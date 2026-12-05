﻿using System;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace PS150.UI.Windows
{
    /// <summary>
    /// krok114: hlídač jediného sdíleného spojení na Windows "Microsoft GS
    /// Wavetable Synth" - na rozdíl od vlastních enginů (Sf2MidiSynth,
    /// OplMidiSynth, SyntheticMidiSynth) je tohle skutečné externí zařízení
    /// Windows, které (viz historický krok64, důvod tehdejšího zrušení v
    /// kroku102) snese jen JEDEN otevřený handle najednou v celé appce.
    ///
    /// krok114oprava2: ZMĚNA chování na přání uživatele - PŮVODNĚ (krok114)
    /// druhý zájemce dostal zdvořile odmítnuto (false + chybová hláška).
    /// Uživateli se to ale nelíbilo ("jedovatě červené hlášky, vždycky se
    /// vyděsím") a navíc to reálně nastalo i omylem (zapomenutý živý rejstřík
    /// na bance 2 z dřívějška, pak spuštěný soubor taky na bance 2). Handle se
    /// místo odmítnutí TICHE PŘEHODÍ: kdo si o banku 2 řekne POSLEDNÍ, ten ji
    /// dostane, a PŘEDCHOZÍ vlastník dostane příležitost (přes vlastní
    /// callback onYield, viz TryAcquire) sám sebe čistě ztišit a zapomenout na
    /// zařízení.
    ///
    /// krok114oprava3: OPRAVA skutečné příčiny tvrdého pádu appky (beze
    /// stopy v logu - typický příznak nativního pádu, ne spravované výjimky).
    /// PŮVODNÍ chyba: GsWavetableFileSynth i GsWavetableLiveSynth si držely
    /// VLASTNÍ odkaz na OutputDevice a volaly na něm SendEvent PŘÍMO, úplně
    /// mimo tenhle _lock - ten hlídal jen TryAcquire/Release, ne samotné
    /// posílání. Živé hraní (vlákno MIDI-IN v App.xaml.cs OnInputEvent) a
    /// přehrávač souboru (vlákno GmPianoMidiPlayer.PlayAsync) tak mohly
    /// zapisovat na TOTOŽNÝ nativní handle současně, ze dvou různých vláken,
    /// bez jakékoliv synchronizace mezi sebou navzájem i vůči Dispose() -
    /// to je přesně situace, která v nativním kódu (DryWetMidi -> winmm.dll)
    /// dřív nebo později spadne tvrdě a beze stopy ve spravovaném logu.
    ///
    /// Od teď NIKDO jiný než tahle třída nedrží přímý odkaz na OutputDevice -
    /// GsWavetableFileSynth i GsWavetableLiveSynth volají výhradně Send()
    /// níž, která zápis provede AŽ POD ZÁMKEM a navíc si sama ověří, že
    /// volající je pořád aktuální vlastník (stejná podmínka jako v Release) -
    /// takže ani "zdvořile přebraný" vlastník už nemůže nic reálně poslat,
    /// i kdyby zavolal SendEvent se zpožděním těsně kolem okamžiku předání.
    /// </summary>
    internal static class GsWavetableHandle
    {
        private const string DeviceName = "Microsoft GS Wavetable Synth";

        private static readonly object _lock = new object();
        private static OutputDevice? _device;
        private static object? _owner;
        private static Action? _ownerYield;

        /// <summary>
        /// Vyzvedne sdílený handle pro daného vlastníka - případného PŘEDCHOZÍHO
        /// vlastníka (jiného než owner) nejdřív zdvořile "odhlásí" (zavolá JEHO
        /// onYield, viz komentář u třídy). Vrací false jen když se zařízení
        /// vůbec nepodařilo na tomhle PC otevřít (poprvé) - ne kvůli obsazenosti.
        /// Zájemce o samotný OutputDevice (out parametr) už od krok114oprava3
        /// není potřeba - volající má posílat výhradně přes Send() níž.
        /// </summary>
        public static bool TryAcquire(object owner, Action? onYield, out string? error)
        {
            lock (_lock)
            {
                if (_device != null && !ReferenceEquals(_owner, owner))
                {
                    // krok114oprava2: "zdvořilé" předání - předchozí vlastník se
                    // sám ztiší/zapomene handle (jeho onYield), MY handle vůbec
                    // nezavíráme ani znovu neotevíráme, jen ho hned níž přepíšeme
                    // na nového vlastníka. Běží na stejném vlákně jako tenhle
                    // lock (Monitor v C# je na jedno vlákno reentrantní), takže
                    // i kdyby onYield sama volala Send()/Release() zpátky sem,
                    // nedojde k zablokování.
                    try { _ownerYield?.Invoke(); }
                    catch { /* yield nesmí zabránit převzetí handle novým vlastníkem */ }
                }

                if (_device == null)
                {
                    try
                    {
                        _device = OutputDevice.GetByName(DeviceName);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        return false;
                    }

                    if (_device == null)
                    {
                        error = $"Výstupní zařízení '{DeviceName}' nebylo na tomto PC nalezeno.";
                        return false;
                    }
                }

                _owner = owner;
                _ownerYield = onYield;

                error = null;
                return true;
            }
        }

        /// <summary>
        /// krok114oprava3: JEDINÉ místo v celé appce, odkud se smí reálně
        /// zapisovat do nativního OutputDevice pro banku 2 - pod zámkem, a jen
        /// pokud je volající pořád aktuální vlastník (jinak tiše nic neudělá,
        /// stejná konvence jako "žádné děsivé hlášky" u Evict). Tím je zaručeno,
        /// že se sem nikdy nedostanou dvě vlákna najednou, ani souběh se
        /// zavřením v Release().
        /// </summary>
        public static void Send(object owner, MidiEvent midiEvent)
        {
            lock (_lock)
            {
                if (_device == null || !ReferenceEquals(_owner, owner)) return;
                try { _device.SendEvent(midiEvent); }
                catch { /* stejná tolerance jako jinde v appce u MIDI-výstupu */ }
            }
        }

        /// <summary>
        /// Vrátí handle - no-op, pokud volající není jeho AKTUÁLNÍ vlastník
        /// (např. Dispose() volaný na někom, komu handle mezitím "zdvořile"
        /// přebral jiný vlastník, nebo druhé Dispose() téhož ownera). Po
        /// skutečném vrácení je zařízení ZAVŘENÉ a volné pro kohokoliv dalšího.
        /// Běží taky pod _lock, takže se nikdy nepřekryje se Send() výš.
        /// </summary>
        public static void Release(object owner)
        {
            lock (_lock)
            {
                if (_device == null || !ReferenceEquals(_owner, owner)) return;

                try { _device.Dispose(); }
                catch { /* uvolňujeme i tak - viz podobný vzor jinde (GmPianoMidiPlayer.Stop) */ }

                _device = null;
                _owner = null;
                _ownerYield = null;
            }
        }
    }
}
