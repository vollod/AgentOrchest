using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace AgentOrchestrator.Engine;

internal sealed class ThinkingSinkWrapper(IWorkflowSink inner, ThinkingFile thinking) : IWorkflowSink
{
    public void Emit(string eventName, JsonObject data)
    {
        thinking.OnEvent(eventName, data);
        inner.Emit(eventName, data);
    }

    public void Log(string line) => inner.Log(line);
}

internal sealed class QuietEventsSink(IWorkflowSink inner) : IWorkflowSink
{
    public void Emit(string eventName, JsonObject data) { }
    public void Log(string line) => inner.Log(line);
}

public static class WorkflowFilesHelper
{
    public const string CompleteHeading = "## Project complete";
    public const int ReviewDiffLimit = 12_000;
    public const int ReviewFileLimit = 200_000;
    public const int ReviewSkipLines = 40;
    public const int ReviewSkipFiles = 2;

    public static readonly Regex CheckFailedRegex = new(
        @"^(?:(?:SYNTAX|CODE|BEHAVIOUR) CHECK|VALIDATION .+?): FAILED",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static readonly Regex ReviewVerdictRegex = new(
        @"\bVERDICT\b[\s:*`_-]*(PASS|FAIL)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ResolveWorkflowRoot(string? workflowRoot) =>
        workflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory;

    public static bool OverlapsRoot(string path, string? workflowRoot = null)
    {
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ResolveWorkflowRoot(workflowRoot)));
        var candidateSep = candidate + Path.DirectorySeparatorChar;
        var rootSep = root + Path.DirectorySeparatorChar;
        return candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
               || candidate.StartsWith(rootSep, StringComparison.OrdinalIgnoreCase)
               || root.StartsWith(candidateSep, StringComparison.OrdinalIgnoreCase);
    }

    public static List<FolderGrant> RequestFolders(JsonNode? raw, string? workflowRoot = null)
    {
        if (raw is not JsonArray arr || arr.Count == 0)
            throw new WorkflowException("Code request needs at least one folder");

        var folders = new List<FolderGrant>(arr.Count);
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject item)
                throw new WorkflowException($"Folder {i + 1} is not an object");
            var rawPath = item["path"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathRooted(rawPath) || !Directory.Exists(rawPath))
                throw new WorkflowException($"Folder {i + 1} is not an existing absolute directory: {rawPath}");

            var access = i == 0 ? "write" : item["access"]?.ToString() ?? "";
            if (access is not ("read" or "write"))
                throw new WorkflowException($"Folder {i + 1} access must be 'read' or 'write', not '{access}'");

            var resolved = Path.GetFullPath(rawPath);
            if (access == "write" && OverlapsRoot(resolved, workflowRoot))
            {
                throw new WorkflowException(
                    $"Folder {i + 1} overlaps the Agent Orchestrator folder ({ResolveWorkflowRoot(workflowRoot)}); " +
                    "it can only be granted read only");
            }
            folders.Add(new FolderGrant { Path = resolved, Access = access });
        }
        return folders;
    }

    public static string FoldersContext(IReadOnlyList<FolderGrant> folders)
    {
        var lines = folders.Select((f, i) => $"- {f.Path} ({f.Access}{(i == 0 ? ", project root" : "")})");
        var exists = folders.Count > 0 && File.Exists(Path.Combine(folders[0].Path, "PROJECT.md")) ? "yes" : "no";
        return "FOLDERS\n" + string.Join("\n", lines) + $"\n\nPROJECT.md exists in the project root: {exists}\n";
    }

    public static void WriteAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text.TrimEnd() + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    public static string StripComplete(string state)
    {
        var trimmed = state.TrimEnd();
        var marker = "\n" + CompleteHeading;
        var idx = trimmed.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return trimmed;
        var tail = trimmed[(idx + marker.Length)..];
        return tail.Contains("\n## ", StringComparison.Ordinal) ? trimmed : trimmed[..idx].TrimEnd();
    }

    public static void RecordComplete(string projectRoot, string summary, IWorkflowSink? sink = null)
    {
        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        var statePath = Path.Combine(projectRoot, "STATE.md");
        var state = StripComplete(PromptLoader.LoadText(statePath));
        WriteAtomic(statePath, $"{state}\n\n{CompleteHeading}\n- Time: {stamp}\n- Summary: {summary}");
        WriteAtomic(
            Path.Combine(projectRoot, WorkflowConstants.HandoffFile),
            $"# Handoff\n\nNo task in progress. Project complete.\n- Time: {stamp}\n- Summary: {summary}\n\n" +
            "A new run asks the Planner again; it plans more work if PROJECT.md now asks for it.");
        sink?.Emit("complete", new JsonObject { ["summary"] = summary });
    }

    public static void ReopenIfComplete(string projectRoot)
    {
        var statePath = Path.Combine(projectRoot, "STATE.md");
        var state = PromptLoader.LoadText(statePath);
        var stripped = StripComplete(state);
        if (stripped != state.TrimEnd())
            WriteAtomic(statePath, stripped);
    }

    public static string DoneItems(string projectRoot)
    {
        var statePath = Path.Combine(projectRoot, "STATE.md");
        if (!File.Exists(statePath))
            return "DONE SO FAR (STATE.md): (none yet)";
        var content = PromptLoader.LoadText(statePath);
        var items = Regex.Matches(content, @"^## Done: (.+)$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(s => s.Length > 0)
            .ToList();
        return "DONE SO FAR (STATE.md): " + (items.Count > 0 ? string.Join("; ", items) : "(none yet)");
    }

    public static string RecordProgress(string projectRoot, string item, string outcome, IWorkflowSink? sink = null)
    {
        var cleanItem = string.Join(' ', item.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var cleanOutcome = string.Join(' ', outcome.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrEmpty(cleanItem))
            throw new WorkflowException("item is empty");

        var stamp = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        var statePath = Path.Combine(projectRoot, "STATE.md");
        var state = File.Exists(statePath) ? StripComplete(PromptLoader.LoadText(statePath)) : "# Verified state";
        WriteAtomic(statePath, $"{state}\n\n## Done: {cleanItem}\n- Time: {stamp}\n- Outcome: {cleanOutcome}");
        WriteAtomic(
            Path.Combine(projectRoot, WorkflowConstants.HandoffFile),
            $"# Handoff\n\nLead project run in progress.\nLast done: {cleanItem}\n- Time: {stamp}\n" +
            $"- Outcome: {cleanOutcome}\n\nThe next run resumes from STATE.md.");

        sink?.Log($"[progress] Done: {cleanItem}");
        sink?.Emit("task", new JsonObject { ["id"] = cleanItem, ["outcome"] = cleanOutcome });
        sink?.Emit("task_end", new JsonObject { ["id"] = cleanItem, ["status"] = "passed" });
        sink?.Emit("task_start", new JsonObject());
        return $"OK: recorded '{cleanItem}' in STATE.md\n{DoneItems(projectRoot)}";
    }

    public static Dictionary<string, string?> ProjectTexts(IReadOnlyList<FolderGrant> folders)
    {
        var root = Path.GetFullPath(folders[0].Path);
        var texts = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (path, isDir) in CodeTools.CodeWalk(root, folders))
        {
            if (isDir)
                continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > ReviewFileLimit)
                    continue;
                var bytes = File.ReadAllBytes(path);
                if (Array.IndexOf(bytes, (byte)0) >= 0)
                    continue;
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                texts[rel] = utf8.GetString(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
            }
        }
        return texts;
    }

    public static string MakeDiff(IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after)
    {
        var names = before.Keys.Union(after.Keys, StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var name in names)
        {
            var oldText = before.GetValueOrDefault(name) ?? "";
            var newText = after.GetValueOrDefault(name) ?? "";
            if (string.Equals(oldText, newText, StringComparison.Ordinal))
                continue;
            sb.Append(UnifiedDiff(oldText, newText, $"a/{name}", $"b/{name}"));
        }
        return sb.Length > 0 ? sb.ToString() : "(no file changes)\n";
    }

    public static bool SmallChange(IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after, int maxLines)
    {
        if (maxLines <= 0)
            return false;
        var changed = before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(n => !string.Equals(before.GetValueOrDefault(n), after.GetValueOrDefault(n), StringComparison.Ordinal))
            .ToList();
        if (changed.Count == 0 || changed.Count > ReviewSkipFiles)
            return false;
        if (changed.Any(n => !before.TryGetValue(n, out var v) || v is null))
            return false;

        var diffLines = MakeDiff(before, after).Split('\n');
        var count = diffLines.Count(l =>
            (l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal))
            || (l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)));
        return count <= maxLines;
    }

    private static string UnifiedDiff(string oldText, string newText, string fromFile, string toFile, int context = 3)
    {
        var a = SplitKeepLines(oldText);
        var b = SplitKeepLines(newText);

        var ops = DiffOps(a, b);
        if (!ops.Any(o => o.Kind != '='))
            return "";

        // Group changed indices into hunks with context.
        var changeRanges = new List<(int Start, int End)>();
        var idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == '=')
            {
                idx++;
                continue;
            }
            var start = Math.Max(0, idx - context);
            var end = idx;
            while (end < ops.Count)
            {
                if (ops[end].Kind != '=')
                {
                    end++;
                    continue;
                }
                var look = end;
                while (look < ops.Count && look - end <= context * 2 && ops[look].Kind == '=')
                    look++;
                if (look < ops.Count && ops[look].Kind != '=')
                {
                    end = look + 1;
                    continue;
                }
                end = Math.Min(ops.Count, end + context);
                break;
            }
            changeRanges.Add((start, end));
            idx = end;
        }

        var sb = new StringBuilder();
        sb.Append("--- ").Append(fromFile).Append('\n');
        sb.Append("+++ ").Append(toFile).Append('\n');

        foreach (var (hStart, hEnd) in changeRanges)
        {
            var oldStart = ops[hStart].OldIndex + 1;
            var newStart = ops[hStart].NewIndex + 1;
            var oldCount = 0;
            var newCount = 0;
            for (var k = hStart; k < hEnd; k++)
            {
                if (ops[k].Kind is '=' or '-') oldCount++;
                if (ops[k].Kind is '=' or '+') newCount++;
            }
            if (oldCount == 0) oldStart = ops[hStart].OldIndex;
            if (newCount == 0) newStart = ops[hStart].NewIndex;

            sb.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n");
            for (var k = hStart; k < hEnd; k++)
            {
                var line = ops[k].Text;
                var prefix = ops[k].Kind switch { '-' => "-", '+' => "+", _ => " " };
                sb.Append(prefix).Append(line);
                if (!line.EndsWith('\n'))
                    sb.Append("\n\\ No newline at end of file\n");
            }
        }
        return sb.ToString();
    }

    private static List<string> SplitKeepLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var list = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                list.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        }
        if (start < text.Length)
            list.Add(text[start..]);
        return list;
    }

    private readonly record struct DiffOp(char Kind, int OldIndex, int NewIndex, string Text);

    private static List<DiffOp> DiffOps(List<string> a, List<string> b)
    {
        var n = a.Count;
        var m = b.Count;
        // Fallback line-by-line for huge files so LCS DP stays fast.
        if ((long)n * m > 2_000_000)
        {
            var fast = new List<DiffOp>(n + m);
            var prefix = 0;
            while (prefix < n && prefix < m && a[prefix] == b[prefix])
            {
                fast.Add(new DiffOp('=', prefix, prefix, a[prefix]));
                prefix++;
            }
            var suffix = 0;
            while (suffix < n - prefix && suffix < m - prefix && a[n - 1 - suffix] == b[m - 1 - suffix])
                suffix++;
            for (var i = prefix; i < n - suffix; i++)
                fast.Add(new DiffOp('-', i, prefix, a[i]));
            for (var j = prefix; j < m - suffix; j++)
                fast.Add(new DiffOp('+', n - suffix, j, b[j]));
            for (var s = 0; s < suffix; s++)
                fast.Add(new DiffOp('=', n - suffix + s, m - suffix + s, a[n - suffix + s]));
            return fast;
        }

        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                dp[i, j] = a[i] == b[j]
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<DiffOp>(n + m);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                ops.Add(new DiffOp('=', x, y, a[x]));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                ops.Add(new DiffOp('-', x, y, a[x]));
                x++;
            }
            else
            {
                ops.Add(new DiffOp('+', x, y, b[y]));
                y++;
            }
        }
        while (x < n)
        {
            ops.Add(new DiffOp('-', x, y, a[x]));
            x++;
        }
        while (y < m)
        {
            ops.Add(new DiffOp('+', x, y, b[y]));
            y++;
        }
        return ops;
    }
}

