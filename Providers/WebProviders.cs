using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WinSpotlight.Core;

namespace WinSpotlight.Providers
{
    // ------------------------------------------------------------------ URL, web search, prefixes (fast, no network)
    public class WebProvider : IProvider
    {
        public bool IsSlow => false;
        public int DebounceMs => 0;

        static readonly Regex SchemeRx = new Regex(@"^(https?|ftp)://\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex DomainRx = new Regex(@"^(?:www\.)?(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+([a-z]{2,24})(?::\d{1,5})?(?:[/?#]\S*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly HashSet<string> Tlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com","net","org","ro","md","io","dev","app","ai","co","eu","uk","de","fr","it","es","gov","edu","info","me","tv",
            "gg","xyz","so","us","ca","nl","ch","at","pl","hu","bg","ly","to","fm","sh","tech","site","online","store","blog",
            "cloud","news","biz","ru","ua","se","no","dk","fi","be","pt","gr","cz","sk","rs","hr","si","tr","jp","cn","in","br",
            "au","nz","mx","ar","page","link","live","shop","pro","club","games","art","design","studio"
        };

        public static bool TryGetUrl(string q, out string url)
        {
            url = null;
            if (string.IsNullOrEmpty(q) || q.Contains(' ')) return false;
            if (SchemeRx.IsMatch(q)) { url = q; return true; }
            if (Regex.IsMatch(q, @"^localhost(:\d+)?(/\S*)?$", RegexOptions.IgnoreCase)) { url = "http://" + q; return true; }
            var m = DomainRx.Match(q);
            if (m.Success && (q.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || Tlds.Contains(m.Groups[1].Value)))
            {
                url = "https://" + q;
                return true;
            }
            return false;
        }

        public static ResultItem UrlItem(string url, string title = null) => new ResultItem
        {
            Title = title ?? "Deschide " + url,
            Subtitle = "Site web",
            BaseGroup = Groups.Web,
            Key = "url:" + url,
            Glyph = "",
            BaseScore = 97,
            CopyText = url,
            Execute = () => Shell.Open(url),
        };

        public static ResultItem SearchItem(string engine, string template, string term, double score, string glyph)
        {
            var url = template.Replace("{0}", Uri.EscapeDataString(term));
            return new ResultItem
            {
                Title = "Caută „" + term + "” pe " + engine,
                Subtitle = url,
                BaseGroup = Groups.Web,
                Key = "url:" + url,
                Glyph = glyph,
                BaseScore = score,
                CopyText = url,
                Execute = () => Shell.Open(url),
            };
        }

        public Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (q.Length == 0 || f == SearchFilter.Apps || f == SearchFilter.Files || f == SearchFilter.Clipboard)
                return Task.FromResult<IList<ResultItem>>(res);

            if (Prefixes.TrySplit(q, out var pre, out var rest))
            {
                if (Prefixes.Bangs.TryGetValue(pre, out var b) && rest.Length > 0)
                {
                    bool yt = Prefixes.YouTube.Contains(pre);
                    // For YouTube the first video becomes the top hit; the search page stays one Enter away.
                    res.Add(SearchItem(b.Name, b.Url, rest, yt ? 50 : 96, b.Glyph));
                }
                return Task.FromResult<IList<ResultItem>>(res);
            }

            if (TryGetUrl(q, out var url)) res.Add(UrlItem(url));
            res.Add(SearchItem("Google", AppSettings.Current.SearchUrl, q, 18, ""));
            res.Add(SearchItem("YouTube", "https://www.youtube.com/results?search_query={0}", q, 14, ""));
            return Task.FromResult<IList<ResultItem>>(res);
        }
    }

    // ------------------------------------------------------------------ Google suggestions (network)
    public class SuggestProvider : IProvider
    {
        public bool IsSlow => true;
        public int DebounceMs => 150;

        public async Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (!AppSettings.Current.WebSuggestions || (f != SearchFilter.All && f != SearchFilter.Web) || q.Length < 2
                || Prefixes.TrySplit(q, out _, out _) || WebProvider.TryGetUrl(q, out _) || CalcProvider.IsExpression(q))
                return res;

            var url = "https://suggestqueries.google.com/complete/search?client=firefox&hl=ro&ie=utf-8&oe=utf-8&q=" + Uri.EscapeDataString(q);
            var json = await Http.Client.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2) return res;
            int i = 0;
            foreach (var s in doc.RootElement[1].EnumerateArray())
            {
                var text = s.GetString();
                if (string.IsNullOrWhiteSpace(text) || text.Equals(q, StringComparison.OrdinalIgnoreCase)) continue;
                var it = WebProvider.SearchItem("Google", AppSettings.Current.SearchUrl, text, 16 - i * 0.5, "");
                it.Title = text;
                it.Subtitle = "Sugestie Google";
                res.Add(it);
                if (++i >= 5) break;
            }
            return res;
        }
    }

