using System;

namespace PS150.Core.Common
{
    /// <summary>
    /// krok122: vstup zvuku ze zvukové karty (mikrofon), nezávislý na platformě -
    /// protějšek k IAudioOutput. Konkrétní implementace leží ve složce 01_Input
    /// (AlsaInput pro Linux, později třeba síťový vstup). Efekty (RoomSimulator...)
    /// znají jen tohle rozhraní, takže se dají zkoušet i bez skutečné zvukové karty.
    /// </summary>
    public interface IAudioInput : IDisposable
    {
        /// <summary>Vzorkovací kmitočet v Hz.</summary>
        int SampleRate { get; }

        /// <summary>Počet vstupních kanálů (mikrofon bývá 1 = mono).</summary>
        int Channels { get; }

        /// <summary>
        /// Načte vzorky ve formátu "interleaved" (kanál 0, kanál 1, ..., kanál N-1,
        /// pak další snímek) do <paramref name="interleaved"/>. Počet snímků je
        /// interleaved.Length / Channels. Volání BLOKUJE, dokud karta nenasbírá
        /// tolik vzorků, kolik se žádá - tím se přirozeně určuje tempo zpracování,
        /// žádné časovače navíc nejsou potřeba.
        /// </summary>
        void Read(Span<float> interleaved);
    }
}
