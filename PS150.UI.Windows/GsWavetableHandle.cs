using System;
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
    /// Bez tohohle hlídače by souběh dvou nezávislých cest, co obě chtějí
    /// bance 2 (GsWavetableFileSynth pro přehrávání souboru + GsWavetableLiveSynth
    /// pro živé hraní, viz App.xaml.cs), mohl appku shodit - přesně to, čemu se
    /// chceme vyhnout ("aby se PS150 nekousalo při přepnutí režimu").
    ///
    /// Princip: kdo první handle "vyzvedne" (TryAcquire), stává se jeho
    /// vlastníkem (owner - libovolný referenční objekt, typicky "this" volající
    /// třídy). Dokud ho nevrátí (Release), žádný JINÝ vlastník ho nedostane -
    /// TryAcquire mu vrátí false a srozumitelnou chybu místo pádu. STEJNÝ
    /// vlastník smí volat TryAcquire klidně vícekrát (typický případ: tónový i
    /// bicí subengine v GmPianoMidiPlayer, oba se stejným ownerem = instance
    /// GmPianoMidiPlayer) - dostane pokaždé ten samý, už otevřený handle.
    /// </summary>
    internal static class GsWavetableHandle
    {
        private const string DeviceName = "Microsoft GS Wavetable Synth";

        private static readonly object _lock = new object();
        private static OutputDevice? _device;
        private static object? _owner;

        /// <summary>
        /// Pokusí se vyzvednout sdílený handle pro daného vlastníka. Vrací
        /// false (device null, error vyplněný) když zařízení drží JINÝ
        /// vlastník, nebo když se ho vůbec nepodařilo na tomhle PC otevřít.
        /// </summary>
        public static bool TryAcquire(object owner, out OutputDevice? device, out string? error)
        {
            lock (_lock)
            {
                if (_device != null && !ReferenceEquals(_owner, owner))
                {
                    device = null;
                    error = "Windows GM syntezátor (Microsoft GS Wavetable Synth) právě používá jiný režim PS150 " +
                            "(živé hraní, nebo přehrávání jiného souboru) - najednou to nejde, nejdřív ho tam vypněte.";
                    return false;
                }

                if (_device == null)
                {
                    try
                    {
                        _device = OutputDevice.GetByName(DeviceName);
                    }
                    catch (Exception ex)
                    {
                        device = null;
                        error = ex.Message;
                        return false;
                    }

                    if (_device == null)
                    {
                        device = null;
                        error = $"Výstupní zařízení '{DeviceName}' nebylo na tomto PC nalezeno.";
                        return false;
                    }

                    _owner = owner;
                }

                device = _device;
                error = null;
                return true;
            }
        }

        /// <summary>
        /// Vrátí handle - no-op, pokud volající není jeho aktuální vlastník
        /// (např. druhé Dispose() téhož ownera, nebo vlastník, co handle nikdy
        /// nezískal). Po skutečném vrácení je zařízení volné pro kohokoliv dalšího.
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
            }
        }
    }
}