    // ------------------------------------------------------------------ YouTube: "yt <piesa>" -> videos, Enter plays
    public class YouTubeProvider : IProvider
    {
        public bool IsSlow => true;
        public int DebounceMs => 220;

        public static ResultItem VideoItem(string id, string title, string sub)
        {
            var url = "https://www.youtube.com/watch?v=" + id;
            return new ResultItem
            {
                Title = title,
                Subtitle = sub,
                BaseGroup = Groups.YouTube,
                Key = "yt:" + id,
                Glyph = "",
                ThumbUrl = "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg",
                CopyText = url,
                Execute = () => Shell.Open(url),
            };
        }

        public async Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (f == SearchFilter.Clipboard || !Prefixes.TrySplit(q, out var pre, out var rest)
                || !Prefixes.YouTube.Contains(pre) || rest.Length < 2)
                return res;

            var html = await Http.Client.GetStringAsync(
                "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(rest) + "&hl=ro&gl=RO", ct);
            int i = html.IndexOf("ytInitialData", StringComparison.Ordinal);
            if (i < 0) return res;
            int start = html.IndexOf('{', i);
            int end = start < 0 ? -1 : html.IndexOf(";</script>", start, StringComparison.Ordinal);
            if (start < 0 || end < 0) return res;

            using var doc = JsonDocument.Parse(html.Substring(start, end - start));
            var vids = new List<JsonElement>();
            Collect(doc.RootElement, vids, 8);
            int n = 0;
            foreach (var v in vids)
            {
                var id = v.TryGetProperty("videoId", out var idEl) ? idEl.GetString() : null;
                var title = Text(v, "title");
                if (id == null || title == null) continue;
                var sub = string.Join(" · ", new[] { Text(v, "ownerText"), Text(v, "lengthText"), Text(v, "shortViewCountText") ?? Text(v, "viewCountText") }
                    .Where(s => !string.IsNullOrEmpty(s)));
                var it = VideoItem(id, title, sub);
                it.BaseScore = 95 - n * 2;
                res.Add(it);
                if (++n >= 6) break;
            }
            return res;
        }

