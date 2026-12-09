using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WinSpotlight.Core;

namespace WinSpotlight.Providers
{
    public interface IProvider
    {
        /// <summary>Slow providers (disk index / network) run after a debounce and merge in when ready.</summary>
        bool IsSlow { get; }
        int DebounceMs { get; }
        Task<IList<ResultItem>> QueryAsync(string query, SearchFilter filter, CancellationToken ct);
    }

    static class R
    {
        public static Task<IList<ResultItem>> Done(List<ResultItem> list) => Task.FromResult<IList<ResultItem>>(list);
    }

    // ------------------------------------------------------------------ Apps
    public class AppProvider : IProvider
    {
        class AppEntry { public string Name, Id, ExePath, Alias; }

        static List<AppEntry> apps = new List<AppEntry>();
        static DateTime indexed = DateTime.MinValue;
        static int refreshing;
        static readonly Dictionary<string, string> pathCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool IsSlow => false;
        public int DebounceMs => 0;

        public static void RefreshIfStale()
        {
            if ((DateTime.Now - indexed).TotalMinutes > 10) Refresh();
        }

        public static void Refresh()
        {
            if (Interlocked.Exchange(ref refreshing, 1) == 1) return;
            IconService.Run(() =>
            {
                try
                {
                    var list = Enumerate();
                    if (list.Count > 0) { apps = list; indexed = DateTime.Now; }
                }
                finally { refreshing = 0; }
            });
        }

        static readonly string[] DocExts = { ".chm", ".txt", ".rtf", ".pdf", ".htm", ".html", ".ini", ".log", ".md", ".xml" };

        static bool Skip(string name, string id)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            var n = name.ToLowerInvariant();
            if (n.Contains("uninstall") || n.Contains("dezinstal")) return true;
            var ext = SafeExt(id);
            return DocExts.Contains(ext);
        }

        static string SafeExt(string p)
        {
            try { return Path.GetExtension(p ?? "").ToLowerInvariant(); } catch { return ""; }
        }