public static class PiEngine
{
    public const int PiToolResultLimit = 6000;
    public const int PiResumes = 2;

    private static readonly string[] PiOwnTools = ["read", "edit", "write"];
    private static readonly HashSet<string> PiGatewayTools = new(StringComparer.Ordinal)
    {
        "list_files", "search_files", "todo", "run_checks", "run_command", "delegate",
        "start_project", "browser", "computer", "generate_image", "web_search",
        "fetch_page", "calculator", "current_time"
    };

    private static readonly Regex PiRewrittenRegex = new(
        @"^\s*(@|~|file:)|^/[A-Za-z]/|[\u00A0\u1680\u2000-\u200B\u202F\u205F\u3000\uFEFF]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkillSectionRegex = new(
        @"\n\nSKILLS\n.*?(?=\n\n|\Z)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static string PiSessionId(JsonObject request)
    {
        var raw = request["session"]?.ToString() ?? "";
        var clean = Regex.Replace(raw, @"[^A-Za-z0-9._-]", "");
        return clean.Trim('.', '_', '-');
    }

    public static string PiHome(JsonObject request)
    {
        var raw = request["pi_home"]?.ToString();
        return string.IsNullOrWhiteSpace(raw)
            ? Path.Combine(Path.GetTempPath(), "agent-orchestrator-pi")
            : raw;
    }

    public static string PiSeededPath(JsonObject request)
    {
        var sid = PiSessionId(request);
        return Path.Combine(PiHome(request), "sessions", $"{(string.IsNullOrEmpty(sid) ? "-" : sid)}.seeded");
    }

    public static List<string> FindPiCommand(string? workflowRoot = null)
    {
        var relCli = Path.Combine("node_modules", "@earendil-works", "pi-coding-agent", "dist", "cli.js");
        var raw = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_PI") ?? "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = FindOnPath("pi") ?? "";
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
            var bundled = Path.Combine(root, relCli);
            if (File.Exists(bundled))
                raw = bundled;
        }
        var path = raw;
        if (!string.IsNullOrEmpty(raw))
        {
            var ext = Path.GetExtension(raw).ToLowerInvariant();
            if (ext is ".cmd" or ".ps1" or "")
            {
                var parent = Path.GetDirectoryName(raw) ?? "";
                var beside = Path.Combine(parent, relCli);
                if (File.Exists(beside))
                    path = beside;
            }
        }

        if (string.IsNullOrEmpty(path) ||
            (Path.GetExtension(path).ToLowerInvariant() is not (".js" or ".mjs")) ||
            !File.Exists(path))
        {
            throw new WorkflowException("Pi is not installed. Run Install in Settings > Engines, or switch back to Built-in.");
        }

        var node = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_NODE")
                   ?? FindOnPath("node")
                   ?? throw new WorkflowException("Node.js was not found for Pi. Install Node.js or switch back to Built-in.");

        return [node, path];
    }

    public static string PiGuard(string raw, IReadOnlyList<FolderGrant> folders, bool write, bool existing = false)
    {
        var candidate = string.IsNullOrEmpty(raw) || PiRewrittenRegex.IsMatch(raw)
            ? null
            : CodeTools.CodePath(raw, folders, write);
        if (candidate is null || PiRewrittenRegex.IsMatch(raw) || PiRewrittenRegex.IsMatch(candidate))
            throw new WorkflowException($"Use a plain relative or absolute path inside the granted folders: {raw}");
        if (existing && !File.Exists(candidate))
            throw new WorkflowException($"file does not exist: {raw}");
        return candidate;
    }

    public static JsonObject PiModelConfig(ApiClient client, string model, JsonObject sampling, int nCtx)
    {
        var p = new JsonObject();
        foreach (var kv in client.RequestDefaults(sampling))
        {
            if (kv.Key is not ("max_tokens" or "enable_thinking" or "reasoning_effort" or "reasoning"))
                p[kv.Key] = kv.Value?.DeepClone();
        }
        var maxTok = ConfigAndRoles.TryInt(sampling["max_tokens"]) ?? 8192;
        var entry = new JsonObject
        {
            ["id"] = model,
            ["name"] = string.IsNullOrEmpty(client.Title) ? model : client.Title,
            ["contextWindow"] = nCtx,
            ["maxTokens"] = maxTok,
            ["samplingParams"] = p,
            ["input"] = new JsonArray("text", "image"),
            ["compat"] = new JsonObject
            {
                ["maxTokensField"] = "max_tokens",
                ["supportsDeveloperRole"] = false,
                ["supportsStore"] = false,
                ["supportsReasoningEffort"] = false,
            }
        };
        return new JsonObject
        {
            ["providers"] = new JsonObject
            {
                ["ao"] = new JsonObject
                {
                    ["baseUrl"] = client.BaseUrl,
                    ["api"] = "openai-completions",
                    ["apiKey"] = "$AO_PI_KEY",
                    ["authHeader"] = true,
                    ["models"] = new JsonArray(entry)
                }
            }
        };
    }

    public static string PiText(JsonNode? content)
    {
        if (content is null)
            return "";
        if (content is JsonValue v && v.TryGetValue<string>(out var s))
            return s;
        if (content is JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
            {
                if (item is JsonObject b && b["type"]?.ToString() == "text")
                    sb.Append(b["text"]?.ToString() ?? "");
            }
            return sb.ToString();
        }
        return "";
    }

    private sealed class PiGateway : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _execLock = new(1, 1);
        private readonly Task _loopTask;

        public string Token { get; } = Guid.NewGuid().ToString("N");
        public string Url { get; }

        public PiGateway(
            IReadOnlyDictionary<string, ToolHandler> handlers,
            IReadOnlyList<FolderGrant> folders,
            int nCtx,
            IWorkflowSink sink)
        {
            var port = AllocatePort();
            Url = $"http://127.0.0.1:{port}/";
            _listener = new HttpListener();
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loopTask = Task.Run(() => ServeAsync(handlers, folders, nCtx, sink, _cts.Token));
        }

