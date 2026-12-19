using System;
using PS150.Core.Effects.Primitives;

namespace PS150.Core.Effects
{
    /// <summary>
    /// krok122: "Hall / Room" efekt pro sluchátkový režim (plná umělá místnost) -
    /// mono vstup (mikrofon), stereo výstup (sluchátka). Viz diskuse v konverzaci:
    /// skládá se z pevných raných odrazů (prostorový dojem, bez modulace) a
    /// difúzního dozvukového "ocasu" (8 komb filtrů + 4 all-pass difuzéry na
    /// kanál, v duchu klasického Freeverbu), jehož zpožďovací linky jsou jemně
    /// modulované pomalým LFO - ne kvůli slyšitelnému vibratu, ale aby se
    /// rozbilo "kovové zvonění" hřebenových rezonancí u udržovaného tónu
    /// (přesně tenhle případ je zpěv/čtené slovo do mikrofonu). Levý a pravý
    /// kanál mají nezávislou modulaci (jiná fáze LFO) a mírně odlišné délky
    /// zpožďovacích linek ("stereospread", stejný trik jako Freeverb) - to dává
    /// přirozenou nekorelovanost L/P, kterou formulář ovládá jako "Šíř".
    ///
    /// Pole formuláře (viz návrh "Hall / Room - varianta SLUCHÁTKA"):
    ///   PreD = PreDelayMs, Size = RoomSize01, RT60 = DecaySeconds, Dif = Diffusion01,
    ///   HFtl = HfDamping01, ErOd = EarlyReflections01, Šíř = Width01, Mix = Mix01.
    ///
    /// Změna PreDelayMs/RoomSize01 za chodu přestaví vnitřní zpožďovací linky
    /// (jiná délka bufferu) - může to způsobit krátké "cvaknutí". Ostatní parametry
    /// (RT60/Dif/HFtl/ErOd/Šíř/Mix) se mění hladce, vzorek po vzorku, beze změny
    /// vnitřních bufferů.
    /// </summary>
    public sealed class RoomSimulator
    {
        private readonly int _sampleRate;

        // ---- ovládací pole (viz formulář) ----
        public double PreDelayMs { get; set; } = 24.0;
        public double RoomSize01 { get; set; } = 0.72;
        public double DecaySeconds { get; set; } = 2.4;
        public double Diffusion01 { get; set; } = 0.85;
        public double HfDamping01 { get; set; } = 0.60;
        public double EarlyReflections01 { get; set; } = 0.35;
        public double Width01 { get; set; } = 0.70;
        public double Mix01 { get; set; } = 0.45;

        // ---- rychlost/hloubka FM modulace zpoždění (interní, nejde o pole formuláře - viz komentář výš) ----
        private const double ModRateHz = 0.31;          // pomalu, ať to nezní jako tremolo
        private const double ModDepthMs = 0.25;         // pod 1 ms - slyšet to je jen jako "hladký" dozvuk, ne jako kolísání výšky
        private const double MaxRingRiskModDepthScale = 2.5;   // krok126: strop prohloubení modulace v rizikovém nastavení, viz Process

        // ---- klasické ladění zpožďovacích linek podle Freeverbu (Jezar at Dreampoint) ----
        // krok125 OPRAVA: tohle jsou PODLE PŮVODNÍHO FREEVERBU POČTY VZORKŮ při 44100 Hz
        // (ne milisekundy, jak tvrdil starý název/komentář - "1617" je 1617 vzorků,
        // tj. cca 36,7 ms při 44100 Hz, ne 1617 ms!). Proto se tu dělí 44100.0, aby
        // vzniklo skutečné trvání v ms, nezávislé na vzorkovacím kmitočtu - ten se
        // uplatní až v DampedCombFilter/AllpassDiffuser přes skutečné _sampleRate.
        // Stará verze počítala "ms" jako (vzorky * rateScale) a pak to ještě jednou
        // násobila vzorkovacím kmitočtem při převodu na vzorky - zpoždění tak rostlo
        // s DRUHOU mocninou vzorkovacího kmitočtu (při 48 kHz z ~37 ms vyšlo přes
        // 2 sekundy na jeden komb filtr - přesně to "echo s nástupem v 4-6 s").
        private static readonly double[] CombSamplesAt44100 = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
        private static readonly double[] AllpassSamplesAt44100 = { 556, 441, 341, 225 };
        private const double StereoSpreadSamples44100 = 23.0;   // posun délky pravého kanálu oproti levému, ve vzorcích při 44100 Hz

        // ---- pre-delay a rané odrazy (čisté zpoždění, beze změny, viz komentář u RebuildIfNeeded) ----
        private ModulatedDelayLine _preDelay = null!;
        private double _preDelaySamples;
        private double[] _earlyTapSamples = Array.Empty<double>();
        private readonly double[] _earlyTapOffsetMs = { 7, 13, 19, 29, 37, 47, 59, 71 };
        private readonly float[] _earlyTapGain = { 0.90f, 0.80f, 0.70f, 0.60f, 0.50f, 0.45f, 0.40f, 0.35f };
        private readonly float[] _earlyTapPan = { -0.8f, 0.7f, -0.6f, 0.5f, -0.4f, 0.3f, -0.2f, 0.1f };

