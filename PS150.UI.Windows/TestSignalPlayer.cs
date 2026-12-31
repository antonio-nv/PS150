using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PS150.Core.Generators;

namespace PS150.UI.Windows
{
    /// <summary>
    /// krok130: zkušební generátor signálu (šumy/sinus/pila/trojúhelník/
    /// lomený trojúhelník/puls/obdélník), ovládaný klávesou G v
    /// FileBrowserWindow. Hraje VŽDY jen na zvukovku počítače (WASAPI, stejná
    /// trasa jako AudioPlayer.WasapiRoute) - na ESP32 i do VU metru ho posílá
    /// univerzální _loopbackBridge (zachytí cokoliv, co jede na zvukovku),
    /// stejně jako u .mp3/.mid (viz komentář u
    /// FileBrowserWindow.OnReceiverChanged). Proto tahle třída vůbec neřeší
    /// síť - jen zapnutí/vypnutí přehrávání a parametry.
    ///
    /// Záměrně NEimplementuje IStereoDspSource - generátor jde mimo
    /// kanálový pás/ekvalizér (viz TestSignalSampleProvider).
    /// </summary>
    public sealed class TestSignalPlayer : IDisposable
    {
        // krok130: pevný kmitočet vzorkování - stejný postup, jaký už
        // AudioPlayer.WasapiRoute prokazatelně zvládá i pro soubory s jiným
        // vzorkovacím kmitočtem (NAudio/WASAPI v sdíleném režimu si poradí
        // samo), takže tu není potřeba zjišťovat "mix format" zvukovky předem.
        private const int SampleRate = 48000;

        private readonly TestSignalSampleProvider _source = new TestSignalSampleProvider(SampleRate);
        private WasapiOut? _out;

        public bool IsPlaying => _out?.PlaybackState == PlaybackState.Playing;

        public TestWaveform Waveform
        {
            get => _source.Waveform;
            set => _source.Waveform = value;
        }

        public double FrequencyHz
        {
            get => _source.FrequencyHz;
            set => _source.FrequencyHz = value;
        }

        /// <summary>0.0-10.0 (0dBFS = 1.0, krok133: nad 1.0 = záměrné přebuzení, max +20dB) - FileBrowserWindow pole "Ampl" pracuje v procentech a přepočítává.</summary>
        public double Amplitude
        {
            get => _source.Amplitude;
            set => _source.Amplitude = value;
        }

        public double PhaseOrDelay
        {
            get => _source.PhaseOrDelay;
            set => _source.PhaseOrDelay = value;
        }

        public double PulseWidthMs
        {
            get => _source.PulseWidthMs;
            set => _source.PulseWidthMs = value;
        }

        public void Play()
        {
            if (_out != null) return;   // už hraje

            _out = new WasapiOut(AudioClientShareMode.Shared, 100);
            _out.Init(_source);
            _out.Play();
        }

        public void Stop()
        {
            if (_out == null) return;

            _out.Stop();
            _out.Dispose();
            _out = null;
        }

        public void Dispose() => Stop();
    }
}
