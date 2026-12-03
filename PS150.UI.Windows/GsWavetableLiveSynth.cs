using System;
using System.Diagnostics;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;   // OutputDevice

namespace PS150.UI.Windows
{
    /// <summary>
    /// krok114: banka 2 (Windows "Microsoft GS Wavetable Synth") pro ŽIVÉ hraní
    /// z MIDI-IN klávesnice - obdoba _liveOpl (OplMidiSynth, banka 8) v
    /// App.xaml.cs, ale BEZ mixování zvuku (viz GsWavetableFileSynth - stejné
    /// zařízení, stejný důvod). Napojuje se přes AudioEngine.RegisterExclusiveBank/
    /// RegisterHardStop (viz App.xaml.cs OnStartup) - mechanismus "jen jeden
    /// program najednou na bance, co hraje mimo ToneEngine" je OBECNÝ a vznikl
    /// už pro OPL3 (krok61/66).
    ///
    /// NA ROZDÍL od _liveOpl (ten drží čip OPL3 po celou dobu běhu appky, i když
    /// zrovna žádný rejstřík z banky 8 není zapnutý - čip nic nikomu nebere) tahle
    /// třída handle Windows zařízení ZÍSKÁVÁ a VRACÍ za chodu (líně, teprve při
    /// prvním zapnutí rejstříku / hned při jeho vypnutí) - jinak by držela
    /// GsWavetableHandle napořád už od startu appky a banka 2 by se pak nikdy
    /// nedala použít pro přehrávání souboru (viz GsWavetableHandle - jen jeden
    /// vlastník najednou).
    /// </summary>
    public sealed class GsWavetableLiveSynth
    {
        private const int PercussionChannel = 9;

        // Vlastní (privátní) owner token pro GsWavetableHandle - nezávislý na
        // GmPianoMidiPlayer (ten pro soubor používá sám sebe jako ownera), ať
        // "živě" a "soubor" jsou pro hlídač dva jasně odlišní vlastníci.
        private readonly object _owner = new object();

        private OutputDevice? _device;
        private int _currentGmProgram = -1;   // -1 = ještě neposláno

        /// <summary>True, pokud je zařízení právě aktivně otevřené (rejstřík zapnutý).</summary>
        public bool IsActive => _device != null;

        private bool TryActivate(out string? error)
        {
            if (_device != null) { error = null; return true; }
            return GsWavetableHandle.TryAcquire(_owner, out _device, out error);
        }

        /// <summary>
        /// Volá AudioEngine přes RegisterExclusiveBank (universalProgram = "lidské"
        /// číslo rejstříku 1-128 = GM program 0-127; 0 = rejstřík právě zhasnul).
        /// Stejná konvence jako u ostatních bank (viz SetMidiMelodicRegister).
        /// </summary>
        public void SetUniversalProgram(int universalProgram)
        {
            if (universalProgram <= 0)
            {
                Deactivate();
                return;
            }

            if (!TryActivate(out var error))
            {
                Debug.WriteLine($"[GsWavetableLiveSynth] Nelze zapnout živé Windows GM: {error}");
                return;
            }

            int gmProgram = Math.Clamp(universalProgram, 1, 128) - 1;
            if (gmProgram == _currentGmProgram) return;
            _currentGmProgram = gmProgram;

            for (int channel = 0; channel <= 15; channel++)
            {
                if (channel == PercussionChannel) continue;
                _device!.SendEvent(new ProgramChangeEvent((SevenBitNumber)gmProgram)
                {
                    Channel = (FourBitNumber)channel
                });
            }
        }

        /// <summary>
        /// Noty ze živé klávesnice (viz App.xaml.cs OnInputEvent, stejný vzor
        /// jako u _liveOpl.SendEvent) - posílá se, jen dokud je rejstřík
        /// zapnutý (_device != null); jinak se tiše ignoruje.
        /// </summary>
        public void SendEvent(MidiEvent midiEvent) => _device?.SendEvent(midiEvent);

        /// <summary>krok66: tvrdý stop (viz AudioEngine.RegisterHardStop/KillRegister) - umlčí okamžitě, bez dozvuku.</summary>
        public void StopAllNotesHard()
        {
            var device = _device;
            if (device == null) return;

            for (int channel = 0; channel <= 15; channel++)
            {
                device.SendEvent(new ControlChangeEvent((SevenBitNumber)120, (SevenBitNumber)0)   // All Sound Off
                {
                    Channel = (FourBitNumber)channel
                });
            }
        }

        /// <summary>Vypne rejstřík a HNED vrátí sdílený handle (viz GsWavetableHandle) - banka 2 je pak volná pro soubor.</summary>
        private void Deactivate()
        {
            if (_device == null) return;

            StopAllNotesHard();
            GsWavetableHandle.Release(_owner);
            _device = null;
            _currentGmProgram = -1;
        }
    }
}
