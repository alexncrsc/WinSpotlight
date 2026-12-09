using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinSpotlight.Core;
using WinSpotlight.Providers;

namespace WinSpotlight
{
    public partial class MainWindow : Window
    {
        readonly List<IProvider> providers = new List<IProvider>
        {
            new CalcProvider(), new AppProvider(), new SettingsProvider(), new WebProvider(), new ClipboardProvider(),
            new RecentProvider(), new ConvertProvider(), new FileProvider(), new SuggestProvider(), new YouTubeProvider(),
        };

        IntPtr handle, prevForeground;
        HotkeyService hotkey;
        CancellationTokenSource cts;
        int generation, previewGen;
        List<ResultItem> pool = new List<ResultItem>();
        List<ResultItem> shown = new List<ResultItem>();
        string query = "";
        SearchFilter filter = SearchFilter.All;
        bool userMoved;
        ResultItem topHit;
        DispatcherTimer footerTimer;
        const string FooterDefault = "↵ Deschide    Ctrl+↵ Arată în folder    Ctrl+Shift+↵ Administrator    Ctrl+C Copiază    Tab Secțiune    Ctrl+1–4 Filtre";

        const double BarHeight = 64;

        static bool IsGlass => !string.Equals(AppSettings.Current.Appearance, "acrylic", StringComparison.OrdinalIgnoreCase);

        public MainWindow()
        {
            InitializeComponent();
            if (IsGlass)
            {
                // Layered window: transparent pixels let the blur-behind show through.
                System.Windows.Shell.WindowChrome.SetWindowChrome(this, null);
                AllowsTransparency = true;
                SizeChanged += (s, e) => ApplyRegion();
            }
            SourceInitialized += OnSourceInitialized;
            Deactivated += (s, e) => HideLauncher();
            PreviewKeyDown += OnKey;
        }

        public void Init()
        {
            handle = new WindowInteropHelper(this).EnsureHandle();
            HwndSource.FromHwnd(handle).AddHook(WndProc);
            Native.AddClipboardFormatListener(handle);
            hotkey = new HotkeyService(handle, AppSettings.Current.Hotkey, Toggle);
            if (!hotkey.Active)
                App.Notify("Scurtătura nu e disponibilă",
                    AppSettings.Current.Hotkey + " e ocupată de alt program. Schimb-o în settings.json (meniul din tray).");

            // Pre-warm: lay out and render once, off-screen and without taking focus,
            // so the very first Alt+Space opens instantly.
            ShowActivated = false;
            Left = -20000; Top = -20000;
            Show();
            UpdateLayout();
            Hide();
            ShowActivated = true;
        }

        const double GlassRadius = 14;

        /// <summary>Clip the window (and its blur) to rounded corners; layered windows get no DWM rounding.</summary>
        void ApplyRegion()
        {
            var h = new WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            var src = PresentationSource.FromVisual(this);
            double s = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            int w = (int)Math.Round(ActualWidth * s), ht = (int)Math.Round(ActualHeight * s), d = (int)Math.Round(GlassRadius * 2 * s);
            if (w <= 0 || ht <= 0) return;
            Native.SetWindowRgn(h, Native.CreateRoundRectRgn(0, 0, w + 1, ht + 1, d, d), true); // OS owns the region afterwards
        }

        DispatcherTimer trimTimer;

