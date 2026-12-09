using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinSpotlight.Core;

namespace WinSpotlight.Providers
{
    /// <summary>
    /// Files and folders through the Windows Search index (the same idea as Spotlight's metadata index):
    /// instant name search plus full-text content search. Falls back to a small own index if Windows Search is off.
    /// </summary>
    public class FileProvider : IProvider
    {
        const string ConnStr = "Provider=Search.CollatorDSO;Extended Properties='Application=Windows';";
        // Dev / app-internal folders that only produce noise (like Spotlight, which ignores package internals).
        static readonly string[] NoiseDirs =
        {
            "AppData", "Start Menu", "node_modules", ".git", ".venv", "venv", "site-packages", "__pycache__", "cache",
            ".cache", "obj", ".runtime", "dist-info", "Saved Games", "Rockstar Games", "PortableGit", ".vs", ".idea",
            "packages", "vendor", "Lib", "include", "share", "$Recycle.Bin", "Temp",
        };
        static readonly string Exclusions = string.Concat(NoiseDirs.Select(d => $" AND System.ItemPathDisplay NOT LIKE '%\\{d}\\%'"));

        static readonly HashSet<string> CommonDocs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".docx", ".doc", ".xlsx", ".xls", ".pptx", ".ppt", ".odt", ".txt", ".md", ".rtf", ".csv",
            ".jpg", ".jpeg", ".png", ".gif", ".heic", ".webp", ".mp4", ".mkv", ".mov", ".mp3", ".wav", ".flac",
            ".zip", ".rar", ".7z", ".exe", ".msi", ".lnk", ".url", ".psd", ".blend", ".epub",
        };

        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        static DateTime indexBrokenUntil = DateTime.MinValue;

        /// <summary>Penalty for deep / unusual locations, bonus for everyday document types.</summary>
        static double LocationAdjust(string path, bool isDir)
        {
            double adj = 0;
            var rel = path.StartsWith(Home, StringComparison.OrdinalIgnoreCase) ? path.Substring(Home.Length) : path;
            int depth = rel.Count(c => c == '\\');
            adj -= Math.Min(18, Math.Max(0, depth - 2) * 2.5);
            if (!isDir && CommonDocs.Contains(Path.GetExtension(path))) adj += 6;
            if (rel.StartsWith(@"\Desktop", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(@"\Downloads", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(@"\Documents", StringComparison.OrdinalIgnoreCase)) adj += 4;
            return adj;
        }

        public bool IsSlow => true;
        public int DebounceMs => 70;

        static readonly HashSet<string> PerFileIcon = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".exe", ".lnk", ".ico", ".url", ".appref-ms", ".msc", ".cpl", ".scr", "" };

        public static ResultItem CreateItem(string path, bool isDir)
        {
            var name = Path.GetFileName(path.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = path;
            var ext = isDir ? "" : Path.GetExtension(path).ToLowerInvariant();
            bool runnable = ext is ".exe" or ".bat" or ".cmd" or ".msi" or ".lnk";
            return new ResultItem
            {
                Title = name,
                Subtitle = Shell.ShortPath(Path.GetDirectoryName(path) ?? path),
                BaseGroup = isDir ? Groups.Folders : Groups.Files,
                Key = "file:" + path,
                FilePath = path,
                CopyText = path,
                IconSource = path,
                IconKey = isDir ? "<folder>" : PerFileIcon.Contains(ext) ? null : "<ext>" + ext,
                Glyph = isDir ? "" : "",
                Execute = () => Shell.Open(path),
                ExecuteAdmin = runnable ? () => Shell.Open(path, null, "runas") : (Action)null,
            };
        }

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            if ((f != SearchFilter.All && f != SearchFilter.Files) || q.Length < 2 || Prefixes.TrySplit(q, out _, out _)
                || CalcProvider.IsExpression(q))
                return Task.FromResult<IList<ResultItem>>(new List<ResultItem>());
            return Task.Run(async () =>
            {
                // One index query at a time; queries superseded while waiting are dropped (fast typing).
                await gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    return Search(q, ct);
                }
                finally { gate.Release(); }
            }, ct);
        }

        static string Esc(string w) => w.Replace("'", "''").Replace("\"", "");
        static string EscLike(string w) => Esc(w).Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

