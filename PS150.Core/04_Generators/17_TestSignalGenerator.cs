using System;
using NAudio.Wave;

namespace PS150.Core.Generators
{
    /// <summary>
    /// krok130: typy průběhů zkušebního generátoru signálu (viz
    /// TestSignalSampleProvider). Pořadí odpovídá pořadí, jak jimi prochází
    /// pole "Tvar" v přehrávači souborů (FileBrowserWindow, klávesa G) -
    /// krokování +/- posouvá o jednu položku tohoto výčtu.
    /// </summary>
    public enum TestWaveform
    {
        PinkNoise,          // růžový šum (-3dB/oktávu, viz NextPink)
        WhiteNoise,         // bílý šum (rovnoměrné spektrum)
        Sine,               // čistý sinus
        Sawtooth,           // pila: lineárně z minima do maxima, pak skok zpátky na minimum
        Triangle,           // trojúhelník: 1/2 periody nahoru, 1/2 periody dolů
        TrapezoidTriangle,  // "lomený trojúhelník": 1/4 nahoru, 1/4 drž nahoře, 1/4 dolů, 1/4 drž dole
        Pulse,              // periodický puls s nastavitelnou šířkou (viz PulseWidthMs), zbytek periody na druhém pólu
        Square              // obdélník, pevně 50 % - stejné jako Pulse se šířkou = půl periody
    }

    /// <summary>
    /// krok130: zkušební generátor signálu pro PC stranu PS150 - zdroj pro
    /// ladění ochranných filtrů PŘÍMO ve firmwaru ESP32 (uživatel chce
    /// filtry v ESP32, ne na PC - viz chat), měření Fb bassreflexové ozvučnice,
    /// a do budoucna i kalibraci měřicího mikrofonu/osciloskopu.
    ///
    /// Záměrně NEJDE přes kanálový pás/ekvalizér (na rozdíl od AudioPlayer/
    /// GmPianoMidiPlayer, viz IStereoDspSource) - účelem je dostat na ESP32 i
    /// do interní zvukovky SUROVÝ, ničím nezkreslený testovací signál.
    ///
    /// Všechny parametry (Waveform/FrequencyHz/Amplitude/PhaseOrDelay/
    /// PulseWidthMs) čte zvukové vlákno (Read), zapisuje UI vlákno (textová
    /// pole formuláře) - proto jsou chráněné jedním zámkem (_gate), stejně
    /// jako SwappableSampleProvider v AudioPlayer.cs. Smí se měnit za chodu,
    /// bez zastavení výstupu.
    /// </summary>
    public sealed class TestSignalSampleProvider : ISampleProvider
    {
        private readonly object _gate = new object();

        private TestWaveform _waveform = TestWaveform.Sine;
        private double _frequencyHz = 1000.0;
        private double _amplitude = 0.5;       // 0..1 (0dBFS = amplituda 1.0, stejná konvence jako všude v PS150)
        private double _phaseOrDelay = 0.0;    // periodické tvary: stupně (-180..+180); šumy: ms zpoždění pravého kanálu
        private double _pulseWidthMs = 10.0;

        // Fázový akumulátor levého kanálu (0..1 = jedna perioda). Pravý kanál
        // se počítá jako STEJNÝ akumulátor posunutý o PhaseOrDelay/360 cyklu
        // (viz Read) - ne přes vlastní nezávislý akumulátor, aby fázový posuv
        // zůstal přesně to, co je zadané, i při změně kmitočtu za chodu.
        private double _phaseL = 0.0;

        // Nezávislé zdroje bílého šumu pro L a P (bez zpoždění = NEKORELOVANÝ
        // šum na obou kanálech, viz komentář u Read) + stav pinkového filtru
        // (Paul Kelletův "refined" IIR návrh bílý šum -> růžový šum) pro oba
        // kanály zvlášť.
        private readonly Random _noiseRandomL = new Random();
        private readonly Random _noiseRandomR = new Random();
        private PinkNoiseState _pinkL;
        private PinkNoiseState _pinkR;

