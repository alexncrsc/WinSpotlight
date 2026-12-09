using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace WinSpotlight.Core
{
    /// <summary>
    /// One STA worker thread for shell/COM work (icons, thumbnails, AppsFolder enumeration).
    /// It blocks on a queue: zero CPU while idle.
    /// </summary>
    public static class IconService
    {
        static readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        static readonly ConcurrentDictionary<string, ImageSource> cache = new ConcurrentDictionary<string, ImageSource>();

        static IconService()
        {
            var t = new Thread(() =>
            {
                foreach (var a in queue.GetConsumingEnumerable())
                {
                    try { a(); } catch { }
                }
            })
            { IsBackground = true, Name = "ShellWorker" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        public static void Run(Action a) => queue.Add(a);

        public static Task<ImageSource> GetAsync(string src, string sharedKey, int size, bool iconOnly)
        {
            bool cacheable = size <= 64;
            string key = (sharedKey ?? src) + "|" + size + "|" + iconOnly;
            if (cacheable && cache.TryGetValue(key, out var hit)) return Task.FromResult(hit);

            var tcs = new TaskCompletionSource<ImageSource>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() =>
            {
                ImageSource img = null;
                try
                {
                    if (cacheable && cache.TryGetValue(key, out var c)) img = c;
                    else
                    {
                        img = Load(src, size, iconOnly);
                        if (img != null && cacheable)
                        {
                            if (cache.Count > 3000) cache.Clear();
                            cache[key] = img;
                        }
                    }
                }
                catch { }
                tcs.TrySetResult(img);
            });
            return tcs.Task;
        }

        static ImageSource Load(string src, int size, bool iconOnly)
        {
            Native.SHCreateItemFromParsingName(src, IntPtr.Zero, typeof(Native.IShellItemImageFactory).GUID, out var factory);
            try
            {
                // SIIGBF_ICONONLY = 0x4, SIIGBF_RESIZETOFIT = 0x0 (thumbnail if available)
                int hr = factory.GetImage(new Native.SIZE { cx = size, cy = size }, iconOnly ? 0x4 : 0x0, out IntPtr hbmp);
                if (hr != 0 || hbmp == IntPtr.Zero) return null;
                try { return Native.HBitmapToSource(hbmp); }
                finally { Native.DeleteObject(hbmp); }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
    }

    public sealed class HotkeyService : IDisposable
    {
        const int Id = 0xB001;
        readonly IntPtr hwnd;
        readonly Action onPressed;
        uint mods, vk;
        bool registered;
        IntPtr hook;
        Native.LowLevelKeyboardProc proc;

        public bool Active => registered || hook != IntPtr.Zero;

        public HotkeyService(IntPtr hwnd, string spec, Action onPressed)
        {
            this.hwnd = hwnd;
            this.onPressed = onPressed;
            if (!Parse(spec, out mods, out vk)) Parse("Alt+Space", out mods, out vk);
            registered = Native.RegisterHotKey(hwnd, Id, mods | 0x4000 /*NOREPEAT*/, vk);
            if (!registered)
            {
                // Someone else owns it (e.g. PowerToys Run): fall back to a keyboard hook, which is event-driven.
                proc = HookProc;
                hook = Native.SetWindowsHookEx(13, proc, Native.GetModuleHandle(null), 0);
            }
        }

        public bool HandleMessage(int msg, IntPtr wParam)
        {
            if (msg == Native.WM_HOTKEY && wParam.ToInt32() == Id) { onPressed(); return true; }
            return false;
        }

        IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == 0x100 || msg == 0x104)
                {
                    var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                    if (k.vkCode == vk && ModsDown())
                    {
                        Application.Current.Dispatcher.InvokeAsync(onPressed);
                        return (IntPtr)1;
                    }
                }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        bool ModsDown()
        {
            static bool Down(int v) => (Native.GetAsyncKeyState(v) & 0x8000) != 0;
            bool alt = Down(0x12), ctrl = Down(0x11), shift = Down(0x10), win = Down(0x5B) || Down(0x5C);
            return alt == ((mods & 1) != 0) && ctrl == ((mods & 2) != 0) && shift == ((mods & 4) != 0) && win == ((mods & 8) != 0);
        }

        static bool Parse(string spec, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(spec)) return false;
            foreach (var raw in spec.Split('+'))
            {
                var t = raw.Trim();
                switch (t.ToLowerInvariant())
                {
                    case "alt": mods |= 1; break;
                    case "ctrl": case "control": mods |= 2; break;
                    case "shift": mods |= 4; break;
                    case "win": mods |= 8; break;
                    default:
                        if (Enum.TryParse<Key>(t, true, out var key)) vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                        else return false;
                        break;
                }
            }
            return vk != 0;
        }

        public void Dispose()
        {
            if (registered) Native.UnregisterHotKey(hwnd, Id);
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        }
    }

    public sealed class TrayIcon : IDisposable
    {
        readonly System.Windows.Forms.NotifyIcon icon;

        public TrayIcon(MainWindow w)
        {
            icon = new System.Windows.Forms.NotifyIcon
            {
                Icon = MakeIcon(),
                Text = "WinSpotlight (" + AppSettings.Current.Hotkey + ")",
                Visible = true
            };
            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Deschide căutarea  (" + AppSettings.Current.Hotkey + ")", null, (s, e) => w.ShowLauncher());
            var auto = new System.Windows.Forms.ToolStripMenuItem("Pornește cu Windows") { Checked = Autostart.IsEnabled, CheckOnClick = true };
            auto.CheckedChanged += (s, e) => Autostart.Set(auto.Checked);
            menu.Opening += (s, e) => auto.Checked = Autostart.IsEnabled;
            menu.Items.Add(auto);
            menu.Items.Add("Reindexează aplicațiile", null, (s, e) => Providers.AppProvider.Refresh());
            menu.Items.Add("Setări (settings.json)", null, (s, e) => Shell.Open(System.IO.Path.Combine(AppSettings.Dir, "settings.json")));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("Ieșire", null, (s, e) => { icon.Visible = false; Application.Current.Shutdown(); });
            icon.ContextMenuStrip = menu;
            icon.MouseClick += (s, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) w.ShowLauncher(); };
        }

        public void Balloon(string title, string text) =>
            icon.ShowBalloonTip(4000, title, text, System.Windows.Forms.ToolTipIcon.Info);

        static System.Drawing.Icon MakeIcon()
        {
            using var bmp = new System.Drawing.Bitmap(32, 32);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                using (var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 47, 111, 219)))
                using (var path = RoundRect(1, 1, 30, 30, 8))
                    g.FillPath(bg, path);
                using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 3.2f)
                {
                    StartCap = System.Drawing.Drawing2D.LineCap.Round,
                    EndCap = System.Drawing.Drawing2D.LineCap.Round
                };
                g.DrawEllipse(pen, 7, 7, 13, 13);
                g.DrawLine(pen, 18.5f, 18.5f, 24.5f, 24.5f);
            }
            return System.Drawing.Icon.FromHandle(bmp.GetHicon());
        }

        static System.Drawing.Drawing2D.GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            p.AddArc(x, y, r, r, 180, 90);
            p.AddArc(x + w - r, y, r, r, 270, 90);
            p.AddArc(x + w - r, y + h - r, r, r, 0, 90);
            p.AddArc(x, y + h - r, r, r, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
        }
    }
}
