using System;

namespace PS150.Core.Generators
{
    /// <summary>
    /// Fyzikální model elektrického piana (Rhodes/Wurlitzer-like) - krok107.
    ///
    /// NENÍ to struna jako PianoVoice/CembaloVoice - zdrojem zvuku je kovový
    /// "tine" (ladičkový hrot, Rhodes) nebo jazýček (reed, Wurlitzer), tedy
    /// fyzikálně TUHÝ NOSNÍK rozkmitaný úderem kladívka, ne napjatá struna.
    /// Vlastní frekvence tuhého nosníku NEJSOU harmonické - jsou dané poměry
    /// ohybových módů podle Euler-Bernoulliho teorie nosníku vetknutého na
    /// jednom konci (clamped-free beam). Proto tenhle hlas nejede na
    /// KarplusStrongString, ale na STEJNOU modální syntézu jako BellVoice.cs
    /// (zvon je taky tuhé těleso s vlastními, neharmonickými módy) - jen s
    /// jinými poměry partiálů a s navíc přidanou nelinearitou snímače.
    ///
    /// Partiály (DefaultPartialRatios) jsou idealizovaný model vetknutého
    /// nosníku bez tlumení - poměry druhých mocnin kořenů frekvenční rovnice
    /// ohybového kmitání (1 : 6.27 : 17.55 : 34.39 : 56.84). Obecný fyzikální
    /// model, ne změřený vzorek konkrétního nástroje - stejný duch jako u
    /// BellVoice.cs. Lze přepsat vlastní tabulkou v presetu
    /// (VoicePreset.PartialRatios/PartialAmplitudes/PartialDecayRates).
    ///
    /// DOZVUK - krok107, VÝSLOVNĚ ZACHOVANÝ osvědčený mechanismus z
    /// BellVoice.cs (na výslovnou žádost v diskuzi k projektu): konec tónu
    /// určuje pokles nejhlasitějšího partiálu pod práh SilenceThresholdDb,
    /// ne pevně daný čas - stejný mechanismus jako u zvonu, jen s jinou
    /// (menší, neharmonickou) sadou partiálů. Na rozdíl od zvonu ale
    /// elektrické piano NEIGNORUJE NoteOff - skutečný Rhodes/Wurlitzer má na
    /// klávese tlumítko (damper), které tón po puštění klávesy zkrátí (viz
    /// Release v ConfigureEnvelope) - v tomhle se chová spíš jako Piano/
    /// CembaloVoice než jako BellVoice.
    ///
    /// NELINEARITA SNÍMAČE ("bark", VoicePreset.PickupBarkAmount): napětí
    /// indukované do elektromagnetického/elektrostatického snímače závisí
    /// nelineárně na vzdálenosti kmitajícího tělesa od snímače, což se u
    /// silného úhozu projeví jako krátký, rychle odeznívající přídavný tón
    /// o oktávu výš. Modeluje se jako další partiál (poměr 2.0), jehož síla
    /// roste s DRUHOU MOCNINOU dynamiky úhozu (velocity) - čím tvrději, tím
    /// víc "bark", při jemném doteku prakticky žádný.
    /// </summary>
    public class ElectricPianoVoice : SynthVoice
    {
        private readonly double[] _phases;
        private double _elapsedSeconds;

        private readonly double[] _partialRatios;
        private readonly double[] _partialAmplitudes;
        private readonly double[] _partialDecayRates;

        // Idealizovaný model vetknutého nosníku (clamped-free beam) bez
        // tlumení - viz komentář u třídy. Obecný model, ne měřený vzorek.
        private static readonly double[] DefaultPartialRatios =
        {
            1.000, 6.267, 17.55, 34.39, 56.84
        };
        private static readonly double[] DefaultPartialAmplitudes =
        {
            1.00, 0.55, 0.25, 0.12, 0.06
        };
        private static readonly double[] DefaultPartialDecayRates =
        {
            0.40, 1.00, 2.00, 3.20, 4.50
        };

        // "Bark" - nelinearita snímače, viz komentář u třídy. Samostatný
        // partiál o oktávu výš (poměr 2.0), síla roste s velocity^2.
        private const double BarkRatio = 2.0;
        private const double BarkDecayRate = 7.0;
        private double _barkPhase;
        private readonly double _barkAmplitude; // 0 = bez nelinearity (čistý modální tón)

        private readonly double _strikeVelocity01; // 0..1, NEOVLIVŇUJE hlasitost (tu řeší SynthVoice.Velocity)

        // --- Konec tónu podle prahu, ne (jen) podle pevného času - stejný
        // mechanismus jako BellVoice.cs, viz komentář u třídy. ---
        private const double SilenceThresholdDb = -90.0;
        private static readonly double SilenceThresholdLinear = Math.Pow(10.0, SilenceThresholdDb / 20.0);
        private double _lastPeakPartialLevel = 1.0;

        public ElectricPianoVoice(double sampleRate) : base(sampleRate)
        {
            _partialRatios = DefaultPartialRatios;
            _partialAmplitudes = DefaultPartialAmplitudes;
            _partialDecayRates = DefaultPartialDecayRates;
            _phases = new double[_partialRatios.Length];

            _strikeVelocity01 = 1.0;
            _barkAmplitude = 0.35;

            ConfigureEnvelope();
        }

