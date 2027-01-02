using PS150.Core.Generators;
using System.Drawing;

namespace PS150.Core.Tones
//    Na výběr je ModWaveform.Sine(výchozí, beze změny chování), .Triangle, .TrapezoidClipped, .Sawtooth, .Square.
//    Pokud ten řádek u některého presetu vynecháš, zůstane to Sine jako dosud — nic se nerozbije.



{
    public static class _001_Bombard16     {
        public static VoicePreset Preset => new VoicePreset
        {
            // TADY JE TA ZMĚNA: Přidat přesný typ pole
            Name = "Bombard16Preset",
            Number = 01,
            PartialRatios = new[] { 1.0, 2.0, 3.0, 4.0, 5.0 },
            PartialAmplitudes = new[] { 1.0, 0, 0, 0, 0 },
            ChiffFilterFreqHz = 800.0,
            ChiffFilterQ = 1.2,
            ModType = ModulationType.FM,
            ModWaveform = ModWaveform.WhiteNoise,
            ModSpeedHz = 1500.5,
            ModDepth = 0.08
        };
    }



    public static class _002_ViolnBas16 { 
            public static VoicePreset Preset => new VoicePreset
        {
            // TADY JE TA ZMĚNA: Přidat přesný typ pole
            Name = "ViolnBas16",
            Number = 02,
            PartialRatios = new[] { 1.0, 2.0, 3.0, 4.0, 5.0 },
            PartialAmplitudes = new[] { 1.0, 0.75, 0.60, 0.40, 0.25 },
            ChiffFilterFreqHz = 800.0,
            ChiffFilterQ = 1.2,
            ModType = ModulationType.AM,
            ModSpeedHz = 5.5,
            ModDepth = 0.08
        };
    }

    // krok23: ukázkový rejstřík s AmplitudeEnvelope (viz VoicePreset.cs) -
    // síla alikvot tří uzlů (nejhlubší/prostřední/nejvyšší hraná nota),
    // mezi nimi OrganVoice lineárně interpoluje. Čísla jsou ZATÍM ILUSTRAČNÍ,
    // nahradit po reálné analýze přes PS150.Analyzer.
    public static class _108_VoxCelesta
    {
        private static readonly double[] Harmonics = { 1.0, 2.0, 3.0, 4.0, 5.0, 6.0 };

        private static readonly PartialBreakpoint[] Envelope =
        {
            //                 1.00  2.00  3.00  4.00  5.00  6.00
            new(Note: 36, new[] { 1.00, 0.55, 0.20, 0.08, 0.03, 0.01 }),   // nejhlubší - C2
            new(Note: 60, new[] { 1.00, 0.40, 0.14, 0.05, 0.02, 0.00 }),   // prostřední - C4
            new(Note: 84, new[] { 1.00, 0.25, 0.07, 0.02, 0.00, 0.00 }),   // nejvyšší - C6
        };

        public static VoicePreset Preset => new VoicePreset
        {
            Name = "VoxCelesta",
            Number = 108,
            PartialRatios = Harmonics,
            PartialAmplitudes = Envelope[1].Amplitudes, // uprostřed - fallback, kdyby Envelope někdo vynuloval
            AmplitudeEnvelope = Envelope,
            ChiffFilterFreqHz = 2200.0,
            ChiffFilterQ = 0.9,
            ModType = ModulationType.None,
            ModSpeedHz = 0.0,
            ModDepth = 0.0
        };
    }

    public static class _085_Aeolus
    {
        // Stejně jako u Cembalo presetu - zvuk je "zadrátovaný" v BellVoice,
        // preset zatím jen vybírá zvukový engine.
        public static VoicePreset Preset => new VoicePreset
        {
            Name = "Aeolus",
            Number = 85,
            Instrument = InstrumentType.Bell,

            // Vlastní partiály - klidně i jiný počet než výchozích 7
            PartialRatios = new[] { 0.50, 1.00, 1.19, 1.55, 2.02, 2.60 },
            PartialAmplitudes = new[] { 0.40, 0.60, 0.35, 0.30, 0.55, 0.15 },
            PartialDecayRates = new[] { 0.15, 0.30, 0.60, 0.75, 0.40, 1.20 },

            ChiffFilterFreqHz = 800.0,
            ChiffFilterQ = 1.2,
            ModType = ModulationType.FM,
            ModSpeedHz = 5.5,
            ModDepth = 0.08
        };
    }


    // krok26/32: AmplitudeEnvelope vyexportován z PS150.Analyzer - 3 zachycených tónů (A (velká), a'' (dvojčárkovaná), a''' (tříčárkovaná)), 50 shluků alikvot (tolerance ±45 centů).
    // Čísla ZATÍM nezkontrolována poslechem - ChiffFilter*/Mod* jsou jen výchozí odhady.
    public static class _007_HVTrumpet8
    {
        public static VoicePreset Preset => new VoicePreset
        {
            Name = "HVTrumpet8",
            Number = 7,
            // Zlomky (info): 0.049× (bez zlomku ≤9) | 0.073× (bez zlomku ≤9) | 0.091× (bez zlomku ≤9) | 1/9 (0.111×) | 1/7 (0.142×) | 0.148× (bez zlomku ≤9) | 0.158× (bez zlomku ≤9) | 1/6 (0.170×) | 0.183× (bez zlomku ≤9) | 0.193× (bez zlomku ≤9) | 0.214× (bez zlomku ≤9) | 1/4 (0.245×) | 0.262× (bez zlomku ≤9) | 2/7 (0.279×) | 0.322× (bez zlomku ≤9) | 0.353× (bez zlomku ≤9) | 3/8 (0.382×) | 3/7 (0.419×) | 0.465× (bez zlomku ≤9) | 0.478× (bez zlomku ≤9) | 1/2 (0.502×) | 0.537× (bez zlomku ≤9) | 4/7 (0.564×) | 3/5 (0.594×) | 2/3 (0.676×) | 3/4 (0.760×) | 0.943× (bez zlomku ≤9) | 1 (1.003×) | 1.092× (bez zlomku ≤9) | 3/2 (1.508×) | 2 (2.003×) | 5/2 (2.522×) | 3 (3.005×) | 4 (4.000×) | 5 (5.000×) | 6 (5.999×) | 7 (6.994×) | 8 (7.999×) | 9 (9.003×) | 9.999× (bez zlomku ≤9) | 10.999× (bez zlomku ≤9) | 11.999× (bez zlomku ≤9) | 12.999× (bez zlomku ≤9) | 13.998× (bez zlomku ≤9) | 14.999× (bez zlomku ≤9) | 15.998× (bez zlomku ≤9) | 16.998× (bez zlomku ≤9) | 17.998× (bez zlomku ≤9) | 19.997× (bez zlomku ≤9) | 21.997× (bez zlomku ≤9)
            PartialRatios = new[] { 0.049, 0.073, 0.091, 0.111, 0.142, 0.148, 0.158, 0.170, 0.183, 0.193, 0.214, 0.245, 0.262, 0.279, 0.322, 0.353, 0.382, 0.419, 0.465, 0.478, 0.502, 0.537, 0.564, 0.594, 0.676, 0.760, 0.943, 1.003, 1.092, 1.508, 2.003, 2.522, 3.005, 4.000, 5.000, 5.999, 6.994, 7.999, 9.003, 9.999, 10.999, 11.999, 12.999, 13.998, 14.999, 15.998, 16.998, 17.998, 19.997, 21.997 },
            AmplitudeEnvelope = new PartialBreakpoint[]
            {
                new(Note: 45, new[] { 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.5416, 0.0000, 0.0000, 0.6866, 0.0000, 0.5607, 0.3651, 0.1510, 0.3346, 1.0000, 0.9054, 0.3409, 0.0291, 0.3472, 0.1923, 0.0971, 0.2427, 0.1374, 0.1753, 0.1286, 0.0380, 0.0304, 0.0329 }), // A (velká)
                new(Note: 81, new[] { 0.0000, 0.0000, 0.0000, 0.1635, 0.0000, 0.1889, 0.0000, 0.6568, 0.0000, 0.2283, 0.3315, 0.0000, 0.2108, 0.2407, 0.2134, 0.1826, 0.1883, 0.1787, 0.2061, 0.0000, 1.0000, 0.0000, 0.1693, 0.0000, 0.1527, 0.0000, 0.1637, 0.3726, 0.1689, 0.1960, 0.3479, 0.3696, 0.6968, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 }), // a'' (dvojčárkovaná)
                new(Note: 93, new[] { 0.0330, 0.1118, 0.0689, 0.0338, 0.0569, 0.0000, 0.0189, 0.0270, 0.0207, 0.0000, 0.0000, 0.0241, 0.0000, 0.0257, 0.0000, 0.0000, 0.0190, 0.0000, 0.0000, 0.0263, 0.0213, 0.0338, 0.0202, 0.0216, 0.0000, 0.0240, 0.0000, 1.0000, 0.0000, 0.0000, 0.3398, 0.0000, 0.6222, 0.5592, 0.0326, 0.0208, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 }), // a''' (tříčárkovaná)
            },
            ChiffFilterFreqHz = 800.0, // TODO: doladit poslechem
            ChiffFilterQ = 1.2,        // TODO: doladit poslechem
            ModType = ModulationType.None,
            ModSpeedHz = 0.0,
            ModDepth = 0.0
        };
    }





}