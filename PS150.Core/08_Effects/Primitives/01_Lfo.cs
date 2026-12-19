using System;

namespace PS150.Core.Effects.Primitives
{
    /// <summary>
    /// krok122: jednoduchý sinusový nízkofrekvenční oscilátor (LFO) - stavební
    /// kámen pro modulaci parametrů efektů (Chorus/Flanger/Vibrato/Tremolo i
    /// uvnitř RoomSimulatoru, kde jemně moduluje délku zpožďovacích linek difúzního
    /// dozvuku, viz tam). Záměrně bez závislosti na konkrétním efektu - jedna
    /// instance = jeden nezávislý oscilátor s vlastní fází.
    /// </summary>
    public sealed class Lfo
    {
        private readonly double _sampleRate;
        private double _phase01;   // 0..1

        /// <summary>
        /// <paramref name="startPhase01"/> (0..1) umožňuje dvěma LFO se stejným
        /// kmitočtem běžet posunutě vůči sobě (např. 0.25 = o čtvrtinu periody) -
        /// využívá se k nekorelovanosti levého a pravého kanálu (viz RoomSimulator).
        /// </summary>
        public Lfo(int sampleRate, double startPhase01 = 0.0)
        {
            _sampleRate = sampleRate;
            _phase01 = startPhase01 - Math.Floor(startPhase01);
        }

        /// <summary>Vrátí další vzorek LFO v rozsahu -1..+1 a posune fázi o <paramref name="rateHz"/>.</summary>
        public double Next(double rateHz)
        {
            double value = Math.Sin(_phase01 * 2.0 * Math.PI);

            _phase01 += rateHz / _sampleRate;
            if (_phase01 >= 1.0) _phase01 -= Math.Floor(_phase01);

            return value;
        }
    }
}
