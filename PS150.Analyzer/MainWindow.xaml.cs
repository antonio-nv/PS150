using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NAudio.Wave;
using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;
using ScottPlot;

using Window = System.Windows.Window;
using MediaColor = System.Windows.Media.Color; // ALIAS PRO VYŘEŠENÍ CHYBY CS0104

namespace PS150.Analyzer
{
    public partial class MainWindow : Window
    {
        private WaveInEvent? _waveIn;
        private const int SampleRate = 44100;

        private int _fftSize = 8192;
        private float[] _sampleBuffer = new float[8192];
        private int _bufferIndex = 0;

        private DateTime _lastRenderTime = DateTime.MinValue;
        private bool _waitForSnap = false;
        private bool _isMeasuringSnap = false;

        // krok28/32: zachycené kroky rozestavěné sekvence (Kroků >= 2, mód
        // VARHANY) - klíč je INDEX KROKU (0-based, NE MIDI nota - viz
        // _sequenceStepIndex níž), hodnota je (MIDI nota, seznam (poměr k
        // dominantě, poměrná amplituda)), přesně jak to vrací
        // AnalyzeOrganSubAndHarmonics (krok32: poměr je teď SKUTEČNÉ, nezaokrouhlené
        // číslo, ne index celočíselné harmonické). Díky klíčování podle kroku
        // (ne podle noty) jde kdykoli ◀/▶ přepnout zpátky na libovolný už
        // zachycený krok a přepsat ho novým SNAPem, aniž by se to dotklo
        // ostatních kroků - viz BtnPrevNote_Click/BtnNextNote_Click.
        // Z tohohle se v ExportAmplitudeEnvelopeMethod poskládá hotová metoda
        // presetu s AmplitudeEnvelope - viz BtnExportSequence_Click.
        private readonly System.Collections.Generic.Dictionary<int, (int MidiNote, System.Collections.Generic.List<(double Ratio, double Amp)> Harmonics)> _sequenceCaptures
            = new System.Collections.Generic.Dictionary<int, (int MidiNote, System.Collections.Generic.List<(double Ratio, double Amp)> Harmonics)>();

        // krok28: který krok rozestavěné sekvence je teď "na mušce" - SNAP ho
        // zachytí/přepíše, ◀/▶ mezi kroky PŘEPÍNAJÍ (0-based index), ale NIC
        // nemění na vybrané notě/oktávě - tu pořád zadáváš ručně v comboboxech.
        private int _sequenceStepIndex = 0;

        public MainWindow()
        {
            InitializeComponent();
            LoadMicrophones();
            InitFftOptions();
            InitNoteSelectors();
            SetupPlot();
            UpdateFrequencyAxisTicks(); // krok27: přepíše výchozí "kulaté" popisky z SetupPlot oktávami výchozí noty
            UpdateModeVisibility(); // krok33: výchozí mód je ŠUM (IsSelected v XAML) - hned schovat nepatřičné ovládací prvky
            StartAudioCapture();
        }

        // krok24: C, C#, D... anglická konvence - žádné české Cis/Es/H/B, ať
        // nevzniká zbytečná diskuse, které písmeno znamená co.
        private static readonly string[] NoteNames =
            { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

        private void InitNoteSelectors()
        {
            ComboNoteName.ItemsSource = NoteNames;
            ComboNoteName.SelectedItem = "A";

            var octaves = System.Linq.Enumerable.Range(-1, 11) // -1 .. 9
                .Select(o => o.ToString(CultureInfo.InvariantCulture)).ToList();
            ComboOctave.ItemsSource = octaves;
            ComboOctave.SelectedItem = "2"; // výchozí A2, jako v dosavadních příkladech

            // krok25: počet předem plánovaných tónů sekvence - 1 = bez aproximace
            // (jako doteď), 2+ = zapne ukládání do sekvence pro export (viz
            // CaptureSequenceTone). krok27: žádný "Krok (půltóny)" mezi nimi už
            // není - rejstříky se měří po 2-3 bodech přes celé oktávy, ne po
            // hustých půltónových krocích, takže se každý naplánovaný tón zadává
            // přímo v comboboxech Nota/Oktáva, ne přes vypočtený interval.
            ComboStepCount.ItemsSource = System.Linq.Enumerable.Range(1, 8)
                .Select(n => n.ToString(CultureInfo.InvariantCulture)).ToList();
            ComboStepCount.SelectedItem = "1";

            UpdateHelmholtzLabel(); // pro jistotu, i kdyby SelectionChanged výš nestihl proběhnout
            UpdateSequenceStepDisplay();
        }

        private void NoteCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateHelmholtzLabel();
            UpdateFrequencyAxisTicks();
        }

        // krok28: změna počtu plánovaných kroků - aktuální index sekvence
        // se ořízne, ať nezůstane mimo rozsah, zobrazení "Krok X/N" se
        // aktualizuje a znovu se vyhodnotí, jestli je sekvence kompletní
        // (Export metody).
        private void ComboStepCount_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int maxIndex = Math.Max(0, GetStepCount() - 1);
            if (_sequenceStepIndex > maxIndex) _sequenceStepIndex = maxIndex;
            UpdateSequenceStepDisplay();
            UpdateExportEnabled();
        }

        private int GetStepCount()
        {
            if (ComboStepCount?.SelectedItem is string s && int.TryParse(s, out int n) && n >= 1) return n;
            return 1;
        }

        // krok33: 0 = VARHANY, 1 = ZVON, 2 = ŠUM - viz ComboMagicMode v XAML.
        private const int ModeOrgan = 0;
        private const int ModeBell = 1;
        private const int ModeNoise = 2;