        // ---- difúzní dozvukový ocas, samostatně pro L a P ----
        private DampedCombFilter[] _combsL = Array.Empty<DampedCombFilter>();
        private DampedCombFilter[] _combsR = Array.Empty<DampedCombFilter>();
        private AllpassDiffuser[] _allpassesL = Array.Empty<AllpassDiffuser>();
        private AllpassDiffuser[] _allpassesR = Array.Empty<AllpassDiffuser>();
        private double[] _combSecondsL = Array.Empty<double>();
        private double[] _combSecondsR = Array.Empty<double>();

        private readonly Lfo _lfoL;
        private readonly Lfo _lfoR;
        private double _modDepthSamplesL;
        private double _modDepthSamplesR;

        // ---- cache, aby se drahá přestavba bufferů dělala jen při skutečné změně ----
        private double _builtRoomSize01 = double.NaN;
        private double _builtPreDelayMs = double.NaN;

        public RoomSimulator(int sampleRate)
        {
            _sampleRate = sampleRate;
            _lfoL = new Lfo(sampleRate, 0.0);
            _lfoR = new Lfo(sampleRate, 0.25);   // o čtvrtinu periody posunuto - viz komentář u třídy (Šíř)
        }

        /// <summary>Zpracuje jeden mono vzorek na stereo výstup (levé/pravé ucho).</summary>
        public void Process(float input, out float left, out float right)
        {
            RebuildIfNeeded();

            _preDelay.Write(input);
            float predelayed = _preDelay.Read(_preDelaySamples);

            // --- rané odrazy (prostorový dojem) - čisté zpoždění, žádná modulace ---
            float earlyL = 0f, earlyR = 0f;
            for (int i = 0; i < _earlyTapSamples.Length; i++)
            {
                float tap = _preDelay.Read(_earlyTapSamples[i]);
                float panL = (1f - _earlyTapPan[i]) * 0.5f;
                float panR = (1f + _earlyTapPan[i]) * 0.5f;
                earlyL += tap * _earlyTapGain[i] * panL;
                earlyR += tap * _earlyTapGain[i] * panR;
            }
            float earlyGain = (float)EarlyReflections01;
            earlyL *= earlyGain;
            earlyR *= earlyGain;

            // --- difúzní ocas ---
            double decay = Math.Max(0.1, DecaySeconds);

            // krok126: pojistka proti "kovovému zvonění" - nejvíc hrozí u kombinace
            // dlouhého dozvuku (comby dlouho drží energii) a nízké difúze (all-passy
            // ji nerozetřou). V takové rizikové oblasti FM modulaci komb filtrů
            // prohloubíme (až 2,5x), jinde (jako teď, Dif vysoko) zůstává beze změny -
            // viz MaxRingRiskModDepthScale a odpovídající rezerva v RebuildIfNeeded.
            double ringRisk = Math.Clamp(decay / 4.0, 0.0, 1.0) * Math.Clamp(1.0 - Diffusion01, 0.0, 1.0);
            double modDepthScale = 1.0 + ringRisk * (MaxRingRiskModDepthScale - 1.0);

            double modSamplesL = _modDepthSamplesL * modDepthScale * _lfoL.Next(ModRateHz);
            double modSamplesR = _modDepthSamplesR * modDepthScale * _lfoR.Next(ModRateHz);

            float damping = (float)Math.Clamp(HfDamping01 * 0.90, 0.0, 0.95);
            float allpassGain = (float)Math.Clamp(0.3 + Diffusion01 * 0.4, 0.1, 0.7);

            float tailL = 0f;
            for (int i = 0; i < _combsL.Length; i++)
            {
                float feedback = (float)Math.Pow(10.0, -3.0 * _combSecondsL[i] / decay);
                tailL += _combsL[i].Process(predelayed, feedback, damping, modSamplesL);
            }
            for (int i = 0; i < _allpassesL.Length; i++) tailL = _allpassesL[i].Process(tailL);

            float tailR = 0f;
            for (int i = 0; i < _combsR.Length; i++)
            {
                float feedback = (float)Math.Pow(10.0, -3.0 * _combSecondsR[i] / decay);
                tailR += _combsR[i].Process(predelayed, feedback, damping, modSamplesR);
            }
            for (int i = 0; i < _allpassesR.Length; i++) tailR = _allpassesR[i].Process(tailR);

            // Šíř: 0 = pravé ucho dostane stejný dozvuk jako levé (mono dozvuk, oba
            // chody se stejně počítají, jen se nepoužije rozdíl), 1 = pravé ucho má
            // svůj vlastní, nezávisle modulovaný a jinak laděný dozvuk.
            float width = (float)Math.Clamp(Width01, 0.0, 1.0);
            float tailRMixed = tailL * (1f - width) + tailR * width;

            float wetL = (earlyL + tailL) * 0.5f;
            float wetR = (earlyR + tailRMixed) * 0.5f;

            float mix = (float)Math.Clamp(Mix01, 0.0, 1.0);
            left = input * (1f - mix) + wetL * mix;
            right = input * (1f - mix) + wetR * mix;
        }

