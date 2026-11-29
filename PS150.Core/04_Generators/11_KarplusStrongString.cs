using System;

namespace PS150.Core.Generators
{
    /// <summary>
    /// Fyzikální model jedné struny metodou Karplus-Strong (rozšířená verze,
    /// Jaffe &amp; Smith 1983 - "Extended Karplus-Strong").
    ///
    /// PRINCIP: krátký impuls (úder kladívka / drnknutí brčkem) se pošle do
    /// zpožďovací smyčky, jejíž délka odpovídá jedné periodě tónu. Uvnitř
    /// smyčky je jednoduchá dolní propust (průměrování dvou po sobě jdoucích
    /// vzorků), která impuls při každém průchodu smyčkou trochu "obrousí" -
    /// vyšší harmonické tak samy od sebe mizí rychleji než základní tón.
    ///
    /// DVĚ VYLEPŠENÍ oproti nejjednodušší učebnicové verzi:
    ///
    ///  1) DETERMINISTICKÝ TVAR BUDICÍHO IMPULSU MÍSTO ČISTÉHO ŠUMU: čistý
    ///     bílý šum (klasická, "učebnicová" varianta KS) má v KAŽDÉ konkrétní
    ///     realizaci NÁHODNĚ rozloženou energii mezi nízkými harmonickými -
    ///     ověřeno numerickou simulací, u některých tónů skutečně vyšla 2.
    ///     harmonická silnější než základní tón (proto ten dojem "hraje o
    ///     oktávu výš"). Skutečná struna se navíc nerozezní náhodně, ale podle
    ///     PŘESNÉHO tvaru výchylky v místě úderu/drnknutí - ten je trojúhelníkový
    ///     (lineární náběh k vrcholu v bodě doteku, pak lineární pokles).
    ///     Fourierova řada trojúhelníku MATEMATICKY ZARUČUJE, že základní tón
    ///     je vždy nejsilnější složka (ověřeno simulací pro basy/středy/výšky).
    ///     Malá příměs šumu (viz noiseAmount) se přidá jen pro texturu/"dech"
    ///     zvuku, ne jako nosič základního tónu.
    ///
    ///  2) ALLPASS FRAKČNÍ ZPOŽDĚNÍ (Thiran 1. řádu) místo prosté lineární
    ///     interpolace: lineární interpolace mezi dvěma vzorky se chová jako
    ///     mírná dolní propust navíc a hlavně nepřesně dolaďuje výšku,
    ///     obzvlášť citelně u vysokých tónů (kde na periodu připadá jen pár
    ///     vzorků) - tam se to projevovalo jako zázněje/součtové kmitočty.
    ///     Allpass filtr zpoždění doladí přesně, beze změny amplitudy na
    ///     žádném kmitočtu.
    ///
    ///  3) KOMPENZACE ZPOŽDĚNÍ SMYČKOVÉHO FILTRU: samotná dolní propust ve
    ///     smyčce (brightness) přidává do smyčky další zpoždění, o kterém
    ///     výpočet frac/allpass jinak vůbec neví. U basů zanedbatelné, u
    ///     vysokých tónů (krátká smyčka) to bez kompenzace znamenalo
    ///     citelné, s výškou tónu NARŮSTAJÍCÍ rozladění - ověřeno simulací,
    ///     u vysokého brightness klidně přes půl tónu. krok110: zpoždění se
    ///     počítá přesným vzorcem PŘÍMO NA KMITOČTU TÓNU, ne odhadem "při
    ///     nule Hz" (viz bod 7 a komentář přímo u výpočtu v Excite) - group
    ///     delay filtru s kmitočtem klesá, takže odhad "při nule Hz" u
    ///     vyšších tónů naopak NADHODNOCUJE kompenzaci.
    ///
    ///  4) SYMETRICKÝ (BIPOLÁRNÍ) BUDICÍ TVAR: trojúhelník posunutý na
    ///     rozsah -1..+1 místo 0..+1. Jednostranně kladný tvar v sobě nese
    ///     stejnosměrnou složku, která se při silné dolní propusti ve smyčce
    ///     a krátké smyčce (vysoký tón) dokázala "zaseknout" a přehlušit
    ///     samotné kmitání na cílovém kmitočtu - slyšitelně jako "chybí
    ///     základní tón, jen dozvuk bez výšky".
    ///
    ///  5) AUTOMATICKÉ ZJEMNĚNÍ (TAPER) BRIGHTNESS U VYSOKÝCH TÓNŮ: i s
    ///     opravou č. 3 platí, že VELMI vysoký brightness (typicky přes
    ///     ~0.6-0.7) kombinovaný s VELMI krátkou smyčkou (pár desítek
    ///     vzorků, tedy tóny zhruba od jednočárkované oktávy nahoru) dělá
    ///     z Thiran allpassu nespolehlivý odhad - ověřeno simulací, jinak
    ///     tam zůstávalo rozladění v řádu desítek až stovek centů. Řešení:
    ///     nad TaperStartHz efektivní brightness plynule klesá směrem k
    ///     TaperFloorBrightness, takže krátká smyčka nikdy nemusí kombinovat
    ///     extrémní brightness s extrémně málo vzorky. Basy a středy (kde na
    ///     tom barva zvuku nejvíc záleží) zůstávají beze změny - taper se jich
    ///     vůbec netýká, dokud je brightness presetu pod TaperFloorBrightness
    ///     (např. cembalo, elektrické piano). Mimochodem takhle se chová i
    ///     skutečná struna - ve výškách je přirozeně méně tlumená/jasnější.
    ///  6) OPRAVA VÝPOČTU DOZNÍVÁNÍ (-60 dB ZA decaySeconds): _loopGain se v
    ///     NextSample() násobí KAŽDÝ VZOREK (protože dolní propust ve smyčce
    ///     má vlastní stav sdílený napříč celým bufferem, ne jen v jedné
    ///     konkrétní pozici) - ne jednou za periodu, jak by se dalo čekat.
    ///     Původní výpočet ale předpokládal "jednou za periodu" (periody =
    ///     decaySeconds*frequencyHz) - ve skutečnosti se tak základní tón
    ///     doznil o -60 dB za decaySeconds*frequencyHz VZORKŮ, ne SEKUND -
    ///     u basů to bylo klidně 100-200x rychleji, než mělo. Opraveno na
    ///     decaySeconds*_sampleRate (počet vzorků za sekundu), takže dozvuk
    ///     teď trvá skutečně tolik sekund, kolik decaySeconds říká, bez
    ///     ohledu na kmitočet tónu.
    ///
    ///  7) krok107 - DISPERZNÍ (TUHOSTNÍ) ALL-PASS KASKÁDA: skutečná klavírní
    ///     struna je slyšitelně TUHÁ (na rozdíl od ideální struny bez tuhosti),
    ///     což roztahuje vyšší harmonické nad jejich ideální celočíselné
    ///     násobky - viz CCRMA výzkum (Rauhala/Välimäki, DAFx 2006) a
    ///     dokument k projektu, Dodatek 3. Řeší se kaskádou all-pass filtrů
    ///     prvního řádu PŘED smyčkovým filtrem - stejná rodina filtrů jako
    ///     allpass pro frakční doladění výše (bod 2), jen s jinak určeným
    ///     koeficientem a ve víc stupních za sebou. Tohle NENÍ přesná
    ///     kalibrace na fyzikální rozměry konkrétní struny podle uzavřeného
    ///     vzorce z literatury - je to zjednodušená, poslechem laditelná
    ///     náhrada (jeden parametr "stiffness" 0-0.95), dost dobrá na to, aby
    ///     bylo slyšet rozdíl mezi "rovnou" a "roztaženou" harmonickou řadou.
    ///     Při stiffness 0 (typicky cembalo) se kaskáda úplně přeskočí, žádná
    ///     režie navíc.
    ///
    ///  8) krok107 - BUZENÍ ZÁVISLÉ NA RYCHLOSTI ÚHOZU (velocity): čím tvrději
    ///     se udeří/drnkne, tím užší a širokopásmovější je skutečný silový
    ///     impuls mezi kladívkem/brčkem a strunou (Van Duyne &amp; Smith,
    ///     Commuted Piano Synthesis, CCRMA) - viz dokument, Dodatek 3. Místo
    ///     plné nelineární dekonvoluce síly úhozu (to by vyžadovalo naměřená
    ///     data konkrétního kladívka) se tu MIDI velocity jednoduše promítne
    ///     do dvou už existujících parametrů buzení: efektivní poloha úderu
    ///     se s rostoucí velocity posune blíž kraji (užší/jasnější impuls) a
    ///     přimíchaný šum mírně přibyde (víc "textury" při tvrdém úhozu).
    ///
    ///  9) krok111 - TAPER STIFFNESS U VYSOKÝCH TÓNŮ: stejný princip jako
    ///     taper brightness (bod 5), jen pro disperzní kaskádu - u krátké
    ///     smyčky (vysoké tóny) se naplno nasazená 4stupňová disperze chová
    ///     stejně nespolehlivě, jako by se choval nezeslabený brightness -
    ///     ověřeno zpětnou vazbou (klavír zněl v horní polovině klaviatury
    ///     jako "pizzicato", neudrží tón, zatímco ve spodních oktávách
    ///     normálně doznívá). Nad TaperEndHz je disperze úplně vypnutá.
    ///
    ///  10) krok112 - ZÁSADNÍ OPRAVA DOZNÍVÁNÍ: dolní propust ve smyčce
    ///     (brightness) a _loopGain NEJSOU dva nezávislé útlumy, které se
    ///     prostě vynásobí (jak předpokládal krok109's "bod 6") - _loopGain
    ///     násobí CELÝ výraz VČETNĚ zpětnovazebního členu brightness*y[n-1],
    ///     takže ve skutečnosti POSOUVÁ PÓL filtru (efektivní koeficient je
    ///     loopGain*brightness, ne brightness samotné) - ověřeno přímou
    ///     numerickou simulací skutečného doznívání (ne jen odhadem
    ///     frekvenční odezvy): u brightness 0.82 byl tón od c4 výš prakticky
    ///     okamžitě tichý (žádný základní tón, jen "pizzicato"), přestože
    ///     decaySeconds žádal 9 vteřin doznívání - zpětnou vazbou popsáno
    ///     jako "od c4 do c6 chybí základní tón", "nejvyšší oktávy jen
    ///     součtové/rozdílové zázněje". Příčina: dolní propust i _loopGain
    ///     se obojí uplatňují JEDNOU ZA OBĚH SMYČKOU (ne jednou za vzorek,
    ///     jak tvrdil - mylně - komentář bodu 6), takže čím vyšší tón (=
    ///     víc oběhů za sekundu), tím katastrofičtěji se i malý útlum
    ///     dolní propusti za vteřinu kumuluje. Řešení ve dvou krocích:
    ///     (a) FindMaxSustainableBrightness - najde nejvyšší brightness,
    ///     který při daném kmitočtu a decaySeconds JEŠTĚ JDE udržet (přes
    ///     "obyčejnou" frekvenční odezvu dolní propusti, platnou při
    ///     loopGain=1), a použije se MENŠÍ z (brightness presetu, tahle
    ///     mez) - to NAHRAZUJE starý, na pevné Hz hranici založený taper
    ///     (bod 5) principiálnějším řešením odvozeným přímo z decaySeconds;
    ///     (b) SolveLoopGain - už jen s takhle ořezaným brightness dopočítá
    ///     _loopGain tak, aby KOMBINOVANÝ útlum (dolní propust JAKO CELEK,
    ///     s posunutým pólem loopGain*brightness) za jeden oběh přesně
    ///     odpovídal zadanému decaySeconds. Obě hledání jsou bisekcí (30-50
    ///     kroků, zanedbatelná režie, počítá se jen jednou za úhoz/drnknutí).
    /// </summary>
    public class KarplusStrongString
    {
        // krok112: TaperStartHz/TaperEndHz se teď používají JEN pro taper
        // stiffness (bod 9) - taper pro brightness nahradilo principiálnější
        // řešení (bod 10, viz Excite), které "bezpečnou" brightness počítá
        // přímo z decaySeconds a kmitočtu, ne z pevné Hz hranice.
        private const double TaperStartHz = 700.0;
        private const double TaperEndHz = 2200.0;

