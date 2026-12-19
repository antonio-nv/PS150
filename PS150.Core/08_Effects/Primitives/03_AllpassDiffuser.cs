using System;

namespace PS150.Core.Effects.Primitives
{
    /// <summary>
    /// krok122: Schroederův all-pass difuzér - zahušťuje jednotlivé odrazy do
    /// hladkého dozvuku, aniž by měnil barvu signálu (frekvenční odezva je
    /// rovná, mění se jen fáze). Několik zapojených za sebou (viz RoomSimulator)
    /// rozbije i to, co by samotné komb filtry nechaly znít jako pravidelné
    /// "zvonění".
    /// </summary>
    public sealed class AllpassDiffuser
    {
        private readonly float[] _buffer;
        private int _writePos;
        private readonly float _gain;

        public AllpassDiffuser(int delaySamples, float gain = 0.5f)
        {
            if (delaySamples < 1) throw new ArgumentOutOfRangeException(nameof(delaySamples));
            _buffer = new float[delaySamples];
            _writePos = 0;
            _gain = gain;
        }

        public float Process(float input)
        {
            float bufOut = _buffer[_writePos];
            float bufIn = input + bufOut * _gain;
            _buffer[_writePos] = bufIn;

            _writePos++;
            if (_writePos >= _buffer.Length) _writePos = 0;

            return bufOut - bufIn * _gain;
        }
    }
}