        /// <summary>
        /// Přestaví pre-delay/rané odrazy/komb filtry podle aktuálního RoomSize01 a
        /// PreDelayMs - voláno z Process, ale fakticky pracuje jen tehdy, když se
        /// některá z těch dvou hodnot od posledního volání skutečně změnila (jinak
        /// by se muselo dokola zahazovat a znovu stavět pole bufferů, viz komentář
        /// u třídy o "cvaknutí").
        /// </summary>
        private void RebuildIfNeeded()
        {
            if (RoomSize01 == _builtRoomSize01 && PreDelayMs == _builtPreDelayMs) return;

            double sizeScale = 0.5 + Math.Clamp(RoomSize01, 0.0, 1.0) * 1.0;   // 0.5x .. 1.5x

            double maxTapMs = 0;
            foreach (double ms in _earlyTapOffsetMs) maxTapMs = Math.Max(maxTapMs, ms);

            double maxPreDelayMs = 100.0;   // viz rozsah pole PreD v AdjustRoomParameter (Program.cs)
            double preDelayBufferMs = maxPreDelayMs + maxTapMs * 1.5 + 20.0;   // rezerva
            int preDelaySamplesBuf = (int)(preDelayBufferMs * 0.001 * _sampleRate) + 8;

            _preDelay = new ModulatedDelayLine(preDelaySamplesBuf);
            _preDelaySamples = Math.Clamp(PreDelayMs, 0.0, maxPreDelayMs) * 0.001 * _sampleRate;

            _earlyTapSamples = new double[_earlyTapOffsetMs.Length];
            for (int i = 0; i < _earlyTapOffsetMs.Length; i++)
            {
                _earlyTapSamples[i] = _preDelaySamples + _earlyTapOffsetMs[i] * sizeScale * 0.001 * _sampleRate;
            }

            // krok126: rezerva počítaná pro nejhlubší možnou modulaci (viz ringRisk
            // v Process), ne jen základní ModDepthMs - jinak by ModulatedDelayLine
            // prohloubenou modulaci v rizikovém nastavení tiše ořízla.
            int modMarginSamples = (int)(ModDepthMs * MaxRingRiskModDepthScale * 0.001 * _sampleRate) + 4;

            _combsL = new DampedCombFilter[CombSamplesAt44100.Length];
            _combsR = new DampedCombFilter[CombSamplesAt44100.Length];
            _combSecondsL = new double[CombSamplesAt44100.Length];
            _combSecondsR = new double[CombSamplesAt44100.Length];

            for (int i = 0; i < CombSamplesAt44100.Length; i++)
            {
                // krok125: samples@44100 -> skutečné ms (nezávisle na _sampleRate) -
                // ten se uplatní až uvnitř DampedCombFilter, viz komentář u polí výš.
                double msL = CombSamplesAt44100[i] / 44100.0 * 1000.0 * sizeScale;
                double msR = (CombSamplesAt44100[i] + StereoSpreadSamples44100) / 44100.0 * 1000.0 * sizeScale;

                _combsL[i] = new DampedCombFilter(_sampleRate, msL, modMarginSamples);
                _combsR[i] = new DampedCombFilter(_sampleRate, msR, modMarginSamples);
                _combSecondsL[i] = _combsL[i].BaseDelaySeconds;
                _combSecondsR[i] = _combsR[i].BaseDelaySeconds;
            }

            _allpassesL = new AllpassDiffuser[AllpassSamplesAt44100.Length];
            _allpassesR = new AllpassDiffuser[AllpassSamplesAt44100.Length];

            for (int i = 0; i < AllpassSamplesAt44100.Length; i++)
            {
                double msL = AllpassSamplesAt44100[i] / 44100.0 * 1000.0 * sizeScale;
                double msR = (AllpassSamplesAt44100[i] + StereoSpreadSamples44100) / 44100.0 * 1000.0 * sizeScale;

                int samplesL = Math.Max(4, (int)(msL * 0.001 * _sampleRate));
                int samplesR = Math.Max(4, (int)(msR * 0.001 * _sampleRate));

                _allpassesL[i] = new AllpassDiffuser(samplesL);
                _allpassesR[i] = new AllpassDiffuser(samplesR);
            }

            _modDepthSamplesL = ModDepthMs * 0.001 * _sampleRate;
            _modDepthSamplesR = ModDepthMs * 0.001 * _sampleRate;

            _builtRoomSize01 = RoomSize01;
            _builtPreDelayMs = PreDelayMs;
        }
    }
}