        private readonly double _sampleRate;
        private float[]? _buffer;
        private int _writeIndex;

        // Allpass filtr pro frakční doladění (Thiran 1. řádu)
        private double _allpassCoeff;
        private double _allpassPrevIn;
        private double _allpassPrevOut;

        // krok107: disperzní (tuhostní) all-pass kaskáda - viz komentář u
        // třídy, bod 7. _dispersionStageCount je 0, když stiffness vyjde 0
        // (žádná dodatečná režie), jinak MaxDispersionStages.
        private const int MaxDispersionStages = 4;
        private readonly double[] _dispersionCoeff = new double[MaxDispersionStages];
        private readonly double[] _dispersionPrevIn = new double[MaxDispersionStages];
        private readonly double[] _dispersionPrevOut = new double[MaxDispersionStages];
        private int _dispersionStageCount;

        // Dolní propust ve smyčce (brightness) + celkový útlum za jeden průchod
        private double _brightness;
        private double _loopGain;
        private double _loopFilterPrev;

        public KarplusStrongString(double sampleRate)
        {
            _sampleRate = sampleRate;
        }

        /// <summary>
        /// "Rozezní" strunu na daný kmitočet - naplní zpožďovací smyčku
        /// tvarem výchylky odpovídající úderu/drnknutí a nastaví, jak
        /// jasně/tmavě zní a jak dlouho doznívá.
        /// </summary>
        /// <param name="frequencyHz">Kmitočet tónu v Hz.</param>
        /// <param name="brightness">
        /// 0.0-0.98: síla dolní propusti ve smyčce. Nižší = jasnější/ostřejší
        /// zvuk (cembalo), vyšší = tmavší/plnější zvuk (klavír).
        /// </param>
        /// <param name="decaySeconds">
        /// Za kolik sekund doznívá ZÁKLADNÍ tón o -60 dB. Vyšší harmonické
        /// doznívají samy rychleji, netřeba nastavovat zvlášť.
        /// </param>
        /// <param name="noise">Zdroj bílého šumu pro texturu (viz noiseAmount).</param>
        /// <param name="sampleRateInt">Vzorkovací kmitočet (pro NoiseGenerator).</param>
        /// <param name="pickPosition">
        /// 0.02-0.5: poloha úderu/drnknutí jako podíl délky struny od kraje.
        /// Blíž kraji (menší číslo) = víc vyšších harmonických, jasnější/
        /// "kovovější" tón (cembalo). Blíž středu (0.5) = měkčí, temnější tón.
        /// </param>
        /// <param name="noiseAmount">
        /// 0.0-1.0: kolik šumu se přimíchá k deterministickému tvaru výchylky
        /// (textura úderu/drnknutí). Základní tón nese vždy hlavně ten
        /// deterministický tvar, ne šum.
        /// </param>
        /// <param name="stiffness">
        /// krok107: 0.0-0.95: síla disperzní (tuhostní) all-pass kaskády -
        /// viz komentář u třídy, bod 7. 0 = struna bez tuhosti (cembalo),
        /// vyšší hodnoty = slyšitelně "roztažená" harmonická řada (klavír,
        /// hlavně v basu).
        /// </param>
        /// <param name="velocity">
        /// krok107: 0.0-1.0: dynamika úhozu/drnknutí (z MIDI velocity) - viz
        /// komentář u třídy, bod 8. Mění efektivní polohu úderu a množství
        /// šumu v buzení, NE hlasitost výsledného tónu (tu řeší
        /// SynthVoice.Velocity nad touhle třídou).
        /// </param>
        public void Excite(double frequencyHz, double brightness, double decaySeconds, NoiseGenerator noise,
            int sampleRateInt, double pickPosition = 0.125, double noiseAmount = 0.15,
            double stiffness = 0.0, double velocity = 1.0)
        {
            if (frequencyHz < 1.0) frequencyHz = 1.0;

            double clampedBrightness = Math.Clamp(brightness, 0.0, 0.98);

            double delaySamples = _sampleRate / frequencyHz;

            // krok110 - DALŠÍ OPRAVA kompenzace zpoždění: krok109 počítal
            // zpoždění obou filtrů (jasová propust i disperzní kaskáda)
            // vzorcem platným jen PŘI NULE Hz ("DC") - N*(1+a)/(1-a), resp.
            // b/(1-b). Jenže group delay obou filtrů NENÍ konstantní napříč
            // kmitočtem - s rostoucím kmitočtem KLESÁ (u allpassu od (1+a)/(1-a)
            // při 0 Hz k (1-a)/(1+a) při Nyquistu; u jednopólové propusti
            // podobně). DC vzorec tedy u reálného (nenulového) kmitočtu tónu
            // zpoždění NADHODNOCUJE - tím víc, čím vyšší tón - což po krok109
            // smyčku zkrátilo o víc, než mělo, a tón vyšel OSTŘEJŠÍ (ne
            // plošší), opět tím hůř, čím vyšší oktáva (ověřeno zpětnou
            // vazbou i numerickou simulací - u brightness 0.82 vychází DC
            // odhad 4.56 vzorku, ale při 1760 Hz je skutečná hodnota jen
            // 1.46 vzorku). Oprava: počítat group delay OBOU filtrů přesným
            // vzorcem PŘÍMO NA KMITOČTU TÓNU (úhlový kmitočet omega), ne při
            // nule Hz - viz komentáře u jednotlivých vzorců níž.
            double omega = 2.0 * Math.PI * frequencyHz / _sampleRate;
            double cosOmega = Math.Cos(omega);

            double clampedStiffness = Math.Clamp(stiffness, 0.0, 0.95);

            // krok111 - TAPER STIFFNESS U VYSOKÝCH TÓNŮ: stejný důvod jako u
            // brightness (bod 5) - čtyřstupňová disperzní all-pass kaskáda
            // naplno nasazená na velmi krátkou smyčku (pár desítek vzorků u
            // vysokých tónů) dělá ze smyčky nespolehlivou stejně, jako by to
            // dělal nezeslabený brightness - ověřeno zpětnou vazbou (klavír
            // 200 - "pizzicato", neudrží tón - právě v horní polovině
            // klaviatury, kde brightness už taper má, ale stiffness ještě
            // donedávna ne). Použit stejný rozsah TaperStartHz/TaperEndHz
            // jako u brightness a podlaha 0 (nad TaperEndHz disperze úplně
            // vypnutá - u krátké smyčky stejně nejde slyšet jako "roztažení
            // harmonických", jen jako šum/nestabilita).
            if (frequencyHz > TaperStartHz)
            {
                double tStiff = Math.Clamp((frequencyHz - TaperStartHz) / (TaperEndHz - TaperStartHz), 0.0, 1.0);
                clampedStiffness = clampedStiffness * (1.0 - tStiff);
            }

            // Disperzní (tuhostní) all-pass kaskáda (bod 7) - group delay
            // jednoho all-pass stupně s koeficientem a při úhlovém kmitočtu
            // omega je (1-a^2) / (1 - 2*a*cos(omega) + a^2) vzorku (obecný
            // vzorec pro all-pass 1. řádu, při omega=0 dá známé (1+a)/(1-a)).
            // N stupňů v kaskádě = N-násobek.
            int dispersionStageCountCandidate = clampedStiffness > 0.001 ? MaxDispersionStages : 0;
            double dispersionCoeff = Math.Clamp(clampedStiffness * 0.9, 0.0, 0.97);
            double dispersionDelayComp = 0.0;
            if (dispersionStageCountCandidate > 0)
            {
                double a = dispersionCoeff;
                double perStageDelay = (1.0 - a * a) / (1.0 - 2.0 * a * cosOmega + a * a);
                dispersionDelayComp = dispersionStageCountCandidate * perStageDelay;
            }

            // krok112 (bod 10) - nejdřív zjistit, kolik brightness daný
            // kmitočet se zadaným decaySeconds vůbec UNESE (viz komentář u
            // třídy), a teprve s TOU hodnotou (ne se syrovou brightness z
            // presetu) počítat zpoždění dolní propusti i vše další -
            // nahrazuje starý taper (bod 5), který byl vázaný na pevnou Hz
            // hranici bez ohledu na decaySeconds.
            double numRoundTrips = Math.Max(1.0, decaySeconds * frequencyHz);
            double desiredPerTrip = Math.Pow(10.0, -3.0 / numRoundTrips);
            double sustainableBrightness = FindMaxSustainableBrightness(clampedBrightness, cosOmega, desiredPerTrip);
            double effectiveBrightness = Math.Min(clampedBrightness, sustainableBrightness);

            // Dolní propust ve smyčce (brightness) - group delay jednopólové
            // IIR propusti y[n] = (1-b)x[n] + b*y[n-1] při úhlovém kmitočtu
            // omega je b*(cos(omega)-b) / (1 - 2*b*cos(omega) + b^2) vzorku
            // (při omega=0 dá známé b/(1-b)). U velmi vysokých kmitočtů
            // kombinovaných s vysokým brightness může vzorec vyjít záporně
            // (filtr má v tom pásmu záporné zpoždění) - to by znamenalo
            // smyčku PRODLUŽOVAT, ne zkracovat, což by šlo proti smyslu téhle
            // kompenzace, proto se dole ořízne na 0 (efektivní brightness u
            // vysokých tónů je navíc už sama o sobě malá díky výšce
            // popsanému omezení udržitelnosti, takže k zápornému výsledku v
            // praxi ani nedochází).
            double brightnessDelayComp = effectiveBrightness *
                (cosOmega - effectiveBrightness) /
                (1.0 - 2.0 * effectiveBrightness * cosOmega + effectiveBrightness * effectiveBrightness);
            brightnessDelayComp = Math.Max(0.0, brightnessDelayComp);

            double filterDelayComp = brightnessDelayComp + dispersionDelayComp;
            // Pojistka: u velmi vysokých tónů + velmi vysoké brightness/
            // stiffness by kompenzace sama sežrala skoro celou periodu -
            // necháme aspoň slušný kus periody pro vlastní zpožďovací buffer.
            filterDelayComp = Math.Min(filterDelayComp, delaySamples * 0.7);
            delaySamples = Math.Max(2.0, delaySamples - filterDelayComp);

            int delayInt = Math.Max(1, (int)delaySamples);
            double frac = delaySamples - delayInt;

            // Allpass koeficient definovaný pro frac v rozsahu 0 až 1 (bez horní
            // meze) - když by vyšlo frac těsně u 1, "překlopíme" o jeden celý
            // vzorek zpoždění navíc.
            if (frac > 0.999)
            {
                delayInt += 1;
                frac = 0.0;
            }
            _allpassCoeff = Math.Clamp((1.0 - frac) / (1.0 + frac), 0.0, 0.9999);
            _allpassPrevIn = 0.0;
            _allpassPrevOut = 0.0;

            int bufferLen = delayInt;
            if (_buffer == null || _buffer.Length != bufferLen)
            {
                _buffer = new float[bufferLen];
            }

            // krok107 (bod 8): tvrdší úhoz/drnknutí -> užší, jasnější impuls
            // (blíž kraji struny) a trochu víc šumové textury. Jde o
            // jednoduchou, poslechem laditelnou náhradu za plnou nelineární
            // dekonvoluci síly úhozu - viz komentář u třídy.
            double clampedVelocity = Math.Clamp(velocity, 0.0, 1.0);
            double effectivePickPosition = Math.Clamp(pickPosition * (1.0 - 0.5 * clampedVelocity), 0.02, 0.5);
            double effectiveNoiseAmount = Math.Clamp(noiseAmount * (0.7 + 0.6 * clampedVelocity), 0.0, 1.0);

            FillExcitation(_buffer, noise, sampleRateInt, effectivePickPosition, effectiveNoiseAmount);

            // krok107 (bod 7) / krok109: disperzní (tuhostní) all-pass kaskáda
            // - viz komentář u třídy a oprava zpoždění výš. Stiffness 0 (nebo
            // zanedbatelně malé) kaskádu úplně vypne, žádná dodatečná režie
            // v NextSample(). dispersionCoeff je už spočítané výš (potřeboval
            // ho i výpočet kompenzace zpoždění).
            _dispersionStageCount = dispersionStageCountCandidate;
            for (int s = 0; s < MaxDispersionStages; s++)
            {
                _dispersionCoeff[s] = dispersionCoeff;
                _dispersionPrevIn[s] = 0.0;
                _dispersionPrevOut[s] = 0.0;
            }

            _writeIndex = 0;
            _brightness = effectiveBrightness;
            _loopFilterPrev = 0.0;

            // krok112 (bod 10) - OPRAVA: _loopGain i dolní propust (brightness)
            // se OBOJÍ uplatňují jednou za OBĚH SMYČKOU (ne jednou za vzorek,
            // jak tvrdil - mylně - předchozí komentář: dolní propust má sice
            // stav _loopFilterPrev sdílený napříč bufferem, ale KAŽDÁ
            // konkrétní pozice bufferu se tímhle stavem "dotkne" jen jednou
            // za delayInt vzorků, tedy jednou za periodu). _loopGain navíc
            // násobí CELOU filtrovanou hodnotu VČETNĚ zpětnovazebního členu
            // brightness*y[n-1], takže neúčinkuje jako nezávislý, dodatečný
            // útlum "navrch" - POSOUVÁ přímo pól filtru (efektivní koeficient
            // zpětné vazby je loopGain*brightness, ne brightness samotné).
            // Proto SolveLoopGain hledá _loopGain tak, aby KOMBINOVANÝ útlum
            // (s touhle posunutou zpětnou vazbou) za jeden oběh přesně
            // odpovídal decaySeconds - prosté dosazení "decaySeconds*
            // sampleRate" (jak dělal krok109) dávalo dozvuk silně závislý na
            // kmitočtu (u brightness 0.82 od c4 výš prakticky okamžité
            // ticho, viz komentář u třídy).
            _loopGain = SolveLoopGain(desiredPerTrip, effectiveBrightness, cosOmega);
        }

