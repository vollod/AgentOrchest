using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public class WorkflowException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class IncompleteReplyException(string message) : WorkflowException(message);

public static class WorkflowConstants
{
    public const double CompactAt = 0.80;
    public const double CompactAtLargeWindow = 0.85;
    public const int ReplyFloor = 4096;
    public const int KeepToolRounds = 6;
    public const int StubOver = 600;
    public const double SlimAt = 0.5;
    public const int LoopSpan = 800;
    public const int ImageTokens = 2500;
    public const int DefaultWindow = 32768;

    public static double EffectiveCompactRatio(int nCtx, double? customRatio = null)
    {
        if (customRatio is double r && double.IsFinite(r) && r > 0)
            return Math.Clamp(r, 0.50, 0.95);
        return nCtx > DefaultWindow ? CompactAtLargeWindow : CompactAt;
    }

    public const string LoopNote = "\n\n(Stopped: the model kept repeating the same text.)";
    public const string ShotNote = "The screenshot the tool took:";
    public const string CompactMark = "\n\nSummary of the earlier steps:\n";
    public const string SummaryPrefix = "Earlier in this conversation (summary):\n";

    public const string CompactPrompt =
        "You compact an AI agent's working history so it can keep working without it. Summarize the steps below " +
        "for the agent itself, tersely, under these headings: Goal; Files read (and what mattered in them); " +
        "Changes made (file: what); Decisions; Errors; What remains. Reply with the summary only.";

    public const string ConversationPrompt =
        "Summarize the earlier part of a conversation between a user and an assistant, so the assistant can " +
        "continue it without the full text. Write tersely, under these headings: What the user asked for " +
        "(over time); What was answered or decided (one line per earlier reply; never reproduce long outputs " +
        "such as essays or code, only what they covered); User preferences and constraints; Open questions. " +
        "Reply with the summary only.";

    public static readonly HashSet<string> WorkflowFiles = new(StringComparer.Ordinal)
    {
        "PROJECT.md", "STATE.md", "TASK.md", "RESULT.md", "REVIEW.md", "ISSUES.md", "config.json"
    };

    public const string CheckpointFile = ".ao_checkpoint.json";
    public const string WorkingStateFile = ".ao_working_state.md";
    public const string HandoffFile = "HANDOFF.md";
    public const string ContractFile = "CONTRACT.md";

    public static readonly HashSet<string> AtomicFiles = new(WorkflowFiles, StringComparer.Ordinal)
    {
        HandoffFile, CheckpointFile, ContractFile
    };

    public static readonly HashSet<string> ProtectedFiles = new(
        AtomicFiles.Concat(AtomicFiles.Select(f => f + ".tmp")),
        StringComparer.Ordinal);

    public static readonly HashSet<string> LocalOnlyFields = new(StringComparer.Ordinal)
    {
        "top_k", "repetition_penalty", "min_p", "chat_template_kwargs", "enable_thinking"
    };
}

public interface IWorkflowSink
{
    void Emit(string eventName, JsonObject data);
    void Log(string line);
}

public sealed class NullWorkflowSink : IWorkflowSink
{
    public static readonly NullWorkflowSink Instance = new();
    public void Emit(string eventName, JsonObject data) { }
    public void Log(string line) { }
}

public sealed class CallbackWorkflowSink(Action<string, JsonObject> onEvent, Action<string>? onLog = null) : IWorkflowSink
{
    public void Emit(string eventName, JsonObject data) => onEvent(eventName, data);
    public void Log(string line) => onLog?.Invoke(line);
}

public static class PromptLoader
{
    public static string LoadText(string path) =>
        File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";

    public static void SaveText(string path, string text) =>
        File.WriteAllText(path, text.TrimEnd() + "\n", Encoding.UTF8);

    public static string PromptText(string name, string? workflowRoot = null)
    {
        var customDir = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_PROMPTS") ?? "";
        if (!string.IsNullOrEmpty(customDir))
        {
            var own = LoadText(Path.Combine(customDir, name));
            if (!string.IsNullOrWhiteSpace(own))
                return own;
        }
        var root = workflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory;
        return LoadText(Path.Combine(root, "prompts", name));
    }