        private async Task ServeAsync(
            IReadOnlyDictionary<string, ToolHandler> handlers,
            IReadOnlyList<FolderGrant> folders,
            int nCtx,
            IWorkflowSink sink,
            CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(ctx, handlers, folders, nCtx, sink, ct), ct);
            }
        }

        private async Task HandleRequestAsync(
            HttpListenerContext ctx,
            IReadOnlyDictionary<string, ToolHandler> handlers,
            IReadOnlyList<FolderGrant> folders,
            int nCtx,
            IWorkflowSink sink,
            CancellationToken ct)
        {
            try
            {
                if (!string.Equals(ctx.Request.Headers["x-ao-token"], Token, StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.Close();
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var rawBody = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                var body = JsonNode.Parse(string.IsNullOrWhiteSpace(rawBody) ? "{}" : rawBody)?.AsObject() ?? new JsonObject();

                JsonObject reply;
                try
                {
                    if (body.ContainsKey("slimmed"))
                    {
                        sink.Emit("slimmed", new JsonObject
                        {
                            ["role"] = "planner",
                            ["results"] = ConfigAndRoles.TryInt(body["slimmed"]) ?? 0,
                            ["before"] = ConfigAndRoles.TryInt(body["before"]) ?? 0,
                            ["after"] = ConfigAndRoles.TryInt(body["after"]) ?? 0,
                        });
                        reply = new JsonObject { ["result"] = "ok" };
                    }
                    else if (body.ContainsKey("guard"))
                    {
                        var guarded = PiGuard(
                            body["guard"]?.ToString() ?? "",
                            folders,
                            ToolSchema.Bool(body, "write"),
                            ToolSchema.Bool(body, "existing"));
                        reply = new JsonObject { ["result"] = guarded };
                    }
                    else
                    {
                        var name = body["tool"]?.ToString() ?? "";
                        var args = body["args"] as JsonObject ?? new JsonObject();
                        if (!handlers.TryGetValue(name, out var handler))
                            throw new WorkflowException($"tool '{name}' is unavailable");

                        await _execLock.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var res = await handler(args, ct).ConfigureAwait(false);
                            var imgArr = new JsonArray();
                            foreach (var img in res.Images)
                                imgArr.Add(img);
                            reply = new JsonObject
                            {
                                ["result"] = CodeTools.CapResult(name, res.Text, args, nCtx),
                                ["images"] = imgArr
                            };
                        }
                        finally
                        {
                            _execLock.Release();
                        }
                    }
                }
                catch (Exception ex) when (ex is WorkflowException or JsonException or IOException or FormatException)
                {
                    reply = new JsonObject { ["error"] = ex.Message };
                }

                var data = Encoding.UTF8.GetBytes(reply.ToJsonString());
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = data.Length;
                await ctx.Response.OutputStream.WriteAsync(data, ct).ConfigureAwait(false);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }

        private static int AllocatePort()
        {
            using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { _loopTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
            _execLock.Dispose();
        }
    }

    public static async Task<string> PiLeadTurnAsync(
        JsonObject config,
        IReadOnlyList<FolderGrant> folders,
        List<EngineMessage> messages,
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string role = "planner",
        IReadOnlyList<string>? turnImageUrls = null,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var piExt = Path.Combine(root, "pi", "agent_orchestrator.ts");
        var piCmd = FindPiCommand(root);

        var session = PiSessionId(request);
        var seededPath = PiSeededPath(request);
        var focus = !string.IsNullOrEmpty(session) && File.Exists(seededPath)
            ? CompactionService.CompactCommand(messages)
            : null;

        var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, sink, root);
        var model = await LlamaManager.EnsureModelAsync(client, role, sink, ct).ConfigureAwait(false);
        var nCtx = await client.ContextSizeAsync(ct).ConfigureAwait(false)
                   ?? ConfigAndRoles.TryInt(client.AutoLoad?["max_seq_length"])
                   ?? WorkflowConstants.DefaultWindow;

        var effectiveReq = request;
        if (request["image_gen"] is JsonObject ig &&
            ig["unload_chat"] is JsonValue ucv && ucv.TryGetValue<bool>(out var uc) && uc &&
            client.LlamaPort > 0)
        {
            effectiveReq = request.DeepClone().AsObject();
            effectiveReq["image_gen"] = null;
        }

        var setup = ChatAndCodeWorkflow.LeadSetup(config, folders, effectiveReq, role, bridge, sink, workflowRoot: root);
        if (setup.Handlers.TryGetValue("delegate", out var innerDelegate))
        {
            setup.Handlers["delegate"] = async (args, innerCt) =>
            {
                try
                {
                    return await innerDelegate(args, innerCt).ConfigureAwait(false);
                }
                finally
                {
                    await LlamaManager.EnsureModelAsync(client, role, sink, innerCt).ConfigureAwait(false);
                }
            };
        }

        var gatewaySpecs = new List<JsonObject>();
        var gatewayCandidateTools = new List<JsonObject>();
        gatewayCandidateTools.AddRange(ProjectToolsAndChecks.CodeTools.Take(3));
        gatewayCandidateTools.Add(ProjectToolsAndChecks.TodoToolSchema);
        gatewayCandidateTools.Add(ProjectToolsAndChecks.ChecksToolSchema);
        gatewayCandidateTools.Add(ProjectToolsAndChecks.RunCommandToolSchema);
        gatewayCandidateTools.Add(ProjectToolsAndChecks.DelegateToolSchema);
        gatewayCandidateTools.AddRange(setup.Tools);

        var specJsonArray = new JsonArray();
        foreach (var t in gatewayCandidateTools)
        {
            var fn = t["function"] as JsonObject;
            var fnName = fn?["name"]?.ToString() ?? "";
            if (!PiGatewayTools.Contains(fnName) && !fnName.StartsWith("mcp_", StringComparison.Ordinal))
                continue;
            var spec = new JsonObject
            {
                ["name"] = fnName,
                ["description"] = fn?["description"]?.DeepClone(),
                ["parameters"] = fn?["parameters"]?.DeepClone()
            };
            gatewaySpecs.Add(spec);
            specJsonArray.Add(t.DeepClone());
        }

        var home = PiHome(request);
        Directory.CreateDirectory(home);
        var turnDir = Path.Combine(home, $"pi-turn-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(turnDir);

        var noteClean = SkillSectionRegex.Replace(setup.Note, "");
        var systemText = $"{PromptLoader.PromptText("lead_pi.txt", root).Trim()}{noteClean}\n\n" +
                         $"{WorkflowFilesHelper.FoldersContext(folders)}{PromptLoader.PonytailBlock(config["ponytail"]?.ToString(), root)}";

        File.WriteAllText(Path.Combine(turnDir, "models.json"), PiModelConfig(client, model, sampling, nCtx).ToJsonString(), Encoding.UTF8);
        File.WriteAllText(Path.Combine(turnDir, "settings.json"), new JsonObject
        {
            ["quietStartup"] = true,
            ["compaction"] = new JsonObject
            {
                ["reserveTokens"] = nCtx - ContextAndHistory.CompactLimit(nCtx, ConfigAndRoles.TryInt(sampling["max_tokens"])),
                ["keepRecentTokens"] = focus is not null ? 2048 : Math.Max(2048, nCtx / 4)
            }
        }.ToJsonString(), Encoding.UTF8);
        File.WriteAllText(Path.Combine(turnDir, "tools.json"), specJsonArray.Select(x =>
        {
            var fn = x!["function"]!;
            return (JsonNode)new JsonObject
            {
                ["name"] = fn["name"]?.DeepClone(),
                ["description"] = fn["description"]?.DeepClone(),
                ["parameters"] = fn["parameters"]?.DeepClone()
            };
        }).Aggregate(new JsonArray(), (arr, n) => { arr.Add(n); return arr; }).ToJsonString(), Encoding.UTF8);
        File.WriteAllText(Path.Combine(turnDir, "system.md"), systemText, Encoding.UTF8);

        var promptText = messages[^1].Content;
        if (messages.Count > 1 && (string.IsNullOrEmpty(session) || !File.Exists(seededPath)))
        {
            var earlier = ContextAndHistory.RenderHistory(messages[..^1]);
            if (earlier.Length > nCtx)
                earlier = earlier[^nCtx..];
            promptText = $"Earlier in this conversation:\n{earlier}\n\nCurrent message:\n{promptText}";
        }

        var gatewayFolders = folders.Concat(setup.Skills.Select(s => new FolderGrant { Path = s, Access = "read" })).ToList();
        using var gateway = new PiGateway(setup.Handlers, gatewayFolders, nCtx, sink);

        var psi = new ProcessStartInfo(piCmd[0])
        {
            WorkingDirectory = folders[0].Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        for (var i = 1; i < piCmd.Count; i++)
            psi.ArgumentList.Add(piCmd[i]);
        foreach (var arg in new[] { "--mode", "rpc", "--offline", "-na", "-ne", "-e", piExt, "--no-mcp", "-nc", "-ns" })
            psi.ArgumentList.Add(arg);
        foreach (var sk in setup.Skills)
        {
            psi.ArgumentList.Add("--skill");
            psi.ArgumentList.Add(sk);
        }
        var toolNamesList = PiOwnTools.Concat(gatewaySpecs.Select(s => s["name"]!.ToString()));
        foreach (var arg in new[]
        {
            "-np", "--no-themes", "--provider", "ao", "--model", model,
            "--tools", string.Join(',', toolNamesList),
            "--append-system-prompt", Path.Combine(turnDir, "system.md")
        })
        {
            psi.ArgumentList.Add(arg);
        }
        if (!string.IsNullOrEmpty(session))
        {
            psi.ArgumentList.Add("--session-dir");
            psi.ArgumentList.Add(Path.Combine(home, "sessions"));
            psi.ArgumentList.Add("--session-id");
            psi.ArgumentList.Add(session);
        }
        else
        {
            psi.ArgumentList.Add("--no-session");
        }

        psi.Environment["PI_CODING_AGENT_DIR"] = turnDir;
        psi.Environment["PI_OFFLINE"] = "1";
        psi.Environment["PI_SKIP_VERSION_CHECK"] = "1";
        psi.Environment["PI_TELEMETRY"] = "0";
        psi.Environment["AO_GATEWAY"] = gateway.Url;
        psi.Environment["AO_TOKEN"] = gateway.Token;
        psi.Environment["AO_TOOLS"] = Path.Combine(turnDir, "tools.json");
        psi.Environment["AO_PI_KEY"] = client.ApiKey;
        psi.Environment["AO_READ_LINES"] = CodeTools.CodeReadLines.ToString(CultureInfo.InvariantCulture);
        psi.Environment["AO_READ_CHARS"] = ((int)(CodeTools.ToolShare["read_file"] * nCtx * 3.5)).ToString(CultureInfo.InvariantCulture);
        psi.Environment["AO_SLIM_CHARS"] = ((int)(WorkflowConstants.SlimAt * nCtx * 3.5)).ToString(CultureInfo.InvariantCulture);
        psi.Environment["AO_NO_IMAGES"] = ImageAndExtras.VisionProblem(config, role, workflowRoot: root);

        var title = ConfigAndRoles.DisplayName(config, role);
        sink.Emit("chat_stage", new JsonObject { ["role"] = role, ["stage"] = "lead", ["title"] = title });

        using var proc = Process.Start(psi) ?? throw new WorkflowException("Failed to start Pi process");
        var stderrTask = Task.Run(async () =>
        {
            while (true)
            {
                var errLine = await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (errLine is null) break;
                if (!string.IsNullOrWhiteSpace(errLine))
                    sink.Log($"[pi] {errLine.TrimEnd()}");
            }
        }, ct);

        var outbox = Channel.CreateUnbounded<JsonObject?>();
        var writerTask = Task.Run(async () =>
        {
            await foreach (var item in outbox.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (item is null)
                {
                    try { proc.StandardInput.Close(); } catch { }
                    break;
                }
                try
                {
                    await proc.StandardInput.WriteLineAsync(item.ToJsonString()).ConfigureAwait(false);
                    await proc.StandardInput.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);

        var answer = "";
        var error = "";
        var stopped = "";
        var started = Stopwatch.StartNew();
        double? firstOutAt = null;
        var argsByCall = new Dictionary<string, string>(StringComparer.Ordinal);
        var compacted = false;
        var settled = false;
        var measured = new Queue<(int Prompt, int Completion)>();
        var pendingSteerKeys = new Queue<string>();
        var prompted = false;
        var blind = ImageAndExtras.VisionOff(config, role, workflowRoot: root);
        var callCap = ConfigAndRoles.TryInt(((config["roles"] as JsonObject)?[role] as JsonObject)?["max_tool_call_chars"]) ?? 0;
        var callChars = new Dictionary<int, int>();
        var cut = 0;
        var notes = new Queue<string>();
        var streamed = new StringBuilder();
        var checkedLen = 0;
        var looped = false;
        var resume = "";
        var resumes = 0;
        var guarded = false;
        var rounds = 0;
        var repeats = new Dictionary<(string Tool, string Args, string Result), int>();
        var maxRounds = ConfigAndRoles.StepCap(config, role, "max_tool_steps", 30, client.Remote);

        var steerPumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var steerPump = Task.Run(async () =>
        {
            while (!steerPumpCts.IsCancellationRequested && !settled)
            {
                foreach (var (sKey, sMsg) in bridge.DrainSteers())
                {
                    pendingSteerKeys.Enqueue(sKey);
                    var msgObj = new JsonObject { ["type"] = "steer", ["message"] = sMsg.Content };
                    if (!blind && sMsg.Images is { Count: > 0 })
                        msgObj["images"] = ToPiImages(sMsg.Images);
                    await outbox.Writer.WriteAsync(msgObj, steerPumpCts.Token).ConfigureAwait(false);
                }
                try { await Task.Delay(50, steerPumpCts.Token).ConfigureAwait(false); } catch { break; }
            }
        }, steerPumpCts.Token);

        try
        {
            JsonObject initialCmd;
            if (focus is not null)
            {
                initialCmd = new JsonObject { ["id"] = "turn", ["type"] = "compact" };
                if (!string.IsNullOrEmpty(focus))
                    initialCmd["customInstructions"] = focus;
            }
            else
            {
                initialCmd = new JsonObject { ["id"] = "turn", ["type"] = "prompt", ["message"] = promptText };
                if (turnImageUrls is { Count: > 0 })
                    initialCmd["images"] = ToPiImages(turnImageUrls);
            }
            await outbox.Writer.WriteAsync(initialCmd, ct).ConfigureAwait(false);

            while (true)
            {
                var rawLine = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (rawLine is null)
                    throw new WorkflowException($"Pi exited before the reply finished (exit code {(proc.HasExited ? proc.ExitCode.ToString() : "?")})");

                JsonObject? ev;
                try { ev = JsonNode.Parse(rawLine) as JsonObject; }
                catch (JsonException) { continue; }
                if (ev is null) continue;

                var kind = ev["type"]?.ToString() ?? "";
                if (kind == "response")
                {
                    var cmd = ev["command"]?.ToString() ?? "";
                    if (cmd is "steer" or "follow_up" or "abort")
                        continue;
                    if (cmd == "compact")
                    {
                        if (!ToolSchema.Bool(ev, "success"))
                        {
                            var why = ev["error"]?.ToString() ?? "Pi refused";
                            answer = why.Contains("Nothing to compact", StringComparison.Ordinal) ||
                                     why.Contains("Already compacted", StringComparison.Ordinal)
                                ? "Nothing to compact yet: only the latest messages are left since the last compaction."
                                : $"The conversation could not be compacted: {why}.";
                            break;
                        }
                        var data = ev["data"] as JsonObject;
                        var before = ConfigAndRoles.TryInt(data?["tokensBefore"]) ?? 0;
                        var after = ConfigAndRoles.TryInt(data?["estimatedTokensAfter"]) ?? 0;
                        if (!compacted)
                            sink.Emit("compacted", new JsonObject { ["role"] = role, ["before"] = before, ["after"] = after });
                        answer = $"Conversation compacted: about {before:N0} -> {after:N0} tokens. The summary replaces the earlier messages from here on.";
                        break;
                    }
                    if (cmd == "get_messages")
                    {
                        if (measured.Count > 0 && ToolSchema.Bool(ev, "success"))
                        {
                            var (pt, comp) = measured.Dequeue();
                            var sentMsgs = PiContextMessages(ev["data"]?["messages"] as JsonArray, systemText);
                            sink.Emit("context", new JsonObject
                            {
                                ["role"] = role,
                                ["n_ctx"] = nCtx,
                                ["prompt_tokens"] = pt,
                                ["completion_tokens"] = comp,
                                ["parts"] = ContextAndHistory.ContextParts(sentMsgs, specJsonArray, pt)
                            });
                        }
                        if (settled && measured.Count == 0)
                            break;
                        continue;
                    }
                    if (!ToolSchema.Bool(ev, "success"))
                        throw new WorkflowException($"Pi refused the prompt: {ev["error"]?.ToString() ?? ev.ToJsonString()}");
                    if (!string.IsNullOrEmpty(session))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(seededPath)!);
                        File.WriteAllText(seededPath, "");
                    }
                }
                else if (kind == "message_start" && ev["message"]?["role"]?.ToString() == "assistant")
                {
                    started.Restart();
                    firstOutAt = null;
                    callChars.Clear();
                    cut = 0;
                    streamed.Clear();
                    checkedLen = 0;
                }
                else if (kind == "message_end" && ev["message"]?["role"]?.ToString() == "user")
                {
                    var msgContent = PiText(ev["message"]?["content"]).Trim();
                    if (notes.Count > 0 && msgContent == notes.Peek())
                        notes.Dequeue();
                    else if (prompted && pendingSteerKeys.Count > 0)
                    {
                        sink.Emit("steered", new JsonObject { ["role"] = role, ["key"] = pendingSteerKeys.Dequeue() });
                        answer = "";
                    }
                    prompted = true;
                }
                else if (kind == "message_update" && ev["assistantMessageEvent"] is JsonObject upd)
                {
                    var uType = upd["type"]?.ToString() ?? "";
                    if (firstOutAt is null && uType is "text_delta" or "thinking_delta" or "toolcall_delta")
                        firstOutAt = started.Elapsed.TotalSeconds;
                    if (uType is "text_delta" or "thinking_delta")
                    {
                        var dText = upd["delta"]?.ToString() ?? "";
                        sink.Emit("delta", new JsonObject
                        {
                            ["role"] = role,
                            ["kind"] = uType == "text_delta" ? "text" : "thinking",
                            ["text"] = dText
                        });
                        streamed.Append(dText);
                        if (!looped && streamed.Length - checkedLen > 1000)
                        {
                            checkedLen = streamed.Length;
                            var full = streamed.ToString();
                            var tail = full.Length > WorkflowConstants.LoopSpan ? full[^WorkflowConstants.LoopSpan..] : full;
                            if (ReasoningUtils.Looping(tail))
                            {
                                looped = true;
                                resumes++;
                                sink.Log($"[{title}] the reply is repeating itself; stopping it" +
                                         (resumes <= PiResumes ? " and asking the model to continue" : ""));
                                if (resumes <= PiResumes)
                                {
                                    var note = ResumeNote("started repeating the same lines", SaveCutReply(folders[0].Path, full));
                                    notes.Enqueue(note);
                                    await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "follow_up", ["message"] = note }, ct).ConfigureAwait(false);
                                }
                                else
                                {
                                    error = $"the reply kept repeating itself ({resumes} times)";
                                }
                                await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "abort" }, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    else if (uType == "toolcall_delta")
                    {
                        var idx = ConfigAndRoles.TryInt(upd["contentIndex"]) ?? 0;
                        var blocks = upd["partial"]?["content"] as JsonArray;
                        var tName = blocks is not null && idx >= 0 && idx < blocks.Count
                            ? blocks[idx]?["name"]?.ToString() ?? ""
                            : "";
                        var dText = upd["delta"]?.ToString() ?? "";
                        sink.Emit("delta", new JsonObject
                        {
                            ["role"] = role,
                            ["kind"] = "tool",
                            ["index"] = idx,
                            ["name"] = tName,
                            ["text"] = dText
                        });
                        callChars[idx] = callChars.GetValueOrDefault(idx) + dText.Length;
                        if (callCap > 0 && cut == 0 && callChars[idx] > callCap)
                        {
                            cut = callChars[idx];
                            var note = $"Your last tool call was cut off after {cut:N0} characters, past this setup's limit of {callCap:N0} per call, " +
                                       "so it did NOT run and nothing was written. Do not repeat it. Send the work in smaller pieces: a short " +
                                       "skeleton first, then one part per call, each well under the limit, and check each result before the next.";
                            notes.Enqueue(note);
                            sink.Log($"[{title}] a tool call passed {callCap:N0} characters; cutting it off and asking the model to send it in pieces");
                            await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "follow_up", ["message"] = note }, ct).ConfigureAwait(false);
                            await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "abort" }, ct).ConfigureAwait(false);
                        }
                    }
                }
                else if (kind == "message_end" && ev["message"] is JsonObject msgObj && msgObj["role"]?.ToString() == "assistant")
                {
                    var blocks = msgObj["content"] as JsonArray;
                    var hasCalls = blocks?.OfType<JsonObject>().Any(b => b["type"]?.ToString() == "toolCall") == true;
                    var usage = msgObj["usage"] as JsonObject;
                    var promptTokens = (ConfigAndRoles.TryInt(usage?["input"]) ?? 0)
                                       + (ConfigAndRoles.TryInt(usage?["cacheRead"]) ?? 0)
                                       + (ConfigAndRoles.TryInt(usage?["cacheWrite"]) ?? 0);
                    var completion = ConfigAndRoles.TryInt(usage?["output"]) ?? 0;

                    sink.Emit("done", new JsonObject { ["role"] = role, ["final"] = !hasCalls });
                    var elapsed = started.Elapsed.TotalSeconds;
                    var generating = firstOutAt is double fo ? Math.Max(elapsed - fo, 1e-3) : Math.Max(elapsed, 1e-3);
                    var reading = firstOutAt ?? elapsed;
                    sink.Emit("usage", new JsonObject
                    {
                        ["role"] = role,
                        ["prompt"] = promptTokens,
                        ["completion"] = completion,
                        ["tps"] = Math.Round(completion / generating, 2),
                        ["prompt_tps"] = firstOutAt is not null && reading > 0.05 ? Math.Round(promptTokens / reading, 1) : null
                    });
                    measured.Enqueue((promptTokens, completion));
                    await outbox.Writer.WriteAsync(new JsonObject { ["id"] = "ctx", ["type"] = "get_messages" }, ct).ConfigureAwait(false);

                    if (hasCalls && string.IsNullOrEmpty(stopped))
                    {
                        rounds++;
                        if (rounds > maxRounds)
                        {
                            stopped = $"the reply stopped after {maxRounds} rounds of tool calls (Tool calls per reply in the model's settings): raise it if the task needs more, or ask for a smaller step";
                            sink.Log($"[{title}] {stopped}");
                            guarded = true;
                            await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "abort" }, ct).ConfigureAwait(false);
                        }
                    }

                    var stopReason = msgObj["stopReason"]?.ToString() ?? "";
                    var txt = PiText(msgObj["content"]).Trim();
                    if ((cut > 0 || looped || guarded) && stopReason == "aborted")
                    {
                        cut = 0;
                        looped = false;
                        guarded = false;
                    }
                    else if (stopReason == "length" && !hasCalls && string.IsNullOrEmpty(txt))
                    {
                        resumes++;
                        sink.Log($"[{title}] the reply hit the output limit ({completion:N0} tokens) before writing anything" +
                                 (resumes <= PiResumes ? "; saving it and asking the model to continue" : ""));
                        if (resumes <= PiResumes)
                        {
                            resume = ResumeNote($"used the whole output limit ({completion:N0} tokens) while still thinking",
                                SaveCutReply(folders[0].Path, streamed.ToString()));
                        }
                        else
                        {
                            error = $"the reply hit the output limit {resumes} times without writing anything: raise sampling.max_tokens or lower the reasoning budget";
                        }
                    }
                    else if (stopReason is "error" or "aborted")
                    {
                        error = msgObj["errorMessage"]?.ToString() ?? stopReason;
                    }
                    else if (!hasCalls)
                    {
                        if (!string.IsNullOrEmpty(txt))
                            answer = txt;
                        if (stopReason == "length" && !string.IsNullOrEmpty(answer))
                            answer += ReasoningUtils.CutNote(completion);
                    }
                }
                else if (kind == "tool_execution_start")
                {
                    var callId = ev["toolCallId"]?.ToString() ?? "";
                    argsByCall[callId] = ev["args"]?.ToJsonString() ?? "{}";
                }
                else if (kind == "tool_execution_end")
                {
                    var callId = ev["toolCallId"]?.ToString() ?? "";
                    var argsStr = argsByCall.Remove(callId, out var stored) ? stored : "{}";
                    var toolName = ev["toolName"]?.ToString() ?? "";
                    var result = PiText(ev["result"]?["content"]);
                    var isErr = ToolSchema.Bool(ev, "isError");
                    var emitRes = (isErr ? "ERROR: " : "") + result;
                    sink.Emit("tool", new JsonObject
                    {
                        ["role"] = role,
                        ["name"] = toolName,
                        ["args"] = argsStr,
                        ["result"] = emitRes.Length > PiToolResultLimit ? emitRes[..PiToolResultLimit] : emitRes
                    });

                    var rKey = (toolName, argsStr, result);
                    repeats[rKey] = repeats.GetValueOrDefault(rKey) + 1;
                    if (repeats[rKey] > AgentLoop.CallRepeats && string.IsNullOrEmpty(stopped))
                    {
                        if (repeats[rKey] > AgentLoop.CallRepeats + AgentLoop.CallWarnings)
                        {
                            stopped = AgentLoop.RepeatStop(title, toolName);
                        }
                        else
                        {
                            var note = AgentLoop.RepeatWarning(toolName, repeats[rKey]);
                            notes.Enqueue(note);
                            await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "follow_up", ["message"] = note }, ct).ConfigureAwait(false);
                        }
                        sink.Log($"[{title}] the same {toolName} call came {repeats[rKey]} times; " +
                                 (string.IsNullOrEmpty(stopped) ? "warning the model" : "stopping the reply"));
                        guarded = true;
                        await outbox.Writer.WriteAsync(new JsonObject { ["type"] = "abort" }, ct).ConfigureAwait(false);
                    }
                }
                else if (kind == "compaction_end" && ev["result"] is JsonObject cRes)
                {
                    sink.Emit("compacted", new JsonObject
                    {
                        ["role"] = role,
                        ["before"] = ConfigAndRoles.TryInt(cRes["tokensBefore"]) ?? 0,
                        ["after"] = ConfigAndRoles.TryInt(cRes["estimatedTokensAfter"]) ?? 0
                    });
                    compacted = true;
                }
                else if (kind == "auto_retry_start")
                {
                    sink.Log($"[{title}] retrying the model request ({ev["attempt"]}/{ev["maxAttempts"]}): {ev["errorMessage"]}");
                }
                else if (kind == "extension_error")
                {
                    sink.Log($"[pi] extension error in {ev["event"]}: {ev["error"]}");
                }
                else if (kind == "agent_settled")
                {
                    if (!string.IsNullOrEmpty(resume))
                    {
                        notes.Enqueue(resume);
                        await outbox.Writer.WriteAsync(new JsonObject { ["id"] = "turn", ["type"] = "prompt", ["message"] = resume }, ct).ConfigureAwait(false);
                        resume = "";
                        continue;
                    }
                    settled = true;
                    if (measured.Count == 0)
                        break;
                }
            }
        }
        finally
        {
            steerPumpCts.Cancel();
            outbox.Writer.TryWrite(null);
            outbox.Writer.TryComplete();
            try
            {
                if (!proc.HasExited)
                {
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            try { await writerTask.ConfigureAwait(false); } catch { }
            try { await steerPump.ConfigureAwait(false); } catch { }
            try { await stderrTask.ConfigureAwait(false); } catch { }
            try { Directory.Delete(turnDir, recursive: true); } catch { }
        }

        if (!string.IsNullOrEmpty(stopped))
            throw new WorkflowException($"{title} (Pi): {stopped}");
        if (string.IsNullOrEmpty(answer) && !string.IsNullOrEmpty(error))
            throw new WorkflowException($"{title} (Pi): {error}");
        return answer;
    }

    private static JsonArray ToPiImages(IReadOnlyList<string> urls)
    {
        var arr = new JsonArray();
        foreach (var url in urls)
        {
            var semi = url.IndexOf(';');
            var comma = url.IndexOf(',');
            if (!url.StartsWith("data:", StringComparison.Ordinal) || semi < 5 || comma < semi)
                continue;
            arr.Add(new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = url[5..semi],
                ["data"] = url[(comma + 1)..]
            });
        }
        return arr;
    }

    private static JsonArray PiContextMessages(JsonArray? messages, string system)
    {
        var sent = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        if (messages is null)
            return sent;

        foreach (var node in messages)
        {
            if (node is not JsonObject m) continue;
            var r = m["role"]?.ToString() ?? "";
            var c = m["content"];
            if (r == "toolResult")
            {
                sent.Add(new JsonObject { ["role"] = "tool", ["content"] = PiText(c) });
            }
            else if (r == "assistant")
            {
                var sb = new StringBuilder();
                var tcArr = new JsonArray();
                if (c is JsonArray blocks)
                {
                    foreach (var bNode in blocks)
                    {
                        if (bNode is not JsonObject b) continue;
                        sb.Append(b["text"]?.ToString() ?? b["thinking"]?.ToString() ?? "");
                        if (b["type"]?.ToString() == "toolCall")
                            tcArr.Add(b.DeepClone());
                    }
                }
                var obj = new JsonObject { ["role"] = "assistant", ["content"] = sb.ToString() };
                if (tcArr.Count > 0)
                    obj["tool_calls"] = tcArr;
                sent.Add(obj);
            }
            else
            {
                var text = PiText(c);
                if (string.IsNullOrEmpty(text))
                    text = m["summary"]?.ToString() ?? "";
                sent.Add(new JsonObject { ["role"] = "user", ["content"] = text });
            }
        }
        return sent;
    }

    private static string? SaveCutReply(string folder, string text)
    {
        var kept = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (kept.Count == 0 || t != kept[^1].Trim() || t.Length == 0)
                kept.Add(line.TrimEnd('\r'));
        }
        try
        {
            var path = Path.Combine(PromptLoader.NotesDir(folder), $"cut-reply-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            PromptLoader.SaveText(path, "# A reply cut off before it acted: its reasoning so far\n\n" + string.Join("\n", kept).Trim() + "\n");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResumeNote(string why, string? saved)
    {
        var where = !string.IsNullOrEmpty(saved)
            ? $" What you had so far is saved in {saved}: read it and continue from it, do not plan again from the start."
            : "";
        return $"Your last reply {why}, so nothing was written and no tool ran.{where} Act now: keep thinking short and make tool " +
               "calls that write the files, one file or part per call, checking each result before the next.";
    }

    private static string? FindOnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var clean = dir.Trim('"');
            if (clean.Length == 0 || !Directory.Exists(clean)) continue;
            var direct = Path.Combine(clean, name);
            if (File.Exists(direct)) return direct;
            foreach (var ext in pathExt)
            {
                var cand = Path.Combine(clean, name + ext);
                if (File.Exists(cand)) return cand;
            }
        }
        return null;
    }
}