        // Kruhový buffer pro volitelné zpoždění pravého kanálu o PhaseOrDelay
        // milisekund (KORELOVANÝ, časově posunutý šum - viz Read). Bez něj by
        // "zpožděný šum" nešel udělat - šum nemá periodu/fázi jako sinus, musí
        // se fyzicky schovat starší vzorek a přehrát ho o kousek později.
        private float[] _delayBuffer = Array.Empty<float>();
        private int _delayWritePos = 0;
        private int _delayBufferSampleRate = -1;

        public TestSignalSampleProvider(int sampleRate)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public TestWaveform Waveform
        {
            get { lock (_gate) return _waveform; }
            set { lock (_gate) { _waveform = value; } }
        }

        /// <summary>Kmitočet periodických tvarů v Hz (rozsah ořízlý ve FileBrowserWindow polem Kmit).</summary>
        public double FrequencyHz
        {
            get { lock (_gate) return _frequencyHz; }
            set { lock (_gate) { _frequencyHz = Math.Max(0.1, value); } }
        }

        /// <summary>
        /// 0.0-1.0 = 0dBFS = amplituda 1.0. krok133: na uživatelovo přání jde
        /// NASTAVIT I NAD 1.0 (až 10.0 = 1000 % = +20dB) - záměrné přebuzení
        /// nad 0dBFS, k vyzkoušení/pozorování přetížení/klipování na
        /// osciloskopu i na VU metru (ten má displej rozšířený až na +10dB,
        /// viz AudioMeter/FileBrowserWindow).
        /// </summary>
        public double Amplitude
        {
            get { lock (_gate) return _amplitude; }
            set { lock (_gate) { _amplitude = Math.Clamp(value, 0.0, 10.0); } }
        }

        /// <summary>
        /// U periodických tvarů (vše kromě PinkNoise/WhiteNoise): fázový posuv
        /// pravého kanálu vůči levému ve stupních (-180..+180). U šumů: STEJNÉ
        /// číslo, ale jako ZPOŽDĚNÍ pravého kanálu vůči levému v milisekundách
        /// (šum nemá periodu, takže "fáze" ve stupních by neměla smysl) - viz
        /// Read.
        /// </summary>
        public double PhaseOrDelay
        {
            get { lock (_gate) return _phaseOrDelay; }
            set { lock (_gate) { _phaseOrDelay = Math.Clamp(value, -180.0, 180.0); } }
        }

        /// <summary>Šířka pulzu (jen Waveform.Pulse) v ms - automaticky oříznutá na délku periody (1000/FrequencyHz), viz Read.</summary>
        public double PulseWidthMs
        {
            get { lock (_gate) return _pulseWidthMs; }
            set { lock (_gate) { _pulseWidthMs = Math.Max(0.0, value); } }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            TestWaveform waveform;
            double freq, amp, phaseOrDelay, pulseWidthMs;
            lock (_gate)
            {
                waveform = _waveform;
                freq = _frequencyHz;
                amp = _amplitude;
                phaseOrDelay = _phaseOrDelay;
                pulseWidthMs = _pulseWidthMs;
            }

            int sampleRate = WaveFormat.SampleRate;
            int frames = count / 2;
            bool isNoise = waveform == TestWaveform.PinkNoise || waveform == TestWaveform.WhiteNoise;

            if (isNoise)
            {
                ReadNoise(buffer, offset, frames, waveform, amp, phaseOrDelay, sampleRate);
            }
            else
            {
                ReadPeriodic(buffer, offset, frames, waveform, freq, amp, phaseOrDelay, pulseWidthMs, sampleRate);
            }

            // krok135: PC-side 2pásmová výhybka/směrování (dřív tady, teď v
            // LoopbackBridge.NetworkOutputMode) se z generátoru ODSTRANILO -
            // platí teď jednotně pro cokoliv, co jde na ESP32, ne jen pro
            // generátor - viz LoopbackBridge.StartNetworkLocked.

            // krok134: nad 0dBFS (Amplitude > 1.0) se vzorky NESMÍ poslat dál
            // syrové - Windows/WASAPI je ve sdíleném režimu stejně tvrdě ořízne
            // na +-1.0 ještě PŘED loopbackem (tedy i před VU metrem) i před
            // zvukovou kartou, ale nenápadně a nekonzistentně - uživatel tak na
            // osciloskopu ani na VU metru neviděl žádnou změnu nad 100%. Proto
            // ořízneme sami, viditelně a předvídatelně, přesně na +-1.0 - čím
            // vyšší Amplitude nad 100%, tím širší plochá špička (klasické tvrdé
            // přebuzení/klipování), a VU metr i osciloskop uvidí přesně totéž.
            for (int i = 0; i < frames * 2; i++)
            {
                float s = buffer[offset + i];
                if (s > 1.0f) buffer[offset + i] = 1.0f;
                else if (s < -1.0f) buffer[offset + i] = -1.0f;
            }

            return frames * 2;
        }

