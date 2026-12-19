using System;

namespace PS150.Core.Effects.Primitives
{
    /// <summary>
    /// krok122: zpětnovazební zpožďovací okruh s útlumem výšek ve zpětné vazbě
    /// (stejný princip jako komb filtry v klasickém Freeverbu - Jezar at
    /// Dreampoint) - základní stavební kámen difúzního dozvukového "ocasu" (viz
    /// RoomSimulator). Délka zpoždění smí být za chodu jemně modulovaná (viz
    /// parametr modulationSamples v Process) - malá hloubka LFO rozbíjí hřebenové
    /// rezonance (to "kovové zvonění" u udržovaných tónů, typicky u varhanní
    /// píšťaly), aniž by šlo slyšet jako kolísání výšky.
    /// </summary>
    public sealed class DampedCombFilter
    {
        private readonly ModulatedDelayLine _delay;
        private readonly double _baseDelaySamples;
        private float _dampingState;

        /// <summary>Délka zpoždění v sekundách - potřeba zvenčí pro výpočet zpětné vazby z RT60 (viz RoomSimulator).</summary>
        public double BaseDelaySeconds { get; }

        public DampedCombFilter(int sampleRate, double delayMs, int maxModulationSamples = 16)
        {
            _baseDelaySamples = delayMs * 0.001 * sampleRate;
            BaseDelaySeconds = delayMs * 0.001;

            int maxDelay = (int)_baseDelaySamples + maxModulationSamples + 4;
            _delay = new ModulatedDelayLine(maxDelay);
        }

        /// <summary>
        /// Zpracuje jeden vzorek. <paramref name="feedback"/> = 0..~0.98 (doba
        /// dozvuku - viz RoomSimulator, kde se počítá z RT60 a délky tohoto
        /// konkrétního komb filtru), <paramref name="damping"/> = 0..~0.95 (útlum
        /// výšek ve zpětné vazbě - 0 = žádný, blíží se "plechovému" dozvuku, blízko
        /// 1 = silný, dozvuk rychle tmavne), <paramref name="modulationSamples"/> =
        /// aktuální hodnota LFO (v jednotkách vzorků), o kterou se k základnímu
        /// zpoždění přičte.
        /// </summary>
        public float Process(float input, float feedback, float damping, double modulationSamples)
        {
            double delaySamples = _baseDelaySamples + modulationSamples;
            float delayed = _delay.Read(delaySamples);

            _dampingState = delayed * (1f - damping) + _dampingState * damping;
            _delay.Write(input + _dampingState * feedback);

            return delayed;
        }
    }
}