        void ScheduleTrim()
        {
            // one-shot, only after hiding: no periodic work while idle
            trimTimer?.Stop();
            trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            trimTimer.Tick += (s, e) => { trimTimer.Stop(); if (!IsVisible) Native.TrimMemory(); };
            trimTimer.Start();
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            var h = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor = Colors.Transparent;
            int on = 1; Native.DwmSetWindowAttribute(h, 20, ref on, 4);        // dark mode
            int round = 2; Native.DwmSetWindowAttribute(h, 33, ref round, 4);  // rounded corners
            bool glass = IsGlass;
            bool ok;
            if (glass)
            {
                // Liquid-glass look: clear blur of what's behind (no frosted noise), our own light tint on top.
                int none = 1; Native.DwmSetWindowAttribute(h, 38, ref none, 4);
                ok = Native.SetAccent(h, 4, 0x10141414);
                ApplyRegion();
            }
            else
            {
                var m = new Native.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                Native.DwmExtendFrameIntoClientArea(h, ref m);
                int acrylic = 3;
                ok = Native.DwmSetWindowAttribute(h, 38, ref acrylic, 4) == 0;  // acrylic backdrop (Win 11)
                Root.Background = new SolidColorBrush(Color.FromArgb(0x38, 0x10, 0x10, 0x10));
                Sheen.Visibility = Visibility.Collapsed;
                Root.CornerRadius = Sheen.CornerRadius = Rim.CornerRadius = new CornerRadius(8); // match DWM rounding
            }
            if (!ok) Root.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E));
            int ex = Native.GetWindowLong(h, -20);
            Native.SetWindowLong(h, -20, (ex | 0x80) & ~0x40000); // tool window: not in Alt+Tab
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (hotkey != null && hotkey.HandleMessage(msg, wParam)) handled = true;
            else if (msg == Native.WM_CLIPBOARDUPDATE) ClipboardProvider.OnClipboardUpdate();
            return IntPtr.Zero;
        }

        // ------------------------------------------------------------------ show / hide

        void Toggle()
        {
            if (IsVisible) HideLauncher(); else ShowLauncher();
        }

        public void ShowLauncher()
        {
            trimTimer?.Stop();
            if (IsVisible) { Activate(); return; }
            prevForeground = Native.GetForegroundWindow();
            PositionOnActiveScreen();
            Show();
            Activate();
            Native.ForceForeground(handle);
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            SearchBox.SelectAll();
            AppProvider.RefreshIfStale();
            if (SearchBox.Text.Length == 0) StartSearch(); // refresh "Recente"
        }

        public void HideLauncher()
        {
            if (!IsVisible) return;
            Hide();
            ScheduleTrim();
        }

        void PositionOnActiveScreen()
        {
            var pt = System.Windows.Forms.Cursor.Position;
            var wa = System.Windows.Forms.Screen.FromPoint(pt).WorkingArea;
            var src = PresentationSource.FromVisual(this);
            double scale = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            // Open at the cursor: the search bar is centered on the mouse pointer,
            // clamped so the fully expanded window (bar + results) stays on that monitor.
            double l = wa.Left / scale, t = wa.Top / scale, r = wa.Right / scale, b = wa.Bottom / scale;
            double cx = pt.X / scale, cy = pt.Y / scale;
            const double maxH = BarHeight + 480 + 31;
            Left = Math.Max(l, Math.Min(cx - Width / 2, r - Width));
            Top = Math.Max(t, Math.Min(cy - BarHeight / 2, b - maxH));
        }

        // ------------------------------------------------------------------ search pipeline

        void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            Placeholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            StartSearch();
        }

        async void StartSearch()
        {
            query = SearchBox.Text.Trim();
            int gen = ++generation;
            cts?.Cancel();
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            pool = new List<ResultItem>();
            userMoved = false;
            var q = query;
            var f = filter;

            // Slow providers (index, network) merge in as they arrive.
            foreach (var p in providers.Where(p => p.IsSlow))
            {
                _ = RunSlow(p, q, f, gen, ct);
            }

            var fast = await Task.WhenAll(providers.Where(p => !p.IsSlow).Select(p => Safe(p, q, f, ct)));
            if (gen != generation) return;
            foreach (var r in fast) if (r != null) pool.AddRange(r);
            Render();
        }

        async Task RunSlow(IProvider p, string q, SearchFilter f, int gen, CancellationToken ct)
        {
            try
            {
                if (p.DebounceMs > 0) await Task.Delay(p.DebounceMs, ct);
                var r = await p.QueryAsync(q, f, ct);
                if (gen != generation || ct.IsCancellationRequested || r == null || r.Count == 0) return;
                pool.AddRange(r);
                Render();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { App.Log(ex); }
        }

        static async Task<IList<ResultItem>> Safe(IProvider p, string q, SearchFilter f, CancellationToken ct)
        {
            try { return await p.QueryAsync(q, f, ct); }
            catch (Exception ex) { App.Log(ex); return null; }
        }

        void Render()
        {
            var qn = Fuzzy.Norm(query);
            var selectedKey = userMoved ? (List.SelectedItem as ResultItem)?.Key : null;

            foreach (var it in pool)
            {
                it.Key ??= "tmp:" + Guid.NewGuid().ToString("N");
                it.Group = null;
                it.Score = it.BaseScore + Usage.Boost(it.Key, qn);
            }
            var unique = pool.GroupBy(i => i.Key).Select(g => g.OrderByDescending(i => i.Score).First()).ToList();

            topHit = query.Length > 0
                ? unique.Where(i => i.TopHitEligible).OrderByDescending(i => i.Score).FirstOrDefault()
                : null;
            if (topHit != null) topHit.Group = Groups.Top;

            shown = unique
                .GroupBy(i => i.Group)
                .OrderBy(g => Groups.Order(g.Key))
                .SelectMany(g => g.OrderByDescending(i => i.Score).Take(Groups.Limit(g.Key)))
                .ToList();

            var view = new ListCollectionView(shown);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResultItem.Group)));
            List.ItemsSource = view;

            int idx = 0;
            if (selectedKey != null)
            {
                int j = shown.FindIndex(i => i.Key == selectedKey);
                if (j >= 0) idx = j;
            }
            List.SelectedIndex = shown.Count > 0 ? idx : -1;
            if (idx == 0) FindScrollViewer(List)?.ScrollToTop();

            // size the window to the content (like Spotlight), with room for the preview
            if (shown.Count > 0)
            {
                int groups = shown.Select(i => i.Group).Distinct().Count();
                double content = shown.Count * 46 + groups * 28 + 14;
                double h = Math.Max(300, Math.Min(480, content)) + 31;
                ResultsArea.Visibility = Visibility.Visible;
                Height = BarHeight + h;
            }
            else
            {
                ResultsArea.Visibility = Visibility.Collapsed;
                Height = BarHeight;
            }

            foreach (var it in shown) LoadIcon(it);
            UpdateGhost();
        }

        async void LoadIcon(ResultItem it)
        {
            if (it.Icon != null || it.IconRequested) return;
            it.IconRequested = true;
            if (it.ThumbUrl != null)
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(it.ThumbUrl);
                    bi.DecodePixelWidth = 96;
                    bi.EndInit();
                    it.Icon = bi;
                }
                catch { }
                return;
            }
            if (it.IconSource == null) return;
            var img = await IconService.GetAsync(it.IconSource, it.IconKey, 48, true);
            if (img != null) it.Icon = img;
        }

        void UpdateGhost()
        {
            var text = SearchBox.Text;
            string rest = "";
            if (topHit != null && text.Length > 0 && !text.EndsWith(" ") && SearchBox.CaretIndex == text.Length
                && topHit.Title.Length > text.Length && topHit.Title.StartsWith(text, StringComparison.CurrentCultureIgnoreCase))
                rest = topHit.Title.Substring(text.Length);
            GhostTyped.Text = text;
            GhostRest.Text = rest;
        }

        // ------------------------------------------------------------------ keyboard

        void OnKey(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            switch (key)
            {
                case Key.Escape:
                    if (SearchBox.Text.Length > 0) SearchBox.Text = "";
                    else if (filter != SearchFilter.All) SetFilter(SearchFilter.All);
                    else HideLauncher();
                    e.Handled = true;
                    break;
                case Key.Down: Move(1); e.Handled = true; break;
                case Key.Up: Move(-1); e.Handled = true; break;
                case Key.PageDown: Move(5); e.Handled = true; break;
                case Key.PageUp: Move(-5); e.Handled = true; break;
                case Key.Tab: JumpGroup(shift ? -1 : 1); e.Handled = true; break;
                case Key.Enter:
                    Execute(ctrl && shift ? 2 : ctrl ? 1 : 0);
                    e.Handled = true;
                    break;
                case Key.Right:
                case Key.End:
                    if (GhostRest.Text.Length > 0 && SearchBox.SelectionLength == 0 && SearchBox.CaretIndex == SearchBox.Text.Length)
                    {
                        SearchBox.Text += GhostRest.Text;
                        SearchBox.CaretIndex = SearchBox.Text.Length;
                        e.Handled = true;
                    }
                    break;
                case Key.C:
                    if (ctrl && SearchBox.SelectionLength == 0) { CopySelected(); e.Handled = true; }
                    break;
                case Key.Back:
                    if (SearchBox.Text.Length == 0 && filter != SearchFilter.All) { SetFilter(SearchFilter.All); e.Handled = true; }
                    break;
                case Key.D0: case Key.NumPad0: if (ctrl) { SetFilter(SearchFilter.All); e.Handled = true; } break;
                case Key.D1: case Key.NumPad1: if (ctrl) { SetFilter(SearchFilter.Apps); e.Handled = true; } break;
                case Key.D2: case Key.NumPad2: if (ctrl) { SetFilter(SearchFilter.Files); e.Handled = true; } break;
                case Key.D3: case Key.NumPad3: if (ctrl) { SetFilter(SearchFilter.Web); e.Handled = true; } break;
                case Key.D4: case Key.NumPad4: if (ctrl) { SetFilter(SearchFilter.Clipboard); e.Handled = true; } break;
            }
        }

        void SetFilter(SearchFilter f)
        {
            filter = f;
            string label = f switch
            {
                SearchFilter.Apps => "Aplicații",
                SearchFilter.Files => "Fișiere",
                SearchFilter.Web => "Web",
                SearchFilter.Clipboard => "Clipboard",
                _ => null
            };
            FilterChip.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
            FilterText.Text = label;
            Placeholder.Text = f switch
            {
                SearchFilter.Apps => "Caută aplicații și setări…",
                SearchFilter.Files => "Caută fișiere și foldere…",
                SearchFilter.Web => "Caută pe web…",
                SearchFilter.Clipboard => "Caută în istoricul clipboard…",
                _ => "Caută aplicații, fișiere, web…"
            };
            StartSearch();
        }

        void Move(int d)
        {
            if (shown.Count == 0) return;
            int i = List.SelectedIndex + d;
            i = Math.Abs(d) == 1 ? (i + shown.Count) % shown.Count : Math.Clamp(i, 0, shown.Count - 1);
            List.SelectedIndex = i;
            userMoved = true;
        }

        void JumpGroup(int dir)
        {
            if (shown.Count == 0) return;
            int i = Math.Max(0, List.SelectedIndex);
            string g = shown[i].Group;
            int target;
            if (dir > 0)
            {
                target = shown.FindIndex(i, x => x.Group != g);
                if (target < 0) target = 0;
            }
            else
            {
                int s = i;
                while (s > 0 && shown[s - 1].Group == g) s--;
                if (s != i) target = s;
                else if (s > 0)
                {
                    string pg = shown[s - 1].Group;
                    target = shown.FindIndex(x => x.Group == pg);
                }
                else target = shown.FindIndex(x => x.Group == shown[shown.Count - 1].Group);
            }
            List.SelectedIndex = target;
            userMoved = true;
        }

        void Execute(int mode)
        {
            if (!(List.SelectedItem is ResultItem it)) return;
            Usage.Record(it, Fuzzy.Norm(query));
            var prev = prevForeground;
            HideLauncher();
            try
            {
                if (mode == 1 && it.FilePath != null) Shell.Reveal(it.FilePath);
                else if (mode == 2 && it.ExecuteAdmin != null) it.ExecuteAdmin();
                else
                {
                    it.Execute?.Invoke();
                    if (it.PasteAfterExecute) PasteInto(prev);
                }
            }
            catch (Exception ex) { App.Log(ex); App.Notify("Eroare", ex.Message); }
        }

        static async void PasteInto(IntPtr target)
        {
            if (target == IntPtr.Zero) return;
            Native.SetForegroundWindow(target);
            await Task.Delay(150);
            Native.SendCtrlV();
        }

        void CopySelected()
        {
            if (!(List.SelectedItem is ResultItem it)) return;
            var text = it.CopyText ?? it.FilePath ?? it.Title;
            Shell.Copy(text);
            Footer.Text = "Copiat: " + (text.Length > 80 ? text.Substring(0, 80) + "…" : text);
            footerTimer?.Stop();
            footerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
            footerTimer.Tick += (s, e) => { Footer.Text = FooterDefault; footerTimer.Stop(); };
            footerTimer.Start();
        }

        // ------------------------------------------------------------------ list & preview

        void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            UpdatePreview();
        }

        void List_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            userMoved = true;
            SearchBox.Focus();
        }

        void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (List.SelectedItem != null) Execute(0);
        }

        static readonly HashSet<string> TextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yml", ".yaml", ".ini", ".cfg", ".conf", ".toml", ".cs", ".js", ".ts",
            ".tsx", ".jsx", ".py", ".java", ".c", ".cpp", ".h", ".hpp", ".go", ".rs", ".php", ".rb", ".html", ".htm", ".css",
            ".scss", ".sql", ".sh", ".ps1", ".bat", ".cmd", ".xaml", ".csproj", ".sln", ".gitignore", ".env", ".kt", ".swift", ".lua"
        };

        async void UpdatePreview()
        {
            int gen = ++previewGen;
            if (!(List.SelectedItem is ResultItem it))
            {
                PreviewPanel.Visibility = Visibility.Hidden;
                return;
            }
            PreviewPanel.Visibility = Visibility.Visible;
            PreviewPanel.ScrollToTop();

            bool big = it.BigText != null;
            ImageHost.Visibility = big ? Visibility.Collapsed : Visibility.Visible;
            PreviewBig.Visibility = big ? Visibility.Visible : Visibility.Collapsed;
            PreviewBig.Text = it.BigText;
            PreviewTitle.Text = big ? null : it.Title;
            PreviewTitle.Visibility = big ? Visibility.Collapsed : Visibility.Visible;
            PreviewSub.Text = it.Subtitle;
            PreviewGlyph.Text = it.Glyph;
            PreviewImage.Source = it.Icon;

            var details = new List<KeyValuePair<string, string>>();
            if (it.Details != null) details.AddRange(it.Details);
            PreviewDetails.ItemsSource = details;
            PreviewText.Text = it.PreviewText;
            PreviewTextBox.Visibility = string.IsNullOrEmpty(it.PreviewText) ? Visibility.Collapsed : Visibility.Visible;

            if (it.ThumbUrl != null)
            {
                try { PreviewImage.Source = new BitmapImage(new Uri(it.ThumbUrl.Replace("mqdefault", "hqdefault"))); } catch { }
            }
            else if (it.IconSource != null && !big)
            {
                var img = await IconService.GetAsync(it.IconSource, null, 256, false);
                if (gen != previewGen) return;
                if (img != null) PreviewImage.Source = img;
            }

            if (it.FilePath != null)
            {
                var path = it.FilePath;
                var info = await Task.Run(() => FileDetails(path));
                if (gen != previewGen || info == null) return;
                details.AddRange(info.Value.details);
                PreviewDetails.ItemsSource = null;
                PreviewDetails.ItemsSource = details;
                if (info.Value.text != null)
                {
                    PreviewText.Text = info.Value.text;
                    PreviewTextBox.Visibility = Visibility.Visible;
                }
            }
        }

        static (List<KeyValuePair<string, string>> details, string text)? FileDetails(string path)
        {
            var d = new List<KeyValuePair<string, string>>();
            string text = null;
            try
            {
                if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    int n = di.EnumerateFileSystemInfos().Take(10001).Count();
                    d.Add(new("Tip", "Folder"));
                    d.Add(new("Conține", n > 10000 ? "peste 10.000 de elemente" : n + " elemente"));
                    d.Add(new("Modificat", Fmt.Date(di.LastWriteTime)));
                }
                else if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    var ext = fi.Extension.ToLowerInvariant();
                    d.Add(new("Tip", ext.Length > 0 ? ext.TrimStart('.').ToUpperInvariant() + " fișier" : "Fișier"));
                    d.Add(new("Mărime", Fmt.Size(fi.Length)));
                    d.Add(new("Modificat", Fmt.Date(fi.LastWriteTime)));
                    d.Add(new("Creat", Fmt.Date(fi.CreationTime)));
                    if (TextExts.Contains(ext) && fi.Length < 20_000_000)
                    {
                        using var sr = new StreamReader(path, Encoding.UTF8, true);
                        var buf = new char[3000];
                        int read = sr.ReadBlock(buf, 0, buf.Length);
                        text = new string(buf, 0, read) + (read == buf.Length ? "\n…" : "");
                    }
                }
                else return null;
                d.Add(new("Locație", Path.GetDirectoryName(path) ?? path));
            }
            catch { }
            return (d, text);
        }

        static ScrollViewer FindScrollViewer(DependencyObject o)
        {
            if (o is ScrollViewer sv) return sv;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            {
                var r = FindScrollViewer(VisualTreeHelper.GetChild(o, i));
                if (r != null) return r;
            }
            return null;
        }
    }
}