public static class ChatAndCodeWorkflow
{
    public const string SuggestPrompt =
        "Write the message the user is most likely to send next: a few words to one sentence, in the user's own voice " +
        "(for example: Add unit tests for the cache class). Reply with that message only: no quotes, no explanation.";

    public const int SuggestMaxChars = 150;

    public const string VoiceNote =
        "\n\nSPOKEN CALL\nYou are in a spoken call: your reply is read aloud. Answer in a few natural spoken sentences, with no " +
        "markdown, lists, code or links; ask a short question back when it helps. When the user asks you to do something " +
        "(make or change a file, run something, look something up, hand work to a worker), you MUST first write one short " +
        "spoken sentence as plain text, before any tool call: confirm what you will do, or ask the question you need " +
        "answered (then stop and wait for the answer). Only after that sentence make the tool calls; when they are done, " +
        "say in a sentence what you did and where. Never read code or a file's contents aloud.";

    public const string TurnReviewBrief =
        "Check the lead's work on the user's latest request in a Code conversation. CONTEXT holds the request, the " +
        "lead's reply and the file changes this turn made. Read the files involved and run the checks where there " +
        "are any; judge whether the request is done correctly, not style. With no file changes, judge the reply " +
        "itself (is it correct and does it answer the request). Begin your final report with the line " +
        "VERDICT: PASS or VERDICT: FAIL, then the defects (file and evidence for each) or, on PASS, what you checked.";

