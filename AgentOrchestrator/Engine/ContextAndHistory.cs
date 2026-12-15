using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed class ToolCallFunction
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "{}";
}

public sealed class ToolCallRecord
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "function";
    public ToolCallFunction Function { get; set; } = new();

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["type"] = Type,
        ["function"] = new JsonObject
        {
            ["name"] = Function.Name,
            ["arguments"] = Function.Arguments
        }
    };
}

public sealed class EngineMessage
{
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string? ReasoningContent { get; set; }
    public List<ToolCallRecord>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
    public List<string>? Images { get; set; }

    public EngineMessage Clone() => new()
    {
        Role = Role,
        Content = Content,
        ReasoningContent = ReasoningContent,
        ToolCalls = ToolCalls?.Select(tc => new ToolCallRecord
        {
            Id = tc.Id,
            Type = tc.Type,
            Function = new ToolCallFunction { Name = tc.Function.Name, Arguments = tc.Function.Arguments }
        }).ToList(),
        ToolCallId = ToolCallId,
        Images = Images is not null ? [.. Images] : null
    };

    public JsonObject ToApiJson(bool includeImagesAsParts = true)
    {
        var obj = new JsonObject { ["role"] = Role };
        if (includeImagesAsParts && Images is { Count: > 0 })
        {
            var parts = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = Content }
            };
            foreach (var url in Images)
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = url }
                });
            }
            obj["content"] = parts;
        }
        else
        {
            obj["content"] = Content;
        }

        if (!string.IsNullOrEmpty(ReasoningContent))
            obj["reasoning_content"] = ReasoningContent;
        if (ToolCalls is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var tc in ToolCalls)
                arr.Add(tc.ToJson());
            obj["tool_calls"] = arr;
        }
        if (!string.IsNullOrEmpty(ToolCallId))
            obj["tool_call_id"] = ToolCallId;
        return obj;
    }
}

public static class ContextAndHistory
{
    private static readonly Regex ContextNoteRegex = new(
        @"\n\n(SKILLS|WEB SEARCH|UTILITIES)\n.*?(?=\n\n|\Z)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TextToolResultNameRegex = new(
        @"^(\w+): ",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static int CompactLimit(int nCtx, int? maxTokens, double? compactRatio = null)
    {
        var ratio = WorkflowConstants.EffectiveCompactRatio(nCtx, compactRatio);
        var floor = Math.Min(maxTokens ?? WorkflowConstants.ReplyFloor, WorkflowConstants.ReplyFloor);
        return (int)Math.Min(ratio * nCtx, nCtx - floor);
    }

    public static string SummarySystem(string task, string? workflowRoot = null) =>
        PromptLoader.PromptText("compactor.txt", workflowRoot).Trim() + "\n\n" + task;

    public static int SummaryTokens(int room) =>
        Math.Min(1500, Math.Max(200, room / 8));

    public static string Clip(string text, int limit = 2000) =>
        text.Length <= limit ? text : text[..limit] + " ...[truncated]";

    public static string FitRender(string render, int room, int overhead)
    {
        var limit = Math.Max((int)(0.5 * room * 3.5) - overhead, 1000);
        if (render.Length <= limit)
            return render;
        var head = limit / 3;
        return render[..head] + "\n\n...[trimmed]...\n\n" + render[^(limit - head)..];
    }

    public static (int TextChars, int ImageCount) MeasureTextCharsAndImages(IReadOnlyList<EngineMessage> messages, JsonArray? tools = null)
    {
        var chars = tools is not null ? tools.ToJsonString().Length : 0;
        var images = 0;
        foreach (var m in messages)
        {
            chars += m.Content.Length;
            if (m.ToolCalls is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var tc in m.ToolCalls) arr.Add(tc.ToJson());
                chars += arr.ToJsonString().Length;
            }
            if (m.Images is { Count: > 0 })
                images += m.Images.Count;
        }
        return (chars, images);
    }

    public static int EstimateTokens(IReadOnlyList<EngineMessage> messages, JsonArray? tools = null) =>
        EstimateTokens(messages, tools, 3.5);

    public static int EstimateTokens(IReadOnlyList<EngineMessage> messages, JsonArray? tools, double charsPerToken)
    {
        var (textChars, images) = MeasureTextCharsAndImages(messages, tools);
        var cpt = double.IsFinite(charsPerToken) ? Math.Clamp(charsPerToken, 1.5, 4.5) : 3.5;
        return (int)(textChars / cpt) + images * WorkflowConstants.ImageTokens;
    }

