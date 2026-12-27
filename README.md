# PS150

Sada projektů okolo přehrávání a syntézy zvuku pro Windows, s výhledem na budoucí hardwarové
rozšíření (elektronické varhany na Raspberry Pi).

## Projekty v tomto řešení

- **PS150.UI.Windows** :
- přehrávač písniček MP3, WAV, FLAC, - změna rychlosti přehrávání, zároveň změna výšky
- přehrávač písniček MID - transpozice, ladění, bez změny rychlosti přehrávání, AJI podle předem předzpracovaného souboru, výběr banky a rejstříku
- přehrávač filmů - AVI, M4V, MP4
- sampler/syntezátor pro živé hraní - transpozice/ladění, AJI s ručním nastavením stupnice i automatické, výběr banky a rejstříku, napojení na MIDI IN
- signálová trasa zatím provizorní  
- **PS150.UI.Linux** – plán do budouctna
- **PS150.Core**:
- SW syntezátor zvuku: vlastní zvukové rejstříky v C#, OPL3. 
- Sampler: používá SW knihovny MuseScore, Burea, Genmidi
- DSP: mixážní pult, spektrální analyzér, ekvalizér, aktivní kmitočtová výhybka
- **PS150.Analyzer** – SW analyzátor zvuku píšťal a zvonů s 2D grafy (WPF).
- **PS150.Raspi** – hardwarový syntezátor a sampler, CPU (Raspberry Pi 5, Compute Module 5)
- **PS150.Esp32** - periferie připojené k CPU přes ethernet: DA a AD převodníky přes I2S, expandéry MCP23016/17 přes I2C, MIDI přes UART, diagnostika, opožděné zapnutí 
- **PS150.Asrock** – testovací projekt

## Ovládání programů:
- přehrávač písniček, sampler, syntezátor - textová konzola VGA, možnost rotace o 90stupňů kvůli lepšímu zobrazení na širokoúhlých displejích, možnost textového přístupu přes ssh
- přehrávač filmů - pouze fullscreen bez možnosti minimalizace
- procházení v souborech v adresáři bez playlistu  

## Datasheety

- [PCM1681](https://www.ti.com/product/PCM1681) (Texas Instruments)
- [PCM1690](https://www.ti.com/product/PCM1690) (Texas Instruments)
- [PCM1808](https://www.ti.com/product/PCM1808) (Texas Instruments)
- [PCM5102A](https://www.ti.com/product/PCM5102A) (Texas Instruments)

## Stav projektu

⚠️ Projekt je ve **rané fázi vývoje**. Struktura i API se mohou často měnit, řada částí
je provizorní nebo nedokončená. Zpětná vazba a nápady vítány.

## Licence

Vlastní kód je licencován pod [MIT licencí](LICENSE).

# Third-Party Notices

This project (PS150) is licensed under the MIT License (see [LICENSE](LICENSE)),
but it also uses the following third-party libraries, which come with their own license terms.

---

## LibVLCSharp / LibVLCSharp.WPF (and LibVLC)

- **License:** GNU Lesser General Public License 2.1 or later (LGPL-2.1-or-later)
- **Source:** https://github.com/videolan/libvlcsharp
- **Note:** The library is referenced via dynamic linking (NuGet package / .dll reference),
  which satisfies the LGPL requirements. PS150's own code, which only consumes
  LibVLCSharp, remains under the MIT license.
  Full text of the LGPL 2.1 license: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

## NAudio (NAudio, NAudio.Asio, NAudio.Midi, NAudio.Wasapi, NAudio.WinForms, NAudio.WinMM, NAudio.Core)

- **License:** MIT
- **Source:** https://github.com/naudio/NAudio

## Melanchall.DryWetMidi

- **License:** MIT
- **Source:** https://github.com/melanchall/drywetmidi

## System.Device.Gpio

- **License:** MIT
- **Source:** https://github.com/dotnet/iot

---

*If additional third-party libraries are added to the project, please list them here
along with their license and source.*