    public const int TurnReviewFixes = 2;

    public const string ReviewBrief =
        "Check one PROJECT.md item the lead says is finished, before it is recorded as done. CONTEXT holds the item, " +
        "the lead's outcome, PROJECT.md and the file changes since this run started or the last recorded item. After a " +
        "resume the diff can be empty or partial because the work predates this run: then judge from the files " +
        "themselves, never FAIL just for 'no changes'. Read the files involved and " +
        "run the checks; judge the item against PROJECT.md and the outcome, not style. Begin your final report with the " +
        "line VERDICT: PASS or VERDICT: FAIL, then the defects (file and evidence for each) or, on PASS, what you checked.";

    public const string LeadNudge =
        "Keep working through PROJECT.md with the tools. Record each verified item with record_progress, and call " +
        "finish(summary) when the completion criteria are met or nothing more can be done.";

    private static readonly Regex StartWordsRegex = new(
        @"(?<![\w-])[/$]?start-project(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PictureNotePrefixRegex = new(
        @"\A\[Your last picture: .*?\]\n\n",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MarkdownFenceRegex = new(
        @"\A```[\w-]*\n(.*?)\n?```\Z",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MarkdownInlineCharsRegex = new(@"[*_`#>]", RegexOptions.Compiled);

    public sealed class LeadSetupResult
    {
        public required List<JsonObject> Tools { get; init; }
        public required Dictionary<string, ToolHandler> Handlers { get; init; }
        public required string Note { get; init; }
        public required List<string> Skills { get; init; }
        public required DelegationService.DelegatorInstance Delegator { get; init; }
    }

    public static bool AskedToStart(JsonObject request)
    {
        if (request["messages"] is not JsonArray arr || arr.Count == 0)
            return false;
        if (arr[^1] is not JsonObject last || last["role"]?.ToString() != "user")
            return false;
        var text = PictureNotePrefixRegex.Replace(last["content"]?.ToString() ?? "", "");
        return StartWordsRegex.IsMatch(text);
    }

    public static string? SkillsRoot(JsonObject request, string? workflowRoot = null)
    {
        if (request["sandbox"] is not JsonObject sb)
            return null;
        var home = sb["home"]?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(home))
            return null;
        var parent = Path.GetDirectoryName(Path.GetFullPath(home));
        if (string.IsNullOrEmpty(parent))
            return null;
        var skills = Path.Combine(parent, "skills");
        if (!Directory.Exists(skills))
            return null;
        try
        {
            var info = new DirectoryInfo(skills);
            if (info.LinkTarget is not null)
                return null;
        }
        catch (IOException)
        {
            return null;
        }
        return WorkflowFilesHelper.OverlapsRoot(skills, workflowRoot) ? null : skills;
    }

    public static LeadSetupResult LeadSetup(
        JsonObject config,
        IReadOnlyList<FolderGrant> folders,
        JsonObject request,
        string role,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        int? delegations = null,
        bool readOnlyCommands = false,
        string? workflowRoot = null)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var skills = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request["skills"] is JsonArray reqSkills)
        {
            foreach (var item in reqSkills)
            {
                var p = item?.ToString() ?? "";
                skills.Add(p);
                if (Path.IsPathRooted(p) && File.Exists(Path.Combine(p, "SKILL.md")))
                    seenNames.Add(ImageAndExtras.SkillInfo(p).Name);
            }
        }

        foreach (var bundledName in new[] { "init-projMD", "start-project" })
        {
            var bundled = Path.Combine(root, "skills", bundledName);
            if (File.Exists(Path.Combine(bundled, "SKILL.md")) && !seenNames.Contains(ImageAndExtras.SkillInfo(bundled).Name))
            {
                skills.Add(bundled);
                seenNames.Add(ImageAndExtras.SkillInfo(bundled).Name);
            }
        }

        var extraReq = request.DeepClone().AsObject();
        var skillsJson = new JsonArray();
        foreach (var s in skills)
            skillsJson.Add(s);
        extraReq["skills"] = skillsJson;

        var (extraTools, extraHandlers, note) = ImageAndExtras.BuildRequestExtras(extraReq, sink);
        var skillsFolder = SkillsRoot(request, root);
        if (!string.IsNullOrEmpty(skillsFolder))
            note += $"\n\nSkills: {skillsFolder} (read-only; run a skill's scripts from there, copy any output into the project)";

        var (leadExtras, research) = DelegationService.WithResearch(extraHandlers);
        var handlers = new Dictionary<string, ToolHandler>(ProjectToolsAndChecks.CodeHandlers(folders), StringComparer.Ordinal);
        foreach (var kv in ProjectToolsAndChecks.CodeWriteHandlers(folders))
            handlers[kv.Key] = kv.Value;
        foreach (var kv in leadExtras)
            handlers[kv.Key] = kv.Value;

        handlers["todo"] = ToolSchema.SyncText(args =>
        {
            var lines = new List<string>();
            if (args["items"] is JsonArray itemsArr)
            {
                foreach (var it in itemsArr)
                    lines.Add(it?.ToString() ?? "");
            }
            else if (args["items"] is not null)
            {
                lines.Add(args["items"]!.ToString());
            }
            return "CHECKLIST\n" + string.Join("\n", lines);
        });

        var writeRunner = ProjectToolsAndChecks.CommandRunnerHandler(folders, request, bridge, sink, readOnly: false, workflowRoot: root);
        var readRunner = ProjectToolsAndChecks.CommandRunnerHandler(folders, request, bridge, sink, readOnly: true, workflowRoot: root);
        handlers["run_checks"] = async (_, ct) => await ProjectToolsAndChecks.RunChecksAsync(config, folders, writeRunner, sink, ct).ConfigureAwait(false);
        handlers["run_command"] = readOnlyCommands ? readRunner : writeRunner;

        var cap = delegations ?? (ConfigAndRoles.TryInt(config["max_delegations"]) ?? 6);
        var delegator = new DelegationService.DelegatorInstance(
            config,
            extraTools,
            extraHandlers,
            note,
            folders,
            cap,
            (role, "lead", ConfigAndRoles.DisplayName(config, role)),
            research,
            (writeRunner, readRunner),
            bridge,
            sink,
            root);
        handlers["delegate"] = delegator.Handler;

        var vision = !ImageAndExtras.VisionOff(config, role, workflowRoot: root);
        var tools = new List<JsonObject>(extraTools) { BrowserAndComputerTools.BrowserToolSchema };
        handlers["browser"] = BrowserAndComputerTools.CreateBrowserHandler(folders, request, vision, bridge);

        var apps = BrowserAndComputerTools.ComputerApps(request);
        if (apps.Count > 0)
        {
            tools.Add(BrowserAndComputerTools.ComputerToolSchema(apps));
            handlers["computer"] = BrowserAndComputerTools.CreateComputerHandler(vision, BrowserAndComputerTools.ComputerAsked(request), bridge);
        }

        var (imgTools, imgHandlers, imgNote) = BrowserAndComputerTools.CreateImageGenExtras(request, vision, bridge, () => LlamaManager.UnloadModels(sink));
        tools.AddRange(imgTools);
        note += imgNote;
        foreach (var kv in imgHandlers)
            handlers[kv.Key] = kv.Value;

        if (AskedToStart(request))
        {
            tools.Add(ProjectToolsAndChecks.StartProjectToolSchema);
            handlers["start_project"] = ToolSchema.SyncText(_ =>
            {
                if (!File.Exists(Path.Combine(folders[0].Path, "PROJECT.md")))
                    throw new WorkflowException("PROJECT.md is missing in the project root; write it first (init-projMD)");
                sink.Emit("code_start", new JsonObject());
                return "OK: the project run starts when this reply ends. Tell the user in a sentence or two and stop.";
            });
        }

