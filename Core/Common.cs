using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinSpotlight.Core
{
    public enum SearchFilter { All, Apps, Files, Web, Clipboard }

    public class ResultItem : INotifyPropertyChanged
    {
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public string BaseGroup { get; set; }
        string group;
        public string Group { get => group ?? BaseGroup; set => group = value; }
        public double BaseScore { get; set; }
        public double Score { get; set; }
        public string Key { get; set; }
        public string Glyph { get; set; } = "";
        ImageSource icon;
        public ImageSource Icon
        {
            get => icon;
            set { icon = value; Raise(nameof(Icon)); Raise(nameof(HasIcon)); }
        }
        public bool HasIcon => icon != null;
        public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
        /// <summary>Shell parsing name used to load the icon (file path or shell:AppsFolder\id).</summary>
        public string IconSource { get; set; }
        /// <summary>Shared cache key for icons (e.g. by extension). Null = per item.</summary>
        public string IconKey { get; set; }
        public string ThumbUrl { get; set; }
        public string FilePath { get; set; }
        public string CopyText { get; set; }
        public Action Execute { get; set; }
        public Action ExecuteAdmin { get; set; }
        public bool TopHitEligible { get; set; } = true;
        public bool PasteAfterExecute { get; set; }
        public string BigText { get; set; }
        public string PreviewText { get; set; }
        public List<KeyValuePair<string, string>> Details { get; set; }
        internal bool IconRequested;

        public event PropertyChangedEventHandler PropertyChanged;
        void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public static class Groups
    {
        public const string Top = "Cel mai relevant", Recent = "Recente", Calc = "Calculator", Apps = "Aplicații",
            Settings = "Setări și sistem", Files = "Fișiere", Folders = "Foldere", YouTube = "YouTube", Web = "Web",
            Clipboard = "Istoric clipboard";

        static readonly string[] order = { Top, Recent, Calc, Apps, Settings, Files, Folders, YouTube, Web, Clipboard };
        public static int Order(string g) { int i = Array.IndexOf(order, g); return i < 0 ? 99 : i; }
        public static int Limit(string g) => g switch
        {
            Top => 1, Recent => 8, Calc => 4, Apps => 6, Settings => 4, Files => 8, Folders => 4,
            YouTube => 6, Web => 7, Clipboard => 50, _ => 5
        };
    }

    public sealed class Bang
    {
        public string Name, Url, Glyph;
        public Bang(string name, string url, string glyph) { Name = name; Url = url; Glyph = glyph; }
    }

    /// <summary>Query prefixes: "yt piesa", "w romania", "> ipconfig", "cb text" ...</summary>
    public static class Prefixes
    {
        public static readonly Dictionary<string, Bang> Bangs = new Dictionary<string, Bang>(StringComparer.OrdinalIgnoreCase)
        {
            ["g"] = new Bang("Google", "https://www.google.com/search?q={0}", ""),
            ["yt"] = new Bang("YouTube", "https://www.youtube.com/results?search_query={0}", ""),
            ["youtube"] = new Bang("YouTube", "https://www.youtube.com/results?search_query={0}", ""),
            ["play"] = new Bang("YouTube", "https://www.youtube.com/results?search_query={0}", ""),
            ["w"] = new Bang("Wikipedia", "https://ro.wikipedia.org/w/index.php?search={0}", ""),
            ["wiki"] = new Bang("Wikipedia", "https://ro.wikipedia.org/w/index.php?search={0}", ""),
            ["maps"] = new Bang("Google Maps", "https://www.google.com/maps/search/{0}", ""),
            ["harta"] = new Bang("Google Maps", "https://www.google.com/maps/search/{0}", ""),
            ["img"] = new Bang("Google Imagini", "https://www.google.com/search?tbm=isch&q={0}", ""),
            ["tr"] = new Bang("Google Translate", "https://translate.google.com/?sl=auto&tl=ro&text={0}", ""),
            ["gh"] = new Bang("GitHub", "https://github.com/search?q={0}", ""),
            ["emag"] = new Bang("eMAG", "https://www.emag.ro/search/{0}", ""),
            ["ai"] = new Bang("Claude", "https://claude.ai/new?q={0}", ""),
        };

        public static readonly HashSet<string> YouTube = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "yt", "youtube", "play" };

        public static bool TrySplit(string q, out string prefix, out string rest)
        {
            prefix = null; rest = null;
            if (string.IsNullOrEmpty(q)) return false;
            if (q.StartsWith(">")) { prefix = ">"; rest = q.Substring(1).Trim(); return true; }
            int i = q.IndexOf(' ');
            if (i <= 0) return false;
            var p = q.Substring(0, i).ToLowerInvariant();
            if (Bangs.ContainsKey(p) || p == "cb" || p == "clip")
            {
                prefix = p; rest = q.Substring(i + 1).Trim(); return true;
            }
            return false;
        }
    }

    public static class Fuzzy
    {
        static char Fold(char c)
        {
            if (c < 128) return char.ToLowerInvariant(c);
            var s = c.ToString().Normalize(NormalizationForm.FormD);
            return char.ToLowerInvariant(s[0]);
        }

        public static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s.Trim()) sb.Append(Fold(c));
            return sb.ToString();
        }

        /// <summary>Score 0..100 of how well normalized query q matches target.</summary>
        public static double Score(string q, string target)
        {
            if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(target)) return 0;
            var t = new char[target.Length];
            var starts = new List<int>();
            for (int i = 0; i < target.Length; i++)
            {
                char c = target[i];
                t[i] = Fold(c);
                if (char.IsLetterOrDigit(c))
                {
                    char prev = i > 0 ? target[i - 1] : ' ';
                    if (i == 0 || !char.IsLetterOrDigit(prev) || (char.IsUpper(c) && char.IsLower(prev)) || (char.IsDigit(c) != char.IsDigit(prev)))
                        starts.Add(i);
                }
            }
            var ts = new string(t);
            if (ts == q) return 100;
            if (ts.StartsWith(q, StringComparison.Ordinal)) return 92 - Math.Min(8, (ts.Length - q.Length) * 0.3);

            var qw = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (qw.Length > 1)
            {
                if (qw.All(w => starts.Any(s => ts.AsSpan(s).StartsWith(w.AsSpan(), StringComparison.Ordinal)))) return 82;
                if (qw.All(w => ts.Contains(w))) return 64;
            }
            foreach (var s in starts)
                if (ts.AsSpan(s).StartsWith(q.AsSpan(), StringComparison.Ordinal)) return 80 - Math.Min(6, s * 0.2);
            if (q.Length >= 2)
            {
                var ini = new string(starts.Select(s => ts[s]).ToArray());
                if (ini.StartsWith(q, StringComparison.Ordinal)) return 76;
            }
            int idx = ts.IndexOf(q, StringComparison.Ordinal);
            if (idx >= 0) return 62 - Math.Min(8, idx * 0.3);
            if (q.Length >= 3 && qw.Length == 1)
            {
                int qi = 0, first = -1, last = 0;
                for (int i = 0; i < ts.Length && qi < q.Length; i++)
                    if (ts[i] == q[qi]) { if (first < 0) first = i; last = i; qi++; }
                if (qi == q.Length)
                {
                    double spread = (last - first + 1) / (double)q.Length;
                    return Math.Max(20, 45 - spread * 3);
                }
            }
            return 0;
        }
    }

    public static class Shell
    {
        public static void Open(string target, string args = null, string verb = null)
        {
            try
            {
                var psi = new ProcessStartInfo(target) { UseShellExecute = true };
                if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
                if (!string.IsNullOrEmpty(verb)) psi.Verb = verb;
                Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { /* user cancelled UAC */ }
            catch (Exception ex) { App.Notify("Nu am putut deschide", target + "\n" + ex.Message); }
        }

        public static void RunHidden(string exe, string args)
        {
            try { Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); }
            catch (Exception ex) { App.Notify("Eroare", ex.Message); }
        }

        public static void LaunchAppId(string id) => Open("explorer.exe", "\"shell:AppsFolder\\" + id + "\"");

        public static void Reveal(string path)
        {
            if (File.Exists(path) || Directory.Exists(path)) Open("explorer.exe", "/select,\"" + path + "\"");
        }

        public static void Copy(string text)
        {
            if (text == null) return;
            for (int i = 0; i < 5; i++)
            {
                try { System.Windows.Clipboard.SetText(text); return; }
                catch { Thread.Sleep(40); }
            }
        }

        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static string ShortPath(string p) =>
            p != null && p.StartsWith(Home, StringComparison.OrdinalIgnoreCase) ? "~" + p.Substring(Home.Length) : p;
    }

    public static class Http
    {
        public static readonly HttpClient Client = Create();
        static HttpClient Create()
        {
            var h = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, UseCookies = false };
            var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(8) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ro-RO,ro;q=0.9,en;q=0.8");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "SOCS=CAI; CONSENT=YES+1");
            return c;
        }
    }

    public class AppSettings
    {
        public string Hotkey { get; set; } = "Alt+Space";
        public string SearchUrl { get; set; } = "https://www.google.com/search?q={0}";
        public bool WebSuggestions { get; set; } = true;
        /// <summary>"glass" (clear blur, Apple-style) or "acrylic" (Windows 11 frosted).</summary>
        public string Appearance { get; set; } = "glass";
        public bool FirstRun { get; set; } = true;

        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSpotlight");
        static string FilePath => Path.Combine(Dir, "settings.json");
        public static AppSettings Current = new AppSettings();

        public static void Load()
        {
            try { if (File.Exists(FilePath)) Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings(); }
            catch { Current = new AppSettings(); }
            Save();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
            }
            catch { }
        }
    }

    public static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "WinSpotlight";

        public static bool IsEnabled
        {
            get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(Name) != null; }
        }

        public static void Set(bool on)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (k == null) return;
                if (on) k.SetValue(Name, "\"" + Environment.ProcessPath + "\"");
                else k.DeleteValue(Name, false);
            }
            catch { }
        }
    }

    public class UsageEntry
    {
        public int Count { get; set; }
        public DateTime Last { get; set; }
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public Dictionary<string, int> Queries { get; set; } = new Dictionary<string, int>();
    }

    /// <summary>Learns what you open (and for which query) to rank results like Spotlight does.</summary>
    public static class Usage
    {
        static Dictionary<string, UsageEntry> data = new Dictionary<string, UsageEntry>();
        static string FilePath => Path.Combine(AppSettings.Dir, "usage.json");

        public static void Load()
        {
            try { if (File.Exists(FilePath)) data = JsonSerializer.Deserialize<Dictionary<string, UsageEntry>>(File.ReadAllText(FilePath)); }
            catch { }
            data ??= new Dictionary<string, UsageEntry>();
        }

        static bool Recordable(string key) =>
            key != null && (key.StartsWith("app:") || key.StartsWith("file:") || key.StartsWith("url:") ||
                            key.StartsWith("set:") || key.StartsWith("yt:") || key.StartsWith("run:"));

        public static void Record(ResultItem it, string qn)
        {
            if (!Recordable(it.Key)) return;
            if (!data.TryGetValue(it.Key, out var e)) data[it.Key] = e = new UsageEntry();
            e.Count++;
            e.Last = DateTime.Now;
            e.Title = it.Title;
            e.Subtitle = it.Subtitle;
            if (!string.IsNullOrEmpty(qn))
            {
                e.Queries.TryGetValue(qn, out int c);
                e.Queries[qn] = c + 1;
                if (e.Queries.Count > 30) e.Queries.Remove(e.Queries.OrderBy(kv => kv.Value).First().Key);
            }
            if (data.Count > 2000)
                foreach (var k in data.OrderBy(kv => kv.Value.Last).Take(200).Select(kv => kv.Key).ToList()) data.Remove(k);
            Save();
        }

        public static double Boost(string key, string qn)
        {
            if (key == null || !data.TryGetValue(key, out var e)) return 0;
            double days = (DateTime.Now - e.Last).TotalDays;
            double rec = days < 1 ? 1 : days < 7 ? 0.8 : days < 30 ? 0.5 : 0.25;
            double b = Math.Min(12, e.Count * 2) * rec;
            if (!string.IsNullOrEmpty(qn))
            {
                int best = 0;
                foreach (var kv in e.Queries)
                    if (kv.Key.StartsWith(qn, StringComparison.Ordinal) || qn.StartsWith(kv.Key, StringComparison.Ordinal))
                        best = Math.Max(best, kv.Value);
                b += Math.Min(30, best * 10);
            }
            return b;
        }

        public static IEnumerable<KeyValuePair<string, UsageEntry>> Recent() =>
            data.OrderByDescending(kv => kv.Value.Last).Take(30).ToList();

        static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Dir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
            }
            catch { }
        }
    }

    public static class Fmt
    {
        public static readonly CultureInfo Ro = new CultureInfo("ro-RO");
        public static string Size(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return (i == 0 ? v.ToString("0", Ro) : v.ToString("0.#", Ro)) + " " + u[i];
        }
        public static string Date(DateTime d) => d.ToString("d MMM yyyy, HH:mm", Ro);
        public static string Number(double v)
        {
            if (Math.Abs(v) >= 1e15 || (Math.Abs(v) < 1e-6 && v != 0)) return v.ToString("G12", CultureInfo.InvariantCulture);
            return Math.Round(v, 10).ToString("0.##########", CultureInfo.InvariantCulture);
        }
    }
}
