using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

/// <summary>
/// SSRF-protected DuckDuckGo web search, HTML page reader, and safe mathematical expression evaluator
/// (native C# port of orchestrator.py web_search, fetch_page, public_url, calculator).
/// </summary>
public static class WebAndMathTools
{
    public const int WebTimeoutSeconds = 20;
    public const int WebMaxBytes = 2_000_000;
    public const int WebMaxText = 120_000;
    public const int WebMaxResults = 8;
    public const int PageLinks = 40;
    public const int PageLinksChars = 3000;

    private static readonly Regex StripBlocksRegex = new(
        @"<(script|style|noscript|svg|template)\b.*?</\1\s*>|<!--.*?-->",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BlockEndRegex = new(
        @"<br\s*/?>|</(p|div|li|tr|h[1-6]|section|article|header|footer|pre|blockquote)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"[ \t\r\f\v\u00a0]+", RegexOptions.Compiled);
    private static readonly Regex MultiBlankRegex = new(@"\n{3,}", RegexOptions.Compiled);

    private static readonly Regex DdgResultRegex = new(
        @"<a([^>]*class=""result__a""[^>]*)>(.*?)</a>(.*?)(?=<a[^>]*class=""result__a""|$)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HrefDoubleRegex = new(@"href=""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex DdgSnippetRegex = new(@"class=""result__snippet""[^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AnchorRegex = new(@"<a\b([^>]*)>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HrefAnyRegex = new(@"href\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AriaTitleRegex = new(@"(?:aria-label|title)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TitleRegex = new(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly HttpClient SharedWebHttp = CreateWebClient();

    private static HttpClient CreateWebClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(WebTimeoutSeconds) };
    }

    public static async Task<string> PublicUrlAsync(string url, CancellationToken ct = default)
    {
        url = (url ?? "").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
            throw new WorkflowException("only http(s) URLs can be fetched");

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new WorkflowException($"cannot resolve {uri.DnsSafeHost}: {ex.Message}", ex);
        }

        if (addresses.Length == 0)
            throw new WorkflowException($"cannot resolve {uri.DnsSafeHost}");

        foreach (var addr in addresses)
        {
            if (!IsGlobalIp(addr))
                throw new WorkflowException($"{uri.DnsSafeHost} is a local or private address; only public pages can be fetched");
        }
        return url;
    }

    public static bool IsGlobalIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return false;                                     // 0.0.0.0/8
            if (b[0] == 10) return false;                                    // 10.0.0.0/8
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;      // 100.64.0.0/10 CGNAT
            if (b[0] == 127) return false;                                   // 127.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return false;                    // 169.254.0.0/16 link-local
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;       // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;         // 192.0.0.0/24
            if (b[0] == 192 && b[1] == 168) return false;                    // 192.168.0.0/16
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;     // 198.18.0.0/15
            if (b[0] >= 224) return false;                                   // multicast / reserved
            return true;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any)) return false;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xfe) == 0xfc) return false; // fc00::/7 ULA
            return true;
        }
        return false;
    }

    public static async Task<(string Text, string ContentType)> WebRequestAsync(
        string url,
        byte[]? postData = null,
        string contentTypeHeader = "application/x-www-form-urlencoded",
        CancellationToken ct = default)
    {
        var currentUrl = await PublicUrlAsync(url, ct).ConfigureAwait(false);
        for (var hops = 0; hops < 6; hops++)
        {
            using var req = new HttpRequestMessage(postData is null || hops > 0 ? HttpMethod.Get : HttpMethod.Post, currentUrl);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AgentOrchestrator/1.0");
            if (postData is not null && hops == 0)
            {
                req.Content = new ByteArrayContent(postData);
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentTypeHeader);
            }

            using var resp = await SharedWebHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                currentUrl = await PublicUrlAsync(next.ToString(), ct).ConfigureAwait(false);
                continue;
            }
            if (!resp.IsSuccessStatusCode)
                throw new WorkflowException($"web request failed: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int read;
            while (ms.Length < WebMaxBytes && (read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, WebMaxBytes - (int)ms.Length)), ct).ConfigureAwait(false)) > 0)
                ms.Write(buf, 0, read);

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "text/plain";
            var charset = resp.Content.Headers.ContentType?.CharSet;
            Encoding enc = Encoding.UTF8;
            if (!string.IsNullOrEmpty(charset))
            {
                try { enc = Encoding.GetEncoding(charset.Trim('"')); } catch (ArgumentException) { }
            }
            return (enc.GetString(ms.ToArray()), mediaType);
        }
        throw new WorkflowException("too many redirects");
    }

    public static string HtmlText(string markup)
    {
        var stripped = StripBlocksRegex.Replace(markup, " ");
        stripped = BlockEndRegex.Replace(stripped, "\n");
        var decoded = WebUtility.HtmlDecode(AnyTagRegex.Replace(stripped, " "));
        var lines = decoded.Split('\n').Select(l => MultiSpaceRegex.Replace(l, " ").Trim());
        return MultiBlankRegex.Replace(string.Join("\n", lines), "\n\n").Trim();
    }

    public static async Task<string> WebSearchAsync(string query, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0)
            throw new WorkflowException("query is empty");

        var body = Encoding.UTF8.GetBytes("q=" + Uri.EscapeDataString(query));
        var (page, _) = await WebRequestAsync("https://html.duckduckgo.com/html/", body, ct: ct).ConfigureAwait(false);

        var results = new List<string>();
        foreach (Match match in DdgResultRegex.Matches(page))
        {
            var hrefMatch = HrefDoubleRegex.Match(match.Groups[1].Value);
            if (!hrefMatch.Success) continue;
            var href = WebUtility.HtmlDecode(hrefMatch.Groups[1].Value);
            var title = HtmlText(match.Groups[2].Value);
            var rest = match.Groups[3].Value;

            var target = href;
            if (Uri.TryCreate(href.StartsWith("//", StringComparison.Ordinal) ? "https:" + href : href, UriKind.Absolute, out var u))
            {
                var uddg = ParseQueryParam(u.Query, "uddg");
                if (!string.IsNullOrEmpty(uddg))
                    target = uddg;
            }
            if (target.StartsWith("//", StringComparison.Ordinal))
                target = "https:" + target;
            if (target.Contains("duckduckgo.com/y.js", StringComparison.OrdinalIgnoreCase))
                continue;

            var snippetMatch = DdgSnippetRegex.Match(rest);
            var snippet = snippetMatch.Success ? HtmlText(snippetMatch.Groups[1].Value) : "";
            var entry = $"{results.Count + 1}. {title}\n   {target}\n   {snippet}".TrimEnd();
            results.Add(entry);
            if (results.Count >= WebMaxResults)
                break;
        }
        return results.Count > 0
            ? string.Join("\n", results)
            : "no results (the search service may have refused the request; try other words)";
    }

    public static string ItemUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;
        var path = Regex.Replace(uri.AbsolutePath, @"/ref=[^/]*$", "");
        if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            return url;
        return $"{uri.Scheme}://{uri.Authority}{path}";
    }

    public static string PageLinksText(string markup, string baseUrl)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { baseUrl.Split('#')[0] };
        var found = new List<(string Label, string Target)>();
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri);

        foreach (Match match in AnchorRegex.Matches(markup))
        {
            var attrs = match.Groups[1].Value;
            var hrefMatch = HrefAnyRegex.Match(attrs);
            if (!hrefMatch.Success) continue;

            var label = string.Join(" ", HtmlText(match.Groups[2].Value).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (label.Length == 0)
            {
                var ariaLabels = AriaTitleRegex.Matches(attrs).Select(m => m.Groups[1].Value);
                label = string.Join(" ", string.Join(" ", ariaLabels).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
            if (label.Length == 0) continue;

            var rawHref = WebUtility.HtmlDecode(hrefMatch.Groups[1].Value.Trim());
            if (!Uri.TryCreate(baseUri, rawHref, out var resolved)) continue;
            var target = ItemUrl(resolved.ToString().Split('#')[0]);
            if ((!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                || !seen.Add(target) || target.Length > 300)
                continue;

            found.Add((label.Length > 90 ? label[..90] : label, target));
        }

        int Rank((string Label, string Target) item)
        {
            if (Uri.TryCreate(item.Target, UriKind.Absolute, out var u))
            {
                var own = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 2 && string.IsNullOrEmpty(u.Query);
                if (own && item.Label.Length >= 20) return 0;
            }
            return item.Label.Length >= 15 ? 1 : 2;
        }

        var ranked = found.OrderBy(Rank).Take(PageLinks).ToList();
        var lines = new List<string>();
        var size = 0;
        foreach (var (label, target) in ranked)
        {
            var line = $"{label} -> {target}";
            if (size + line.Length > PageLinksChars)
                break;
            lines.Add(line);
            size += line.Length + 1;
        }
        return string.Join("\n", lines);
    }

    public static async Task<string> FetchPageAsync(string url, CancellationToken ct = default)
    {
        var (text, kind) = await WebRequestAsync(url, ct: ct).ConfigureAwait(false);
        if (kind is not ("text/html" or "application/xhtml+xml" or "application/json" or "application/xml") &&
            !kind.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            throw new WorkflowException($"not a text page ({kind})");

        if (kind.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            var titleMatch = TitleRegex.Match(text);
            var links = PageLinksText(text, url);
            var sb = new StringBuilder();
            if (titleMatch.Success)
                sb.Append("TITLE: ").Append(HtmlText(titleMatch.Groups[1].Value)).Append("\n\n");
            if (links.Length > 0)
                sb.Append("LINKS ON THE PAGE (text -> address)\n").Append(links).Append("\n\nTEXT\n");
            sb.Append(HtmlText(text));
            text = sb.ToString();
        }

        return text.Length > WebMaxText
            ? text[..WebMaxText] + $"\n... truncated at {WebMaxText} characters"
            : text;
    }

    private static string? ParseQueryParam(string query, string name)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && string.Equals(Uri.UnescapeDataString(kv[0]), name, StringComparison.Ordinal))
                return Uri.UnescapeDataString(kv[1].Replace('+', ' '));
        }
        return null;
    }

    // ---- Safe Math Expression Evaluator (replaces Python ast.parse calculator)

    public static string EvaluateMath(string expression)
    {
        var text = (expression ?? "").Trim();
        if (text.Length is 0 or > 500)
            throw new WorkflowException("expression must be 1-500 characters");

        var parser = new MathParser(text);
        var result = parser.Parse();
        if (double.IsInfinity(result) || double.IsNaN(result))
            throw new WorkflowException("cannot evaluate: result is not finite");
        if (Math.Abs(result) <= long.MaxValue && result == Math.Truncate(result) && !text.Contains('.', StringComparison.Ordinal))
            return ((long)result).ToString(CultureInfo.InvariantCulture);
        return result.ToString("G17", CultureInfo.InvariantCulture);
    }

    private ref struct MathParser(string src)
    {
        private int _pos = 0;

        public double Parse()
        {
            var val = ParseAddSub();
            SkipWs();
            if (_pos < src.Length)
                throw new WorkflowException($"invalid expression near '{src[_pos..]}'");
            return val;
        }

        private double ParseAddSub()
        {
            var left = ParseMulDiv();
            while (true)
            {
                SkipWs();
                if (Match('+')) left += ParseMulDiv();
                else if (Match('-')) left -= ParseMulDiv();
                else return left;
            }
        }

        private double ParseMulDiv()
        {
            var left = ParseUnary();
            while (true)
            {
                SkipWs();
                if (Match("//"))
                {
                    var right = ParseUnary();
                    if (right == 0) throw new WorkflowException("cannot evaluate: division by zero");
                    left = Math.Floor(left / right);
                }
                else if (Match("**"))
                {
                    var right = ParseUnary();
                    left = SafePow(left, right);
                }
                else if (Match('*')) left *= ParseUnary();
                else if (Match('/'))
                {
                    var right = ParseUnary();
                    if (right == 0) throw new WorkflowException("cannot evaluate: division by zero");
                    left /= right;
                }
                else if (Match('%'))
                {
                    var right = ParseUnary();
                    if (right == 0) throw new WorkflowException("cannot evaluate: modulo by zero");
                    left %= right;
                }
                else return left;
            }
        }

        private double ParseUnary()
        {
            SkipWs();
            if (Match('+')) return ParseUnary();
            if (Match('-')) return -ParseUnary();
            var baseVal = ParsePrimary();
            SkipWs();
            if (Match("**"))
            {
                var exp = ParseUnary();
                return SafePow(baseVal, exp);
            }
            return baseVal;
        }

        private double ParsePrimary()
        {
            SkipWs();
            if (_pos >= src.Length)
                throw new WorkflowException("invalid expression: unexpected end");

            if (Match('('))
            {
                var inner = ParseAddSub();
                SkipWs();
                if (!Match(')'))
                    throw new WorkflowException("invalid expression: missing ')'");
                return inner;
            }

            if (char.IsDigit(src[_pos]) || src[_pos] == '.')
            {
                var start = _pos;
                while (_pos < src.Length && (char.IsDigit(src[_pos]) || src[_pos] == '.' || src[_pos] == '_' ||
                       ((src[_pos] is 'e' or 'E') && _pos > start) ||
                       ((src[_pos] is '+' or '-') && _pos > start && src[_pos - 1] is 'e' or 'E')))
                    _pos++;
                var numStr = src[start.._pos].Replace("_", "", StringComparison.Ordinal);
                if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                    throw new WorkflowException($"invalid number '{numStr}'");
                return num;
            }

            if (char.IsLetter(src[_pos]) || src[_pos] == '_')
            {
                var start = _pos;
                while (_pos < src.Length && (char.IsLetterOrDigit(src[_pos]) || src[_pos] == '_'))
                    _pos++;
                var ident = src[start.._pos];
                SkipWs();
                if (Match('('))
                {
                    var args = new List<double>();
                    SkipWs();
                    if (!Match(')'))
                    {
                        while (true)
                        {
                            args.Add(ParseAddSub());
                            SkipWs();
                            if (Match(')')) break;
                            if (!Match(',')) throw new WorkflowException($"invalid expression in {ident}(...)");
                        }
                    }
                    return CallFunc(ident, args);
                }

                return ident switch
                {
                    "pi" => Math.PI,
                    "e" => Math.E,
                    "tau" => Math.Tau,
                    _ => throw new WorkflowException($"unsupported identifier: {ident}")
                };
            }

            throw new WorkflowException($"invalid expression near '{src[_pos..]}'");
        }

        private static double SafePow(double left, double right)
        {
            if (Math.Abs(right) > 1000 || (Math.Abs(left) > 1 && right > 0 && Math.Log2(Math.Abs(left)) * right > 100_000))
                throw new WorkflowException("result too large (power limit: exponent 1000, about 100,000 bits)");
            return Math.Pow(left, right);
        }

        private static double CallFunc(string name, List<double> a) => (name, a.Count) switch
        {
            ("sqrt", 1) => Math.Sqrt(a[0]),
            ("sin", 1) => Math.Sin(a[0]),
            ("cos", 1) => Math.Cos(a[0]),
            ("tan", 1) => Math.Tan(a[0]),
            ("asin", 1) => Math.Asin(a[0]),
            ("acos", 1) => Math.Acos(a[0]),
            ("atan", 1) => Math.Atan(a[0]),
            ("log", 1) => Math.Log(a[0]),
            ("log", 2) => Math.Log(a[0], a[1]),
            ("log10", 1) => Math.Log10(a[0]),
            ("log2", 1) => Math.Log2(a[0]),
            ("exp", 1) => Math.Exp(a[0]),
            ("floor", 1) => Math.Floor(a[0]),
            ("ceil", 1) => Math.Ceiling(a[0]),
            ("abs", 1) => Math.Abs(a[0]),
            ("round", 1) => Math.Round(a[0], MidpointRounding.ToEven),
            ("round", 2) => Math.Round(a[0], (int)a[1], MidpointRounding.ToEven),
            ("min", >= 1) => a.Min(),
            ("max", >= 1) => a.Max(),
            _ => throw new WorkflowException($"unsupported function: {name}")
        };

        private void SkipWs() { while (_pos < src.Length && char.IsWhiteSpace(src[_pos])) _pos++; }
        private bool Match(char c) { if (_pos < src.Length && src[_pos] == c) { _pos++; return true; } return false; }
        private bool Match(string s) { if (src.AsSpan(_pos).StartsWith(s, StringComparison.Ordinal)) { _pos += s.Length; return true; } return false; }
    }
}