    public static string NotesDir(string folder)
    {
        var dir = Path.Combine(folder, ".agent-orchestrator");
        Directory.CreateDirectory(dir);
        var gitignore = Path.Combine(dir, ".gitignore");
        if (!File.Exists(gitignore))
            SaveText(gitignore, "*\n");
        return dir;
    }

    public static string PonytailBlock(string? level = null, string? workflowRoot = null)
    {
        level ??= Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_PONYTAIL") ?? "";
        if (level is not ("lite" or "full" or "ultra"))
            return "";
        return $"\n\n=== PONYTAIL ({level}) ===\n" +
               PromptText("ponytail.txt", workflowRoot).Replace("{level}", level, StringComparison.Ordinal).Trim() + "\n";
    }
}

/// <summary>
/// Writes the lead's live reply to `.agent-orchestrator/thinking.md` at most every 2 seconds.
/// </summary>
public sealed class ThinkingFile(string folder, string role)
{
    private readonly StringBuilder _text = new();
    private bool _fresh;
    private DateTime _savedAt = DateTime.MinValue;

    public void OnEvent(string eventName, JsonObject data)
    {
        if (data["role"]?.GetValue<string>() != role)
            return;
        if (eventName == "done")
        {
            _fresh = true;
            Write();
        }
        else if (eventName == "delta" && data["kind"]?.GetValue<string>() is "thinking" or "text")
        {
            if (_fresh)
            {
                _text.Clear();
                _fresh = false;
            }
            _text.Append(data["text"]?.GetValue<string>() ?? "");
            if ((DateTime.UtcNow - _savedAt).TotalSeconds > 2)
                Write();
        }
    }