        static void Collect(JsonElement e, List<JsonElement> acc, int max)
        {
            if (acc.Count >= max) return;
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.NameEquals("videoRenderer")) { acc.Add(p.Value.Clone()); if (acc.Count >= max) return; }
                    else Collect(p.Value, acc, max);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in e.EnumerateArray()) { Collect(x, acc, max); if (acc.Count >= max) return; }
            }
        }

        static string Text(JsonElement v, string name)
        {
            if (!v.TryGetProperty(name, out var t) || t.ValueKind != JsonValueKind.Object) return null;
            if (t.TryGetProperty("simpleText", out var st)) return st.GetString();
            if (t.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
                return string.Concat(runs.EnumerateArray().Select(r => r.TryGetProperty("text", out var x) ? x.GetString() : ""));
            return null;
        }
    }

    // ------------------------------------------------------------------ Units & currency: "10 km in mi", "100 eur in ron", "50 usd"
    public class ConvertProvider : IProvider
    {
        public bool IsSlow => true;
        public int DebounceMs => 0;

        static readonly Regex Rx = new Regex(@"^\s*(-?\d+(?:[.,]\d+)?)\s*([^\d\s]+?)\s*(?:(?:in|to|în|la|->|=)\s*([^\d\s]+))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly Dictionary<string, (string dim, double f)> Units = new Dictionary<string, (string, double)>(StringComparer.OrdinalIgnoreCase)
        {
            ["mm"] = ("len", .001), ["cm"] = ("len", .01), ["dm"] = ("len", .1), ["m"] = ("len", 1), ["km"] = ("len", 1000),
            ["in"] = ("len", .0254), ["inch"] = ("len", .0254), ["inches"] = ("len", .0254), ["ft"] = ("len", .3048), ["feet"] = ("len", .3048),
            ["foot"] = ("len", .3048), ["yd"] = ("len", .9144), ["mi"] = ("len", 1609.344), ["mile"] = ("len", 1609.344), ["miles"] = ("len", 1609.344),
            ["mg"] = ("mass", 1e-6), ["g"] = ("mass", .001), ["kg"] = ("mass", 1), ["t"] = ("mass", 1000), ["tona"] = ("mass", 1000),
            ["oz"] = ("mass", .028349523125), ["lb"] = ("mass", .45359237), ["lbs"] = ("mass", .45359237),
            ["ml"] = ("vol", .001), ["cl"] = ("vol", .01), ["dl"] = ("vol", .1), ["l"] = ("vol", 1), ["gal"] = ("vol", 3.785411784),
            ["qt"] = ("vol", .946352946), ["pt"] = ("vol", .473176473), ["cup"] = ("vol", .2365882365), ["floz"] = ("vol", .0295735295625), ["m3"] = ("vol", 1000),
            ["b"] = ("data", 1), ["kb"] = ("data", 1024), ["mb"] = ("data", 1048576), ["gb"] = ("data", 1073741824d), ["tb"] = ("data", 1099511627776d),
            ["ms"] = ("time", .001), ["s"] = ("time", 1), ["sec"] = ("time", 1), ["min"] = ("time", 60), ["h"] = ("time", 3600), ["ore"] = ("time", 3600),
            ["ora"] = ("time", 3600), ["zi"] = ("time", 86400), ["zile"] = ("time", 86400), ["day"] = ("time", 86400), ["days"] = ("time", 86400),
            ["week"] = ("time", 604800), ["saptamani"] = ("time", 604800), ["an"] = ("time", 31557600), ["ani"] = ("time", 31557600), ["year"] = ("time", 31557600),
            ["kmh"] = ("speed", 1 / 3.6), ["km/h"] = ("speed", 1 / 3.6), ["m/s"] = ("speed", 1), ["mph"] = ("speed", .44704), ["kn"] = ("speed", .514444),
            ["m2"] = ("area", 1), ["km2"] = ("area", 1e6), ["ha"] = ("area", 1e4), ["acre"] = ("area", 4046.8564224), ["ft2"] = ("area", .09290304), ["cm2"] = ("area", 1e-4),
            ["j"] = ("energy", 1), ["kj"] = ("energy", 1000), ["cal"] = ("energy", 4.184), ["kcal"] = ("energy", 4184), ["kwh"] = ("energy", 3.6e6),
            ["w"] = ("power", 1), ["kw"] = ("power", 1000), ["hp"] = ("power", 745.699872), ["cp"] = ("power", 735.49875),
        };

        static readonly Dictionary<string, string> CurAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["lei"] = "RON", ["leu"] = "RON", ["ron"] = "RON", ["euro"] = "EUR", ["eur"] = "EUR", ["€"] = "EUR",
            ["$"] = "USD", ["usd"] = "USD", ["dolari"] = "USD", ["dollar"] = "USD", ["£"] = "GBP", ["lire"] = "GBP",
        };

        static string Temp(string u) => u.ToLowerInvariant().TrimStart('°') switch
        {
            "c" or "celsius" or "grade" => "C",
            "f" or "fahrenheit" => "F",
            "k" or "kelvin" => "K",
            _ => null
        };

        static Dictionary<string, double> rates;
        static DateTime ratesAt;
        static string ratesDate;

        static async Task<Dictionary<string, double>> GetRates(CancellationToken ct)
        {
            if (rates != null && (DateTime.Now - ratesAt).TotalHours < 12) return rates;
            var cache = Path.Combine(AppSettings.Dir, "rates.xml");
            string xml = null;
            try
            {
                xml = await Http.Client.GetStringAsync("https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml", ct);
                Directory.CreateDirectory(AppSettings.Dir);
                File.WriteAllText(cache, xml);
            }
            catch (OperationCanceledException) { throw; }
            catch { if (File.Exists(cache)) xml = File.ReadAllText(cache); }
            if (xml == null) return rates;

            var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["EUR"] = 1 };
            foreach (Match m in Regex.Matches(xml, @"currency='(\w{3})'\s+rate='([\d.]+)'"))
                d[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            ratesDate = Regex.Match(xml, @"time='([\d-]+)'").Groups[1].Value;
            rates = d;
            ratesAt = DateTime.Now;
            return rates;
        }

        string Cur(string u)
        {
            if (CurAlias.TryGetValue(u, out var c)) return c;
            if (u.Length == 3 && u.All(char.IsLetter) && !Units.ContainsKey(u)) return u.ToUpperInvariant();
            return null;
        }

        static ResultItem Item(string value, string unit, string sub, double score) => new ResultItem
        {
            Title = "= " + value + " " + unit,
            Subtitle = sub,
            BaseGroup = Groups.Calc,
            Glyph = "",
            BaseScore = score,
            BigText = value + " " + unit,
            CopyText = value,
            Execute = () => Shell.Copy(value),
        };

        public async Task<IList<ResultItem>> QueryAsync(string q, SearchFilter f, CancellationToken ct)
        {
            var res = new List<ResultItem>();
            if (f != SearchFilter.All) return res;
            var m = Rx.Match(q);
            if (!m.Success) return res;
            double amt = double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            string from = m.Groups[2].Value.Trim();
            string to = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;

            // currency
            var cf = Cur(from);
            var cto = to != null ? Cur(to) : null;
            if (cf != null && (to == null || cto != null))
            {
                var r = await GetRates(ct);
                if (r == null || !r.ContainsKey(cf)) return res;
                var targets = cto != null ? new[] { cto } : (cf == "RON" ? new[] { "EUR", "USD" } : new[] { "RON", "EUR" }).Where(t => t != cf).ToArray();
                double score = 190;
                foreach (var t in targets)
                {
                    if (!r.ContainsKey(t)) continue;
                    double v = amt / r[cf] * r[t];
                    res.Add(Item(v.ToString("0.00", CultureInfo.InvariantCulture), t,
                        $"{Fmt.Number(amt)} {cf} → {t} · curs BCE {ratesDate} · Enter copiază", score--));
                }
                return res;
            }
            if (to == null) return res;

            // temperature
            var tf = Temp(from); var tt = Temp(to);
            if (tf != null && tt != null)
            {
                double c = tf == "C" ? amt : tf == "F" ? (amt - 32) * 5 / 9 : amt - 273.15;
                double v = tt == "C" ? c : tt == "F" ? c * 9 / 5 + 32 : c + 273.15;
                res.Add(Item(Math.Round(v, 2).ToString(CultureInfo.InvariantCulture), "°" + tt, $"{Fmt.Number(amt)} °{tf} → °{tt}", 190));
                return res;
            }

            if (Units.TryGetValue(from, out var uf) && Units.TryGetValue(to, out var ut) && uf.dim == ut.dim)
            {
                double v = amt * uf.f / ut.f;
                var s = Math.Abs(v) >= 1e-4 ? Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture) : Fmt.Number(v);
                res.Add(Item(s, to, $"{Fmt.Number(amt)} {from} → {to} · Enter copiază", 190));
            }
            return res;
        }
    }
}
