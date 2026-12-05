using PS150.Core.Generators;

namespace PS150.Core.Tones
{
    // krok108: soubor přejmenován z _200_Piano.cs na _200_Keyboards.cs a
    // čembalo (dřív číslo 300, vlastní soubor _300_Cembalo.cs - ten je teď
    // ZRUŠENÝ) se přestěhovalo sem jako číslo 203, hned za klavír - ať jsou
    // všechny klávesové nástroje na fyzikálním modelu struny (Karplus-Strong)
    // pohromadě v jednom souboru, protože sdílí stejný engine (PianoVoice/
    // CembaloVoice, viz KarplusStrongString.cs).
    //
    // krok116: StringDecaySeconds/StringBrightness/PickPosition/
    // ExcitationNoiseAmount/StringStiffness se přestěhovaly z plochých polí
    // VoicePreset do VoicePreset.Piano (nový typ PianoPreset, viz 02_WaveType.cs) -
    // "úklid" na přání uživatele, co se těchhle (Karplus-Strong) presetů
    // netýká věcně, jen mění, KAM se zapisují.

    /// <summary>
    /// Ušlechtilé koncertní křídlo Petrof.
    /// Ušlechtilý plstěný úder, dlouhý dozvuk basů a jemné zázněry chóru strun.
    /// Tělo tónu = fyzikální model struny (Karplus-Strong), viz PianoVoice.cs.
    /// </summary>
    public static class _200_Piano_Petrof
    {
        public static VoicePreset Preset => new VoicePreset
        {
            Name = "Piano Petrof",
            Number = 200,
            Instrument = InstrumentType.Piano,
            Temperament = Temperament.Equal,
            Piano = new PianoPreset
            {
                StringDecaySeconds = 9.0,  // Dlouhý ušlechtilý dozvuk
                StringBrightness = 0.82,   // Plný, ne příliš jasný tón  bylo 0.52
                PickPosition = 0.3,           // Měkký úder plstěného kladívka blíž středu struny   bylo 0.15
                ExcitationNoiseAmount = 0.20,  // Trocha texturního šumu k dechu úderu
            },

            // Parametry filtru pro úder kladívka a rozladění strun
            ChiffFilterFreqHz = 450.0, // Měkké plstěné kladívko
            ChiffFilterQ = 1.2,        // Mírná inharmonicita
            ModDepth = 4.0              // Jemné rozladění chóru strun (v CENTECH) pro živost
        };
    }

    /// <summary>
    /// Původní stávající elektronický/syntetický tón (zachován jako #201).
    /// </summary>
    public static class _201_Piano_Eletricke
    {
        public static VoicePreset Preset => new VoicePreset
        {
            Name = "Piano Elektrické",
            Number = 201,
            Instrument = InstrumentType.Piano,
            Temperament = Temperament.QuarterCommaMeantone,
            Piano = new PianoPreset
            {
                StringDecaySeconds = 4.5,  // Kratší, "elektrický" dozvuk
                StringBrightness = 0.40,   // Jasnější, ostřejší tón
                PickPosition = 0.10,
                ExcitationNoiseAmount = 0.10,
            },

            ChiffFilterFreqHz = 1200.0,
            ChiffFilterQ = 1.0,
            ModDepth = 1.5
        };
    }

    /// <summary>
    /// Rozladěné hospodské saloonové piano (Honky-Tonk / Limonádový Joe).
    /// Ostrý úder, silná inharmonicita a silně rozladěný chór strun.
    ///
    /// krok108: StringStiffness tu je explicitně nastavené VÝŠ než výchozí
    /// hodnota z VoicePreset - staré, dlouho neladěné saloonové piano má
    /// typicky nerovnoměrně povolené struny, a tím i výraznější tuhostní
    /// disperzi (ještě "rozjetější" vyšší harmonické). Nové metody z
    /// KarplusStrongString.cs (disperzní all-pass kaskáda + buzení tvarované
    /// podle síly úhozu) na tenhle preset sedí obzvlášť dobře - jsou to
    /// přesně ty samé fyzikální jevy (tuhost struny, síla úhozu), které
    /// dělají honky-tonk piano honky-tonkem.
    /// </summary>
    public static class _202_Piano_LimonadovyJoe
    {
        public static VoicePreset Preset => new VoicePreset
        {
            Name = "Piano Limonádový Joe",
            Number = 202,
            Instrument = InstrumentType.Piano,
            Temperament = Temperament.QuarterCommaMeantone,
            Piano = new PianoPreset
            {
                StringDecaySeconds = 6.0,
                StringBrightness = 0.35,   // Nízké tlumení = drsnější, "rozstřesenější" tón
                PickPosition = 0.06,           // Blízko kraje - drsný, "cinkavý" opotřebovaný tón
                ExcitationNoiseAmount = 0.35,  // Hodně texturního šumu - opotřebovaná plsť/struny
                StringStiffness = 0.55      // krok108 - viz komentář u třídy výš
            },

            ChiffFilterFreqHz = 2200.0, // Opotřebovaná tvrdá plsť až na dřevo
            ChiffFilterQ = 4.5,         // Silná inharmonicita rozladěných strun
            ModDepth = 30.0            // Extrémní rozladění chóru strun (v CENTECH) pro rozstřesený saloonový tón
        };
    }

    /// <summary>
    /// krok108: přestěhováno sem ze ZRUŠENÉHO souboru _300_Cembalo.cs a
    /// přečíslováno z 300 na 203, ať je pohromadě se zbytkem klávesových
    /// nástrojů na fyzikálním modelu struny (viz komentář u souboru).
    ///
    /// Tělo tónu = fyzikální model struny (Karplus-Strong), viz CembaloVoice.cs.
    /// PartialRatios/PartialAmplitudes se u Cembalo presetů nepoužívají -
    /// barvu teď řídí StringBrightness/StringDecaySeconds a ostrost brnknutí
    /// ChiffFilterFreqHz/ChiffFilterQ. Z nových metod (disperze, buzení podle
    /// velocity) cembalo těží jen málo - viz CembaloVoice.cs, kde se
    /// StringStiffness záměrně vůbec nečte z presetu (čembalové struny jsou
    /// tak tenké a málo napjaté, že tuhost je zanedbatelná) a vliv velocity
    /// na buzení je záměrně mnohem slabší než u klavíru (skutečné brčko
    /// brnkne vždy přibližně stejnou silou, bez ohledu na úhoz klávesy).
    /// </summary>
    public static class _203_Cembalo_RandallHopkirk
    {
        public static VoicePreset Preset => new VoicePreset
        {
            Number = 203,
            Name = "Cembalo (Randall & Hopkirk)",
            Instrument = InstrumentType.Cembalo,

            Piano = new PianoPreset
            {
                StringDecaySeconds = 3.5,  // Rychlejší dozvuk než klavír
                StringBrightness = 0.30,   // Jasnější, "kovovější" tón brnkané struny
                PickPosition = 0.09,           // Blízko kraje - typické pro brnknutí brčkem
                ExcitationNoiseAmount = 0.10,  // Brnknutí je "čistší" než úder plsti
            },

            ChiffFilterFreqHz = 3800.0, // Ostré brnknutí brčkem (plectrum)
            ChiffFilterQ = 2.0
        };
    }
}
