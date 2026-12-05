﻿using Melanchall.DryWetMidi.Core;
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
    ///
    /// krok114oprava2: GsWavetableHandle teď místo odmítnutí druhého zájemce
    /// (živé GsWavetableLiveSynth) handle TICHE PŘEHODÍ - tahle třída proto
    /// může kdykoliv dostat Evict() (viz níž), což znamená "handle teď patří
    /// živému hraní, přestaň posílat MIDI eventy, hraj dál potichu" - BEZ
    /// pádu, BEZ hlášky. Soubor jako takový klidně hraje dál (bicí/jiné kanály
    /// nejsou dotčené), jen tahle jedna banka zmlkne, dokud ji nikdo zpátky
    /// nevyžádá (nový GsWavetableFileSynth, typicky při dalším spuštění souboru).
    ///
    /// krok114oprava3: tahle třída už NEDRŽÍ vlastní odkaz na OutputDevice -
    /// SendEvent jde výhradně přes GsWavetableHandle.Send (zamčené, ověří si
    /// aktuální vlastnictví samo), aby se nemohlo stát, že tenhle engine a
    /// zároveň GsWavetableLiveSynth zapisují na stejné nativní zařízení ze
    /// dvou vláken bez synchronizace (skutečná příčina tvrdého pádu appky
    /// beze stopy v logu - nativní pád v DryWetMidi/winmm.dll, "pastička" na
    /// spravované výjimky na něj nemá dosah).
    /// </summary>
    public sealed class GsWavetableFileSynth : IMidiOut
    {
        public string Description { get; } = "Microsoft GS Wavetable Synth (Windows GM)";

        private readonly object _owner;
        private bool _evicted;
        private bool _disposed;

        private GsWavetableFileSynth(object owner)
        {
            _owner = owner;
        }

        /// <summary>
        /// owner = typicky instance volajícího GmPianoMidiPlayer - STEJNÝ owner
        /// pro tónový i bicí subengine (obojí může být banka 2 najednou), ať
        /// oba sdílejí tentýž handle místo soupeření o něj - viz GsWavetableHandle.
        /// Null (+ popis chyby) jen když zařízení na PC vůbec není - obsazenost
        /// druhým vlastníkem se od kroku114oprava2 neřeší odmítnutím (viz Evict).
        /// </summary>
        public static GsWavetableFileSynth? TryCreate(object owner, out string? error)
        {
            GsWavetableFileSynth? self = new GsWavetableFileSynth(owner);
            if (!GsWavetableHandle.TryAcquire(owner, () => self.Evict(), out error))
                return null;

            return self;
        }

        /// <summary>
        /// krok114oprava2: handle nám "zdvořile" přebral jiný vlastník (živé
        /// GsWavetableLiveSynth) - od teď jen tiše přestaneme posílat (viz
        /// SendEvent níž, krok114oprava3: Send() by to ostatně ověřil i sám,
        /// tohle je jen rychlá zkratka bez zbytečného volání pod zámkem).
        /// </summary>
        private void Evict() => _evicted = true;

        public void SendEvent(MidiEvent midiEvent)
        {
            if (_evicted || _disposed) return;
            GsWavetableHandle.Send(_owner, midiEvent);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            GsWavetableHandle.Release(_owner);
        }
    }
}
