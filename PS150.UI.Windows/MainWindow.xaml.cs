using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using PS150.Core;
using PS150.UI.Windows.Audio;
using LibVLCSharp.Shared;

namespace PS150.UI.Windows
{
    public partial class MainWindow : Window
    {
        private DirectoryNavigator _navigator = new();

        // Nastaveno, pokud navigace (PageUp/PageDown) "přejede" na soubor,
        // který už není video - MainWindow se sama zavře a MediaLauncher
        // podle tohohle pozná, že má pokračovat spuštěním VgaEngine na
        // tomhle souboru. Null = uživatel jen normálně zavřel okno.
        public string? HandoffFile { get; private set; }

        private readonly AppSettings _settings = AppSettings.Load();

        // VLC objekty
        private LibVLC? _libVLC;
        private MediaPlayer? _mediaPlayer;

        // Samostatné okno s panely (cesta, čas, šoupátko, hlasitost) - viz
        // OverlayWindow.xaml.cs pro vysvětlení, proč to nejde jako obsah
        // přímo v tomhle okně (WPF "airspace" - video HWND by ho překrývalo).
        private readonly OverlayWindow _overlay = new();

        private readonly DispatcherTimer _seekOverlayUpdateTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

        // Docasny test protokolu ESP32<->PS150: vysilani testovaciho tonu
        // pres UDP na GPIO2/GPIO6 (SDM DAC) ESP32 uzlu. Az bude hotove
        // skutecne zachytavani systemoveho zvuku (WASAPI loopback), tohle
        // se nahradi.
        private readonly Esp32AudioStreamer _audioStreamer = new("192.168.150.10", 3333);

        public MainWindow()
        {
            InitializeComponent();

            // Inicializace samotného jádra LibVLC
            LibVLCSharp.Shared.Core.Initialize();
            _libVLC = new LibVLC();
            _mediaPlayer = new MediaPlayer(_libVLC);

            // Propojení VLC s WPF prvkem v XAML
            VideoViewer.MediaPlayer = _mediaPlayer;

            // Vždycky fullscreen, bez přepínání do okna - dřívější zvyk
            // "spustit v okně, pak přepnout na fullscreen" je dnes zbytečný
            // krok navíc, tak zůstává rovnou jen u tohohle. ŽÁDNÉ
            // Topmost=true - to by bránilo přepnout se na jiný program
            // (Alt+Tab, kliknutí jinam); fullscreen je jen otázka velikosti
            // a chybějícího rámu okna, ne vynuceného "vždy navrchu".
            this.WindowStyle = WindowStyle.None;
            this.WindowState = WindowState.Maximized;

            // _overlay musí zůstat vizuálně NAD tímhle oknem (jinak by ho
            // video HWND překrývalo - viz komentář v OverlayWindow.xaml.cs),
            // ale ne nad úplně vším na obrazovce - proto vztah Owner/vlastník
            // místo Topmost: Windows pak sám drží vlastněné okno nad
            // vlastníkem, a celá dvojice (video+overlay) se dá společně
            // zakrýt jiným oknem stejně jako kterékoliv normální okno.
            // _overlay.Owner se NESMÍ nastavit tady v konstruktoru - v tuhle
            // chvíli ještě tohle okno (MainWindow) nemá vytvořené vlastní
            // nativní okno (HWND), to vznikne až při Show()/ShowDialog(),
            // který volá až MediaLauncher zvenčí. WPF by jinak vyhodilo
            // InvalidOperationException ("Owner, které nebylo nikdy dříve
            // zobrazeno"). Počká se na SourceInitialized - to je nejdřívější
            // okamžik, kdy HWND už bezpečně existuje.
            this.SourceInitialized += (s, e) =>
            {
                _overlay.Owner = this;
                _overlay.Show();
            };
            _overlay.SeekRequested += fraction =>
            {
                if (_mediaPlayer != null && _mediaPlayer.Length > 0)
                {
                    _mediaPlayer.SeekTo(TimeSpan.FromMilliseconds(fraction * _mediaPlayer.Length));
                }
            };

            _seekOverlayUpdateTimer.Tick += (s, e) =>
            {
                if (_mediaPlayer == null) return;
                _overlay.UpdateTime(_mediaPlayer.Time, _mediaPlayer.Length);
            };
            _seekOverlayUpdateTimer.Start();

            // Docasny test: hned po startu zacne hrat 440Hz test ton pres
            // sit na ESP32 (GPIO2/GPIO6 SDM DAC -> sluchatka).
            _audioStreamer.StartTestTone(440.0);
        }

        public void PlayFile(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return;

                _navigator.LoadDirectory(filePath);
                StartPlayingCurrentFile();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Chyba načítání videa: {ex.Message}");
            }
        }

