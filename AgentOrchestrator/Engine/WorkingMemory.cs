using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed record WorkingStateSnapshot(
    string PinnedGoalAndConstraints,
    string CurrentSubtask,
    string FilesAndSymbols,
    string EditsMade,
    string ChecksAndResults,
    string NextStep);

public static class WorkingMemoryStore
{
    public const string StateFileName = WorkflowConstants.WorkingStateFile;
    public const string BlockStartMark = "[WORKING STATE ON DISK";
    public const string BlockEndMark = "[END WORKING STATE ON DISK]";
    private const int MaxStateReadChars = 6000;
    private const int MaxPinnedChars = 1800;

    private static readonly Regex BlockRegex = new(
        @"(\r?\n)*\[WORKING STATE ON DISK[^\]]*\][\s\S]*?\[END WORKING STATE ON DISK\](\r?\n)*",
        RegexOptions.Compiled);

    private static readonly Regex PinnedSectionRegex = new(
        @"^##\s+Pinned Goal & Constraints\s*\r?\n([\s\S]*?)(?=^##\s+|\z)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex InvalidFileCharsRegex = new(
        @"[^A-Za-z0-9._-]+",
        RegexOptions.Compiled);

    public static readonly JsonObject SaveWorkingStateToolSchema = ToolSchema.FunctionTool(
        "save_working_state",
        "Persist compact working memory to disk before context compaction so execution can continue accurately without re-reading everything.",
        new JsonObject
        {
            ["pinned_goal_and_constraints"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Original user goal, hard requirements, constraints, and key architectural decisions that must not be lost."
            },
            ["current_subtask"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "What is currently in progress right now."
            },
            ["files_and_symbols"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Exact file paths, class/method names, endpoints, line numbers, or config keys needed next."
            },
            ["edits_made"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Files and changes already applied and verified."
            },
            ["checks_and_results"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Commands/tests/checks run so far and their exact outcomes or remaining errors."
            },
            ["next_step"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "The exact immediate next action to perform after compaction."
            }
        },
        "pinned_goal_and_constraints", "current_subtask", "next_step");

    public static string? ResolveStateFilePath(string? workFolder, string? sessionId, string? dataRoot = null)
    {
        var folder = string.IsNullOrWhiteSpace(workFolder) ? "" : Path.GetFullPath(workFolder);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var isTempScratch = string.IsNullOrEmpty(folder)
            || folder.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || folder.Equals(tempRoot, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(folder).StartsWith("AgentOrchestrator-chat-", StringComparison.OrdinalIgnoreCase);

        if (!isTempScratch && Directory.Exists(folder))
            return Path.Combine(folder, StateFileName);

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var root = string.IsNullOrWhiteSpace(dataRoot) ? AppSettings.DataRoot : dataRoot;
            var safeSession = InvalidFileCharsRegex.Replace(sessionId.Trim(), "_");
            if (safeSession.Length > 80)
                safeSession = safeSession[..80];
            if (!string.IsNullOrEmpty(safeSession))
                return Path.Combine(root, "working_state", $"{safeSession}.md");
        }

        return !string.IsNullOrEmpty(folder) ? Path.Combine(folder, StateFileName) : null;
    }

