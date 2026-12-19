using System;

namespace PS150.Core.Effects.Primitives
{
    /// <summary>
    /// krok122: kruhová vyrovnávací paměť se zápisem o 1 vzorek a čtením na
    /// libovolné (i neceločíselné) zpoždění zpět - základ pro Echo/Chorus/
    /// Flanger/Hall. Čtení s neceločíselným zpožděním je lineárně interpolované,
    /// což stačí na jemnou FM modulaci zpoždění (viz RoomSimulator/DampedCombFilter) -
    /// pro slyšitelně laděné efekty (budoucí Chorus/Flanger) by to časem šlo
    /// vyměnit za kvalitnější interpolaci, zatím je lineární dost.
    /// </summary>
    public sealed class ModulatedDelayLine
    {
        private readonly float[] _buffer;
        private int _writePos;

        public int MaxDelaySamples { get; }

        public ModulatedDelayLine(int maxDelaySamples)
        {
            if (maxDelaySamples < 2) throw new ArgumentOutOfRangeException(nameof(maxDelaySamples));
            MaxDelaySamples = maxDelaySamples;
            _buffer = new float[maxDelaySamples];
            _writePos = 0;
        }

        public void Write(float sample)
        {
            _buffer[_writePos] = sample;
            _writePos++;
            if (_writePos >= _buffer.Length) _writePos = 0;
        }

        /// <summary>
        /// Přečte vzorek zpožděný o <paramref name="delaySamples"/> (smí být necelé
        /// číslo, 0 až MaxDelaySamples-2 - mimo rozsah se ořízne, ať nikdy
        /// nepřepíšeme právě zapisovaný vzorek).
        /// </summary>
        public float Read(double delaySamples)
        {
            if (delaySamples < 0) delaySamples = 0;
            double maxAllowed = MaxDelaySamples - 2;
            if (delaySamples > maxAllowed) delaySamples = maxAllowed;

            double readPosExact = _writePos - 1 - delaySamples;
            int len = _buffer.Length;
            while (readPosExact < 0) readPosExact += len;

            int i0 = (int)readPosExact;
            double frac = readPosExact - i0;
            int i1 = i0 + 1;
            if (i1 >= len) i1 -= len;

            return (float)(_buffer[i0] * (1.0 - frac) + _buffer[i1] * frac);
        }
    }
}
