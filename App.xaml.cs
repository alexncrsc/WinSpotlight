using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using WinSpotlight.Core;
using WinSpotlight.Providers;

namespace WinSpotlight
{
    public partial class App : Application
    {
        static Mutex mutex;
        static EventWaitHandle showEvent;
        public static TrayIcon Tray;
        public static MainWindow Launcher;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Length > 0 && e.Args[0] == "--selftest")
            {
                SelfTest.Run(e.Args.Skip(1).ToArray());
                return;
            }

            if (e.Args.Length > 0 && e.Args[0] == "--shot")
            {
                SelfTest.Shot(e.Args.Skip(1).ToArray());
                return;
            }

            mutex = new Mutex(true, "WinSpotlight.SingleInstance", out bool created);
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "WinSpotlight.Show");
            if (!created)
            {
                // Already running: ask the running instance to show itself.
                showEvent.Set();
                Shutdown();
                return;
            }

            base.OnStartup(e);
            DispatcherUnhandledException += (s, a) => { Log(a.Exception); a.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Log(a.ExceptionObject as Exception);

            AppSettings.Load();
            Usage.Load();

            Launcher = new MainWindow();
            Tray = new TrayIcon(Launcher);
            Launcher.Init();

            // Event-driven (no polling): a second launch signals this handle.
            ThreadPool.RegisterWaitForSingleObject(showEvent,
                (_, __) => Dispatcher.InvokeAsync(() => Launcher.ShowLauncher()), null, -1, false);

            AppProvider.Refresh();

            if (Autostart.IsEnabled) Autostart.Set(true); // keep the path pointing at this exe
            if (AppSettings.Current.FirstRun)
            {
                AppSettings.Current.FirstRun = false;
                AppSettings.Save();
                Autostart.Set(true);
                Notify("WinSpotlight rulează", "Apasă " + AppSettings.Current.Hotkey + " oricând ca să cauți.");
            }

            if (e.Args.Contains("--show")) Launcher.ShowLauncher();

            // Startup time = process creation -> hotkey ready. Then release startup memory once.
            try
            {
                var ms = (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                File.WriteAllText(Path.Combine(AppSettings.Dir, "perf.txt"), $"startup_ms={ms:0}\n");
            }
            catch { }
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            t.Tick += (s, a) => { t.Stop(); if (!Launcher.IsVisible) Native.TrimMemory(); };
            t.Start();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Tray?.Dispose();
            base.OnExit(e);
        }

        public static void Notify(string title, string text)
        {
            Current?.Dispatcher.InvokeAsync(() => Tray?.Balloon(title, text));
        }

        public static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(AppSettings.Dir);
                File.AppendAllText(Path.Combine(AppSettings.Dir, "error.log"),
                    DateTime.Now.ToString("s") + "  " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }
}
