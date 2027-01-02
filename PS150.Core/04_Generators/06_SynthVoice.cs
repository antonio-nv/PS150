using System;

namespace PS150.Core.Generators
{
    public abstract class SynthVoice
    {
        protected readonly double SampleRate;
        protected readonly AdsrEnvelope NoteEnvelope = new AdsrEnvelope();
        protected bool HasStarted = false;

        /// <summary>NOVÉ: dynamika úhozu 0..1 (z MIDI velocity). Násobí výsledný vzorek hlasu.
        /// Nastavuje ToneEngine; u varhan zůstává 1 (píšťala nezná dynamiku úhozu).</summary>
        public double Velocity { get; set; } = 1.0;

        // Konec tónu: Až po stisku (HasStarted) a doznění obálky (Idle).
        // VIRTUAL - nástroje s vlastním fyzikálním modelem dozvuku (Bell, Cembalo)
        // si tohle mohou rozšířit o vlastní podmínku (pokles pod práh v dB),
        // místo aby konec tónu určovala jen sdílená ADSR obálka.
        public virtual bool IsFinished => HasStarted && !NoteEnvelope.IsActive;

        protected SynthVoice(double sampleRate)
        {
            SampleRate = sampleRate;
        }

        public virtual void NoteOn()
        {
            HasStarted = true;
            NoteEnvelope.TriggerGate(true);
        }

        public virtual void NoteOff()
        {
            NoteEnvelope.TriggerGate(false);
        }

        /// <summary>
        /// Pomocná jednotná metoda pro posun fáze oscilátoru (0.0 až 1.0)
        /// </summary>
        protected double AdvancePhase(ref double phase, double frequencyMult, double baseFreq)
        {
            phase += (baseFreq * frequencyMult) / SampleRate;
            if (phase >= 1.0) phase -= Math.Floor(phase);
            return phase;
        }

        // krok141: stav pro šumové tvary modulátoru - vytvoří se líně (jen když
        // preset opravdu použije WhiteNoise/PinkNoise), takže periodické tvary
        // (drtivá většina presetů) nemají žádnou dodatečnou zátěž ani paměť navíc.
        private NoiseGenerator? _modWhiteNoiseGen;
        private PinkNoiseGenerator? _modPinkNoiseGen;
        private double _modNoiseSmoothState;

        /// <summary>
        /// krok140/141: tvar LFO modulátoru pro AM/FM (vibrato/tremolo) podle
        /// VoicePreset.ModWaveform - společné pro OrganVoice i BellVoice, ať se to
        /// nepíše dvakrát. phase je 0.0-1.0 (jedna perioda, stejná konvence jako
        /// AdvancePhase výš), vrací hodnotu -1.0 až +1.0 (dřív to bylo vždycky
        /// Math.Sin(phase*2*PI) natvrdo). Sawtooth a Square mají jeden skok na
        /// periodu (resp. dva u Square) - to je normální vlastnost těchhle tvarů,
        /// ne chyba. Triangle je TrapezoidClipped s nulovou plochou částí (stejná
        /// fáze 0 = -1 u obou, jen jiná délka náběhu), žádný klik při přepnutí.
        ///
        /// U WhiteNoise/PinkNoise se phase nepoužije (šum žádnou fázi nemá) -
        /// místo toho se surový šum prožene jednopólovým vyhlazovacím filtrem,
        /// jehož mezní kmitočet je speedHz (= stejné ModSpeedHz, které u
        /// periodických tvarů určuje kmitočet LFO). Žádný nový parametr navíc.
        /// </summary>
        protected double ModulatorValue(double phase, double speedHz, ModWaveform waveform)
        {
            switch (waveform)
            {
                case ModWaveform.Triangle:
                    // 0-0.5: úsečka -1..+1, 0.5-1: úsečka +1..-1.
                    return phase < 0.5
                        ? -1.0 + 4.0 * phase
                        : 3.0 - 4.0 * phase;

                case ModWaveform.TrapezoidClipped:
                    // Po čtvrtperiodách: úsečka -1..+1, konstanta +1, úsečka +1..-1, konstanta -1.
                    if (phase < 0.25) return -1.0 + 8.0 * phase;
                    if (phase < 0.5) return 1.0;
                    if (phase < 0.75) return 1.0 - 8.0 * (phase - 0.5);
                    return -1.0;

                case ModWaveform.Sawtooth:
                    return 2.0 * phase - 1.0;

                case ModWaveform.Square:
                    return phase < 0.5 ? -1.0 : 1.0;

                case ModWaveform.WhiteNoise:
                {
                    _modWhiteNoiseGen ??= new NoiseGenerator();
                    double raw = _modWhiteNoiseGen.NextSample((int)SampleRate);
                    return SmoothNoise(raw, speedHz);
                }

                case ModWaveform.PinkNoise:
                {
                    _modPinkNoiseGen ??= new PinkNoiseGenerator();
                    double raw = _modPinkNoiseGen.NextSample();
                    return SmoothNoise(raw, speedHz);
                }

                default: // ModWaveform.Sine
                    return Math.Sin(phase * 2.0 * Math.PI);
            }
        }

        // krok141: jednopólový IIR dolní propust bez umělého dolního omezení
        // mezní frekvence (na rozdíl od Filters.LowPassFilter, který má floor
        // 20 Hz kvůli zvukovému pásmu - tady naopak chceme klidně desetiny Hz,
        // ModSpeedHz u modulátoru bývá jednotky Hz nebo míň).
        private double SmoothNoise(double rawValue, double cutoffHz)
        {
            double alpha = 1.0 - Math.Exp(-2.0 * Math.PI * Math.Max(cutoffHz, 0.01) / SampleRate);
            _modNoiseSmoothState += alpha * (rawValue - _modNoiseSmoothState);
            return _modNoiseSmoothState;
        }

        /// <summary>
        /// Jednotné generování vzorku pro libovolný nástroj - jeden mono vzorek.
        /// ZMĚNA: dřív tři pásma (BandSample), teď jediný signál; dělení na
        /// hloubky/středy/výšky patří až na výstup (výhybka reproduktorů).
        /// </summary>
        public double GenerateSample(double frequency)
        {
            // Obálka se spočítá automaticky pro VŠECHNY nástroje stejně!
            double envelopeValue = NoteEnvelope.Process((int)SampleRate);

            // Pokud tón nehraje nebo dozněl, šetříme procesor
            if (envelopeValue <= 0.00001 && HasStarted) return default;

            // Zavolá specifický tvar vlny pro daný nástroj (už rozdělený do pásem)
            double rawWave = CalculateWaveform(frequency);

            return rawWave * envelopeValue * Velocity;
        }

        /// <summary>
        /// Každý nástroj zde definuje POUZE svůj jedinečný tvar vlny/zvuku (mono).
        /// </summary>
        protected abstract double CalculateWaveform(double frequency);
    }
}