    public static string RenderHistory(IReadOnlyList<EngineMessage> messages)
    {
        var parts = new List<string>();
        foreach (var m in messages)
        {
            var role = m.Role == "tool" ? "tool result" : m.Role;
            var content = m.Role == "assistant" ? ReasoningUtils.AnswerText(m.Content, m.ReasoningContent) : m.Content;
            if (content.Length > 0)
                parts.Add($"[{role}] {Clip(content)}");
            if (m.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in m.ToolCalls)
                    parts.Add($"[tool call] {tc.Function.Name} {Clip(tc.Function.Arguments)}");
            }
        }
        return string.Join("\n\n", parts);
    }

    public static string ToolCallNote(IReadOnlyList<EngineMessage> messages)
    {
        var calls = new List<string>();
        foreach (var m in messages)
        {
            if (m.ToolCalls is null) continue;
            foreach (var tc in m.ToolCalls)
            {
                var target = "";
                try
                {
                    if (JsonNode.Parse(string.IsNullOrWhiteSpace(tc.Function.Arguments) ? "{}" : tc.Function.Arguments) is JsonObject args)
                    {
                        foreach (var key in new[] { "path", "pattern" })
                        {
                            if (args[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                            {
                                target = s;
                                break;
                            }
                        }
                    }
                }
                catch (JsonException) { }
                calls.Add($"- {tc.Function.Name} {target}".TrimEnd());
            }
        }
        return "(No summary could be written.) Tool calls made in the compacted steps:\n" +
               (calls.Count > 0 ? string.Join("\n", calls) : "- none");
    }

    public static List<EngineMessage> WithSummary(IReadOnlyList<EngineMessage> messages, string summary)
    {
        if (string.IsNullOrEmpty(summary))
            return messages.Select(m => m.Clone()).ToList();

        var head = $"{WorkflowConstants.SummaryPrefix}{summary.Trim()}";
        var copy = messages.Select(m => m.Clone()).ToList();
        if (copy.Count > 0 && copy[0].Role == "user")
        {
            var sep = copy.Count == 1 ? "\n\nCurrent message:\n" : "\n\n---\n\n";
            copy[0].Content = $"{head}{sep}{copy[0].Content}";
            return copy;
        }
        copy.Insert(0, new EngineMessage { Role = "user", Content = head });
        return copy;
    }

    public static List<EngineMessage> SlimToolResults(IReadOnlyList<EngineMessage> messages, int? nCtx = null)
    {
        var rounds = new List<int>();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == "assistant")
                rounds.Add(i);
        }

        if (rounds.Count <= WorkflowConstants.KeepToolRounds ||
            (nCtx is int ctx && ctx > 0 && EstimateTokens(messages) <= WorkflowConstants.SlimAt * ctx))
            return messages.ToList();

        var keepFrom = rounds[^WorkflowConstants.KeepToolRounds];
        var calls = new Dictionary<string, ToolCallFunction>(StringComparer.Ordinal);
        for (var i = 0; i < keepFrom; i++)
        {
            if (messages[i].ToolCalls is not { Count: > 0 } tcs) continue;
            foreach (var tc in tcs)
                calls[tc.Id] = tc.Function;
        }

        var sent = new List<EngineMessage>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (i < keepFrom && m.Images is { Count: > 0 } && m.Content == WorkflowConstants.ShotNote)
            {
                var replaced = m.Clone();
                replaced.Images = null;
                replaced.Content = $"{m.Content} (the image is left out to save context; take it again if you need it)";
                sent.Add(replaced);
            }
            else if (i < keepFrom && m.Content.Length > WorkflowConstants.StubOver &&
                     (m.Role == "tool" || (m.Role == "user" && m.Content.StartsWith("TOOL RESULTS\n", StringComparison.Ordinal))))
            {
                string what;
                if (m.Role == "tool")
                {
                    calls.TryGetValue(m.ToolCallId ?? "", out var fn);
                    what = $"result of {fn?.Name ?? "a tool"} {Clip(fn?.Arguments ?? "", 200)}";
                }
                else
                {
                    var names = TextToolResultNameRegex.Matches(m.Content["TOOL RESULTS\n".Length..])
                        .Select(x => x.Groups[1].Value)
                        .Distinct()
                        .Take(5);
                    what = "tool results of " + string.Join(", ", names);
                }
                var lineCount = m.Content.Count(c => c == '\n') + 1;
                var replaced = m.Clone();
                replaced.Content = $"[older {what} ({m.Content.Length:N0} characters, {lineCount} lines) left out to save context; " +
                                   "call the tool again if you need it]";
                sent.Add(replaced);
            }
            else
            {
                sent.Add(m);
            }
        }
        return sent;
    }

    public static int SlimNotice(int? before, IReadOnlyList<EngineMessage> original, IReadOnlyList<EngineMessage> sent, string role, IWorkflowSink sink)
    {
        var stubbed = 0;
        for (var i = 0; i < Math.Min(original.Count, sent.Count); i++)
        {
            if (!ReferenceEquals(original[i], sent[i]))
                stubbed++;
        }
        if (stubbed > 0 && before == 0)
        {
            sink.Emit("slimmed", new JsonObject
            {
                ["role"] = role,
                ["results"] = stubbed,
                ["before"] = EstimateTokens(original),
                ["after"] = EstimateTokens(sent)
            });
        }
        return stubbed;
    }

    public static List<EngineMessage> WithPonytail(IReadOnlyList<EngineMessage> messages, bool eventsEnabled, string? ponytailLevel = null, string? workflowRoot = null)
    {
        if (!eventsEnabled)
            return messages.ToList();
        var block = PromptLoader.PonytailBlock(ponytailLevel, workflowRoot);
        if (string.IsNullOrEmpty(block))
            return messages.ToList();

        var copy = messages.Select(m => m.Clone()).ToList();
        if (copy.Count > 0 && copy[0].Role == "system")
        {
            copy[0].Content = copy[0].Content.TrimEnd() + block;
            return copy;
        }
        copy.Insert(0, new EngineMessage { Role = "system", Content = block.Trim() });
        return copy;
    }

    public static List<EngineMessage> WithImages(IReadOnlyList<EngineMessage> messages, string turnImageText, IReadOnlyList<string> turnImageUrls)
    {
        var list = messages.Select(m => m.Clone()).ToList();
        if (turnImageUrls.Count == 0)
            return list;

        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Role == "user" && list[i].Content.Contains(turnImageText, StringComparison.Ordinal))
            {
                list[i].Images = [.. (list[i].Images ?? []), .. turnImageUrls];
                return list;
            }
        }
        return list;
    }

    public static JsonObject ContextParts(JsonArray messagesJson, JsonArray? tools, int promptTokens)
    {
        var chars = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["system"] = 0,
            ["tools"] = tools is not null ? tools.ToJsonString().Length : 0,
            ["skills"] = 0,
            ["messages"] = 0,
            ["tool_results"] = 0,
        };

        foreach (var node in messagesJson)
        {
            if (node is not JsonObject m) continue;
            var contentStr = "";
            if (m["content"] is JsonArray arr)
            {
                var imgCount = 0;
                var sb = new System.Text.StringBuilder();
                foreach (var part in arr)
                {
                    if (part is not JsonObject p) continue;
                    sb.Append(p["text"]?.GetValue<string>() ?? "");
                    if (p["type"]?.GetValue<string>() == "image_url")
                        imgCount++;
                }
                contentStr = sb.ToString() + new string(' ', (int)(WorkflowConstants.ImageTokens * 3.5 * imgCount));
            }
            else
            {
                contentStr = m["content"]?.ToString() ?? "";
            }

            var role = m["role"]?.GetValue<string>() ?? "";
            if (role == "system")
            {
                foreach (Match note in ContextNoteRegex.Matches(contentStr))
                {
                    var bucket = note.Groups[1].Value == "SKILLS" ? "skills" : "tools";
                    chars[bucket] += note.Length;
                }
                chars["system"] += ContextNoteRegex.Replace(contentStr, "").Length;
            }
            else if (role == "tool" || contentStr.StartsWith("TOOL RESULTS\n", StringComparison.Ordinal))
            {
                chars["tool_results"] += contentStr.Length;
            }
            else
            {
                var tcLen = m["tool_calls"] is { } tc ? tc.ToJsonString().Length : 0;
                chars["messages"] += contentStr.Length + tcLen;
            }
        }

        var total = chars.Values.Sum();
        var parts = new JsonObject();
        var assigned = 0;
        foreach (var (key, val) in chars)
        {
            var share = total > 0 ? (int)((long)promptTokens * val / total) : 0;
            parts[key] = share;
            assigned += share;
        }
        parts["messages"] = parts["messages"]!.GetValue<int>() + (promptTokens - assigned);
        return parts;
    }
}