        // krok107: preset (volitelná vlastní tabulka partiálů, viz
        // VoicePreset.PartialRatios/PartialAmplitudes/PartialDecayRates a
        // PickupBarkAmount) + velocity (0..1, z MIDI úhozu) - mění jen sílu
        // "bark" nelinearity, NE hlasitost tónu.
        public ElectricPianoVoice(VoicePreset preset, double velocity, double sampleRate) : base(sampleRate)
        {
            _strikeVelocity01 = Math.Clamp(velocity, 0.0, 1.0);

            bool customPartials =
                preset?.PartialRatios != null &&
                preset.PartialAmplitudes != null &&
                preset.PartialDecayRates != null &&
                preset.PartialRatios.Length == preset.PartialAmplitudes.Length &&
                preset.PartialRatios.Length == preset.PartialDecayRates.Length;

            if (customPartials)
            {
                _partialRatios = preset.PartialRatios;
                _partialAmplitudes = preset.PartialAmplitudes;
                _partialDecayRates = preset.PartialDecayRates;
            }
            else
            {
                if (preset?.PartialRatios != null || preset?.PartialAmplitudes != null || preset?.PartialDecayRates != null)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ElectricPianoVoice] Preset '{preset?.Name}' má nekompletní/nesouhlasící partiály - použit výchozí model.");
                }

                _partialRatios = DefaultPartialRatios;
                _partialAmplitudes = DefaultPartialAmplitudes;
                _partialDecayRates = DefaultPartialDecayRates;
            }

            _phases = new double[_partialRatios.Length];
            // krok116: PickupBarkAmount se přestěhoval z VoicePreset do
            // VoicePreset.ElectricPiano (ElectricPianoPreset) - viz 02_WaveType.cs.
            _barkAmplitude = preset != null ? Math.Clamp(preset.ElectricPiano.PickupBarkAmount, 0.0, 1.0) : 0.35;

            ConfigureEnvelope();
        }

        private void ConfigureEnvelope()
        {
            // Rychlý náběh (úder kladívka o tine/jazýček), sustain na 1.0 -
            // dozvuk řeší výhradně fyzikální model partiálů (PartialDecayRates),
            // stejně jako u BellVoice.cs. Na rozdíl od zvonu má ale elektrické
            // piano skutečné tlumítko - Release zkrátí tón po puštění klávesy.
            NoteEnvelope.AttackTime = 0.001f;
            NoteEnvelope.DecayTime = 0.01f;
            NoteEnvelope.SustainLevel = 1.0f;
            NoteEnvelope.ReleaseTime = 0.35f;
        }

        public override void NoteOn()
        {
            base.NoteOn();
            _elapsedSeconds = 0.0;
            _lastPeakPartialLevel = 1.0;
        }

        // krok107 - DŮLEŽITÉ: na rozdíl od BellVoice.cs se tohle NEPŘEPISUJE na
        // prázdné tělo - elektrické piano má skutečné tlumítko na klávese,
        // takže NoteOff normálně spustí Release v ADSR obálce (viz base.NoteOff
        // v SynthVoice), stejně jako u Piano/CembaloVoice.

        public override bool IsFinished =>
            base.IsFinished || (HasStarted && _lastPeakPartialLevel < SilenceThresholdLinear);

        protected override double CalculateWaveform(double frequency)
        {
            double sum = 0.0;
            double peakLevel = 0.0;

            for (int i = 0; i < _partialRatios.Length; i++)
            {
                double phase = AdvancePhase(ref _phases[i], _partialRatios[i], frequency);
                double decay = Math.Exp(-_elapsedSeconds * _partialDecayRates[i]);
                double level = _partialAmplitudes[i] * decay;

                sum += Math.Sin(phase * 2.0 * Math.PI) * level;

                if (level > peakLevel) peakLevel = level;
            }

            // "Bark" - nelinearita snímače (viz komentář u třídy): extra
            // partiál o oktávu výš, jehož síla roste s druhou mocninou
            // dynamiky úhozu a odeznívá mnohem rychleji než hlavní partiály.
            // Záměrně NEVSTUPUJE do peakLevel - konec tónu (IsFinished) má
            // určovat doznění HLAVNÍHO tónu, ne krátký nástupní "bark".
            if (_barkAmplitude > 0.0001)
            {
                double barkPhase = AdvancePhase(ref _barkPhase, BarkRatio, frequency);
                double barkDecay = Math.Exp(-_elapsedSeconds * BarkDecayRate);
                double barkLevel = _barkAmplitude * _strikeVelocity01 * _strikeVelocity01 * barkDecay;

                sum += Math.Sin(barkPhase * 2.0 * Math.PI) * barkLevel;
            }

            _lastPeakPartialLevel = peakLevel;
            _elapsedSeconds += 1.0 / SampleRate;

            // Normalizace - stejný duch jako u BellVoice.cs, ať hlas nepřebuzuje výstup.
            return sum * 0.35;
        }
    }
}