    public void Write()
    {
        var content = _text.ToString();
        if (string.IsNullOrWhiteSpace(content))
            return;
        try
        {
            var path = Path.Combine(PromptLoader.NotesDir(folder), "thinking.md");
            PromptLoader.SaveText(path, "# The lead's latest reply as it was written (thinking, then text)\n\n" + content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _savedAt = DateTime.UtcNow;
    }
}

/// <summary>
/// Splits streamed model content into ("thinking" | "text", chunk) pieces, handling inline &lt;think&gt;...&lt;/think&gt; blocks
/// and templates that open &lt;think&gt; in the generation prompt.
/// </summary>
public sealed class ThinkSplitter
{
    public const int AutoHold = 200;
    private string _buf = "";
    private bool _thinking;
    private bool _pending;
    private readonly bool _auto;

    public ThinkSplitter(bool? startThinking = false)
    {
        _thinking = startThinking == true;
        _pending = startThinking is not false;
        _auto = startThinking is null;
    }

    public List<(string Kind, string Text)> Feed(string text)
    {
        _buf += text;
        if (_pending)
        {
            var head = _buf.TrimStart();
            if (head.Length < "<think>".Length && "<think>".StartsWith(head, StringComparison.Ordinal))
                return [];

            if (head.StartsWith("<think>", StringComparison.Ordinal))
            {
                _buf = head["<think>".Length..];
                _thinking = true;
            }
            else if (_auto)
            {
                var close = head.IndexOf("</think>", StringComparison.Ordinal);
                var opened = head.IndexOf("<think>", StringComparison.Ordinal);
                if (close < 0 && opened < 0 && head.Length < AutoHold)
                    return [];
                _thinking = close >= 0 && (opened < 0 || close < opened);
            }
            _pending = false;
        }

        var result = new List<(string Kind, string Text)>();
        while (true)
        {
            var tag = _thinking ? "</think>" : "<think>";
            var kind = _thinking ? "thinking" : "text";
            var at = _buf.IndexOf(tag, StringComparison.Ordinal);
            if (at >= 0)
            {
                if (at > 0)
                    result.Add((kind, _buf[..at]));
                _buf = _buf[(at + tag.Length)..];
                _thinking = !_thinking;
                continue;
            }

            var keep = 0;
            var maxCheck = Math.Min(tag.Length - 1, _buf.Length);
            for (var k = maxCheck; k >= 1; k--)
            {
                if (tag.StartsWith(_buf[^k..], StringComparison.Ordinal))
                {
                    keep = k;
                    break;
                }
            }
            if (_buf.Length > keep)
                result.Add((kind, _buf[..(_buf.Length - keep)]));
            _buf = _buf[(_buf.Length - keep)..];
            return result;
        }
    }

    public List<(string Kind, string Text)> Flush()
    {
        var rest = _buf;
        _buf = "";
        return rest.Length > 0 ? [(_thinking ? "thinking" : "text", rest)] : [];
    }
}

public static partial class ReasoningUtils
{
    private static readonly Regex ClosedThinkRegex = new(@"<think>(.*?)</think>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex UnclosedPrefixThinkRegex = new(@"^(.*?)</think>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex UnterminatedThinkRegex = new(@"<think>.*\z", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AnyThinkTagRegex = new(@"</?think>", RegexOptions.Compiled);

    public static (string Thinking, string Answer) SplitReasoning(string? content, string? reasoningContent = null)
    {
        var text = content ?? "";
        var thinking = reasoningContent ?? "";
        var match = ClosedThinkRegex.Match(text);
        if (!match.Success && !text.Contains("<think>", StringComparison.Ordinal))
            match = UnclosedPrefixThinkRegex.Match(text);

        if (match.Success)
        {
            thinking = string.Join("\n", new[] { thinking, match.Groups[1].Value }.Where(p => !string.IsNullOrEmpty(p))).Trim();
            text = (text[..match.Index] + text[(match.Index + match.Length)..]).Trim();
        }
        return (thinking, text);
    }

    public static string AnswerText(string? content, string? reasoningContent = null)
    {
        var (_, split) = SplitReasoning(content, reasoningContent);
        var noClosed = ClosedThinkRegex.Replace(split, "");
        return UnterminatedThinkRegex.Replace(noClosed, "").Trim();
    }

    public static string ReplyText(string? content, string? reasoningContent = null)
    {
        var answer = AnswerText(content, reasoningContent);
        if (answer.Length > 0)
            return answer;
        var (thinking, rest) = SplitReasoning(content, reasoningContent);
        return AnyThinkTagRegex.Replace(thinking + "\n" + rest, "").Trim();
    }

    public static bool HasOutput(string? content, string? reasoningContent, bool hasToolCalls) =>
        hasToolCalls || AnswerText(content, reasoningContent).Length > 0;

    public static bool OpensThink(string template)
    {
        var idx = template.LastIndexOf("add_generation_prompt", StringComparison.Ordinal);
        return idx >= 0 && template[idx..].Contains("<think>", StringComparison.Ordinal);
    }

    public static bool Looping(string tail)
    {
        if (tail.Length < WorkflowConstants.LoopSpan)
            return false;
        for (var period = 1; period <= 32; period++)
        {
            if (tail.AsSpan(0, tail.Length - period).SequenceEqual(tail.AsSpan(period)))
                return true;
        }
        return false;
    }

    public static string CutNote(int? limit)
    {
        var size = limit is > 0 ? $" ({limit.Value:N0} tokens)" : "";
        return $"\n\n(Cut off at the output limit{size}. Say \"continue\" for the rest, or raise this model's Max tokens.)";
    }
}

public static class JsonExtractor
{
    public static (int End, string Fixed)? ScanObject(string text, int start)
    {
        var outChars = new List<char>(256);
        var depth = 0;
        char? quote = null;
        var i = start;

        while (i < text.Length)
        {
            var ch = text[i];
            if (quote is char q)
            {
                if (ch == '\\')
                {
                    outChars.Add(ch);
                    if (i + 1 < text.Length)
                        outChars.Add(text[i + 1]);
                    i += 2;
                    continue;
                }
                if (ch == q || (q != '"' && ch is '"' or '“' or '”'))
                {
                    quote = null;
                    ch = '"';
                }
                switch (ch)
                {
                    case '\n': outChars.Add('\\'); outChars.Add('n'); break;
                    case '\r': outChars.Add('\\'); outChars.Add('r'); break;
                    case '\t': outChars.Add('\\'); outChars.Add('t'); break;
                    default: outChars.Add(ch); break;
                }
            }
            else if (ch is '"' or '“' or '”')
            {
                quote = ch == '"' ? '"' : '”';
                outChars.Add('"');
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                var nl = text.IndexOf('\n', i);
                i = nl < 0 ? text.Length : nl;
                continue;
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                var endComment = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (endComment < 0)
                    return null;
                i = endComment + 2;
                continue;
            }
            else
            {
                if (ch is '}' or ']')
                {
                    while (outChars.Count > 0 && char.IsWhiteSpace(outChars[^1]))
                        outChars.RemoveAt(outChars.Count - 1);
                    if (outChars.Count > 0 && outChars[^1] == ',')
                        outChars.RemoveAt(outChars.Count - 1);
                }
                outChars.Add(ch);
                if (ch is '{' or '[') depth++;
                else if (ch is '}' or ']') depth--;
                if (depth == 0)
                    return (i + 1, new string(outChars.ToArray()));
            }
            i++;
        }
        return null;
    }

    public static JsonObject ExtractJson(string rawReply)
    {
        var text = ReasoningUtils.AnswerText(rawReply);
        var found = new List<JsonObject>();
        var lastError = "";
        var i = text.IndexOf('{');

        while (i >= 0)
        {
            var scanned = ScanObject(text, i);
            if (scanned is null)
                throw new IncompleteReplyException("Model did not return valid JSON: the reply ends inside an unfinished JSON object");
            var (end, fixedText) = scanned.Value;
            foreach (var candidate in new[] { text[i..end], fixedText })
            {
                try
                {
                    if (JsonNode.Parse(candidate) is JsonObject obj)
                    {
                        found.Add(obj);
                        break;
                    }
                }
                catch (JsonException ex)
                {
                    lastError = ex.Message;
                }
            }
            i = text.IndexOf('{', end);
        }

        if (found.Count > 0)
            return found[^1];
        if (string.IsNullOrEmpty(lastError))
            throw new IncompleteReplyException("Model did not return valid JSON: no JSON object in the reply");
        throw new WorkflowException($"Model did not return valid JSON: {lastError}");
    }
}

public static class PathGuards
{
    public static string SafeRelativePath(string raw, string projectRoot)
    {
        if (Path.IsPathRooted(raw))
            throw new WorkflowException($"Absolute path is not allowed: {raw}");
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var resolved = Path.GetFullPath(Path.Combine(rootFull, raw));
        var rootWithSep = rootFull + Path.DirectorySeparatorChar;
        if (!resolved.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            && !resolved.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new WorkflowException($"Path leaves project root: {raw}");
        return resolved;
    }

    public static string PathIsAllowed(string raw, IReadOnlyList<string> allowedPatterns, string projectRoot)
    {
        var full = SafeRelativePath(raw, projectRoot);
        var rootFull = Path.GetFullPath(projectRoot);
        var normalized = Path.GetRelativePath(rootFull, full).Replace('\\', '/');
        var parts = normalized.ToLowerInvariant().Split('/');
        if (parts.Contains("api_key.txt") || parts.Any(p => p.StartsWith('.')))
            throw new WorkflowException($"Path is outside this task's file scope: {raw}");
        if (WorkflowConstants.ProtectedFiles.Contains(normalized) || !allowedPatterns.Any(p => GlobMatch(normalized, p)))
            throw new WorkflowException($"Path is outside this task's file scope: {raw}");
        return full;
    }

    public static bool GlobMatch(string path, string pattern)
    {
        var regexPattern = "^" + Regex.Escape(pattern.Replace('\\', '/'))
            .Replace(@"\*", ".*")
            .Replace(@"\?", ".") + "$";
        return Regex.IsMatch(path, regexPattern, RegexOptions.IgnoreCase);
    }
}