    public static string ReadFullState(string? statePath)
    {
        if (string.IsNullOrWhiteSpace(statePath) || !File.Exists(statePath))
            return "";
        try
        {
            var text = File.ReadAllText(statePath, Encoding.UTF8).Trim();
            return text.Length <= MaxStateReadChars ? text : text[..MaxStateReadChars] + "\n...[working state clipped]";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static string ReadPinnedSection(string? statePath)
    {
        if (string.IsNullOrWhiteSpace(statePath) || !File.Exists(statePath))
            return "";
        try
        {
            var text = File.ReadAllText(statePath, Encoding.UTF8);
            var m = PinnedSectionRegex.Match(text);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static string StripRehydratedBlock(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return BlockRegex.Replace(text, "\n\n").Trim();
    }

    public static bool RehydrateMessages(List<EngineMessage> messages, string? statePath)
    {
        var state = ReadFullState(statePath);
        if (string.IsNullOrWhiteSpace(state))
            return false;

        var label = Path.GetFileName(statePath!);
        var block = $"{BlockStartMark} ({label}) — continue from this saved state without redoing finished work]\n" +
                    $"{state}\n" +
                    $"{BlockEndMark}";

        var firstUser = messages.FindIndex(m => m.Role == "user");
        if (firstUser < 0)
        {
            messages.Insert(0, new EngineMessage { Role = "user", Content = block });
            return true;
        }

        var updated = messages[firstUser].Clone();
        var cleaned = StripRehydratedBlock(updated.Content ?? "");
        updated.Content = string.IsNullOrWhiteSpace(cleaned)
            ? block
            : $"{cleaned}\n\n{block}";
        messages[firstUser] = updated;
        return true;
    }

    public static void SaveSnapshot(string statePath, WorkingStateSnapshot snap, string? fallbackGoal, IWorkflowSink? sink = null)
    {
        var dir = Path.GetDirectoryName(statePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var existingPinned = ReadPinnedSection(statePath);
        var incomingPinned = string.IsNullOrWhiteSpace(snap.PinnedGoalAndConstraints)
            ? (fallbackGoal ?? "").Trim()
            : snap.PinnedGoalAndConstraints.Trim();

        var mergedPinned = MergePinned(existingPinned, incomingPinned);

        static string SectionValue(string? val, string fallback = "(none)") =>
            string.IsNullOrWhiteSpace(val) ? fallback : val.Trim();

        var sb = new StringBuilder();
        sb.AppendLine("# Working State (Auto-Compaction Memory)");
        sb.AppendLine($"Updated: {DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        sb.AppendLine("## Pinned Goal & Constraints");
        sb.AppendLine(SectionValue(mergedPinned));
        sb.AppendLine();
        sb.AppendLine("## Current Subtask");
        sb.AppendLine(SectionValue(snap.CurrentSubtask));
        sb.AppendLine();
        sb.AppendLine("## Files & Symbols");
        sb.AppendLine(SectionValue(snap.FilesAndSymbols));
        sb.AppendLine();
        sb.AppendLine("## Edits Made");
        sb.AppendLine(SectionValue(snap.EditsMade));
        sb.AppendLine();
        sb.AppendLine("## Checks & Results");
        sb.AppendLine(SectionValue(snap.ChecksAndResults));
        sb.AppendLine();
        sb.AppendLine("## Next Step");
        sb.AppendLine(SectionValue(snap.NextStep));

        var payload = sb.ToString().TrimEnd() + "\n";
        var tmp = statePath + ".tmp";
        File.WriteAllText(tmp, payload, Encoding.UTF8);
        File.Move(tmp, statePath, overwrite: true);

        sink?.Log($"[memory] working state saved to {statePath} ({Encoding.UTF8.GetByteCount(payload):N0} B)");
        sink?.Emit("working_state_saved", new JsonObject
        {
            ["path"] = statePath,
            ["bytes"] = Encoding.UTF8.GetByteCount(payload)
        });
    }

    public static async Task<bool> FlushAsync(
        ApiClient client,
        string model,
        IReadOnlyList<EngineMessage> messages,
        JsonObject sampling,
        string statePath,
        string? taskGoal,
        IWorkflowSink sink,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(statePath) || messages.Count == 0)
            return false;

        var existingPinned = ReadPinnedSection(statePath);
        var existingState = ReadFullState(statePath);
        var goalText = string.IsNullOrWhiteSpace(taskGoal)
            ? (messages.FirstOrDefault(m => m.Role == "user")?.Content ?? "")
            : taskGoal;
        goalText = StripRehydratedBlock(goalText);
        if (goalText.Length > 1200)
            goalText = goalText[..1200] + "...";

        var tail = messages.Count > 28 ? messages.Skip(messages.Count - 28).ToList() : messages;
        var transcript = ContextAndHistory.RenderHistory(tail);
        if (transcript.Length > 14000)
            transcript = transcript[^14000..];

        var sys =
            "Context memory is about to be compacted. Preserve critical working state to disk BEFORE older turns are summarized.\n" +
            "Call `save_working_state` once with concise, exact facts: exact file paths, symbol names, edited files, test/command outcomes, " +
            "key user constraints, and the immediate next step. Keep pinned_goal_and_constraints faithful to the original goal.";

        var userSb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(existingPinned))
        {
            userSb.AppendLine("EXISTING PINNED GOAL & CONSTRAINTS (preserve this):");
            userSb.AppendLine(existingPinned);
            userSb.AppendLine();
        }
        else if (!string.IsNullOrWhiteSpace(goalText))
        {
            userSb.AppendLine("PRIMARY GOAL / INITIAL REQUEST:");
            userSb.AppendLine(goalText);
            userSb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(existingState))
        {
            userSb.AppendLine("PREVIOUS WORKING STATE ON DISK:");
            userSb.AppendLine(ContextAndHistory.Clip(existingState, 2000));
            userSb.AppendLine();
        }
        userSb.AppendLine("RECENT HISTORY TO DISTILL:");
        userSb.AppendLine(transcript);

        var flushPrompt = new List<EngineMessage>
        {
            new() { Role = "system", Content = sys },
            new() { Role = "user", Content = userSb.ToString() }
        };

        var quiet = sampling.DeepClone().AsObject();
        quiet.Remove("reasoning_effort");
        quiet["max_tokens"] = 900;
        quiet["enable_thinking"] = false;
        quiet["temperature"] = 0.1;

        var who = string.IsNullOrEmpty(client.Title) ? client.Role : client.Title;
        sink.Log($"[{(string.IsNullOrEmpty(who) ? "memory" : who)}] flushing key state to {Path.GetFileName(statePath)} before compaction...");

        WorkingStateSnapshot? parsed = null;
        try
        {
            var tools = new JsonArray { SaveWorkingStateToolSchema.DeepClone() };
            EngineMessage reply;
            try
            {
                reply = await client.CompleteAsync(
                    model,
                    flushPrompt,
                    quiet,
                    tools,
                    eventsEnabled: false,
                    allowAutoCompact: false,
                    ct: ct).ConfigureAwait(false);
            }
            catch (WorkflowException ex) when (ex.Message.Contains("\"param\":\"tools\"", StringComparison.Ordinal))
            {
                reply = await client.CompleteAsync(
                    model,
                    flushPrompt,
                    quiet,
                    tools: null,
                    eventsEnabled: false,
                    allowAutoCompact: false,
                    ct: ct).ConfigureAwait(false);
            }

            parsed = ParseFlushReply(reply);
        }
        catch (Exception ex) when (ex is WorkflowException or IOException or JsonException or FormatException)
        {
            sink.Log($"[memory] pre-compact flush fallback used: {ex.Message}");
        }

        parsed ??= BuildFallbackSnapshot(messages, goalText, existingState);
        try
        {
            SaveSnapshot(statePath, parsed, string.IsNullOrWhiteSpace(existingPinned) ? goalText : existingPinned, sink);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sink.Log($"[memory] failed to save {statePath}: {ex.Message}");
            return false;
        }
    }

    private static string MergePinned(string existing, string incoming)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return incoming.Length <= MaxPinnedChars ? incoming : incoming[..MaxPinnedChars];
        if (string.IsNullOrWhiteSpace(incoming))
            return existing.Length <= MaxPinnedChars ? existing : existing[..MaxPinnedChars];

        var seen = new HashSet<string>(
            existing.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var extra = new List<string>();
        foreach (var rawLine in incoming.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || seen.Contains(line))
                continue;
            if (existing.Contains(line, StringComparison.OrdinalIgnoreCase))
                continue;
            extra.Add(line);
            seen.Add(line);
        }

        var merged = extra.Count == 0
            ? existing
            : existing.TrimEnd() + "\n" + string.Join("\n", extra);
        return merged.Length <= MaxPinnedChars ? merged : merged[..MaxPinnedChars];
    }

    private static WorkingStateSnapshot? ParseFlushReply(EngineMessage reply)
    {
        if (reply.ToolCalls is { Count: > 0 } calls)
        {
            var call = calls.FirstOrDefault(c => c.Function.Name == "save_working_state") ?? calls[0];
            try
            {
                if (JsonNode.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments) is JsonObject args)
                {
                    return new WorkingStateSnapshot(
                        ToolSchema.Str(args, "pinned_goal_and_constraints"),
                        ToolSchema.Str(args, "current_subtask"),
                        ToolSchema.Str(args, "files_and_symbols"),
                        ToolSchema.Str(args, "edits_made"),
                        ToolSchema.Str(args, "checks_and_results"),
                        ToolSchema.Str(args, "next_step"));
                }
            }
            catch (JsonException) { }
        }

        var answer = ReasoningUtils.AnswerText(reply.Content, reply.ReasoningContent);
        if (string.IsNullOrWhiteSpace(answer))
            return null;

        try
        {
            var json = JsonExtractor.ExtractJson(answer);
            if (json.ContainsKey("pinned_goal_and_constraints") || json.ContainsKey("current_subtask") || json.ContainsKey("next_step"))
            {
                return new WorkingStateSnapshot(
                    ToolSchema.Str(json, "pinned_goal_and_constraints"),
                    ToolSchema.Str(json, "current_subtask"),
                    ToolSchema.Str(json, "files_and_symbols"),
                    ToolSchema.Str(json, "edits_made"),
                    ToolSchema.Str(json, "checks_and_results"),
                    ToolSchema.Str(json, "next_step"));
            }
        }
        catch (WorkflowException) { }

        var recovered = TextToolCallRecovery.Extract(answer, new HashSet<string>(StringComparer.Ordinal) { "save_working_state" });
        if (recovered.Count > 0)
        {
            try
            {
                if (JsonNode.Parse(recovered[0].Function.Arguments) is JsonObject args)
                {
                    return new WorkingStateSnapshot(
                        ToolSchema.Str(args, "pinned_goal_and_constraints"),
                        ToolSchema.Str(args, "current_subtask"),
                        ToolSchema.Str(args, "files_and_symbols"),
                        ToolSchema.Str(args, "edits_made"),
                        ToolSchema.Str(args, "checks_and_results"),
                        ToolSchema.Str(args, "next_step"));
                }
            }
            catch (JsonException) { }
        }

        return new WorkingStateSnapshot(
            "",
            ContextAndHistory.Clip(answer, 1200),
            "",
            "",
            "",
            "Continue from the recorded notes above.");
    }

    private static WorkingStateSnapshot BuildFallbackSnapshot(
        IReadOnlyList<EngineMessage> messages,
        string goalText,
        string existingState)
    {
        var toolSummary = ContextAndHistory.ToolCallNote(messages);
        var lastAssistant = messages.LastOrDefault(m => m.Role == "assistant");
        var lastText = lastAssistant is not null
            ? ContextAndHistory.Clip(ReasoningUtils.AnswerText(lastAssistant.Content, lastAssistant.ReasoningContent), 500)
            : "";
        return new WorkingStateSnapshot(
            goalText,
            string.IsNullOrWhiteSpace(lastText) ? "Resuming after automatic context compaction" : lastText,
            toolSummary,
            string.IsNullOrWhiteSpace(existingState) ? "" : "See previous working state",
            "",
            "Continue from the latest tool results and saved state.");
    }
}
