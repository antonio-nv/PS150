# PS150 – pokyny pro Claude Code v tomhle repozitáři

Než začneš cokoliv měnit, přečti si:

- **`docs/ADR.md`** – architektonická rozhodnutí a PROČ je kód postavený tak, jak je
  (včetně historie oprav/kompromisů – GM Wavetable banka, ladění MIDI vs. varispeed,
  `SwappableSampleProvider` vzor atd.). Na konci je úplná chronologická tabulka všech
  komentářů `krokNN` v kódu.
- **`docs/BDD.md`** – jaké chování má appka mít z pohledu uživatele (Dáno/Když/Pak),
  aby se při úpravách nerozbilo to, co dnes funguje.
- **`README.md`** – přehled projektů v řešení.

## Autor a kontext

Autor projektu je průmyslový automatizačník, který se učí C#. Komunikuje a chce
odpovědi **v češtině**. Oceňuje stručné, věcné vysvětlení PŘÍČINY chyby (ne jen
samotnou opravu) – viz styl `docs/ADR.md`.

## Konvence v kódu

- Historie změn se v komentářích značí `krokNN:` (číslo postupně roste, viz
  `docs/ADR.md`). U další netriviální změny pokračuj dalším číslem (např. pokud
  poslední je krok120, další je krok121) a stručně v komentáři napiš, co a proč se
  mění – stejným stylem jako dosavadní komentáře.
- Komentáře v kódu jsou v češtině.
- `.cs` soubory: CRLF konce řádků + UTF-8 BOM (kvůli diakritice v komentářích a
  Visual Studio). Pokud soubor upravuješ nástrojem, který při uložení převede konce
  řádků na LF (běžné u leckterých editorů), před commitnutím/doručením zkontroluj a
  případně převeď zpátky.
- `.xaml` soubory: zachovej jejich současné kódování, neměň ho.
- Markdown (`docs/*.md`, `README.md`): taky UTF-8 BOM + CRLF, pro konzistenci se
  zbytkem repozitáře.

## Dokumentace po každé změně

Po každém úspěšném (přeloženém a ověřeném) zásahu hned, bez vyzvání, aktualizuj:

- `docs/ADR.md` – řádek do tabulky kroků, u většího rozhodnutí i nový záznam `ADR-00NN`.
- `docs/BDD.md` – nový nebo upravený scénář, pokud se změnilo chování pro uživatele.
- `CLAUDE.md` – jen když se změnily pokyny nebo konvence.

## Build

Pokud máš k dispozici `dotnet`/MSBuild (lokálně v tomhle prostředí ano, na rozdíl od
dřívější praxe, kdy se kód posílal jako ZIP a kompiloval se až ručně ve Visual
Studiu) – **vždy si změny přelož** (`dotnet build` nad `PS150.slnx`, nebo konkrétní
`.csproj`) před tím, než řekneš, že je něco hotové. Nekompilovaný/neověřený kód
nikdy nehlas jako dokončený.

## Co NEDĚLAT bez výslovného zadání

- Neměnit chování OPL3 enginu (`OplMidiSynth`) směrem k "vyladění" jeho autentického
  (nedokonalého) zvuku – je to záměr, viz `docs/ADR.md` ADR-0007.
- Nepovažovat Windows GM Wavetable banku (2) za bug kvůli chybějícímu EQ/měřidlu –
  je to trvale přijaté omezení externího zařízení, viz ADR-0006.
- Před jakoukoliv větší úpravou rozpracovaného stavu v gitu nejdřív `git fetch
  origin` a ověřit soulad se skutečným `origin/master` – viz ADR-0013 (poučení
  z vlastní dřívější chyby: práce nad zastaralým klonem tiše smazala cizí
  mezitímní práci).
- Necommitovat ani nepushovat bez výslovného pokynu autora.
- Nepřidávat do gitu obsah `dokumentace-neverejna/` (cizí datasheety, licenční důvody) –
  repozitář je na GitHubu; do README patří jen odkazy na stránky výrobce.