        static List<AppEntry> Enumerate()
        {
            var list = new List<AppEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // shell:AppsFolder = everything in Start: Win32, Store/UWP, PWAs, games.
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                dynamic items = folder.Items();
                int count = items.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic item = items.Item(i);
                    string name = item.Name;
                    string id = item.Path;
                    if (Skip(name, id) || !seen.Add(name + "|" + id)) continue;
                    var e = new AppEntry { Name = name, Id = id, ExePath = Resolve(id) };
                    if (e.ExePath != null) e.Alias = Path.GetFileNameWithoutExtension(e.ExePath);
                    list.Add(e);
                }
            }
            catch (Exception ex) { App.Log(ex); }

            if (list.Count == 0)
            {
                foreach (var root in new[] {
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) })
                {
                    try
                    {
                        foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                        {
                            var n = Path.GetFileNameWithoutExtension(lnk);
                            if (!Skip(n, lnk) && seen.Add(n)) list.Add(new AppEntry { Name = n, ExePath = lnk });
                        }
                    }
                    catch { }
                }
            }
            return list;
        }

        static readonly Regex KnownFolderRx = new Regex(@"^\{([0-9A-Fa-f-]{36})\}\\(.+)$", RegexOptions.Compiled);

        static string Resolve(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try
            {
                if (id.Length > 2 && id[1] == ':' && File.Exists(id)) return id;
                var m = KnownFolderRx.Match(id);
                if (m.Success && Native.SHGetKnownFolderPath(new Guid(m.Groups[1].Value), 0, IntPtr.Zero, out string root) == 0)
                {
                    var full = Path.Combine(root, m.Groups[2].Value);
                    if (File.Exists(full)) return full;
                }
            }
            catch { }
            return null;
        }

        static ResultItem CreateItem(AppEntry a)
        {
            bool store = a.Id != null && a.Id.Contains("!");
            return new ResultItem
            {
                Title = a.Name,
                Subtitle = store ? "Aplicație Microsoft Store" : a.ExePath != null ? "Aplicație · " + Shell.ShortPath(a.ExePath) : "Aplicație",
                BaseGroup = Groups.Apps,
                Key = "app:" + (a.Id ?? a.ExePath),
                Glyph = "",
                IconSource = a.Id != null ? "shell:AppsFolder\\" + a.Id : a.ExePath,
                FilePath = a.ExePath,
                CopyText = a.ExePath ?? a.Name,
                Execute = () => { if (a.Id != null) Shell.LaunchAppId(a.Id); else Shell.Open(a.ExePath); },
                ExecuteAdmin = a.ExePath != null ? () => Shell.Open(a.ExePath, null, "runas") : (Action)null,
            };
        }

        public static ResultItem FromKey(string payload)
        {
            var a = apps.FirstOrDefault(x => string.Equals(x.Id ?? x.ExePath, payload, StringComparison.OrdinalIgnoreCase));
            return a == null ? null : CreateItem(a);
        }

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if ((f != SearchFilter.All && f != SearchFilter.Apps) || q.Length == 0) return R.Done(res);

            if (Prefixes.TrySplit(q, out var pre, out var rest))
            {
                if (pre == ">" && rest.Length > 0)
                    res.Add(new ResultItem
                    {
                        Title = "Rulează: " + rest,
                        Subtitle = "În Command Prompt · Ctrl+Shift+Enter ca administrator",
                        BaseGroup = Groups.Apps,
                        Glyph = "",
                        BaseScore = 150,
                        Execute = () => Shell.Open("cmd.exe", "/k " + rest),
                        ExecuteAdmin = () => Shell.Open("cmd.exe", "/k " + rest, "runas"),
                    });
                return R.Done(res);
            }

            var qn = Fuzzy.Norm(q);
            foreach (var a in apps)
            {
                double s = Fuzzy.Score(qn, a.Name);
                if (a.Alias != null) s = Math.Max(s, Fuzzy.Score(qn, a.Alias) - 8);
                if (s <= 0) continue;
                var it = CreateItem(a);
                it.BaseScore = s + 12; // apps beat files with similar names, like Spotlight
                res.Add(it);
            }

            if (q.Length >= 2 && !q.Contains(' '))
            {
                var exe = FindInPath(q);
                if (exe != null && !res.Any(r => string.Equals(r.FilePath, exe, StringComparison.OrdinalIgnoreCase)))
                    res.Add(new ResultItem
                    {
                        Title = Path.GetFileName(exe),
                        Subtitle = "Comandă · " + exe,
                        BaseGroup = Groups.Apps,
                        Key = "run:" + exe,
                        Glyph = "",
                        IconSource = exe,
                        FilePath = exe,
                        CopyText = exe,
                        BaseScore = 72,
                        Execute = () => Shell.Open(exe),
                        ExecuteAdmin = () => Shell.Open(exe, null, "runas"),
                    });
            }
            return R.Done(res);
        }

        public static string FindInPath(string name)
        {
            if (pathCache.TryGetValue(name, out var cached)) return cached;
            string found = null;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(d => d.Length > 0)
                    .Prepend(Environment.SystemDirectory);
                var exts = Path.HasExtension(name) ? new[] { "" } : new[] { ".exe", ".msc", ".cpl" };
                foreach (var d in dirs)
                {
                    foreach (var e in exts)
                    {
                        try
                        {
                            var p = Path.Combine(Environment.ExpandEnvironmentVariables(d), name + e);
                            if (File.Exists(p)) { found = p; break; }
                        }
                        catch { }
                    }
                    if (found != null) break;
                }
            }
            if (pathCache.Count > 500) pathCache.Clear();
            pathCache[name] = found;
            return found;
        }
    }

    // ------------------------------------------------------------------ Calculator
    public class CalcProvider : IProvider
    {
        public bool IsSlow => false;
        public int DebounceMs => 0;

        static readonly Regex Looks = new Regex(@"[\d)]\s*[-+*/^%×÷x!]|\b(sqrt|cbrt|sin|cos|tan|log|ln|abs|round|floor|ceil|exp|pi)\b|\(",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsExpression(string q) =>
            q.Length > 1 && (q.Any(char.IsDigit) || q.Contains("pi")) && Looks.IsMatch(q) && ExprParser.TryEvaluate(q, out _);

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (f == SearchFilter.All && q.Length > 1 && (q.Any(char.IsDigit) || q.Contains("pi")) && Looks.IsMatch(q)
                && ExprParser.TryEvaluate(q, out double v))
            {
                var s = Fmt.Number(v);
                res.Add(new ResultItem
                {
                    Title = "= " + s,
                    Subtitle = q + "   ·   Enter copiază rezultatul",
                    BaseGroup = Groups.Calc,
                    Glyph = "",
                    BaseScore = 200,
                    BigText = s,
                    CopyText = s,
                    Execute = () => Shell.Copy(s),
                    Details = new List<KeyValuePair<string, string>> { new("Expresie", q) },
                });
            }
            return R.Done(res);
        }
    }

    // ------------------------------------------------------------------ System settings & commands
    public class SettingsProvider : IProvider
    {
        sealed class Entry
        {
            public string Title, Keywords, Target, Glyph;
            public Action Action;
            public bool Confirm;
        }

        static Entry S(string title, string kw, string target, string glyph) =>
            new Entry { Title = title, Keywords = kw, Target = target, Glyph = glyph };

        static Entry C(string title, string kw, string id, string glyph, Action a, bool confirm = false) =>
            new Entry { Title = title, Keywords = kw, Target = "cmd:" + id, Glyph = glyph, Action = a, Confirm = confirm };

        static readonly Entry[] Entries =
        {
            S("Wi-Fi", "wifi wireless retea internet wlan", "ms-settings:network-wifi", ""),
            S("Bluetooth și dispozitive", "bluetooth bt casti dispozitive devices", "ms-settings:bluetooth", ""),
            S("Ecran", "display monitor rezolutie luminozitate brightness scalare", "ms-settings:display", ""),
            S("Sunet", "sound audio volum volume microfon difuzor", "ms-settings:sound", ""),
            S("Notificări", "notifications nu deranja focus", "ms-settings:notifications", ""),
            S("Alimentare și baterie", "power battery baterie sleep energie", "ms-settings:powersleep", ""),
            S("Stocare", "storage disk spatiu stocare", "ms-settings:storagesense", ""),
            S("Windows Update", "update actualizari", "ms-settings:windowsupdate", ""),
            S("Aplicații instalate", "apps uninstall dezinstalare programe aplicatii", "ms-settings:appsfeatures", ""),
            S("Aplicații implicite", "default apps browser implicit", "ms-settings:defaultapps", ""),
            S("Aplicații la pornire", "startup pornire autostart", "ms-settings:startupapps", ""),
            S("Fundal desktop", "wallpaper background fundal imagine", "ms-settings:personalization-background", ""),
            S("Culori și mod întunecat", "dark mode light tema culori accent theme", "ms-settings:colors", ""),
            S("Lumină de noapte", "night light lumina noapte", "ms-settings:nightlight", ""),
            S("Mouse", "mouse cursor touchpad", "ms-settings:mousetouchpad", ""),
            S("Tastatură", "keyboard typing tastatura", "ms-settings:typing", ""),
            S("Limbă și regiune", "language limba regiune region", "ms-settings:regionlanguage", ""),
            S("Dată și oră", "date time ceas data ora", "ms-settings:dateandtime", ""),
            S("VPN", "vpn", "ms-settings:network-vpn", ""),
            S("Rețea și Internet", "network ethernet proxy ip retea", "ms-settings:network-status", ""),
            S("Hotspot mobil", "hotspot", "ms-settings:network-mobilehotspot", ""),
            S("Imprimante și scanere", "printer imprimanta scanner", "ms-settings:printers", ""),
            S("Confidențialitate", "privacy camera microfon permisiuni", "ms-settings:privacy", ""),
            S("Contul tău", "account user utilizator cont", "ms-settings:yourinfo", ""),
            S("Despre acest PC", "about specificatii pc info ram procesor sistem", "ms-settings:about", ""),
            S("Multitasking", "snap ferestre multitasking", "ms-settings:multitasking", ""),
            S("Setări Windows", "settings setari", "ms-settings:", ""),
            S("Task Manager", "task manager procese gestionare activitati", "taskmgr.exe", ""),
            S("Panou de control", "control panel", "control.exe", ""),
            S("Manager dispozitive", "device manager drivere", "devmgmt.msc", ""),
            C("Blochează calculatorul", "lock blocare blocheaza", "lock", "", () => Native.LockWorkStation()),
            C("Repaus (Sleep)", "sleep somn repaus", "sleep", "", () => Native.SetSuspendState(false, false, false)),
            C("Hibernare", "hibernate hibernare", "hibernate", "", () => Native.SetSuspendState(true, false, false), true),
            C("Repornește", "restart reboot reporneste", "restart", "", () => Shell.RunHidden("shutdown.exe", "/r /t 0"), true),
            C("Oprește calculatorul", "shutdown oprire opreste inchide power off", "shutdown", "", () => Shell.RunHidden("shutdown.exe", "/s /t 0"), true),
            C("Deconectare", "sign out logoff log off deconectare", "logoff", "", () => Shell.RunHidden("shutdown.exe", "/l"), true),
            C("Golește Coșul de gunoi", "empty recycle bin cos gunoi goleste", "recycle", "", () => Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0)),
        };

        public bool IsSlow => false;
        public int DebounceMs => 0;

        static ResultItem Create(Entry e) => new ResultItem
        {
            Title = e.Title,
            Subtitle = e.Action != null ? "Comandă de sistem" : "Setări Windows",
            BaseGroup = Groups.Settings,
            Key = "set:" + e.Target,
            Glyph = e.Glyph,
            CopyText = e.Target,
            Execute = () =>
            {
                if (e.Action == null) { Shell.Open(e.Target); return; }
                if (e.Confirm && MessageBox.Show(e.Title + "?", "WinSpotlight", MessageBoxButton.YesNo, MessageBoxImage.Question,
                        MessageBoxResult.No, MessageBoxOptions.DefaultDesktopOnly) != MessageBoxResult.Yes) return;
                e.Action();
            },
        };

        public static ResultItem FromKey(string target)
        {
            var e = Entries.FirstOrDefault(x => x.Target == target);
            return e == null ? null : Create(e);
        }

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if ((f != SearchFilter.All && f != SearchFilter.Apps) || q.Length < 2 || Prefixes.TrySplit(q, out _, out _)) return R.Done(res);
            var qn = Fuzzy.Norm(q);
            foreach (var e in Entries)
            {
                double s = Fuzzy.Score(qn, e.Title);
                foreach (var kw in e.Keywords.Split(' ')) s = Math.Max(s, Fuzzy.Score(qn, kw) - 6);
                if (s < 45) continue;
                var it = Create(e);
                it.BaseScore = s - 4;
                res.Add(it);
            }
            return R.Done(res);
        }
    }

    // ------------------------------------------------------------------ Clipboard history
    public class ClipboardProvider : IProvider
    {
        static readonly List<string> history = new List<string>();

        public static void OnClipboardUpdate()
        {
            try
            {
                if (!Clipboard.ContainsText()) return;
                var t = Clipboard.GetText();
                if (string.IsNullOrWhiteSpace(t) || t.Length > 200000) return;
                history.Remove(t);
                history.Insert(0, t);
                if (history.Count > 50) history.RemoveAt(history.Count - 1);
            }
            catch { }
        }

        public bool IsSlow => false;
        public int DebounceMs => 0;

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            string term = null;
            if (f == SearchFilter.Clipboard) term = q;
            else if (Prefixes.TrySplit(q, out var pre, out var rest) && (pre == "cb" || pre == "clip")) term = rest;
            if (term == null) return R.Done(res);

            var tn = Fuzzy.Norm(term);
            int i = 0;
            foreach (var t in history)
            {
                if (tn.Length > 0 && !Fuzzy.Norm(t).Contains(tn)) continue;
                var text = t;
                var line = Regex.Replace(text.Trim(), @"\s+", " ");
                res.Add(new ResultItem
                {
                    Title = line.Length > 90 ? line.Substring(0, 90) + "…" : line,
                    Subtitle = text.Length + " caractere · Enter lipește",
                    BaseGroup = Groups.Clipboard,
                    Glyph = "",
                    BaseScore = 100 - i++,
                    TopHitEligible = false,
                    CopyText = text,
                    PreviewText = text.Length > 4000 ? text.Substring(0, 4000) + "…" : text,
                    PasteAfterExecute = true,
                    Execute = () => Shell.Copy(text),
                });
            }
            return R.Done(res);
        }
    }

    // ------------------------------------------------------------------ Recents (empty query)
    public class RecentProvider : IProvider
    {
        public bool IsSlow => false;
        public int DebounceMs => 0;

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (q.Length != 0 || f != SearchFilter.All) return R.Done(res);
            int i = 0;
            foreach (var kv in Usage.Recent())
            {
                ResultItem it = null;
                try { it = FromKey(kv.Key, kv.Value); } catch { }
                if (it == null) continue;
                it.BaseGroup = Groups.Recent;
                it.BaseScore = 100 - i;
                it.TopHitEligible = false;
                res.Add(it);
                if (++i >= 8) break;
            }
            return R.Done(res);
        }

        static ResultItem FromKey(string key, UsageEntry e)
        {
            int i = key.IndexOf(':');
            if (i < 0) return null;
            var kind = key.Substring(0, i);
            var payload = key.Substring(i + 1);
            switch (kind)
            {
                case "app": return AppProvider.FromKey(payload);
                case "file":
                    bool dir = Directory.Exists(payload);
                    return dir || File.Exists(payload) ? FileProvider.CreateItem(payload, dir) : null;
                case "run": return File.Exists(payload) ? FileProvider.CreateItem(payload, false) : null;
                case "url":
                    var it = WebProvider.UrlItem(payload, e.Title);
                    it.Subtitle = e.Subtitle;
                    return it;
                case "set": return SettingsProvider.FromKey(payload);
                case "yt": return YouTubeProvider.VideoItem(payload, e.Title, e.Subtitle);
            }
            return null;
        }
    }
}
