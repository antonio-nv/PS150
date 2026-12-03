using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;   // OutputDevice
using PS150.Core.Sampler;   // IMidiOut

namespace PS150.UI.Windows
{
    /// <summary>
    /// krok114: obnoveno po zrušení v kroku102 (tehdy "GsWavetableOut") - banka 2
    /// (Windows "Microsoft GS Wavetable Synth") jako volba vedle Sf2/OPL3/
    /// Synteticke pro přehrávání souboru .mid (GmPianoMidiPlayer.CreateBankEngine).
    ///
    /// Na rozdíl od ostatních enginů je tohle ÚMYSLNĚ hloupý průchod bez
    /// vlastní logiky - jen přeposílá MIDI události na skutečné zařízení
    /// Windows beze změny. VŠECHNA chytrost (ping-pong panoráma, ladění, AJI,
    /// rozhodnutí "0 = nástroje ze souboru / N = univerzální rejstřík") se
    /// děje už v GmPianoMidiPlayer PŘED voláním SendEvent - viz tamní
    /// EventPlayed (konkrétně "case ProgramChangeEvent pc" rozhoduje podle
    /// toho, že tahle třída NEIMPLEMENTUJE ISupportsMelodicRegister/
    /// ISupportsDrumRegister, takže GmPianoMidiPlayer ví, že si program
    /// nesleduje sama a musí ho sama případně potlačit).
    ///
    /// NEIMPLEMENTUJE ISampleProvider (na rozdíl od Sf2MidiSynth/OplMidiSynth/
    /// SyntheticMidiSynth) - žádný zvuk odsud do sdíleného mixpultu netече,
    /// Windows ho rendruje sám mimo PS150 (viz GsWavetableHandle). GmPianoMidiPlayer
    /// to řeší tak, že engine bez ISampleProvider prostě vynechá ze sčítání
    /// (viz "sources.Add" v PlayAsync) - žádná výjimka, jen tichá absence
    /// EQ/VU metru pro tuhle banku.
    /// </summary>
    public sealed class GsWavetableFileSynth : IMidiOut
    {
        public string Description { get; } = "Microsoft GS Wavetable Synth (Windows GM)";

        private readonly OutputDevice _device;
        private readonly object _owner;
        private bool _disposed;

        private GsWavetableFileSynth(OutputDevice device, object owner)
        {
            _device = device;
            _owner = owner;
        }

        /// <summary>
        /// owner = typicky instance volajícího GmPianoMidiPlayer - STEJNÝ owner
        /// pro tónový i bicí subengine (obojí může být banka 2 najednou), ať
        /// oba sdílejí tentýž handle místo soupeření o něj - viz GsWavetableHandle.
        /// Null (+ popis chyby), když handle drží jiný vlastník (typicky živé
        /// GsWavetableLiveSynth) nebo zařízení na PC vůbec není.
        /// </summary>
        public static GsWavetableFileSynth? TryCreate(object owner, out string? error)
        {
            if (!GsWavetableHandle.TryAcquire(owner, out var device, out error) || device == null)
                return null;

            return new GsWavetableFileSynth(device, owner);
        }

        public void SendEvent(MidiEvent midiEvent) => _device.SendEvent(midiEvent);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            GsWavetableHandle.Release(_owner);
        }
    }
}