        var validSkills = skills.Where(s => Path.IsPathRooted(s) && File.Exists(Path.Combine(s, "SKILL.md"))).ToList();
        return new LeadSetupResult
        {
            Tools = tools,
            Handlers = handlers,
            Note = note,
            Skills = validSkills,
            Delegator = delegator,
        };
    }

    public static async Task<string> ChatCallAsync(
        JsonObject config,
        string role,
        string stage,
        string system,
        List<EngineMessage> messages,
        List<JsonObject> tools,
        Dictionary<string, ToolHandler> handlers,
        string extrasNote,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        bool acceptSteers = true,
        string turnImageText = "",
        IReadOnlyList<string>? turnImageUrls = null,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, sink, workflowRoot);
        sink.Emit("chat_stage", new JsonObject
        {
            ["role"] = role,
            ["stage"] = stage,
            ["title"] = string.IsNullOrEmpty(client.Title) ? role : client.Title
        });

        if (tools.Count > 0)
        {
            return await AgentLoop.CodeLoopAsync(
                config,
                role,
                system + extrasNote,
                messages,
                tools,
                handlers,
                bridge,
                sink,
                acceptSteers: acceptSteers,
                turnImageText: turnImageText,
                turnImageUrls: turnImageUrls,
                workflowRoot: workflowRoot,
                ct: ct).ConfigureAwait(false);
        }

        var model = await LlamaManager.EnsureModelAsync(client, role, sink, ct).ConfigureAwait(false);
        var fullMessages = new List<EngineMessage> { new() { Role = "system", Content = system } };
        fullMessages.AddRange(ImageAndExtras.PlainPictures(messages));
        if (!string.IsNullOrEmpty(client.WorkingStatePath)
            && File.Exists(client.WorkingStatePath)
            && !fullMessages.Any(m => m.Content.Contains(WorkingMemoryStore.BlockStartMark, StringComparison.Ordinal)))
        {
            WorkingMemoryStore.RehydrateMessages(fullMessages, client.WorkingStatePath);
        }
        var reply = await client.CompleteAsync(
            model,
            fullMessages,
            sampling,
            tools: null,
            eventsEnabled: true,
            turnImageText: turnImageText,
            turnImageUrls: turnImageUrls,
            ct: ct).ConfigureAwait(false);
        return client.FinalReply(reply);
    }

    public static async Task<string> ChatTitleAsync(
        JsonObject config,
        string role,
        IReadOnlyList<EngineMessage> messages,
        string reply,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var question = messages.FirstOrDefault(m => m.Role == "user")?.Content ?? "";
        var qClip = question.Length > 2000 ? question[..2000] : question;
        var rClip = reply.Length > 1000 ? reply[..1000] : reply;
        var quietSink = new QuietEventsSink(sink);

        try
        {
            var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, quietSink, workflowRoot);
            var model = await LlamaManager.EnsureModelAsync(client, role, quietSink, ct).ConfigureAwait(false);
            var titleSampling = sampling.DeepClone().AsObject();
            titleSampling["max_tokens"] = 40;
            titleSampling["temperature"] = 0.3;
            titleSampling["enable_thinking"] = false;

            var msg = await client.CompleteAsync(
                model,
                [
                    new EngineMessage
                    {
                        Role = "system",
                        Content = "Write a short title (2 to 6 words) for this conversation, like a chat app's sidebar title. Reply with the title only: no quotes, no punctuation at the end, no explanation."
                    },
                    new EngineMessage
                    {
                        Role = "user",
                        Content = $"USER: {qClip}\n\nASSISTANT: {rClip}"
                    }
                ],
                titleSampling,
                tools: null,
                eventsEnabled: false,
                ct: ct).ConfigureAwait(false);

            var text = ReasoningUtils.AnswerText(msg.Content, msg.ReasoningContent);
            var line = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
            line = line.Trim().Trim('"', '\'', '*', '#', '`', ' ');
            if (line.StartsWith("Title:", StringComparison.Ordinal))
                line = line["Title:".Length..].Trim();
            if (line.Length > 60)
                line = line[..60];
            return line.TrimEnd(' ', '.', ':', ';', ',');
        }
        catch (Exception ex) when (ex is WorkflowException or IOException or JsonException or FormatException)
        {
            return "";
        }
    }

    public static async Task<string> ChatSuggestionAsync(
        JsonObject config,
        string role,
        string system,
        IReadOnlyList<EngineMessage> messages,
        IReadOnlyList<JsonObject> tools,
        string reply,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var prompt = new List<EngineMessage> { new() { Role = "system", Content = system } };
        prompt.AddRange(messages);
        prompt.Add(new EngineMessage { Role = "assistant", Content = reply });
        prompt.Add(new EngineMessage { Role = "user", Content = SuggestPrompt });

        var quietSink = new QuietEventsSink(sink);
        try
        {
            var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, quietSink, workflowRoot);
            var model = await LlamaManager.EnsureModelAsync(client, role, quietSink, ct).ConfigureAwait(false);
            var quiet = sampling.DeepClone().AsObject();
            quiet.Remove("reasoning_effort");
            quiet["max_tokens"] = 40;
            quiet["enable_thinking"] = false;

            JsonArray? toolsArr = null;
            if (tools.Count > 0)
            {
                toolsArr = new JsonArray();
                foreach (var t in tools)
                    toolsArr.Add(t.DeepClone());
            }

            var msg = await client.CompleteAsync(
                model,
                prompt,
                quiet,
                toolsArr,
                eventsEnabled: false,
                ct: ct).ConfigureAwait(false);
            var text = ReasoningUtils.AnswerText(msg.Content, msg.ReasoningContent);
            var line = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
            line = MarkdownInlineCharsRegex.Replace(line, "").Trim().TrimStart('-', '•', ' ').Trim()
                .Trim('"', '\'', '“', '”', '‘', '’').Trim();
            return line.Length <= SuggestMaxChars ? line : "";
        }
        catch (Exception ex) when (ex is WorkflowException or IOException or JsonException or FormatException)
        {
            return "";
        }
    }

    public static async Task<int> RunChatAsync(
        JsonObject config,
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var messages = ImageAndExtras.ChatMessages(request, picturesAsCalls: true);
        if (messages.Count == 0 || messages[^1].Role != "user")
            throw new WorkflowException("Chat request needs messages ending with a user message");

        var chatPrompt = PromptLoader.PromptText("chat.txt", root).Trim();
        var (tools, handlers, note) = ImageAndExtras.BuildRequestExtras(request, sink);
        var (pcTools, pcHandlers, pcNote) = BrowserAndComputerTools.ChatPcAccess(request, bridge, sink, root);
        var turnConfig = ConfigAndRoles.WithEffort(config, request);
        if (ReferenceEquals(turnConfig, config))
            turnConfig = config.DeepClone().AsObject();
        var role = request["worker"]?.ToString();
        if (string.IsNullOrWhiteSpace(role))
            role = "planner";
        var worker = ConfigAndRoles.ChatWorker(turnConfig, role);
        var title = ConfigAndRoles.DisplayName(turnConfig, role);

        var (leadExtras, research) = DelegationService.WithResearch(handlers);
        var pcFolders = BrowserAndComputerTools.ChatPcFolders(request, root);
        var chatFolder = pcFolders.Count > 0
            ? pcFolders[0].Path
            : (request["folders"] is JsonArray reqFolders && reqFolders.Count > 0 ? reqFolders[0]?["path"]?.ToString() : null);
        var workingStatePath = WorkingMemoryStore.ResolveStateFilePath(chatFolder, request["session"]?.ToString());
        if (!string.IsNullOrEmpty(workingStatePath))
            turnConfig["_working_state_path"] = workingStatePath;
        var delegator = new DelegationService.DelegatorInstance(
            turnConfig,
            tools,
            handlers,
            note,
            pcFolders.Count > 0 ? pcFolders : null,
            ProjectToolsAndChecks.ChatDelegations,
            (role, "answer", title),
            research,
            runners: null,
            bridge,
            sink,
            root);

        var combinedHandlers = new Dictionary<string, ToolHandler>(leadExtras, StringComparer.Ordinal)
        {
            ["delegate"] = delegator.Handler,
            ["browser"] = BrowserAndComputerTools.CreateBrowserHandler(pcFolders, request, !ImageAndExtras.VisionOff(turnConfig, role, workflowRoot: root), bridge)
        };
        var combinedTools = new List<JsonObject>(tools) { ProjectToolsAndChecks.DelegateToolSchema, BrowserAndComputerTools.BrowserToolSchema };
        var combinedNote = note;

        var apps = BrowserAndComputerTools.ComputerApps(request);
        if (apps.Count > 0)
        {
            combinedTools.Add(BrowserAndComputerTools.ComputerToolSchema(apps));
            combinedHandlers["computer"] = BrowserAndComputerTools.CreateComputerHandler(
                !ImageAndExtras.VisionOff(turnConfig, role, workflowRoot: root),
                BrowserAndComputerTools.ComputerAsked(request),
                bridge);
        }

        if (pcTools.Count > 0)
        {
            combinedTools.AddRange(pcTools);
            foreach (var kv in pcHandlers)
                combinedHandlers[kv.Key] = kv.Value;
            combinedNote += pcNote;
        }

        var (imgTools, imgHandlers, imgNote) = BrowserAndComputerTools.CreateImageGenExtras(
            request,
            !ImageAndExtras.VisionOff(turnConfig, role, workflowRoot: root),
            bridge,
            () => LlamaManager.UnloadModels(sink));
        combinedTools.AddRange(imgTools);
        foreach (var kv in imgHandlers)
            combinedHandlers[kv.Key] = kv.Value;
        combinedNote += imgNote;

        var roleBlock = ConfigAndRoles.RoleBlock(turnConfig, role, worker);
        if (string.IsNullOrEmpty(roleBlock))
        {
            var capRole = role.Length > 0 ? char.ToUpperInvariant(role[0]) + role[1..] : role;
            roleBlock = $"\n\n=== YOUR ROLE: {capRole} ===\n";
        }
        var system = chatPrompt + roleBlock;
        var voice = ToolSchema.Bool(request, "voice");
        if (voice)
            system += VoiceNote;

        if (CompactionService.CompactCommand(messages) is { } focus)
        {
            var compactedReply = await CompactionService.CompactNowAsync(turnConfig, role, messages, request, focus, sink, root, ct).ConfigureAwait(false);
            sink.Emit("chat_reply", new JsonObject { ["role"] = role, ["text"] = compactedReply });
            return 0;
        }

        var (preparedMsgs, turnImgText, turnImgUrls) = ImageAndExtras.PrepareTurnImages(turnConfig, role, messages, request, sink, root);
        var toolsArr = new JsonArray();
        foreach (var t in combinedTools)
            toolsArr.Add(t.DeepClone());

        preparedMsgs = await CompactionService.CompactConversationAsync(
            turnConfig,
            [role],
            system + combinedNote,
            preparedMsgs,
            toolsArr,
            request,
            sink,
            workflowRoot: root,
            workingStatePath: workingStatePath,
            ct: ct).ConfigureAwait(false);

        var text = await ChatCallAsync(
            turnConfig,
            role,
            "answer",
            system,
            preparedMsgs,
            combinedTools,
            combinedHandlers,
            combinedNote,
            bridge,
            sink,
            acceptSteers: true,
            turnImageText: turnImgText,
            turnImageUrls: turnImgUrls,
            workflowRoot: root,
            ct: ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(text))
            throw new WorkflowException("The model returned an empty reply");

        sink.Emit("chat_reply", new JsonObject { ["role"] = role, ["text"] = text });

        if (ToolSchema.Bool(request, "title"))
        {
            var generatedTitle = await ChatTitleAsync(config, role, preparedMsgs, text, sink, root, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(generatedTitle))
                sink.Emit("chat_title", new JsonObject { ["text"] = generatedTitle });
        }

        if (ToolSchema.Bool(request, "suggest") && !voice)
        {
            sink.Emit("suggesting", new JsonObject());
            var line = await ChatSuggestionAsync(config, role, system + combinedNote, preparedMsgs, combinedTools, text, sink, root, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(line))
                sink.Emit("suggestion", new JsonObject { ["text"] = line });
        }

        return 0;
    }

    public static async Task<string> WriteProjectAsync(
        JsonObject config,
        string role,
        IReadOnlyList<FolderGrant> folders,
        IReadOnlyList<EngineMessage> messages,
        string notes,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var target = Path.Combine(folders[0].Path, "PROJECT.md");
        var current = PromptLoader.LoadText(target).Trim();
        var convo = string.Join("\n\n", messages.Select(m => $"{m.Role.ToUpperInvariant()}: {m.Content}"));
        var template = PromptLoader.LoadText(Path.Combine(root, "PROJECT.md")).Trim();
        var user = $"TEMPLATE\n{template}\n\n" +
                   (!string.IsNullOrEmpty(convo) ? $"CONVERSATION\n{convo}\n\n" : "") +
                   $"NOTES\n{(string.IsNullOrWhiteSpace(notes) ? "(none)" : notes.Trim())}" +
                   (!string.IsNullOrEmpty(current) ? $"\n\nCURRENT PROJECT.md\n{current}" : "");
        var system = $"{PromptLoader.PromptText("project_writer.txt", root).Trim()}\n\n{WorkflowFilesHelper.FoldersContext(folders)}";

        var text = await AgentLoop.CodeLoopAsync(
            config,
            role,
            system,
            [new EngineMessage { Role = "user", Content = user }],
            ProjectToolsAndChecks.CodeTools.Take(3).ToList(),
            ProjectToolsAndChecks.CodeHandlers(folders),
            bridge,
            sink,
            workflowRoot: root,
            ct: ct).ConfigureAwait(false);

        var fenced = MarkdownFenceRegex.Match(text.Trim());
        text = fenced.Success ? fenced.Groups[1].Value.Trim() : text.Trim();
        if (!Regex.IsMatch(text, @"^## ", RegexOptions.Multiline))
            throw new WorkflowException($"{ConfigAndRoles.DisplayName(config, role)} did not return a PROJECT.md (empty or no '## ' heading); nothing was written");

        if (File.Exists(target))
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var n = 1;
            string backup;
            while (File.Exists(backup = Path.Combine(folders[0].Path, $"PROJECT.backup-{stamp}{(n == 1 ? "" : $"-{n}")}.md")))
                n++;
            File.Copy(target, backup);
        }

        PromptLoader.SaveText(target, text);
        sink.Emit("code_project", new JsonObject { ["role"] = role, ["path"] = target });
        return target;
    }

    public static async Task<string> LeadLoopAsync(
        JsonObject config,
        IReadOnlyList<FolderGrant> folders,
        List<EngineMessage> messages,
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string role = "planner",
        string turnImageText = "",
        IReadOnlyList<string>? turnImageUrls = null,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var setup = LeadSetup(config, folders, request, role, bridge, sink, workflowRoot: root);
        var system = $"{PromptLoader.PromptText("lead.txt", root).Trim()}{setup.Note}\n\n{WorkflowFilesHelper.FoldersContext(folders)}";
        var tools = new List<JsonObject>(ProjectToolsAndChecks.CodeTools)
        {
            ProjectToolsAndChecks.TodoToolSchema,
            ProjectToolsAndChecks.ChecksToolSchema,
            ProjectToolsAndChecks.RunCommandToolSchema,
            ProjectToolsAndChecks.DelegateToolSchema,
        };
        tools.AddRange(setup.Tools);

        var toolsArr = new JsonArray();
        foreach (var t in tools)
            toolsArr.Add(t.DeepClone());

        var compacted = await CompactionService.CompactConversationAsync(
            config,
            [role],
            system,
            messages,
            toolsArr,
            request,
            sink,
            workflowRoot: root,
            ct: ct).ConfigureAwait(false);

        sink.Emit("chat_stage", new JsonObject
        {
            ["role"] = role,
            ["stage"] = "lead",
            ["title"] = ConfigAndRoles.DisplayName(config, role)
        });

        return await AgentLoop.CodeLoopAsync(
            config,
            role,
            system,
            compacted,
            tools,
            setup.Handlers,
            bridge,
            sink,
            acceptSteers: true,
            turnImageText: turnImageText,
            turnImageUrls: turnImageUrls,
            workflowRoot: root,
            ct: ct).ConfigureAwait(false);
    }

    public static async Task<string> ReviewedTurnAsync(
        JsonObject config,
        IReadOnlyList<FolderGrant> folders,
        List<EngineMessage> messages,
        JsonObject request,
        string role,
        Func<List<EngineMessage>, Task<string>> leadAsync,
        string text,
        IReadOnlyDictionary<string, string?> before,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var setup = LeadSetup(config, folders, request, role, bridge, sink, workflowRoot: root);
        var asked = messages.Count > 0 ? messages[^1].Content : "";
        var steered = bridge.Steered.ToList();

        for (var round = 1; round <= TurnReviewFixes + 1; round++)
        {
            var diff = WorkflowFilesHelper.MakeDiff(before, WorkflowFilesHelper.ProjectTexts(folders));
            var steerSection = string.Concat(steered.Select(m =>
                $"USER'S LATER MESSAGE (sent while the lead worked)\n{ContextAndHistory.Clip(m.Content, 6000)}\n\n"));
            var ctx = $"USER'S REQUEST\n{ContextAndHistory.Clip(asked, 6000)}\n\n{steerSection}" +
                      $"LEAD'S REPLY\n{ContextAndHistory.Clip(text, 6000)}\n\n" +
                      $"CHANGES THIS TURN\n{ContextAndHistory.Clip(diff, WorkflowFilesHelper.ReviewDiffLimit)}";

            var report = await setup.Delegator.UncountedAsync("reviewer", TurnReviewBrief, ctx, ct).ConfigureAwait(false);
            var verdicts = WorkflowFilesHelper.ReviewVerdictRegex.Matches(report)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal);
            var verdict = verdicts.Count == 1 ? verdicts.First() : "";

            sink.Emit("verdict", new JsonObject
            {
                ["role"] = "reviewer",
                ["id"] = "turn",
                ["verdict"] = string.IsNullOrEmpty(verdict) ? "FAIL" : verdict,
                ["round"] = round
            });

            var withoutVerdict = WorkflowFilesHelper.ReviewVerdictRegex.Replace(report, "", 1);
            var cleaned = string.Join(' ', withoutVerdict.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .TrimStart(' ', '*', ':', '.', '-');
            var summary = ContextAndHistory.Clip(cleaned, 600);

            if (verdict == "PASS")
                return $"{text.TrimEnd()}\n\n**Review: PASS.** {summary}".TrimEnd();
            if (round > TurnReviewFixes)
                return $"{text.TrimEnd()}\n\n**Review: FAIL** after {TurnReviewFixes} fix rounds. {summary}".TrimEnd();

            var why = string.IsNullOrEmpty(verdict)
                ? "gave no readable verdict, which counts as FAIL"
                : "failed your work";

            var nextMsgs = new List<EngineMessage>(messages);
            nextMsgs.AddRange(steered);
            nextMsgs.Add(new EngineMessage { Role = "assistant", Content = text });
            nextMsgs.Add(new EngineMessage
            {
                Role = "user",
                Content = $"The reviewer {why}. Fix the problems it reports, verify, and reply with what you changed.\n\nREVIEW\n{report}"
            });

            var nextText = await leadAsync(nextMsgs).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(nextText))
                text = nextText;
            if (bridge.Steered.Count > steered.Count)
                steered.AddRange(bridge.Steered.Skip(steered.Count));
        }
        return text;
    }

    public static async Task<int> RunCodeAsync(
        JsonObject config,
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var action = request["action"]?.ToString() ?? "";
        if (action is not ("chat" or "write_project"))
            throw new WorkflowException($"Unknown code action '{action}'");

        var isPi = request["engine"]?.ToString() == "pi";
        var messages = ImageAndExtras.ChatMessages(request, picturesAsCalls: !isPi);
        if (action == "chat" && (messages.Count == 0 || messages[^1].Role != "user"))
            throw new WorkflowException("Code request needs messages ending with a user message");

        var role = request["worker"]?.ToString();
        if (string.IsNullOrWhiteSpace(role))
            role = "planner";
        if (action == "chat" && !ConfigAndRoles.BuiltInRoles.Contains(role) &&
            ConfigAndRoles.CustomWorkers(config).All(w => w["id"]?.ToString() != role))
        {
            role = "planner";
        }
        ConfigAndRoles.ChatWorker(config, role);

        var folders = CodeTools.WithSuperAccess(
            WorkflowFilesHelper.RequestFolders(request["folders"], root),
            request["sandbox"]?["super_access"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb,
            root);

        var turnConfig = ConfigAndRoles.WithEffort(config, request);
        if (ReferenceEquals(turnConfig, config))
            turnConfig = config.DeepClone().AsObject();
        var workingStatePath = WorkingMemoryStore.ResolveStateFilePath(folders[0].Path, request["session"]?.ToString());
        if (!string.IsNullOrEmpty(workingStatePath))
            turnConfig["_working_state_path"] = workingStatePath;
        var plainConfig = config;

        if (action == "write_project")
        {
            var target = await WriteProjectAsync(turnConfig, role, folders, messages, "", bridge, sink, root, ct).ConfigureAwait(false);
            var lines = PromptLoader.LoadText(target).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var goal = lines.FirstOrDefault(l => !l.StartsWith('#')) ?? (lines.Count > 0 ? lines[0].TrimStart('#', ' ') : "PROJECT.md");
            sink.Emit("code_reply", new JsonObject { ["role"] = role, ["text"] = $"PROJECT.md written: {goal}" });
            return 0;
        }

        if (CompactionService.CompactCommand(messages) is { } focus &&
            !(isPi && File.Exists(PiEngine.PiSeededPath(request))))
        {
            var compacted = await CompactionService.CompactNowAsync(turnConfig, role, messages, request, focus, sink, root, ct).ConfigureAwait(false);
            sink.Emit("code_reply", new JsonObject { ["role"] = role, ["text"] = compacted });
            return 0;
        }

        var (preparedMsgs, turnImgText, turnImgUrls) = ImageAndExtras.PrepareTurnImages(turnConfig, role, messages, request, sink, root);
        var wantReview = ToolSchema.Bool(request, "review");
        var before = wantReview ? WorkflowFilesHelper.ProjectTexts(folders) : [];
        bridge.Steered.Clear();
        bridge.PictureReply = "";

        var thinkingFile = new ThinkingFile(folders[0].Path, role);
        var wrappedSink = new ThinkingSinkWrapper(sink, thinkingFile);

        Task<string> RunLeadAsync(List<EngineMessage> msgs) => isPi
            ? PiEngine.PiLeadTurnAsync(turnConfig, folders, msgs, request, bridge, wrappedSink, role, turnImgUrls, root, ct)
            : LeadLoopAsync(turnConfig, folders, msgs, request, bridge, wrappedSink, role, turnImgText, turnImgUrls, root, ct);

        var text = await RunLeadAsync(preparedMsgs).ConfigureAwait(false);
        if (string.IsNullOrEmpty(text))
            throw new WorkflowException("The model returned an empty reply");

        if (wantReview &&
            !(bridge.PictureReply.Length > 0 && text == bridge.PictureReply && DictionariesEqual(before, WorkflowFilesHelper.ProjectTexts(folders))))
        {
            text = await ReviewedTurnAsync(
                turnConfig,
                folders,
                preparedMsgs,
                request,
                role,
                RunLeadAsync,
                text,
                before,
                bridge,
                wrappedSink,
                root,
                ct).ConfigureAwait(false);
        }

        sink.Emit("code_reply", new JsonObject { ["role"] = role, ["text"] = text });
        if (ToolSchema.Bool(request, "title"))
        {
            var title = await ChatTitleAsync(plainConfig, "planner", preparedMsgs, text, sink, root, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(title))
                sink.Emit("chat_title", new JsonObject { ["text"] = title });
        }
        return 0;
    }

    public static async Task<int> RunLeadProjectAsync(
        JsonObject config,
        string projectRoot,
        bool once,
        JsonObject? request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var root = WorkflowFilesHelper.ResolveWorkflowRoot(workflowRoot);
        var projFull = Path.GetFullPath(projectRoot);
        if (WorkflowFilesHelper.OverlapsRoot(projFull, root))
        {
            throw new WorkflowException(
                $"The project overlaps the Agent Orchestrator folder ({root}); the lead project run needs another --project");
        }

        var req = request ?? new JsonObject();
        var rawFolders = new JsonArray { new JsonObject { ["path"] = projFull, ["access"] = "write" } };
        if (req["folders"] is JsonArray extraArr)
        {
            for (var i = 1; i < extraArr.Count; i++)
                rawFolders.Add(extraArr[i]?.DeepClone());
        }

        var folders = CodeTools.WithSuperAccess(
            WorkflowFilesHelper.RequestFolders(rawFolders, root),
            req["sandbox"]?["super_access"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb,
            root);

        var turnConfig = ConfigAndRoles.WithEffort(config, req);
        if (ReferenceEquals(turnConfig, config))
            turnConfig = config.DeepClone().AsObject();
        var workingStatePath = WorkingMemoryStore.ResolveStateFilePath(projFull, req["session"]?.ToString());
        if (!string.IsNullOrEmpty(workingStatePath))
            turnConfig["_working_state_path"] = workingStatePath;
        var title = ConfigAndRoles.DisplayName(turnConfig, "planner");
        var statePath = Path.Combine(projFull, "STATE.md");
        var rawWorkflow = req["workflow"]?.ToString();
        var workflow = rawWorkflow is "dual" or "tri" or "solo" ? rawWorkflow : "dual";

        Dictionary<string, byte[]?> SnapshotRecords()
        {
            var dict = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            foreach (var name in new[] { "STATE.md", WorkflowConstants.HandoffFile })
            {
                var p = Path.Combine(projFull, name);
                dict[name] = File.Exists(p) ? File.ReadAllBytes(p) : null;
            }
            return dict;
        }

        var finished = false;
        var progressCount = 0;
        var lastFiles = WorkflowFilesHelper.ProjectTexts(folders);
        var roundsByItem = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastRecords = SnapshotRecords();

        var steps = ConfigAndRoles.TryInt(turnConfig["max_lead_steps"]) ?? 200;
        var setup = LeadSetup(turnConfig, folders, req, "planner", bridge, sink, delegations: steps, readOnlyCommands: workflow == "tri", workflowRoot: root);
        var origDelegate = setup.Handlers["delegate"];
        var origCommand = setup.Handlers["run_command"];
        var origChecks = setup.Handlers["run_checks"];

        setup.Handlers["record_progress"] = async (args, innerCt) =>
        {
            var rawItem = ToolSchema.Str(args, "item");
            var outcome = ToolSchema.Str(args, "outcome");
            var name = string.Join(' ', rawItem.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrEmpty(name))
                throw new WorkflowException("item is empty");

            var rounds = roundsByItem.GetValueOrDefault(name) + 1;
            roundsByItem[name] = rounds;
            var now = WorkflowFilesHelper.ProjectTexts(folders);

            if (workflow == "solo")
            {
                progressCount++;
                var res = WorkflowFilesHelper.RecordProgress(projFull, name, outcome, sink);
                lastFiles = now;
                lastRecords = SnapshotRecords();
                return res;
            }

            var checks = (await origChecks(new JsonObject(), innerCt).ConfigureAwait(false)).Text;
            if (WorkflowFilesHelper.CheckFailedRegex.IsMatch(checks))
                return $"NOT RECORDED: the automated checks failed. Fix them, verify, and call record_progress again.\n\n{checks}";

            var skipLines = ConfigAndRoles.TryInt(turnConfig["review_skip_lines"]) ?? WorkflowFilesHelper.ReviewSkipLines;
            if (WorkflowFilesHelper.SmallChange(lastFiles, now, skipLines))
            {
                sink.Log($"[review] skipped for '{name}': checks clean, small change");
                progressCount++;
                var res = WorkflowFilesHelper.RecordProgress(projFull, name, $"{outcome} Review: skipped (checks clean, small change).", sink);
                lastFiles = now;
                lastRecords = SnapshotRecords();
                return res;
            }

            var diff = WorkflowFilesHelper.MakeDiff(lastFiles, now);
            var projectMd = ContextAndHistory.Clip(PromptLoader.LoadText(Path.Combine(projFull, "PROJECT.md")).Trim(), 6000);
            var ctx = $"ITEM\n{name}\n\nLEAD'S OUTCOME\n{outcome}\n\nPROJECT.md\n{projectMd}\n\n" +
                      $"CHANGES SINCE THIS RUN STARTED OR THE LAST RECORDED ITEM\n{ContextAndHistory.Clip(diff, WorkflowFilesHelper.ReviewDiffLimit)}";
            var report = await setup.Delegator.UncountedAsync("reviewer", ReviewBrief, ctx, innerCt).ConfigureAwait(false);

            var verdicts = WorkflowFilesHelper.ReviewVerdictRegex.Matches(report)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal);
            var verdict = verdicts.Count == 1 ? verdicts.First() : "";
            sink.Emit("verdict", new JsonObject
            {
                ["role"] = "reviewer",
                ["id"] = name,
                ["verdict"] = string.IsNullOrEmpty(verdict) ? "FAIL" : verdict,
                ["round"] = rounds
            });

            if (verdict != "PASS")
            {
                var why = !string.IsNullOrEmpty(verdict)
                    ? "failed the item"
                    : "gave no readable verdict (VERDICT: PASS or FAIL), which counts as FAIL";
                return $"NOT RECORDED: the reviewer {why}. Fix the problems it reports, verify, and call record_progress again.\n\nREVIEW\n{report}";
            }

            var withoutVerdict = WorkflowFilesHelper.ReviewVerdictRegex.Replace(report, "", 1);
            var summaryText = string.Join(' ', withoutVerdict.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .TrimStart(' ', '*', ':', '.', '-');
            var clippedSummary = ContextAndHistory.Clip(summaryText, 600);
            var finalOutcome = $"{outcome} Review: {(string.IsNullOrEmpty(clippedSummary) ? "PASS" : clippedSummary)}";
            var recorded = WorkflowFilesHelper.RecordProgress(projFull, name, finalOutcome, sink);
            progressCount++;
            lastFiles = WorkflowFilesHelper.ProjectTexts(folders);
            lastRecords = SnapshotRecords();
            return recorded;
        };

        setup.Handlers["finish"] = ToolSchema.SyncText(args =>
        {
            var rawSum = ToolSchema.Str(args, "summary");
            var summary = string.Join(' ', rawSum.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrEmpty(summary))
                summary = "Project goal complete";
            sink.Emit("task_end", new JsonObject { ["id"] = "finish", ["status"] = "passed" });
            WorkflowFilesHelper.RecordComplete(projFull, summary, sink);
            lastRecords = SnapshotRecords();
            sink.Log($"\nCOMPLETE: {summary}");
            finished = true;
            return "OK: the run ends now.";
        });

        setup.Handlers["delegate"] = async (args, innerCt) =>
        {
            var w = ToolSchema.Str(args, "worker");
            if (workflow == "solo" || (workflow == "dual" && w == "implementer"))
            {
                throw new WorkflowException(workflow == "dual"
                    ? "the implementer is not in this workflow (Lead + Reviewer); make the change yourself"
                    : "there are no workers in this workflow (Lead only); do the work yourself");
            }
            return await origDelegate(args, innerCt).ConfigureAwait(false);
        };

        setup.Handlers["run_command"] = async (args, innerCt) =>
        {
            ToolResult cmdRes;
            var changed = new List<string>();
            try
            {
                cmdRes = await origCommand(args, innerCt).ConfigureAwait(false);
            }
            finally
            {
                var now = SnapshotRecords();
                foreach (var (name, nowBytes) in now)
                {
                    var prevBytes = lastRecords.GetValueOrDefault(name);
                    var same = (nowBytes is null && prevBytes is null)
                               || (nowBytes is not null && prevBytes is not null && nowBytes.AsSpan().SequenceEqual(prevBytes));
                    if (!same)
                    {
                        changed.Add(name);
                        var p = Path.Combine(projFull, name);
                        if (prevBytes is null)
                        {
                            try { File.Delete(p); } catch (IOException) { }
                        }
                        else
                        {
                            File.WriteAllBytes(p, prevBytes);
                        }
                    }
                }
                if (changed.Count > 0)
                    sink.Log($"[workflow] restored protected record(s): {string.Join(", ", changed)}");
            }

            if (changed.Count > 0)
            {
                var note = $"\nNOTE: {string.Join(" and ", changed)} restored: the workflow records change only through record_progress.";
                return new ToolResult(cmdRes.Text + note, cmdRes.Images);
            }
            return cmdRes;
        };

        if (workflow == "tri")
        {
            setup.Handlers.Remove("write_file");
            setup.Handlers.Remove("replace_text");
        }

        var tools = new List<JsonObject>();
        tools.AddRange(workflow != "tri" ? ProjectToolsAndChecks.CodeTools : ProjectToolsAndChecks.CodeTools.Take(3));
        tools.Add(ProjectToolsAndChecks.TodoToolSchema);
        tools.Add(ProjectToolsAndChecks.ChecksToolSchema);
        tools.Add(ProjectToolsAndChecks.RunCommandToolSchema);
        if (workflow == "tri")
            tools.Add(ProjectToolsAndChecks.DelegateToolSchema);
        else if (workflow == "dual")
            tools.Add(ProjectToolsAndChecks.ReviewerDelegateToolSchema);
        tools.AddRange(setup.Tools);
        tools.Add(ProjectToolsAndChecks.ProgressToolSchema);
        tools.Add(ProjectToolsAndChecks.FinishToolSchema);

        var system = $"{PromptLoader.PromptText("lead_project.txt", root).Trim()}\n\n" +
                     $"{PromptLoader.PromptText($"lead_project_{workflow}.txt", root).Trim()}" +
                     $"{setup.Note}\n\n{WorkflowFilesHelper.FoldersContext(folders)}";
        var user = $"PROJECT.md\n{PromptLoader.LoadText(Path.Combine(projFull, "PROJECT.md")).Trim()}\n\n" +
                   "PROGRESS (STATE.md; every '## Done:' item is finished: do not redo it)\n" +
                   $"{(File.Exists(statePath) ? PromptLoader.LoadText(statePath).Trim() : "(none yet)")}\n\n" +
                   $"FILES (project root)\n{CodeTools.ListFiles(folders)}";

        sink.Emit("task_start", new JsonObject());
        sink.Emit("chat_stage", new JsonObject { ["role"] = "planner", ["stage"] = "lead", ["title"] = title });

        await AgentLoop.CodeLoopAsync(
            turnConfig,
            "planner",
            system,
            [new EngineMessage { Role = "user", Content = user }],
            tools,
            setup.Handlers,
            bridge,
            sink,
            capKey: "max_lead_steps",
            capDefault: 200,
            stop: () => finished || (once && progressCount > 0),
            nudge: () => $"{LeadNudge}\n\n{WorkflowFilesHelper.DoneItems(projFull)}",
            workflowRoot: root,
            ct: ct).ConfigureAwait(false);

        return 0;
    }

    private static bool DictionariesEqual(IReadOnlyDictionary<string, string?> a, IReadOnlyDictionary<string, string?> b)
    {
        if (a.Count != b.Count)
            return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