        private void ReadPeriodic(float[] buffer, int offset, int frames, TestWaveform waveform, double freq, double amp, double phaseOrDelay, double pulseWidthMs, int sampleRate)
        {
            double phaseStepPerSample = freq / sampleRate;          // v periodách/vzorek
            double phaseOffsetCycles = phaseOrDelay / 360.0;        // stupně -> podíl periody

            double periodMs = 1000.0 / Math.Max(freq, 0.0001);
            double dutyCycle = waveform == TestWaveform.Square
                ? 0.5
                : Math.Clamp(pulseWidthMs / periodMs, 0.0, 1.0);

            for (int i = 0; i < frames; i++)
            {
                double pL = _phaseL - Math.Floor(_phaseL);
                double pR = pL + phaseOffsetCycles;
                pR -= Math.Floor(pR);   // zpátky do 0..1, i pro záporný posuv

                buffer[offset + i * 2] = (float)(amp * WaveformValue(waveform, pL, dutyCycle));
                buffer[offset + i * 2 + 1] = (float)(amp * WaveformValue(waveform, pR, dutyCycle));

                _phaseL += phaseStepPerSample;
                if (_phaseL >= 1.0) _phaseL -= Math.Floor(_phaseL);
            }
        }

        /// <summary>
        /// Jeden vzorek tvaru v rozsahu -1..+1 pro danou normalizovanou fázi
        /// (0..1 = jedna perioda). dutyCycle se používá jen u Pulse/Square.
        /// </summary>
        private static double WaveformValue(TestWaveform waveform, double phase01, double dutyCycle)
        {
            switch (waveform)
            {
                case TestWaveform.Sine:
                    return Math.Sin(2.0 * Math.PI * phase01);

                case TestWaveform.Sawtooth:
                    // z minima (-1) lineárně do maxima (+1) přes celou periodu,
                    // pak nekonečně krátký skok zpátky na minimum.
                    return 2.0 * phase01 - 1.0;

                case TestWaveform.Triangle:
                    // 1. půlperiody nahoru (-1 -> +1), 2. půlperiody dolů (+1 -> -1).
                    return phase01 < 0.5
                        ? -1.0 + 4.0 * phase01
                        : 3.0 - 4.0 * phase01;

                case TestWaveform.TrapezoidTriangle:
                {
                    double q = phase01 * 4.0;   // 0..4 (čtvrtiny periody)
                    if (q < 1.0) return -1.0 + 2.0 * q;         // nahoru
                    if (q < 2.0) return 1.0;                    // drž nahoře
                    if (q < 3.0) return 1.0 - 2.0 * (q - 2.0);  // dolů
                    return -1.0;                                 // drž dole
                }

                case TestWaveform.Pulse:
                case TestWaveform.Square:
                    // Bipolární (-1/+1, ne 0/+1) - unipolární puls by do
                    // reproduktoru/zesilovače posílal stejnosměrnou složku.
                    return phase01 < dutyCycle ? 1.0 : -1.0;

                default:
                    return 0.0;
            }
        }