        /// <summary>
        /// krok112 - najde nejvyšší brightness (0..requestedBrightness), který
        /// dolní propust sama o sobě (bez pomoci _loopGain, tedy jako by
        /// loopGain=1) ještě dovolí udržet útlum "desiredPerTrip" za jeden
        /// oběh smyčkou. Nad touhle mezí by SolveLoopGain musel žádat
        /// loopGain&gt;1 (zesílení), což je nefyzikální a nestabilní - reálná
        /// struna prostě nemůže být zároveň "tak tmavá" A "takhle dlouho znít"
        /// na tomhle kmitočtu, stejně jako skutečná krátká/tenká struna v
        /// klavírní výšce nemůže mít stejné tlumení jako dlouhá basová.
        /// </summary>
        private static double FindMaxSustainableBrightness(double requestedBrightness, double cosOmega, double desiredPerTrip)
        {
            double lo = 0.0, hi = requestedBrightness;
            for (int i = 0; i < 40; i++)
            {
                double mid = 0.5 * (lo + hi);
                double mag = (1.0 - mid) / Math.Sqrt(Math.Max(1e-12, 1.0 - 2.0 * mid * cosOmega + mid * mid));
                if (mag >= desiredPerTrip) lo = mid; else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// krok112 - najde _loopGain tak, aby skutečný (ne naivně předpokládaný)
        /// útlum dolní propusti SE ZAPOČTENÝM _loopGain v její vlastní zpětné
        /// vazbě (pól při loopGain*brightness, viz komentář u třídy, bod 10)
        /// za jeden oběh smyčkou přesně odpovídal "desiredPerTrip".
        /// </summary>
        private static double SolveLoopGain(double desiredPerTrip, double brightness, double cosOmega)
        {
            double lo = 0.0, hi = 1.0;
            for (int i = 0; i < 50; i++)
            {
                double mid = 0.5 * (lo + hi);
                double loopCoeff = mid * brightness;
                double num = mid * (1.0 - brightness);
                double den = Math.Sqrt(Math.Max(1e-12, 1.0 - 2.0 * loopCoeff * cosOmega + loopCoeff * loopCoeff));
                double mag = num / den;
                if (mag < desiredPerTrip) lo = mid; else hi = mid;
            }
            return lo;
        }

        private static void FillExcitation(float[] buffer, NoiseGenerator noise, int sampleRateInt,
            double pickPosition, double noiseAmount)
        {
            int n = buffer.Length;

            // Deterministický trojúhelníkový tvar výchylky - viz komentář u
            // třídy, bod 1. peakIndex je omezený na <1, n-2>, ať jsou oba
            // jmenovatele níže vždy aspoň 1 (žádné dělení nulou na krajích).
            double clampedPick = Math.Clamp(pickPosition, 0.02, 0.5);
            int peakIndex = Math.Max(1, Math.Min(n - 2, (int)(n * clampedPick)));

            // Tvar necháme trojúhelníkový (0 v krajích, 1 ve vrcholu v místě
            // úderu), ale nakonec ho posuneme a roztáhneme na -1..+1 misto
            // 0..1. Nesymetrický (jednostranně kladný) budicí impuls totiž
            // v sobě nese kus stejnosměrné složky - ta se v silné dolní
            // propusti ve smyčce (vysoký brightness) umí "zaseknout" a u
            // krátkých bufferů (vysoké tóny) pak převládne nad samotným
            // kmitáním na cílovém kmitočtu. Symetrický tvar žádnou
            // stejnosměrnou složku nenese.
            var shape = new float[n];
            for (int i = 0; i <= peakIndex; i++)
            {
                shape[i] = (float)i / peakIndex;
            }
            for (int i = peakIndex; i < n; i++)
            {
                shape[i] = (float)(n - 1 - i) / (n - 1 - peakIndex);
            }
            for (int i = 0; i < n; i++)
            {
                shape[i] = shape[i] * 2.0f - 1.0f;
            }

            double clampedNoise = Math.Clamp(noiseAmount, 0.0, 1.0);

            for (int i = 0; i < n; i++)
            {
                float noiseSample = noise.NextSample(sampleRateInt);
                buffer[i] = (float)((1.0 - clampedNoise) * shape[i] + clampedNoise * noiseSample);
            }
        }

        /// <summary>Vypočítá další vzorek výstupu struny (jeden krok smyčkou).</summary>
        public float NextSample()
        {
            if (_buffer == null || _buffer.Length < 1) return 0f;

            int bufferLen = _buffer.Length;
            double rawDelayed = _buffer[_writeIndex];

            // Allpass frakční doladění (viz komentář u třídy, bod 2).
            double allpassOut = _allpassCoeff * rawDelayed + _allpassPrevIn - _allpassCoeff * _allpassPrevOut;
            _allpassPrevIn = rawDelayed;
            _allpassPrevOut = allpassOut;

            // krok107: disperzní (tuhostní) all-pass kaskáda - viz komentář u
            // třídy, bod 7. Stejná all-pass rovnice jako výš (frakční
            // zpoždění), jen zřetězená přes víc stupňů s jiným koeficientem.
            // Při _dispersionStageCount == 0 (stiffness 0) smyčka neproběhne
            // ani jednou - žádná dodatečná režie.
            double dispersed = allpassOut;
            for (int s = 0; s < _dispersionStageCount; s++)
            {
                double coeff = _dispersionCoeff[s];
                double stageOut = -coeff * dispersed + _dispersionPrevIn[s] + coeff * _dispersionPrevOut[s];
                _dispersionPrevIn[s] = dispersed;
                _dispersionPrevOut[s] = stageOut;
                dispersed = stageOut;
            }

            // Dolní propust ve smyčce (tlumení vyšších harmonických) + celkový
            // útlum za jeden průchod smyčkou.
            double filtered = ((1.0 - _brightness) * dispersed + _brightness * _loopFilterPrev) * _loopGain;
            _loopFilterPrev = filtered;

            _buffer[_writeIndex] = (float)filtered;
            _writeIndex = (_writeIndex + 1) % bufferLen;

            return (float)filtered;
        }
    }
}