        private void StartPlayingCurrentFile()
        {
            try
            {
                string? currentFile = _navigator.CurrentFile;
                if (currentFile == null || !File.Exists(currentFile) || _libVLC == null || _mediaPlayer == null)
                    return;

                // Nejdřív zastavíme předchozí přehrávání - přímé spuštění nového
                // Media bez Stop() (hlavně při rychlém opakovaném PageUp/PageDown)
                // občas způsobovalo pád LibVLC (AccessViolationException uvnitř
                // nativní knihovny) a aplikace šla zavřít jen přes Alt+F4.
                _mediaPlayer.Stop();

                using var media = new Media(_libVLC, new Uri(currentFile));
                _mediaPlayer.Play(media);

                _overlay.ShowFileInfo(currentFile);

                // Stejná oprava jako ve VgaEngine - ať settings.json sleduje
                // skutečnou navigaci (PageUp/PageDown), ne jen soubor, se
                // kterým appka nastartovala.
                _settings.LastFilePath = currentFile;
                _settings.LastFolderPath = Path.GetDirectoryName(currentFile);
                _settings.Save();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Chyba při přepínání videa: {ex.Message}");
            }
        }

        private void MainWindow_MouseMove(object sender, MouseEventArgs e)
        {
            _overlay.NotifyMouseActivity();
        }

        private void MainWindow_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_mediaPlayer == null) return;

            // Hlasitost ve VLC je 0 až 100
            _mediaPlayer.Volume = e.Delta > 0
                ? Math.Min(100, _mediaPlayer.Volume + 5)
                : Math.Max(0, _mediaPlayer.Volume - 5);

            _overlay.ShowVolume(_mediaPlayer.Volume);
        }

        private void MainWindow_KeyDown(object sender, KeyEventArgs e)
        {
            if (_mediaPlayer == null) return;

            // Alt + F4
            if (e.Key == Key.System && e.SystemKey == Key.F4)
            {
                Close();
                return;
            }

            switch (e.Key)
            {
                case Key.Escape:
                    Close();
                    e.Handled = true;
                    break;

                case Key.Space:
                    if (_mediaPlayer.IsPlaying)
                    {
                        _mediaPlayer.Pause();
                    }
                    else
                    {
                        _mediaPlayer.Play();
                    }
                    e.Handled = true;
                    break;

                // Hlasitost šipkami nahoru/dolů - jen číslo v overlay, žádné druhé šoupátko
                case Key.Up:
                    _mediaPlayer.Volume = Math.Min(100, _mediaPlayer.Volume + 5);
                    _overlay.ShowVolume(_mediaPlayer.Volume);
                    e.Handled = true;
                    break;

                case Key.Down:
                    _mediaPlayer.Volume = Math.Max(0, _mediaPlayer.Volume - 5);
                    _overlay.ShowVolume(_mediaPlayer.Volume);
                    e.Handled = true;
                    break;

                // BLESKOVÉ PŘEVÍJENÍ ŠIPKAMI (+/- 5000 ms)
                case Key.Right:
                    _mediaPlayer.SeekTo(TimeSpan.FromMilliseconds(_mediaPlayer.Time + 5000));
                    _overlay.ShowSeekOverlayForKeySeek(_mediaPlayer.Time, _mediaPlayer.Length);
                    e.Handled = true;
                    break;

                case Key.Left:
                    _mediaPlayer.SeekTo(TimeSpan.FromMilliseconds(Math.Max(0, _mediaPlayer.Time - 5000)));
                    _overlay.ShowSeekOverlayForKeySeek(_mediaPlayer.Time, _mediaPlayer.Length);
                    e.Handled = true;
                    break;

                // Přeskakování souborů
                case Key.PageDown:
                    try
                    {
                        string? next = _navigator.GetNextFile();
                        if (next != null && !PS150.Core.MediaKind.IsVideo(next))
                        {
                            // Navigace přejela na zvuk/MIDI - tohle okno
                            // (video) tady končí, MediaLauncher pokračuje
                            // spuštěním FileBrowserWindow na tomhle souboru.
                            HandoffFile = next;
                            Close();
                            break;
                        }
                        StartPlayingCurrentFile();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Chyba při přechodu na další soubor: {ex.Message}");
                    }
                    e.Handled = true;
                    break;

                case Key.PageUp:
                    try
                    {
                        string? prev = _navigator.GetPreviousFile();
                        if (prev != null && !PS150.Core.MediaKind.IsVideo(prev))
                        {
                            HandoffFile = prev;
                            Close();
                            break;
                        }
                        StartPlayingCurrentFile();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Chyba při přechodu na předchozí soubor: {ex.Message}");
                    }
                    e.Handled = true;
                    break;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            // Úklid paměti při zavření okna
            _audioStreamer.Dispose();
            _seekOverlayUpdateTimer.Stop();
            _overlay.Close();
            _mediaPlayer?.Stop();
            _mediaPlayer?.Dispose();
            _libVLC?.Dispose();

            base.OnClosed(e);
        }
    }
}