        private void ReadNoise(float[] buffer, int offset, int frames, TestWaveform waveform, double amp, double phaseOrDelay, int sampleRate)
        {
            EnsureDelayBuffer(sampleRate);

            int delaySamples = Math.Clamp(
                (int)Math.Round(Math.Abs(phaseOrDelay) * sampleRate / 1000.0),
                0, _delayBuffer.Length - 1);

            for (int i = 0; i < frames; i++)
            {
                float rawL = waveform == TestWaveform.PinkNoise
                    ? NextPink(ref _pinkL, _noiseRandomL)
                    : NextWhite(_noiseRandomL);

                _delayBuffer[_delayWritePos] = rawL;

                float sampleR;
                if (delaySamples == 0)
                {
                    // Bez zpoždění: NEZÁVISLÝ (nekorelovaný) šum na pravém
                    // kanálu - realističtější test oddělení kanálů/difuzního
                    // pole než dvě identické kopie téhož šumu.
                    sampleR = waveform == TestWaveform.PinkNoise
                        ? NextPink(ref _pinkR, _noiseRandomR)
                        : NextWhite(_noiseRandomR);
                }
                else
                {
                    int readPos = _delayWritePos - delaySamples;
                    if (readPos < 0) readPos += _delayBuffer.Length;
                    sampleR = _delayBuffer[readPos];
                }

                _delayWritePos++;
                if (_delayWritePos >= _delayBuffer.Length) _delayWritePos = 0;

                buffer[offset + i * 2] = rawL * (float)amp;
                buffer[offset + i * 2 + 1] = sampleR * (float)amp;
            }
        }

        /// <summary>Kruhový buffer musí pokrýt max. možné zpoždění (180 ms) - 200 ms je bezpečná rezerva.</summary>
        private void EnsureDelayBuffer(int sampleRate)
        {
            if (_delayBufferSampleRate == sampleRate && _delayBuffer.Length > 0) return;

            int size = Math.Max(1, (int)Math.Ceiling(sampleRate * 0.2));
            _delayBuffer = new float[size];
            _delayWritePos = 0;
            _delayBufferSampleRate = sampleRate;
        }

        private static float NextWhite(Random rnd) => (float)(rnd.NextDouble() * 2.0 - 1.0);

        /// <summary>
        /// Stav Paul Kelletova "refined" IIR filtru bílý šum -> růžový šum
        /// (-3dB/oktávu) - běžně používaný, veřejně známý postup se sedmi
        /// kaskádovými členy.
        /// </summary>
        private struct PinkNoiseState
        {
            public float B0, B1, B2, B3, B4, B5, B6;
        }

        private static float NextPink(ref PinkNoiseState s, Random rnd)
        {
            float white = NextWhite(rnd);

            s.B0 = 0.99886f * s.B0 + white * 0.0555179f;
            s.B1 = 0.99332f * s.B1 + white * 0.0750759f;
            s.B2 = 0.96900f * s.B2 + white * 0.1538520f;
            s.B3 = 0.86650f * s.B3 + white * 0.3104856f;
            s.B4 = 0.55000f * s.B4 + white * 0.5329522f;
            s.B5 = -0.7616f * s.B5 - white * 0.0168980f;

            float pink = s.B0 + s.B1 + s.B2 + s.B3 + s.B4 + s.B5 + s.B6 + white * 0.5362f;
            s.B6 = white * 0.115926f;

            // Empirická normalizace zhruba zpátky na -1..+1 (součet sedmi členů
            // jinak vychází o dost hlasitější než vstupní bílý šum).
            return pink * 0.11f;
        }
    }
}
