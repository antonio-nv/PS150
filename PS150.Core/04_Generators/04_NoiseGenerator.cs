using System;

namespace PS150.Core.Generators
{
    public class NoiseGenerator : IOscillator
    {
        private readonly Random _random = new Random();

        public void SetFrequency(float frequencyHz)
        {
            // Šum nemá konkrétní frekvenci (pitch), ale rozhraní to vyžaduje
        }

        public void Reset()
        {
            // Není co resetovat u náhodného generátoru
        }

        public float NextSample(int sampleRate)
        {
            // Náhodný vzorek od -1.0 do +1.0
            return (float)(_random.NextDouble() * 2.0 - 1.0);
        }
    }

    /// <summary>
    /// krok141: Paul Kelletův "refined" IIR filtr bílý šum -> růžový šum
    /// (-3dB/oktávu) - stejné, osvědčené koeficienty jako v
    /// TestSignalGenerator.cs (krok130), jen vytažené do samostatné
    /// znovupoužitelné třídy pro modulátor AM/FM (viz
    /// SynthVoice.ModulatorValue / VoicePreset.ModWaveform).
    /// </summary>
    public class PinkNoiseGenerator
    {
        private readonly Random _random = new Random();
        private float _b0, _b1, _b2, _b3, _b4, _b5, _b6;

        public float NextSample()
        {
            float white = (float)(_random.NextDouble() * 2.0 - 1.0);

            _b0 = 0.99886f * _b0 + white * 0.0555179f;
            _b1 = 0.99332f * _b1 + white * 0.0750759f;
            _b2 = 0.96900f * _b2 + white * 0.1538520f;
            _b3 = 0.86650f * _b3 + white * 0.3104856f;
            _b4 = 0.55000f * _b4 + white * 0.5329522f;
            _b5 = -0.7616f * _b5 - white * 0.0168980f;

            float pink = _b0 + _b1 + _b2 + _b3 + _b4 + _b5 + _b6 + white * 0.5362f;
            _b6 = white * 0.115926f;

            // Empirická normalizace zhruba zpátky na -1..+1 (stejná jako v
            // TestSignalGenerator.cs - součet sedmi členů jinak vychází o dost
            // hlasitější než vstupní bílý šum).
            return pink * 0.11f;
        }
    }
}