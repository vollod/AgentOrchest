using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AgentOrchestrator;

// The phone's Knowledge page (the drawer's Knowledge, web/js/knowledge.js): the PC's Memory & Knowledge > Knowledge, through the
// same knowledge.py and Fetch now (FetchFeeds). The phone keeps its own search; a feed or claim change also redraws the PC's page.
public partial class MainWindow
{
    // GET /api/knowledge?q=words&offset=n: the feeds (on the first page), one page of claims (newest first, or a search's best
    // matches), and the last fetch's line and errors.
    private async Task<(int, object)> WebKnowledge(IReadOnlyDictionary<string, string> query)
    {
        var folder = LauncherLogic.LearningFolder;
        var words = query.GetValueOrDefault("q", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var offset = int.TryParse(query.GetValueOrDefault("offset"), NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var feeds = offset == 0 ? RunLearningAsync("knowledge.py", folder, "feeds") : Task.FromResult<(JsonElement?, string?)>((null, null));
        var claims = RunLearningAsync("knowledge.py", [folder, "claims", offset.ToString(CultureInfo.InvariantCulture), .. words]);
        var ((f, feedsError), (c, claimsError)) = (await feeds, await claims);
        var error = feedsError ?? claimsError;
        if (error is not null && f is null && c is null)
            return (500, new { error });
        var page = c is { ValueKind: JsonValueKind.Array } list ? list : JsonDocument.Parse("[]").RootElement;
        return (200, new
        {
            feeds = f is { ValueKind: JsonValueKind.Array } ? f : null,
            claims = page,
            more = words.Length == 0 && page.GetArrayLength() > 0, // as the PC's More: a search is one page, best first
            fetching = _digestRunning,
            digest = _digestLine,
            digestErrors = _digestErrors,
            error,
        });
    }

    // POST /api/knowledge {action: add-feed|remove-feed (url), delete-claim (id), fetch}.
    private async Task<(int, object)> WebKnowledgeSet(JsonElement body)
    {
        var action = WebField(body, "action");
        if (action == "fetch")
        {
            if (_digestRunning)
                return (409, new { error = "The feeds are being fetched already." });
            var (list, listError) = await RunLearningAsync("knowledge.py", LauncherLogic.LearningFolder, "feeds");
            if (list is not { ValueKind: JsonValueKind.Array } l || l.GetArrayLength() == 0)
                return (409, new { error = listError ?? "Follow a feed first." });
            _ = FetchFeeds(); // minutes; the phone asks again while fetching shows
            return (200, new { fetching = true });
        }
        string[]? args = action switch
        {
            "add-feed" or "remove-feed" when WebField(body, "url").Trim() is { Length: > 0 } url => [action, url],
            "delete-claim" when body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) => [action, n.ToString(CultureInfo.InvariantCulture)],
            _ => null,
        };
        if (args is null)
            return (400, new { error = "Unknown action, or its url or id is missing." });
        var (result, error) = await RunLearningAsync("knowledge.py", [LauncherLogic.LearningFolder, .. args]);
        if (result is not { } r)
            return (400, new { error });
        if (action == "delete-claim")
        {
            if (r.TryGetProperty("deleted", out var gone) && gone.ValueKind == JsonValueKind.True)
                _claims.RemoveAll(c => c.GetProperty("id").GetRawText() == args[1]);
            RenderKnowledgePage(null);
            return (200, new { deleted = r.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True });
        }
        _feeds = r;
        RenderKnowledgePage(null);
        return (200, new { feeds = r });
    }

    // --webapp-smoke: the real knowledge.py on the smoke's own data folder; follows and unfollows a feed, refuses a bad one,
    // lists no claims, and refuses Fetch now with nothing followed (it never fetches: no network in a smoke).
    internal async Task<string?> WebKnowledgeSmoke()
    {
        var root = _workflowRoot;
        _workflowRoot = LauncherLogic.FindWorkflowRoot();
        try
        {
            var none = new Dictionary<string, string>();
            Directory.CreateDirectory(LauncherLogic.LearningFolder); // the smoke's own data folder: no starter feeds, so nothing to fetch
            File.WriteAllText(Path.Combine(LauncherLogic.LearningFolder, "feeds.json"), "[]");
            async Task<(int, string)> Call(string method, string body = "{}", Dictionary<string, string>? q = null)
            {
                var (status, result) = await WebApi(method, "/api/knowledge", q ?? none, System.Text.Encoding.UTF8.GetBytes(body), "application/json", null);
                return (status, JsonSerializer.Serialize(result));
            }
            var (s, j) = await Call("POST", """{"action":"fetch"}""");
            if (s != 409)
                return "Fetch now with nothing followed: " + s + " " + j;
            (s, j) = await Call("POST", """{"action":"add-feed","url":"https://example.com/smoke.xml"}""");
            if (s != 200 || !j.Contains("https://example.com/smoke.xml") || _feeds is not { } feeds || !feeds.GetRawText().Contains("smoke.xml"))
                return "add-feed: " + s + " " + j;
            (s, j) = await Call("POST", """{"action":"add-feed","url":"ftp://nope"}""");
            if (s != 400 || !j.Contains("http"))
                return "a bad feed: " + s + " " + j;
            (s, j) = await Call("GET");
            if (s != 200 || !j.Contains("smoke.xml") || !j.Contains("\"claims\":[]") || j.Contains("\"more\":true"))
                return "GET: " + s + " " + j;
            (s, j) = await Call("GET", q: new() { ["q"] = "llama cpp" });
            if (s != 200 || !j.Contains("\"claims\":[]"))
                return "search: " + s + " " + j;
            (s, j) = await Call("POST", """{"action":"delete-claim","id":999}""");
            if (s != 200 || !j.Contains("\"deleted\":false"))
                return "delete-claim: " + s + " " + j;
            (s, j) = await Call("POST", """{"action":"remove-feed","url":"https://example.com/smoke.xml"}""");
            if (s != 200 || j.Contains("smoke.xml"))
                return "remove-feed: " + s + " " + j;
            (s, j) = await Call("POST", """{"action":"nope"}""");
            return s == 400 ? null : "an unknown action: " + s + " " + j;
        }
        finally { _workflowRoot = root; }
    }
}