        IList<ResultItem> Search(string q, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            var qn = Fuzzy.Norm(q);
            if (DateTime.Now > indexBrokenUntil)
            {
                try
                {
                    var words = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(w => Esc(w).Length > 0).ToArray();
                    if (words.Length == 0) return res;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using var conn = new OleDbConnection(ConnStr);
                    conn.Open();

                    // Short queries match a lot: word-prefix only (indexed, fast). Longer ones also LIKE 'q%'.
                    bool shortQ = q.Length < 3;
                    var nameCond = string.Join(" AND ", words.Select(w => shortQ
                        ? $"CONTAINS(System.FileName, '\"{Esc(w)}*\"')"
                        : $"(System.FileName LIKE '{EscLike(w)}%' OR CONTAINS(System.FileName, '\"{Esc(w)}*\"'))"));
                    Run(conn, $"SELECT TOP {(shortQ ? 40 : 80)} System.ItemPathDisplay, System.ItemType, System.DateModified FROM SYSTEMINDEX " +
                              $"WHERE SCOPE='file:' AND {nameCond}{Exclusions}",
                        res, seen, q, qn, false, ct);

                    if (q.Length >= 4 && !ct.IsCancellationRequested)
                    {
                        var contentCond = string.Join(" AND ", words.Select(w => $"CONTAINS(*, '\"{Esc(w)}*\"')"));
                        Run(conn, "SELECT TOP 10 System.ItemPathDisplay, System.ItemType, System.DateModified FROM SYSTEMINDEX " +
                                  $"WHERE SCOPE='file:' AND {contentCond} AND System.Kind = 'document'{Exclusions} ORDER BY System.Search.Rank DESC",
                            res, seen, q, qn, true, ct);
                    }
                    return res;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    App.Log(ex);
                    indexBrokenUntil = DateTime.Now.AddMinutes(5);
                }
            }
            return FallbackIndex.Search(qn, ct);
        }

        static void Run(OleDbConnection conn, string sql, List<ResultItem> res, HashSet<string> seen, string q, string qn,
            bool content, CancellationToken ct)
        {
            using var cmd = new OleDbCommand(sql, conn);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                var path = r[0] as string;
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                bool isDir = string.Equals(r[1] as string, "Directory", StringComparison.OrdinalIgnoreCase);
                DateTime? mod = r[2] is DateTime d ? d.ToLocalTime() : (DateTime?)null;

                var item = CreateItem(path, isDir);
                double s = Fuzzy.Score(qn, Path.GetFileName(path));
                if (!isDir) s = Math.Max(s, Fuzzy.Score(qn, Path.GetFileNameWithoutExtension(path)));
                if (content)
                {
                    item.Subtitle = "Conține „" + q + "” · " + item.Subtitle;
                    s = s * 0.5 + 22;
                }
                else if (s <= 0) s = 30;
                if (mod.HasValue && (DateTime.Now - mod.Value).TotalDays < 7) s += 4;
                s += LocationAdjust(path, isDir);
                item.BaseScore = s;
                res.Add(item);
            }
        }

        /// <summary>Used only when Windows Search is unavailable: scans the user's main folders (cached 10 min).</summary>
        static class FallbackIndex
        {
            static List<(string path, bool dir)> entries;
            static DateTime built;
            static readonly object lk = new object();

            public static IList<ResultItem> Search(string qn, CancellationToken ct)
            {
                Ensure();
                return entries
                    .Select(e => (e, s: Fuzzy.Score(qn, Path.GetFileName(e.path))))
                    .Where(x => x.s > 0)
                    .OrderByDescending(x => x.s)
                    .Take(40)
                    .Select(x => { var it = CreateItem(x.e.path, x.e.dir); it.BaseScore = x.s; return it; })
                    .ToList();
            }

            static void Ensure()
            {
                lock (lk)
                {
                    if (entries != null && (DateTime.Now - built).TotalMinutes < 10) return;
                    var list = new List<(string, bool)>();
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    foreach (var root in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos" })
                        Walk(Path.Combine(home, root), 0, list);
                    entries = list;
                    built = DateTime.Now;
                }
            }

            static void Walk(string dir, int depth, List<(string, bool)> list)
            {
                if (depth > 5 || list.Count > 60000 || !Directory.Exists(dir)) return;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir)) list.Add((f, false));
                    foreach (var d in Directory.EnumerateDirectories(dir))
                    {
                        var n = Path.GetFileName(d);
                        if (n.StartsWith(".") || n == "node_modules") continue;
                        list.Add((d, true));
                        Walk(d, depth + 1, list);
                    }
                }
                catch { }
            }
        }
    }
}
