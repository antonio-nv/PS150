﻿using System;
using System.Diagnostics;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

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
    /// vlastník najednou, dnes už řešeno tichým předáním, ne odmítnutím).
    ///
    /// krok114oprava3: tahle třída už NEDRŽÍ vlastní odkaz na OutputDevice -
    /// SendEvent/program change/hlasitost jdou výhradně přes
    /// GsWavetableHandle.Send (zamčené, ověří si aktuální vlastnictví samo).
    /// Důvod: dřívější přímé volání _device.SendEvent mimo zámek umožňovalo,
    /// aby tahle třída a zároveň GsWavetableFileSynth (přehrávač souboru,
    /// jiné vlákno) zapisovaly na TOTOŽNÝ nativní handle současně - to je
    /// skutečná příčina tvrdého pádu appky beze stopy v logu (nativní pád v
    /// DryWetMidi/winmm.dll, mimo dosah spravované "pastičky" na výjimky).
    /// IsActive teď sleduje vlastní bool místo "_device != null", chování
    /// navenek je stejné.
    /// </summary>
    public sealed class GsWavetableLiveSynth
    {
        private const int PercussionChannel = 9;
        private const int VolumeControlNumber = 7;   // GM/MIDI Control Change č. 7 = Channel Volume

        // Vlastní (privátní) owner token pro GsWavetableHandle - nezávislý na
        // GmPianoMidiPlayer (ten pro soubor používá sám sebe jako ownera), ať
        // "živě" a "soubor" jsou pro hlídač dva jasně odlišní vlastníci.
        private readonly object _owner = new object();

        private bool _isActive;
        private int _currentGmProgram = -1;   // -1 = ještě neposláno

        /// <summary>True, pokud je zařízení právě aktivně otevřené (rejstřík zapnutý) - viz Evict/Deactivate.</summary>
        public bool IsActive => _isActive;

        /// <summary>
        /// krok114oprava: po ÚSPĚŠNÉM (znovu)získání handle MUSÍME explicitně
        /// poslat hlasitost (CC7) na melodických kanálech - "Microsoft GS
        /// Wavetable Synth" je trvalý softwarový syntezátor v rámci Windows,
        /// NE nová zvuková karta, a stav kanálů (hlasitost, pedál...) si mezi
        /// jednotlivými otevřeními/zavřeními OutputDevice PAMATUJE. Bez tohohle
        /// by živé hraní mohlo zůstat NĚMÉ, kdyby kanál zůstal ztlumený z
        /// předchozího přehrávání souboru.
        /// </summary>
        private bool TryActivate(out string? error)
        {
            if (_isActive) { error = null; return true; }

            if (!GsWavetableHandle.TryAcquire(_owner, Evict, out error))
                return false;

            _isActive = true;

            for (int channel = 0; channel <= 15; channel++)
            {
                if (channel == PercussionChannel) continue;
                GsWavetableHandle.Send(_owner, new ControlChangeEvent((SevenBitNumber)VolumeControlNumber, (SevenBitNumber)100)
                {
                    Channel = (FourBitNumber)channel
                });
            }

            return true;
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
                GsWavetableHandle.Send(_owner, new ProgramChangeEvent((SevenBitNumber)gmProgram)
                {
                    Channel = (FourBitNumber)channel
                });
            }
        }

        /// <summary>
        /// Noty ze živé klávesnice (viz App.xaml.cs OnInputEvent, stejný vzor
        /// jako u _liveOpl.SendEvent) - posílá se, jen dokud je rejstřík
        /// zapnutý (_isActive); jinak se tiše ignoruje. I při _isActive navíc
        /// Send() sama ověří, že jsme pořád aktuální vlastník handle.
        /// </summary>
        public void SendEvent(MidiEvent midiEvent)
        {
            if (!_isActive) return;
            GsWavetableHandle.Send(_owner, midiEvent);
        }

        /// <summary>krok66: tvrdý stop (viz AudioEngine.RegisterHardStop/KillRegister) - umlčí okamžitě, bez dozvuku.</summary>
        public void StopAllNotesHard()
        {
            if (!_isActive) return;

            for (int channel = 0; channel <= 15; channel++)
            {
                GsWavetableHandle.Send(_owner, new ControlChangeEvent((SevenBitNumber)120, (SevenBitNumber)0)   // All Sound Off
                {
                    Channel = (FourBitNumber)channel
                });
            }
        }

        /// <summary>Vypne rejstřík a HNED vrátí sdílený handle (viz GsWavetableHandle) - banka 2 je pak volná pro soubor.</summary>
        private void Deactivate()
        {
            if (!_isActive) return;

            StopAllNotesHard();
            GsWavetableHandle.Release(_owner);
            _isActive = false;
            _currentGmProgram = -1;
        }

        /// <summary>
        /// krok114oprava2: handle nám "zdvořile" přebral jiný vlastník (soubor,
        /// GsWavetableFileSynth) - viz GsWavetableHandle.TryAcquire. Na rozdíl
        /// od Deactivate() NEVOLÁME GsWavetableHandle.Release - ten handle teď
        /// už patří tomu druhému, "vracet" ho zpátky by bylo jednak zbytečné,
        /// jednak by mu ho to omylem sebralo. Jen potichu ztišíme, co jsme
        /// drželi (StopAllNotesHard ještě PŘED _isActive = false, protože Send
        /// si vlastnictví ověřuje podle GsWavetableHandle, ne podle _isActive -
        /// v okamžiku volání Evict jsme tam ještě pořád my), a zapomeneme na
        /// zařízení - další SendEvent/SetUniversalProgram se chová, jako by
        /// rejstřík právě teď zhasnul (zelená ve formuláři přitom zůstane
        /// svítit, dokud ho uživatel sám nepřepne - drobná kosmetická
        /// nepřesnost, kterou tenhle "zdvořilý" model vědomě přijímá výměnou
        /// za žádné děsivé hlášky a žádné tvrdé odmítnutí).
        /// </summary>
        private void Evict()
        {
            StopAllNotesHard();
            _isActive = false;
            _currentGmProgram = -1;
        }
    }
}
