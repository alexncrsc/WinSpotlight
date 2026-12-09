using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WinSpotlight.Core;
using WinSpotlight.Providers;

namespace WinSpotlight
{
    /// <summary>Headless check: WinSpotlight.exe --selftest out.txt "query1" "query2" ...</summary>
    static class SelfTest
    {
        /// <summary>WinSpotlight.exe --shot out.png "query": shows the window for ~3 s without taking focus and saves a screenshot.</summary>
        public static async void Shot(string[] args)
        {
            try
            {
                AppSettings.Load();
                Usage.Load();
                AppProvider.Refresh();
                await Task.Delay(1500);
                var w = new MainWindow { ShowActivated = false };
                var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                double scale = 1;
                w.Show();
                var src = PresentationSource.FromVisual(w);
                if (src?.CompositionTarget != null) scale = src.CompositionTarget.TransformToDevice.M11;
                w.Left = wa.Left / scale + (wa.Width / scale - w.Width) / 2;
                w.Top = wa.Top / scale + wa.Height / scale * 0.18;
                w.SearchBox.Text = args.Length > 1 ? args[1] : "";
                await Task.Delay(3000);
                Native.GetWindowRect(new System.Windows.Interop.WindowInteropHelper(w).Handle, out var r);
                int pad = 40;
                using (var bmp = new System.Drawing.Bitmap(r.Right - r.Left + 2 * pad, r.Bottom - r.Top + 2 * pad))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                        g.CopyFromScreen(r.Left - pad, r.Top - pad, 0, 0, bmp.Size);
                    bmp.Save(args[0], System.Drawing.Imaging.ImageFormat.Png);
                }
                w.Close();
            }
            catch (Exception ex) { File.WriteAllText(args[0] + ".err.txt", ex.ToString()); }
            Application.Current.Shutdown();
        }

        public static async void Run(string[] args)
        {
            var sb = new StringBuilder();
            try
            {
                AppSettings.Load();
                var sw = Stopwatch.StartNew();
                AppProvider.Refresh();
                var providers = new List<IProvider>
                {
                    new CalcProvider(), new AppProvider(), new SettingsProvider(), new WebProvider(), new ConvertProvider(),
                    new FileProvider(), new SuggestProvider(), new YouTubeProvider(),
                };
                // wait for the app index (built on the shell worker thread)
                for (int i = 0; i < 100; i++)
                {
                    var r = await new AppProvider().QueryAsync("e", SearchFilter.All, CancellationToken.None);
                    if (r.Count > 0) break;
                    await Task.Delay(50);
                }
                sb.AppendLine($"app index ready in {sw.ElapsedMilliseconds} ms");

                foreach (var q in args.Skip(1))
                {
                    sw.Restart();
                    var all = new List<ResultItem>();
                    foreach (var p in providers)
                    {
                        try
                        {
                            var r = await p.QueryAsync(q, SearchFilter.All, CancellationToken.None);
                            if (r != null) all.AddRange(r);
                        }
                        catch (Exception ex) { sb.AppendLine($"  !! {p.GetType().Name}: {ex.Message}"); }
                    }
                    sb.AppendLine($"=== \"{q}\"  ({sw.ElapsedMilliseconds} ms, {all.Count} results)");
                    foreach (var it in all.OrderByDescending(i => i.BaseScore).Take(8))
                        sb.AppendLine($"  [{it.BaseGroup}] {it.BaseScore,6:0.0}  {it.Title}  |  {it.Subtitle}");
                }
            }
            catch (Exception ex) { sb.AppendLine("FATAL " + ex); }
            File.WriteAllText(args.Length > 0 ? args[0] : "selftest.txt", sb.ToString());
            Application.Current.Shutdown();
        }
    }
}