        private void ComboMagicMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateModeVisibility();
        }

        // krok33: úklid - každý mód Kouzla potřebuje jiný podmnožinu ovládacích
        // prvků. VARHANY: nota (dominanta) + vícebodová sekvence + export.
        // ZVON: nota (dominanta, podle níž se počítají poměry alikvot stejně
        // jako u píšťal) + export, ale VŽDY jen jedno jediné měření (jeden
        // úder) - žádná sekvence, Kroků se proto vynutí na 1. ŠUM: nemá výšku
        // ani export VoicePresetu (zatím) - schová se nota, sekvence, SNAP
        // i export úplně.
        private void UpdateModeVisibility()
        {
            if (PanelNote == null) return; // při startu, než se XAML dotáhne

            int mode = ComboMagicMode.SelectedIndex;
            bool isOrgan = mode == ModeOrgan;
            bool isNoise = mode == ModeNoise;

            PanelNote.Visibility = isNoise ? Visibility.Collapsed : Visibility.Visible;
            PanelSequence.Visibility = isOrgan ? Visibility.Visible : Visibility.Collapsed;
            BtnSnap.Visibility = isNoise ? Visibility.Collapsed : Visibility.Visible;
            PanelExport.Visibility = isNoise ? Visibility.Collapsed : Visibility.Visible;

            // ZVON (a kdyby ŠUM časem taky dostal export) je vždycky "jedno
            // měření" - vynutíme Kroků=1, ať sdílená sekvenční logika
            // (GetStepCount/CaptureSequenceTone/UpdateExportEnabled) funguje
            // beze změny a Export je aktivní hned po prvním úspěšném SNAPu.
            if (!isOrgan && ComboStepCount != null)
                ComboStepCount.SelectedItem = "1";

            // Přepnutí módu vždycky začíná čistou sekvencí, ať do exportu
            // nezůstanou viset záznamy z předchozího módu/rejstříku.
            ResetSequence("[SEKVENCE] Nový mód Kouzla - vynulováno.");
        }

        // krok25: tradiční varhanářské/hudební označení oktávy (subkontra, kontra,
        // velká, malá, jednočárkovaná...) vedle GM čísla - to je ten tvar, kterým
        // se domlouváš s varhaníkem, ne "C#4". Apostrofy místo horních indexů
        // (c', c''...) - běžný a bezpečný zápis, když nejsou k dispozici notové znaky.
        private static readonly string[] CzechNoteNames =
            { "C", "Cis", "D", "Dis", "E", "F", "Fis", "G", "Gis", "A", "B", "H" };

        private static readonly string[] LowOctaveNames =
            { "velká", "kontra", "subkontra", "sub-subkontra" };

        private static readonly string[] HighOctaveNames =
            { "malá", "jednočárkovaná", "dvojčárkovaná", "tříčárkovaná", "čtyřčárkovaná", "pětičárkovaná", "šestičárkovaná" };

        private static string FormatHelmholtz(int midiNote)
        {
            int pitchClass = midiNote % 12;
            int scientificOctave = midiNote / 12 - 1; // stejné číslování jako ComboOctave (c1 = C4 = MIDI 60)
            string baseName = CzechNoteNames[pitchClass];

            if (scientificOctave <= 2)
            {
                int commas = Math.Clamp(2 - scientificOctave, 0, LowOctaveNames.Length - 1);
                string mark = new string(',', commas);
                return $"{baseName}{mark} ({LowOctaveNames[commas]})";
            }
            else
            {
                int ticks = Math.Clamp(scientificOctave - 3, 0, HighOctaveNames.Length - 1);
                string lower = char.ToLowerInvariant(baseName[0]) + baseName.Substring(1);
                string mark = ticks == 0 ? "" : new string('\'', ticks);
                return $"{lower}{mark} ({HighOctaveNames[ticks]})";
            }
        }

        private void UpdateHelmholtzLabel()
        {
            if (TxtHelmholtz == null) return; // při startu, než se XAML dotáhne

            // krok35: na přání doplněn i kmitočet v Hz vedle číselné oktávy
            // (ComboOctave, -1..9) a čárkovaného značení (FormatHelmholtz) -
            // všechny tři způsoby pohromadě, ať se dá oktáva trefit podle oka
            // přímo proti vodorovné ose grafu (ta je taky v Hz), ne jen odhadem.
            int midiNote = GetSelectedMidiNote();
            double freqHz = MidiNoteToFrequency(midiNote);
            TxtHelmholtz.Text = string.Format(CultureInfo.InvariantCulture,
                "= {0} ({1:F1} Hz)", FormatHelmholtz(midiNote), freqHz);
        }

        // krok24: MIDI číslo z vybrané noty/oktávy (C4 = střední C = 60, stejně jako v Core).
        private int GetSelectedMidiNote()
        {
            int pitchClass = Math.Max(0, ComboNoteName.SelectedIndex);
            int octave = int.Parse((string)(ComboOctave.SelectedItem ?? "2"), CultureInfo.InvariantCulture);
            return (octave + 1) * 12 + pitchClass;
        }

        private void SetSelectedMidiNote(int midiNote)
        {
            midiNote = Math.Clamp(midiNote, 0, 119); // horní mez B9 - víc, než kam ladička varhan sahá
            ComboNoteName.SelectedIndex = midiNote % 12;
            ComboOctave.SelectedItem = (midiNote / 12 - 1).ToString(CultureInfo.InvariantCulture);
        }

        // krok28: ◀/▶ teď přepínají mezi KROKY rozestavěné sekvence (index
        // _sequenceStepIndex), NE mezi půltóny/notami - Nota/Oktáva se tím
        // vůbec nemění, pořád je zadáváš ručně pro aktuální krok sám. Mimo
        // sekvenci (Kroků=1) obě tlačítka jen zůstanou na jediném kroku 1/1,
        // nic se neděje - note navigaci přes ně žádnou neprovádíme.
        private void BtnNextNote_Click(object sender, RoutedEventArgs e) => StepSequenceIndex(+1);
        private void BtnPrevNote_Click(object sender, RoutedEventArgs e) => StepSequenceIndex(-1);

        private void StepSequenceIndex(int direction)
        {
            int maxIndex = Math.Max(0, GetStepCount() - 1);
            _sequenceStepIndex = Math.Clamp(_sequenceStepIndex + direction, 0, maxIndex);
            UpdateSequenceStepDisplay();
        }

        // krok28: jen zobrazení "Krok X/N" - NENÍ to zadávací pole, mění se
        // výhradně přes ◀/▶ (StepSequenceIndex) nebo při změně Kroků.
        private void UpdateSequenceStepDisplay()
        {
            if (TxtSequenceStep == null) return; // při startu, než se XAML dotáhne
            int planned = GetStepCount();
            TxtSequenceStep.Text = string.Format(CultureInfo.InvariantCulture, "{0}/{1}", _sequenceStepIndex + 1, planned);
        }





        // krok29: volá se teď na KAŽDÉM kompletním snímku (graf i rozbor běží
        // pořád živě, žádné zamrzávání) - "isSnapCapture" říká, jestli je
        // tenhle konkrétní snímek ten, co vznikl kvůli stisku SNAP (viz
        // OnAudioDataAvailable), a smí se tedy zapsat do sekvence. Sekvenční
        // stavový řádek se ale ukazuje VŽDY (i mezi SNAPy), ať je vidět postup.
        private void ApplyMagicAnalysis(double[] freqsLog, double[] magnitudesDb, double[] freqsHz, bool isSnapCapture)
        {
            int selectedMode = ComboMagicMode.SelectedIndex;
            string resultText = "";

            switch (selectedMode)
            {
                case 0: // 🎹 VARHANY: Píky seřazené podle síly + násobky (včetně subharmonických < 1.0x)
                    resultText = AnalyzeOrganSubAndHarmonics(freqsHz, magnitudesDb, out var harmonics);

                    // krok26/28/29/30: sekvence (i jednokroková, Kroků=1 - jediný
                    // tón, žádná aproximace) se zapisuje do aktuálního kroku
                    // (_sequenceStepIndex, přepínaný ◀/▶) JEN na snímku vzniklém
                    // ze SNAP. Stav sekvence (i chybu zápisu, když se tenhle snímek
                    // nepodařilo vyhodnotit) se dopisuje pod výpis PRŮBĚŽNĚ, při
                    // každém živém snímku - ne jen po úspěšném zápisu, ať je vidět,
                    // že SNAP něco nezachytil, a ne jen ticho.
                    if (isSnapCapture)
                    {
                        if (harmonics != null)
                        {
                            CaptureSequenceTone(_sequenceStepIndex, GetSelectedMidiNote(), harmonics);
                        }
                        else
                        {
                            resultText += "\n\n[SEKVENCE] SNAP se NEPOVEDLO zapsat - analýza nenašla žádnou harmonickou (viz zpráva výš). Krok zůstává nezachycen, zkus SNAP znovu.";
                        }
                    }
                    resultText += "\n\n" + BuildSequenceStatusLine();
                    break;

                case 1: // 🔔 ZVONY: stejný princip jako VARHANY (dominanta podle
                        // zadané noty + VŠECHNA lokální maxima jako poměr k ní),
                        // ale vždycky jen JEDNO měření (jeden úder) - Kroků je
                        // vynuceno na 1 (viz UpdateModeVisibility), takže Export
                        // je aktivní hned po prvním úspěšném SNAPu.
                    resultText = AnalyzeBellSubAndHarmonics(freqsHz, magnitudesDb, out var bellHarmonics);

                    if (isSnapCapture)
                    {
                        if (bellHarmonics != null)
                        {
                            CaptureSequenceTone(_sequenceStepIndex, GetSelectedMidiNote(), bellHarmonics);
                        }
                        else
                        {
                            resultText += "\n\n[SEKVENCE] SNAP se NEPOVEDLO zapsat - analýza nenašla žádnou harmonickou (viz zpráva výš). Zkus SNAP znovu.";
                        }
                    }
                    resultText += "\n\n" + BuildSequenceStatusLine();
                    break;

                case 2: // 🥁 ŠUMY: Detekce vrcholku kopce, šířky základny a spádu v dB
                    resultText = AnalyzeNoiseShape(freqsHz, magnitudesDb);
                    break;
            }

            TxtMagicOutput.Text = resultText;
        }

        // 🎹 KOUZLO 1: VARHANY (krok32: dominanta podle zadané noty, VŠECHNA
        // lokální maxima v celém spektru jako samostatné alikvoty, se SKUTEČNÝM
        // (nezaokrouhleným) poměrem k dominantě - nižší i vyšší než 1.0,
        // soudělná i nesoudělná. U reálné píšťaly nemá smysl předpokládat
        // čistou harmonickou řadu jako u struny/zvonu.)
        private string AnalyzeOrganSubAndHarmonics(double[] freqs, double[] dbs)
        {
            return AnalyzeOrganSubAndHarmonics(freqs, dbs, out _);
        }

        // krok26/32: stejná analýza jako doteď (beze změny chování/výstupu pro
        // Kroků=1), jen navíc přes "out" vrací STRUKTUROVANÁ data (poměr k
        // dominantě + poměrná amplituda), ne jen hotový text - aby je šlo
        // ukládat do _sequenceCaptures pro pozdější export AmplitudeEnvelope
        // (viz CaptureSequenceTone / ExportAmplitudeEnvelopeMethod níž).
        // "harmonics" zůstane null, pokud se analýza nepovedla (žádný pík).
        private string AnalyzeOrganSubAndHarmonics(double[] freqs, double[] dbs, out System.Collections.Generic.List<(double Ratio, double Amp)> harmonics)
            => AnalyzeDominantAndPartials(freqs, dbs, "VARHANY", -75.0, out harmonics);

        // krok33: ZVON - stejný princip jako u VARHAN (dominanta podle zadané
        // noty + VŠECHNA lokální maxima jako jejich syrový poměr k ní), žádný
        // samostatný algoritmus navíc - u reálné píšťaly i zvonu stejně nemá
        // smysl předpokládat čistou harmonickou řadu. Jediný rozdíl je nižší
        // práh (-70 dB, zvon zvoní hlasitěji/čistěji než tichá píšťala) a jiný
        // popisek ve výpisu.
        private string AnalyzeBellSubAndHarmonics(double[] freqs, double[] dbs, out System.Collections.Generic.List<(double Ratio, double Amp)> harmonics)
            => AnalyzeDominantAndPartials(freqs, dbs, "ZVON", -70.0, out harmonics);

        // krok34: tolerance (v centech) a strop na čitatele/jmenovatele pro
        // hledání "hezkých" zlomků (viz TrySimplestFractionInInterval níž) -
        // ±45 centů je STEJNÁ hodnota, jakou už kód používal na shlukování
        // naměřených poměrů napříč sekvencí (clusterToleranceCents v
        // ExportAmplitudeEnvelopeMethod) - schválně stejné číslo, ať se obě
        // tolerance (shlukování i zlomky) chovají konzistentně. Strop 9 podle
        // dohody - zvyš na 13 (nebo jinam), pokud se 9 ukáže v praxi jako
        // zbytečně přísné (málo zlomků se "trefí").
        private const double FractionSnapToleranceCents = 45.0;
        private const int FractionMaxTerm = 9;

        // krok34: nejjednodušší zlomek p/q (čitatel i jmenovatel <= maxTerm)
        // ležící v intervalu [lo, hi] - založeno na řetězových zlomcích /
        // Stern-Brocotově stromu. Teorie: nejlepší racionální aproximace
        // čísla jsou vždy konvergenty jeho řetězového zlomku, žádný jiný
        // zlomek se stejným nebo menším jmenovatelem není blíž. Místo
        // zlomkování JEDNOHO naměřeného čísla se tu rovnou hledá nejjednodušší
        // zlomek konzistentní s CELÝM intervalem okolo něj (±tolerance v
        // centech) - díky tomu při opakovaných měřeních téhož alikvotu
        // (mírně jiný šum pokaždé) vyjde POKAŽDÉ stejný zlomek, dokud se
        // měření nedostane za hranici sousední "Fareyho" frakce.
        // Vrátí false, pokud by čitatel NEBO jmenovatel musely být > maxTerm
        // (poměr není v daném omezení žádný jednoduchý zlomek).
        private static bool TrySimplestFractionInInterval(double lo, double hi, int maxTerm, out long p, out long q)
        {
            const double eps = 1e-9;
            p = 0; q = 0;

            if (lo > hi) (lo, hi) = (hi, lo);
            if (lo <= 0) return false;   // poměry k dominantě jsou vždy kladné

            double ceilLo = Math.Ceiling(lo - eps);
            if (ceilLo <= hi + eps)
            {
                if (ceilLo > maxTerm) return false;
                p = (long)ceilLo;
                q = 1;
                return true;
            }

            long a = (long)Math.Floor(lo + eps);
            if (!TrySimplestFractionInInterval(1.0 / (hi - a), 1.0 / (lo - a), maxTerm, out long pInner, out long qInner))
                return false;

            long pResult = a * pInner + qInner;
            long qResult = pInner;
            if (pResult > maxTerm || qResult > maxTerm) return false;

            p = pResult;
            q = qResult;
            return true;
        }

        // krok34: poměr vyjádřený i jako zlomek (když v toleranci existuje) -
        // varhanáři/varhaníci značí alikvoty/mutace běžně zlomkem (Kvinta
        // 2 2/3', Tercie 1 3/5', Septima 1 1/7'...), ne desetinným číslem,
        // proto je zlomek (když se najde) na prvním místě a desetinné číslo
        // (vždy, pro kontrolu přesnosti) za ním v závorce.
        private static string FormatRatioWithFraction(double ratio, double toleranceCents = FractionSnapToleranceCents, int maxTerm = FractionMaxTerm)
        {
            if (ratio <= 0) return ratio.ToString("F3", CultureInfo.InvariantCulture);

            double lo = ratio * Math.Pow(2.0, -toleranceCents / 1200.0);
            double hi = ratio * Math.Pow(2.0, toleranceCents / 1200.0);

            if (TrySimplestFractionInInterval(lo, hi, maxTerm, out long p, out long q))
            {
                return q == 1
                    ? string.Format(CultureInfo.InvariantCulture, "{0} ({1:F3}×)", p, ratio)
                    : string.Format(CultureInfo.InvariantCulture, "{0}/{1} ({2:F3}×)", p, q, ratio);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0:F3}× (bez zlomku ≤{1})", ratio, maxTerm);
        }

        // krok32/33: společné jádro pro VARHANY i ZVON - najde dominantu v
        // okolí vybrané noty (±50 centů), vezme VŠECHNA lokální maxima v
        // celém spektru (nižší i vyšší než dominanta, soudělná i nesoudělná),
        // jejich SKUTEČNÝ (nezaokrouhlený) poměr k dominantě, omezené jen na
        // "maxPartialCount" nejsilnějších, a normalizuje amplitudy podle
        // NEJSILNĚJŠÍ z nich (= 1.0000).
        private string AnalyzeDominantAndPartials(double[] freqs, double[] dbs, string modeLabel, double minDbThreshold, out System.Collections.Generic.List<(double Ratio, double Amp)> harmonics)
        {
            harmonics = null;

            var pikes = FindAllPikes(freqs, dbs, minDbThreshold);
            if (pikes.Count == 0) return string.Format(CultureInfo.InvariantCulture, "[{0}] Žádný výrazný tón nenalezen (nízký signál).", modeLabel);

            // krok24: dominanta se hledá JEN v okolí vybrané noty z ComboNoteName/
            // ComboOctave (±50 centů - s rezervou pokryje jiný komorní tón i
            // temperaturu i rozladění konkrétní píšťaly/zvonu).
            int expectedNote = GetSelectedMidiNote();
            double expectedFreq = MidiNoteToFrequency(expectedNote);
            double lo = expectedFreq * Math.Pow(2.0, -50.0 / 1200.0);
            double hi = expectedFreq * Math.Pow(2.0, 50.0 / 1200.0);
            var inWindow = pikes.Where(p => p.Freq >= lo && p.Freq <= hi).ToList();

            if (inWindow.Count == 0)
                return string.Format(CultureInfo.InvariantCulture,
                    "[{0}] V okolí noty {1}{2} ({3:F1} Hz ±50 centů) nebyl nalezen žádný pík.",
                    modeLabel, NoteNames[expectedNote % 12], expectedNote / 12 - 1, expectedFreq);

            var mainPeak = inWindow.OrderByDescending(p => p.Db).First();
            double fMax = mainPeak.Freq;

            // krok32: ŽÁDNÉ zaokrouhlování na nejbližší celý násobek a žádné
            // zahazování "ústřelů" podle tolerance v centech - bereme VŠECHNA
            // nalezená lokální maxima v celém spektru, s jejich SKUTEČNÝM
            // (nezaokrouhleným) poměrem k fMax. Omezujeme jen POČET alikvot
            // (nejsilnějších "maxPartialCount"), ať preset nenabobtná do
            // stovek harmonických ze šumu - ne jejich poměr k dominantě.
            const int maxPartialCount = 24;

            // krok34: řazení NECHÁNO podle síly (OrderByDescending(Db)) - dřív
            // se tu ještě přerovnávalo vzestupně podle poměru/kmitočtu
            // (.OrderBy(p => p.Ratio)), ale to bylo na přání zrušeno: pořadí
            // v tabulce má odpovídat tomu, co je slyšet nejvíc, ne tomu, co
            // je nejníž/nejvýš v kmitočtu.
            var allRatios = pikes
                .Select(p => (Ratio: p.Freq / fMax, Db: p.Db))
                .OrderByDescending(p => p.Db)
                .Take(maxPartialCount)
                .ToList();

            if (allRatios.Count == 0)
                return string.Format(CultureInfo.InvariantCulture, "[{0}] Žádná alikvota se nepodařila najít.", modeLabel);

            // krok31: normalizace podle NEJSILNĚJŠÍ nalezené alikvoty (ne podle
            // základního tónu/1. harmonické jako dřív) - u slabšího/šumnějšího
            // signálu (slabý mikrofon) se běžně stává, že nějaký overtón je
            // hlasitější než základní tón, a amplitudy pak vycházely přes 1.0.
            // Takhle je vždycky nejsilnější alikvota přesně 1.0000 a všechny
            // ostatní úměrně pod ní.
            double maxDb = allRatios.Max(p => p.Db);

            var ratios = allRatios.Select(p => p.Ratio).ToList();
            var relDbs = allRatios.Select(p => p.Db - maxDb).ToList();
            var amps = relDbs.Select(db => Math.Pow(10.0, db / 20.0)).ToList();

            // krok36: sloučení píků, co padnou na STEJNÝ jednoduchý zlomek
            // (stejná tolerance/strop jako FormatRatioWithFraction výš) - u
            // skutečné píšťaly jde skoro jistě o víc detekcí jednoho a téhož
            // alikvotu (šum/rozmazání FFT), u bohatšího zdroje (chór/ensemble,
            // viz Casio STRINGS) o vážně samostatné, těsně rozladěné kopie -
            // v obou případech ale pro přehlednou tabulku/preset stačí JEDEN
            // řádek na zlomek. Poměr sloučeného řádku = vážený průměr (váha =
            // amplituda) přes všechny sloučené položky - přesnější než kterýkoli
            // z nich samotný. Amplituda = NEJSILNĚJŠÍ z nich (ne součet - u
            // skutečné píšťaly by součet stejný alikvot uměle nafoukl). Položky
            // BEZ jednoduchého zlomku v toleranci zůstávají samostatné beze
            // změny.
            var fractionGroups = new System.Collections.Generic.Dictionary<(long P, long Q), System.Collections.Generic.List<int>>();
            var unsnappedIndices = new System.Collections.Generic.List<int>();
            for (int i = 0; i < ratios.Count; i++)
            {
                double fracLo = ratios[i] * Math.Pow(2.0, -FractionSnapToleranceCents / 1200.0);
                double fracHi = ratios[i] * Math.Pow(2.0, FractionSnapToleranceCents / 1200.0);
                if (TrySimplestFractionInInterval(fracLo, fracHi, FractionMaxTerm, out long fp, out long fq))
                {
                    var fracKey = (fp, fq);
                    if (!fractionGroups.TryGetValue(fracKey, out var members))
                    {
                        members = new System.Collections.Generic.List<int>();
                        fractionGroups[fracKey] = members;
                    }
                    members.Add(i);
                }
                else
                {
                    unsnappedIndices.Add(i);
                }
            }

            var mergedRatios = new System.Collections.Generic.List<double>();
            var mergedAmps = new System.Collections.Generic.List<double>();
            foreach (var group in fractionGroups.Values)
            {
                double weightSum = 0.0, ratioWeighted = 0.0, bestAmp = 0.0;
                foreach (int idx in group)
                {
                    weightSum += amps[idx];
                    ratioWeighted += ratios[idx] * amps[idx];
                    bestAmp = Math.Max(bestAmp, amps[idx]);
                }
                mergedRatios.Add(weightSum > 0.0 ? ratioWeighted / weightSum : group.Select(idx => ratios[idx]).Average());
                mergedAmps.Add(bestAmp);
            }
            foreach (int idx in unsnappedIndices)
            {
                mergedRatios.Add(ratios[idx]);
                mergedAmps.Add(amps[idx]);
            }

            // zpátky seřadit podle síly - sloučením se pořadí rozhodilo.
            var mergedOrder = Enumerable.Range(0, mergedRatios.Count)
                .OrderByDescending(i => mergedAmps[i])
                .ToList();
            ratios = mergedOrder.Select(i => mergedRatios[i]).ToList();
            amps = mergedOrder.Select(i => mergedAmps[i]).ToList();
            relDbs = amps.Select(a => 20.0 * Math.Log10(Math.Max(a, 1e-6))).ToList();

            // krok26/32: totéž, co ratiosLine/ampsLine níž potřebují na výpis, ale
            // ve strukturované podobě pro volajícího (sekvence/export).
            harmonics = new System.Collections.Generic.List<(double Ratio, double Amp)>();
            for (int i = 0; i < ratios.Count; i++)
            {
                harmonics.Add((ratios[i], amps[i]));
            }

            // krok34: stejné poměry i jako zlomky (viz FormatRatioWithFraction
            // výš) - jen informační komentář pro oči/varhaníka, čísla v
            // ratiosLine níž (skutečná PartialRatios pro preset) zůstávají
            // beze změny, plná nezaokrouhlená desetinná přesnost.
            string fracLine = "// Zlomky (info):    " +
                string.Join(" | ", ratios.Select(r => FormatRatioWithFraction(r)));

            string ratiosLine = "PartialRatios    = new[] { " +
                string.Join(", ", ratios.Select(r => r.ToString("F3", CultureInfo.InvariantCulture))) + " },";
            string ampsLine = "PartialAmplitudes = new[] { " +
                string.Join(", ", amps.Select(a => a.ToString("F4", CultureInfo.InvariantCulture))) + " },";
            string dbLine = "// dB (info):        " +
                string.Join(" | ", relDbs.Select(db => db.ToString("F1", CultureInfo.InvariantCulture)));

            return string.Format(CultureInfo.InvariantCulture,
                "[{0}] DOMINANTA = {1:F2} Hz ({2:F1} dBFS) | lokálních maxim ve spektru: {3}, použito nejsilnějších: {4}, po sloučení stejných zlomků: {5}\n",
                modeLabel, fMax, mainPeak.Db, pikes.Count, allRatios.Count, ratios.Count) +
                   fracLine + "\n" + ratiosLine + "\n" + ampsLine + "\n" + dbLine;
        }

        // krok23: MIDI nota -> frekvence (A4 = 440 Hz = MIDI 69).
        private static double MidiNoteToFrequency(int midiNote) => 440.0 * Math.Pow(2.0, (midiNote - 69) / 12.0);

        // 🥁 KOUZLO 3: ŠUMY A FUKY (Popis geometrie kopce pro ruční přepis)

        // 🥁 KOUZLO 3: ŠUMY A FUKY (Přepočet na kmitočty filtrů a sklon 20 dB/dekádu)
        private string AnalyzeNoiseShape(double[] freqs, double[] dbs)
        {
            // 1. Najdeme vrchol kopce (Střední kmitočet f0)
            int maxIdx = 0;
            double maxDb = -999;
            for (int i = 0; i < dbs.Length; i++)
            {
                if (freqs[i] >= 50 && dbs[i] > maxDb) // Ignorujeme brum pod 50 Hz
                {
                    maxDb = dbs[i];
                    maxIdx = i;
                }
            }

            if (maxDb < -75) return "[ŠUM] Žádný výrazný šumový profil nenalezen.";

            double f0 = freqs[maxIdx]; // Vrchol (střední kmitočet)

            // 2. Hledáme pokles o -3 dB (Mezní kmitočty f_low a f_high pro 3dB šířku pásma)
            double target3Db = maxDb - 3.0;

            double fLow = f0;
            for (int i = maxIdx; i >= 0; i--)
            {
                if (dbs[i] <= target3Db) { fLow = freqs[i]; break; }
            }

            double fHigh = f0;
            for (int i = maxIdx; i < dbs.Length; i++)
            {
                if (dbs[i] <= target3Db) { fHigh = freqs[i]; break; }
            }

            // Výpočet šířky pásma a činitele jakosti Q = f0 / Bandwidth
            double bandwidth = Math.Max(1.0, fHigh - fLow);
            double Q = f0 / bandwidth;

            // 3. Výpočet mezer pro sklon 20 dB / dekádu (pokles o 20 dB odpovídá faktoru 10x v kmitočtu)
            double target20Db = maxDb - 20.0;
            double fHp20dB = f0 / 10.0; // Teoretických 20dB/dekádu doleva
            double fLp20dB = f0 * 10.0; // Teoretických 20dB/dekádu doprava

            // Skutečně naměřené kmitočty při poklesu o -20 dB
            double fLow20 = f0;
            for (int i = maxIdx; i >= 0; i--)
            {
                if (dbs[i] <= target20Db) { fLow20 = freqs[i]; break; }
            }

            double fHigh20 = f0;
            for (int i = maxIdx; i < dbs.Length; i++)
            {
                if (dbs[i] <= target20Db) { fHigh20 = freqs[i]; break; }
            }

            return string.Format(CultureInfo.InvariantCulture,
                "[ŠUM / FILTR] Předpis pro filtr bílého šumu:\n" +
                "1. PÁSMOVÁ PROPUST (BPF 2.řád, 20dB/dek): Střed f0 = {0:F0} Hz | Jakost Q ≈ {1:F2}\n" +
                "2. KASKÁDA (HP + LP 20dB/dek): HP Cutoff (-20dB) = {2:F0} Hz | LP Cutoff (-20dB) = {3:F0} Hz",
                f0, Q, fLow20, fHigh20);
        }



        // Pomocná metoda pro nalezení všech lokálních píků (vrcholků) ve spektru.
        // krok23: frekvence i dB už nejsou "na bin přesně", ale doladěné parabolickou
        // interpolací přes 3 sousední body - u FFT 8192/44100 je to jinak jen ~5,4 Hz
        // na bin, což je na poměry alikvot hrubé.
        private System.Collections.Generic.List<(double Freq, double Db)> FindAllPikes(double[] freqs, double[] dbs, double minDbThreshold)
        {
            var list = new System.Collections.Generic.List<(double Freq, double Db)>();

            for (int i = 2; i < dbs.Length - 2; i++)
            {
                if (freqs[i] < 35) continue; // Ignorujeme brum pod 35 Hz

                // Lokální maximum (bod je vyšší než jeho 2 sousedi vlevo i vpravo)
                if (dbs[i] > minDbThreshold &&
                    dbs[i] > dbs[i - 1] && dbs[i] > dbs[i - 2] &&
                    dbs[i] > dbs[i + 1] && dbs[i] > dbs[i + 2])
                {
                    list.Add(ParabolicPeak(freqs, dbs, i));
                }
            }

            return list;
        }

        // krok23: kvadratická (parabolická) interpolace vrcholu přes bin i a jeho
        // dva sousedy - standardní trik na zpřesnění frekvence/amplitudy FFT píku
        // bez nutnosti většího okna. Pracuje přímo na dB hodnotách.
        private static (double Freq, double Db) ParabolicPeak(double[] freqs, double[] dbs, int i)
        {
            double y0 = dbs[i - 1], y1 = dbs[i], y2 = dbs[i + 1];
            double denom = y0 - 2.0 * y1 + y2;

            double p = Math.Abs(denom) > 1e-9 ? 0.5 * (y0 - y2) / denom : 0.0;
            p = Math.Clamp(p, -1.0, 1.0); // pojistka proti úletu u téměř plochého vrcholu

            double binWidth = freqs[i] - freqs[i - 1]; // rovnoměrná mřížka FFT, stačí jeden rozdíl
            double freq = freqs[i] + p * binWidth;
            double db = y1 - 0.25 * (y0 - y2) * p;

            return (freq, db);
        }












        // krok29: SNAP už nic "nezamrazuje" - graf i rozbor běží pořád živě
        // (viz ProcessFFT), SNAP jen zajistí, že se zahodí starý/rozečtený
        // buffer (_waitForSnap) a že se PRÁVĚ ten nejbližší kompletní snímek po
        // zmáčknutí označí jako "tenhle se má zachytit do sekvence" (viz
        // OnAudioDataAvailable/ApplyMagicAnalysis).
        private void BtnSnap_Click(object sender, RoutedEventArgs e)
        {
            _waitForSnap = true;        // Vyhodíme starý buffer
            _isMeasuringSnap = true;    // Nastavíme příznak pro audio vlákno

            BtnSnap.Content = "⏳ MĚŘÍM...";
        }

        // krok28: uloží/přepíše zachycený AKTUÁLNÍ KROK sekvence (klíčováno
        // indexem kroku, ne notou - viz _sequenceCaptures výš) a podle toho,
        // jestli jsou zachycené VŠECHNY naplánované kroky, povolí/zakáže export.
        private void CaptureSequenceTone(int stepIndex, int midiNote, System.Collections.Generic.List<(double Ratio, double Amp)> harmonics)
        {
            _sequenceCaptures[stepIndex] = (midiNote, harmonics);
            UpdateExportEnabled();
        }

        // krok28/30: export je aktivní, jen když jsou zachycené VŠECHNY kroky
        // 0..GetStepCount()-1 - i jediný (Kroků=1, viz ExportAmplitudeEnvelopeMethod,
        // tam se pak exportuje obyčejný plochý preset bez AmplitudeEnvelope).
        // Vrácení se na starší krok a jeho přepsání export nedeaktivuje, dokud
        // nepřijde výslovně "Nová sekvence".
        private void UpdateExportEnabled()
        {
            int planned = GetStepCount();
            bool complete = System.Linq.Enumerable.Range(0, planned).All(i => _sequenceCaptures.ContainsKey(i));
            BtnExportSequence.IsEnabled = complete;
        }

        private string BuildSequenceStatusLine()
        {
            int planned = GetStepCount();
            var parts = new System.Collections.Generic.List<string>();
            for (int i = 0; i < planned; i++)
            {
                string marker = i == _sequenceStepIndex ? "*" : "";
                parts.Add(_sequenceCaptures.TryGetValue(i, out var captured)
                    ? string.Format(CultureInfo.InvariantCulture, "{0}{1}:{2}", i + 1, marker, FormatHelmholtz(captured.MidiNote))
                    : string.Format(CultureInfo.InvariantCulture, "{0}{1}:--", i + 1, marker));
            }

            int capturedCount = System.Linq.Enumerable.Range(0, planned).Count(i => _sequenceCaptures.ContainsKey(i));
            return string.Format(CultureInfo.InvariantCulture,
                "[SEKVENCE] Zachyceno {0}/{1} kroků ({2}) - * = aktuální krok", capturedCount, planned, string.Join(", ", parts));
        }

        // krok26/28: "Nová sekvence" - zahodí dosud zachycené kroky i vrátí
        // index kroku na začátek, ať se dá rozjet nový rejstřík bez restartu
        // Analyzeru.
        private void BtnSequenceReset_Click(object sender, RoutedEventArgs e)
        {
            ResetSequence("[SEKVENCE] Vynulováno - zachyť kroky znovu od prvního (nejhlubšího).");
        }

        // krok33: společné jádro pro ruční "Nová sekvence" i pro automatický
        // reset při přepnutí módu Kouzla (viz UpdateModeVisibility).
        private void ResetSequence(string statusMessage)
        {
            _sequenceCaptures.Clear();
            _sequenceStepIndex = 0;
            UpdateSequenceStepDisplay();
            UpdateExportEnabled();
            TxtMagicOutput.Text = statusMessage;
        }

        // krok26/29: ze všech dosud zachycených kroků sekvence poskládá hotovou
        // metodu presetu s AmplitudeEnvelope (přímo ke zkopírování do
        // _001_199_organ.cs, stejný tvar jako ruční vzor _108_VoxCelesta) a
        // rovnou ji zkopíruje do schránky (Ctrl+V), ať se nemusí ručně
        // vybírat text z TxtMagicOutput.
        private void BtnExportSequence_Click(object sender, RoutedEventArgs e)
        {
            if (!BtnExportSequence.IsEnabled)
            {
                TxtMagicOutput.Text = "[EXPORT] Sekvence ještě není kompletní - chybí zachytit některý krok (viz stav pod grafem po SNAPu).";
                return;
            }

            string code = ExportAmplitudeEnvelopeMethod();

            // krok33: cílový soubor presetů se liší podle módu - VARHANY jdou
            // do _001_199_organ.cs, ZVON do nějakého _4xx_zvon_*.cs (podle
            // vzoru _400_zvon_Zikmund.cs).
            string targetFileHint = ComboMagicMode.SelectedIndex == ModeBell
                ? "_4xx_zvon_*.cs (podle vzoru _400_zvon_Zikmund.cs)"
                : "_001_199_organ.cs";

            try
            {
                System.Windows.Clipboard.SetText(code);
                TxtMagicOutput.Text = code + $"\n\n[EXPORT] Zkopírováno do schránky (Ctrl+V) - vlož přímo do {targetFileHint}.";
            }
            catch (Exception ex)
            {
                // Schránka bývá občas zamčená jinou aplikací - kód i tak
                // zůstane čitelný v TxtMagicOutput, jen ho zkopíruj ručně.
                TxtMagicOutput.Text = code + "\n\n[EXPORT] Do schránky se zkopírovat nepodařilo (" + ex.Message + ") - zkopíruj ručně z textu výš.";
            }
        }

        // krok26/28/32: PartialRatios se bere jako SJEDNOCENÍ (union) všech
        // naměřených alikvot napříč CELOU sekvencí - jenže teď jsou to SYROVÁ
        // (nezaokrouhlená) čísla, ne indexy celočíselných harmonických, takže
        // "stejná" alikvota ve dvou různých měřeních vyjde jako dvě BLÍZKÁ, ne
        // nutně stejná čísla. Proto se shlukují (clusterují) podle centové
        // tolerance (stejná ±45 centů jako dřív u celočíselného rozpoznávání) -
        // každý shluk reprezentuje jednu alikvotu sdílenou napříč celou
        // AmplitudeEnvelope, jeho výsledný poměr je průměr všech naměřených
        // hodnot, co do něj spadly. U tónu, kde do daného shluku nespadla žádná
        // vlastní alikvota, se dosadí amplituda 0.0 (fyzikálně odpovídá tomu,
        // že na té výšce v tom rejstříku prostě vymizela - ne chyba měření).
        // Zdroj dat je _sequenceCaptures.Values (seřazené podle MIDI noty, NE
        // podle indexu kroku - ten sloužil jen k pořízení záznamu). ChiffFilterFreqHz/Q
        // a ModType/ModSpeedHz/ModDepth analýza neřeší (nejdou z FFT snímku
        // jednoho tónu rozumně vyčíst) - zůstávají jako výchozí hodnoty k
        // doladění poslechem.
        // krok33: plochý preset (bez AmplitudeEnvelope) pro jediný zachycený
        // tón - sdíleno VARHANAMI (Kroků=1) i ZVONEM (vždycky, viz volání výš).
        // ZVON navíc potřebuje "Instrument = InstrumentType.Bell" (jinak by
        // VoicePreset skončil u výchozího varhanního enginu) a
        // "PartialDecayRates" - BellVoice bez něj (nebo s jiným počtem prvků
        // než PartialRatios) naměřené partiály TICHA ZAHODÍ a použije svůj
        // vestavěný výchozí model zvonu (viz BellVoice konstruktor v Core) -
        // takže pole musí být přítomné, i když ze STATICKÉHO snímku jednoho
        // úderu se rychlost dozvuku jednotlivých partiálů změřit nedá (na to
        // by bylo potřeba sledovat pokles amplitudy v čase, ne jeden snímek) -
        // proto je to zatím jen placeholder (1.0 = žádný rozdíl v tlumení
        // mezi partiály) k doladění poslechem, stejně jako ChiffFilter*/Mod*.
        private string ExportFlatPreset((int MidiNote, System.Collections.Generic.List<(double Ratio, double Amp)> Harmonics) only, string name, int number, bool isBellMode)
        {
            var sbFlat = new System.Text.StringBuilder();
            sbFlat.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    // krok30/33: vyexportováno z PS150.Analyzer - jediný zachycený tón ({0}), bez AmplitudeEnvelope.",
                FormatHelmholtz(only.MidiNote)));
            sbFlat.AppendLine("    // Čísla ZATÍM nezkontrolována poslechem - ChiffFilter*/Mod*" +
                (isBellMode ? "/PartialDecayRates jsou jen výchozí odhady." : " jsou jen výchozí odhady."));
            sbFlat.AppendLine(string.Format(CultureInfo.InvariantCulture, "    public static class _{0:D3}_{1}", number, name));
            sbFlat.AppendLine("    {");
            sbFlat.AppendLine("        public static VoicePreset Preset => new VoicePreset");
            sbFlat.AppendLine("        {");
            sbFlat.AppendLine(string.Format(CultureInfo.InvariantCulture, "            Name = \"{0}\",", name));
            sbFlat.AppendLine(string.Format(CultureInfo.InvariantCulture, "            Number = {0},", number));
            if (isBellMode)
                sbFlat.AppendLine("            Instrument = InstrumentType.Bell,");
            sbFlat.AppendLine("            // Zlomky (info): " +
                string.Join(" | ", only.Harmonics.Select(h => FormatRatioWithFraction(h.Ratio))));
            sbFlat.AppendLine("            PartialRatios = new[] { " +
                string.Join(", ", only.Harmonics.Select(h => h.Ratio.ToString("F3", CultureInfo.InvariantCulture))) + " },");
            sbFlat.AppendLine("            PartialAmplitudes = new[] { " +
                string.Join(", ", only.Harmonics.Select(h => h.Amp.ToString("F4", CultureInfo.InvariantCulture))) + " },");
            if (isBellMode)
            {
                string decayPlaceholders = string.Join(", ", Enumerable.Repeat("1.0", only.Harmonics.Count));
                sbFlat.AppendLine("            PartialDecayRates = new[] { " + decayPlaceholders +
                    " }, // TODO: rychlost dozvuku NEJDE z jednoho snímku (úderu) změřit - doladit poslechem (menší číslo = pomalejší dozvuk)");
            }
            sbFlat.AppendLine("            ChiffFilterFreqHz = 800.0, // TODO: doladit poslechem");
            sbFlat.AppendLine("            ChiffFilterQ = 1.2,        // TODO: doladit poslechem");
            sbFlat.AppendLine("            ModType = ModulationType.None,");
            sbFlat.AppendLine("            ModSpeedHz = 0.0,");
            sbFlat.AppendLine("            ModDepth = 0.0");
            sbFlat.AppendLine("        };");
            sbFlat.AppendLine("    }");
            return sbFlat.ToString();
        }

        private string ExportAmplitudeEnvelopeMethod()
        {
            string name = string.IsNullOrWhiteSpace(TxtRegisterName.Text) ? "NovyRejstrik" : TxtRegisterName.Text.Trim();
            int number = int.TryParse(TxtRegisterNumber.Text, out int parsedNumber) ? parsedNumber : 0;

            var captured = _sequenceCaptures.Values.OrderBy(c => c.MidiNote).ToList();

            // krok30/33: Kroků=1 - jediný zachycený tón, žádná aproximace napříč
            // rejstříkem nedává smysl (nemáme podle čeho interpolovat) - obyčejný
            // plochý preset bez AmplitudeEnvelope. U VARHAN jedno SNAP a hotovo
            // (Kroků bylo nastaveno na 1 ručně); u ZVONU je to JEDINÝ možný
            // způsob exportu (Kroků je vynuceno na 1 - viz UpdateModeVisibility),
            // protože zvon se měří jedním úderem, ne sekvencí přes klaviaturu.
            if (captured.Count == 1)
            {
                return ExportFlatPreset(captured[0], name, number, isBellMode: ComboMagicMode.SelectedIndex == ModeBell);
            }

            // krok32: seskupení (clusterování) syrových poměrů napříč sekvencí -
            // seřadit všechny naměřené (poměr, amplituda, nota) vzestupně podle
            // poměru a postupně je slučovat do shluků, dokud je další hodnota
            // do ±45 centů od PRŮMĚRU dosavadního shluku; jinak založit nový.
            const double clusterToleranceCents = 45.0;

            var tagged = captured
                .SelectMany(c => c.Harmonics.Select(h => (h.Ratio, h.Amp, Note: c.MidiNote)))
                .OrderBy(p => p.Ratio)
                .Select(p => (p.Ratio, p.Amp, p.Note, ClusterIndex: -1))
                .ToList();

            var clusterRatioSum = new System.Collections.Generic.List<double>();
            var clusterCount = new System.Collections.Generic.List<int>();
            for (int i = 0; i < tagged.Count; i++)
            {
                var item = tagged[i];
                int assigned = -1;
                if (clusterRatioSum.Count > 0)
                {
                    int lastIdx = clusterRatioSum.Count - 1;
                    double clusterAvg = clusterRatioSum[lastIdx] / clusterCount[lastIdx];
                    double deviationCents = 1200.0 * Math.Log2(item.Ratio / clusterAvg);
                    if (Math.Abs(deviationCents) <= clusterToleranceCents) assigned = lastIdx;
                }
                if (assigned < 0)
                {
                    clusterRatioSum.Add(0.0);
                    clusterCount.Add(0);
                    assigned = clusterRatioSum.Count - 1;
                }
                clusterRatioSum[assigned] += item.Ratio;
                clusterCount[assigned]++;
                tagged[i] = (item.Ratio, item.Amp, item.Note, assigned);
            }

            var unionRatios = clusterRatioSum.Select((sum, i) => sum / clusterCount[i]).ToList();

            // nejsilnější naměřená amplituda pro danou (notu, shluk) - většinou
            // jen jedna hodnota, ale pro jistotu (dvě blízké alikvoty téže noty
            // spadlé do stejného shluku) se bere ta silnější.
            var bestByNoteCluster = new System.Collections.Generic.Dictionary<(int Note, int ClusterIndex), double>();
            foreach (var t in tagged)
            {
                var key = (t.Note, t.ClusterIndex);
                if (!bestByNoteCluster.TryGetValue(key, out double existing) || t.Amp > existing)
                    bestByNoteCluster[key] = t.Amp;
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    // krok26/32: AmplitudeEnvelope vyexportován z PS150.Analyzer - {0} zachycených tónů ({1}), {2} shluků alikvot (tolerance ±{3:F0} centů).",
                captured.Count, string.Join(", ", captured.Select(c => FormatHelmholtz(c.MidiNote))), unionRatios.Count, clusterToleranceCents));
            sb.AppendLine("    // Čísla ZATÍM nezkontrolována poslechem - ChiffFilter*/Mod* jsou jen výchozí odhady.");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    public static class _{0:D3}_{1}", number, name));
            sb.AppendLine("    {");
            sb.AppendLine("        public static VoicePreset Preset => new VoicePreset");
            sb.AppendLine("        {");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "            Name = \"{0}\",", name));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "            Number = {0},", number));
            // krok34: zlomky ze zprůměrovaného poměru KAŽDÉHO shluku - tolerance
            // intervalu je schválně STEJNÁ clusterToleranceCents, kterou už
            // použilo samotné shlukování výš, ať je to konzistentní.
            sb.AppendLine("            // Zlomky (info): " +
                string.Join(" | ", unionRatios.Select(r => FormatRatioWithFraction(r, clusterToleranceCents, FractionMaxTerm))));
            sb.AppendLine("            PartialRatios = new[] { " +
                string.Join(", ", unionRatios.Select(r => r.ToString("F3", CultureInfo.InvariantCulture))) + " },");
            sb.AppendLine("            AmplitudeEnvelope = new PartialBreakpoint[]");
            sb.AppendLine("            {");
            foreach (var c in captured)
            {
                var aligned = System.Linq.Enumerable.Range(0, unionRatios.Count)
                    .Select(ci => bestByNoteCluster.TryGetValue((c.MidiNote, ci), out double a) ? a : 0.0);
                string ampsText = string.Join(", ", aligned.Select(a => a.ToString("F4", CultureInfo.InvariantCulture)));

                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "                new(Note: {0}, new[] {{ {1} }}), // {2}",
                    c.MidiNote, ampsText, FormatHelmholtz(c.MidiNote)));
            }
            sb.AppendLine("            },");
            sb.AppendLine("            ChiffFilterFreqHz = 800.0, // TODO: doladit poslechem");
            sb.AppendLine("            ChiffFilterQ = 1.2,        // TODO: doladit poslechem");
            sb.AppendLine("            ModType = ModulationType.None,");
            sb.AppendLine("            ModSpeedHz = 0.0,");
            sb.AppendLine("            ModDepth = 0.0");
            sb.AppendLine("        };");
            sb.AppendLine("    }");

            return sb.ToString();
        }








        private void LoadMicrophones()
        {
            ComboMicrophones.Items.Clear();
            for (int i = 0; i < WaveIn.DeviceCount; i++)
            {
                var capabilities = WaveIn.GetCapabilities(i);
                ComboMicrophones.Items.Add(capabilities.ProductName);
            }
            if (ComboMicrophones.Items.Count > 0)
                ComboMicrophones.SelectedIndex = 0;
        }

        private void InitFftOptions()
        {
            ComboFftSize.Items.Clear();
            ComboFftSize.Items.Add("8 192 (0,18 s - Fuk / Náběh, step 5,38 Hz)");
            ComboFftSize.Items.Add("16 384 (0,37 s - Rychlý náhled, step 2,69 Hz)");
            ComboFftSize.Items.Add("65 536 (1,48 s - Standard Břitva, step 0,67 Hz)");
            ComboFftSize.Items.Add("262 144 (5,93 s - Sub-Bass 16'/32', step 0,17 Hz)");

            ComboFftSize.SelectedIndex = 0;
        }

        private void ComboFftSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            switch (ComboFftSize.SelectedIndex)
            {
                case 0: _fftSize = 8192; break;
                case 1: _fftSize = 16384; break;
                case 2: _fftSize = 65536; break;
                case 3: _fftSize = 262144; break;
                default: _fftSize = 16384; break;
            }

            _sampleBuffer = new float[_fftSize];
            _bufferIndex = 0;
        }

        private void SetupPlot()
        {
            WpfPlot1.Plot.Title("Výpomocný frekvenční analyzátor");
            WpfPlot1.Plot.XLabel("Frekvence (Hz)");
            WpfPlot1.Plot.YLabel("Amplituda (dBFS)");

            // krok27: tyhle "kulaté" technické popisky (50/100/200 Hz...) jsou
            // jen startovní záchytka, než se po InitializeComponent() dotáhnou
            // comboboxy Nota/Oktáva - hned po SetupPlot() v konstruktoru je
            // přepíše UpdateFrequencyAxisTicks() popisky podle vybrané noty.
            double[] tickPositions = new double[] {
                Math.Log10(20), Math.Log10(50), Math.Log10(100), Math.Log10(200),
                Math.Log10(500), Math.Log10(1000), Math.Log10(2000), Math.Log10(5000), Math.Log10(10000)
            };

            string[] tickLabels = new string[] {
                "20 Hz", "50 Hz", "100 Hz", "200 Hz",
                "500 Hz", "1 kHz", "2 kHz", "5 kHz", "10 kHz"
            };

            WpfPlot1.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(tickPositions, tickLabels);
            WpfPlot1.Plot.Axes.SetLimits(Math.Log10(20), Math.Log10(10000), -90, 0);
            WpfPlot1.Refresh();
        }

        // krok27: osa X grafu zůstává semilogaritmická (20 Hz - 10 kHz, stejné
        // meze jako v SetupPlot), jen popisky už nejsou "kulatá" technická čísla
        // (50/100/200 Hz...), ale OKTÁVY aktuálně vybraného analyzovaného tónu
        // (pro A: 27,5 - 55 - 110 - 220 - 440 - 880 - 1760 - 3520 - 7040 Hz).
        // Síťový brum (50/60 Hz) tím z popisků zmizí, zato je hned vidět, jak
        // daleko je libovolný jiný brum/ústřel od oktáv zkoumaného tónu - k
        // identifikaci cizího rušení je to užitečnější. Volá se při každé
        // změně Nota/Oktáva (viz NoteCombo_SelectionChanged) i jednou při startu.
        private void UpdateFrequencyAxisTicks()
        {
            if (WpfPlot1 == null) return; // při startu, než se XAML dotáhne

            const double axisLowHz = 20.0;
            const double axisHighHz = 10000.0;

            double f = MidiNoteToFrequency(GetSelectedMidiNote());
            while (f / 2.0 >= axisLowHz) f /= 2.0; // sjet na nejnižší oktávu ještě v rozsahu grafu

            var positions = new System.Collections.Generic.List<double>();
            var labels = new System.Collections.Generic.List<string>();
            while (f <= axisHighHz)
            {
                positions.Add(Math.Log10(f));
                labels.Add(f.ToString("0.#", CultureInfo.InvariantCulture) + " Hz");
                f *= 2.0;
            }

            WpfPlot1.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual(positions.ToArray(), labels.ToArray());
            WpfPlot1.Refresh();
        }

        private void StartAudioCapture()
        {
            if (_waveIn != null) return;

            int selectedDevice = ComboMicrophones.SelectedIndex >= 0 ? ComboMicrophones.SelectedIndex : 0;
            _waveIn = new WaveInEvent
            {
                DeviceNumber = selectedDevice,
                WaveFormat = new WaveFormat(SampleRate, 16, 1)
            };

            _waveIn.DataAvailable += OnAudioDataAvailable;
            _waveIn.StartRecording();
        }




        // krok37: VU metr dřív dostával špičku spočítanou přes CELÉ FFT okno
        // (_maxPeak, resetované jen v OnAudioDataAvailable při každém novém
        // _fftSize vzorků) - u rychlého okna (0,18 s) to nevadilo, ale u
        // pomalých (1,48 s "Standard Břitva") se VU metr prakticky zasekával
        // na skoro vteřinu, takže nešlo podle něj včas trefit hlasitost.
        // Teď běží úplně NEZÁVISLE na velikosti FFT okna - aktualizuje se
        // pevně každých VuUpdateIntervalSamples vzorků (50 ms = 20x/s),
        // bez ohledu na to, kdy/jak velké FFT okno se zrovna plní.
        private const int VuUpdateIntervalMs = 50;
        private const int VuUpdateIntervalSamples = SampleRate * VuUpdateIntervalMs / 1000;
        private float _vuPeak = 0f;
        private int _vuSampleCounter = 0;

        private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
        {
            for (int i = 0; i < e.BytesRecorded; i += 2)
            {
                short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                float floatSample = sample / 32768.0f;

                float absSample = Math.Abs(floatSample);

                // krok37: rychlý, na FFT oknu nezávislý VU metr - viz komentář výš.
                if (absSample > _vuPeak) _vuPeak = absSample;
                _vuSampleCounter++;
                if (_vuSampleCounter >= VuUpdateIntervalSamples)
                {
                    _vuSampleCounter = 0;
                    float vuPeakSnapshot = _vuPeak;
                    _vuPeak = 0f;
                    UpdateVuMeter(vuPeakSnapshot);
                }

                // Pokud jsme zmáčkli SNAP, okamžitě zahodíme stará data
                if (_waitForSnap)
                {
                    _bufferIndex = 0;
                    _waitForSnap = false;
                }

                if (_bufferIndex < _sampleBuffer.Length)
                {
                    _sampleBuffer[_bufferIndex] = floatSample;
                    _bufferIndex++;
                }

                // Máme naplněné celé nové okno!
                if (_bufferIndex >= _fftSize)
                {
                    _bufferIndex = 0;

                    // Bezpečně zjišťujeme stav z naší C# proměnné (žádné WPF UI!)
                    bool wasSnapCapture = _isMeasuringSnap;

                    ProcessFFT(_sampleBuffer, wasSnapCapture);

                    // krok29: žádné zamrzávání - jen vrátíme tlačítko SNAP do
                    // klidového stavu, jakmile je snímek, na který čekalo, hotový.
                    if (wasSnapCapture)
                    {
                        _isMeasuringSnap = false;
                        Dispatcher.Invoke(() => BtnSnap.Content = "📸 SNAP [Enter]");
                    }
                }
            }
        }

        // krok37: samostatná, rychlá aktualizace VU metru (viz komentář u
        // OnAudioDataAvailable) - oddělená od vykreslení grafu/rozboru, které
        // zůstává vázané na dokončení celého FFT okna v ProcessFFT.
        private void UpdateVuMeter(float peak)
        {
            double peakDb = 20 * Math.Log10(Math.Max(peak, 1e-4));
            double vuPercent = Math.Min(100, Math.Max(0, (peakDb + 60) * (100.0 / 60.0)));

            Dispatcher.Invoke(() =>
            {
                VuMeter.Value = vuPercent;
                TxtVuDb.Text = peakDb.ToString("F1", CultureInfo.InvariantCulture) + " dB";

                if (peakDb >= -1.0)
                    VuMeter.Foreground = new SolidColorBrush(MediaColor.FromRgb(231, 76, 60));
                else if (peakDb >= -6.0)
                    VuMeter.Foreground = new SolidColorBrush(MediaColor.FromRgb(241, 196, 15));
                else
                    VuMeter.Foreground = new SolidColorBrush(MediaColor.FromRgb(46, 204, 113));
            });
        }



        // krok29: "isSnapCapture" = tenhle snímek vznikl kvůli stisku SNAP -
        // graf a rozbor se teď kreslí VŽDY (viz Dispatcher.Invoke níž), tenhle
        // příznak putuje dál jen do ApplyMagicAnalysis, aby věděla, jestli smí
        // zapsat aktuální krok do sekvence.
        // krok37: "peak" parametr zmizel - VU metr teď žije ve vlastní,
        // rychlejší smyčce (viz UpdateVuMeter/OnAudioDataAvailable), nezávisle
        // na tom, jak velké/pomalé je zrovna zvolené FFT okno.
        private void ProcessFFT(float[] samples, bool isSnapCapture)
        {
            int n = samples.Length;
            double[] window = MathNet.Numerics.Window.Hann(n);

            Complex32[] buffer = new Complex32[n];
            for (int i = 0; i < n; i++)
            {
                float windowedSample = samples[i] * (float)window[i];
                buffer[i] = new Complex32(windowedSample, 0);
            }

            Fourier.Forward(buffer, FourierOptions.Matlab);

            int halfSize = n / 2;
            double[] freqsLog = new double[halfSize];
            double[] freqsHz = new double[halfSize];
            double[] magnitudesDb = new double[halfSize];

            for (int i = 0; i < halfSize; i++)
            {
                double freqHz = (i * (double)SampleRate) / n;
                freqsHz[i] = freqHz;
                freqsLog[i] = freqHz > 0 ? Math.Log10(freqHz) : 0;

                double mag = (buffer[i].Magnitude * 2.0) / n;
                magnitudesDb[i] = 20 * Math.Log10(Math.Max(mag, 1e-4));
            }

            Dispatcher.Invoke(() =>
            {
                // krok29: graf a rozbor se kreslí VŽDY, pořád živě - žádné
                // zamrzávání, žádné tlačítko "Živě" (viz zrušené _isFrozen).
                WpfPlot1.Plot.Clear();
                var scatter = WpfPlot1.Plot.Add.Scatter(freqsLog, magnitudesDb);
                scatter.LineWidth = 1.5f;
                scatter.MarkerSize = 0;
                WpfPlot1.Refresh();

                // Výpočet a výpis Kouzla
                ApplyMagicAnalysis(freqsLog, magnitudesDb, freqsHz, isSnapCapture);
            });
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // ENTER nebo MEZERNÍK = SNAP (Zachytit)
            if (e.Key == System.Windows.Input.Key.Enter || e.Key == System.Windows.Input.Key.Space)
            {
                TriggerSnap();
                e.Handled = true; // Zamezí nechtěnému klikání na jiné prvky
            }
        }


        private void TriggerSnap()
        {
            _waitForSnap = true;
            _isMeasuringSnap = true;
            BtnSnap.Content = "⏳ MĚŘÍM...";
        }



    }
}