using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed record HubContract(
    bool RequiresJson,
    IReadOnlyList<string> JsonFields,
    IReadOnlyList<string> RequiredFences)
{
    public bool HasAnyConstraint => RequiresJson || RequiredFences.Count > 0;
}

public sealed record ParsedOpenAiRequest(
    IReadOnlyList<string> SystemPrompts,
    IReadOnlyList<EngineMessage> Messages,
    string LastUserText,
    bool HasImages);

public sealed record OpenAiChatResult(
    string Model,
    string Content,
    int PromptTokens,
    int CompletionTokens,
    IReadOnlyList<string> RolesExecuted);

/// <summary>
/// OpenAI-compatible multi-role orchestration, VLM routing, Hub contract preservation,
/// and VRAM unload coordination for desktop integrations (e.g. Universal 3D Hub).
/// </summary>
public static class OpenAiOrchestratorService
{
    public const string ModeAuto = "agent-orchestrator-auto";
    public const string ModeFast = "agent-orchestrator-fast";
    public const string ModeVision = "agent-orchestrator-vision";

    public static readonly string[] AllModes = [ModeAuto, ModeFast, ModeVision];

    private static readonly string[] HubJsonFieldNames =
        ["action", "targetTool", "scriptCode", "boneMappingSuggestions", "comment"];

    private static readonly string[] HubFenceNames =
        ["agent_tool", "python", "pymxs", "daz"];

    private static readonly Regex OuterFenceRegex = new(
        @"^\s*```(?:json)?\s*\r?\n([\s\S]*?)\r?\n```\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReviewPassPrefixRegex = new(
        @"^\s*(?:\*{0,2}Review:\s*(?:PASS|APPROVED)\.?\*{0,2}|VERDICT:\s*(?:PASS|APPROVED)|AO_REVIEW_PASS)\s*(?:\r?\n)*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReviewPassSuffixRegex = new(
        @"(?:\r?\n)+\s*(?:\*{0,2}Review:\s*(?:PASS|APPROVED)\.?\*{0,2}|VERDICT:\s*(?:PASS|APPROVED)|AO_REVIEW_PASS)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string? ResolveMode(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;
        return model.Trim().ToLowerInvariant() switch
        {
            ModeAuto or "auto" => ModeAuto,
            ModeFast or "fast" => ModeFast,
            ModeVision or "vision" => ModeVision,
            _ => null
        };
    }

    public static object BuildModelsPayload(
        JsonObject? config,
        IEnumerable<(string Role, string Title)>? cardRoles,
        IEnumerable<(string Id, string Name)>? imageModels)
    {
        var items = new List<object>
        {
            new
            {
                id = ModeAuto,
                @object = "model",
                owned_by = "agent-orchestrator",
                name = "Agent Orchestrator Auto (Planner -> Implementer -> Reviewer)",
                kind = "orchestrator"
            },
            new
            {
                id = ModeFast,
                @object = "model",
                owned_by = "agent-orchestrator",
                name = "Agent Orchestrator Fast (Implementer)",
                kind = "orchestrator"
            },
            new
            {
                id = ModeVision,
                @object = "model",
                owned_by = "agent-orchestrator",
                name = "Agent Orchestrator Vision (VLM)",
                kind = "orchestrator"
            }
        };

        var seenIds = new HashSet<string>(AllModes, StringComparer.OrdinalIgnoreCase);

        if (cardRoles is not null)
        {
            foreach (var (role, title) in cardRoles)
            {
                if (string.IsNullOrWhiteSpace(role) || !seenIds.Add(role))
                    continue;
                items.Add(new
                {
                    id = role,
                    @object = "model",
                    owned_by = "agent-orchestrator",
                    name = string.IsNullOrWhiteSpace(title) ? role : title,
                    kind = "chat"
                });
            }
        }
        else if (config is not null)
        {
            if (config["roles"] is JsonObject roles)
            {
                foreach (var kv in roles)
                {
                    if (!seenIds.Add(kv.Key))
                        continue;
                    items.Add(new
                    {
                        id = kv.Key,
                        @object = "model",
                        owned_by = "agent-orchestrator",
                        name = ConfigAndRoles.DisplayName(config, kv.Key),
                        kind = "chat"
                    });
                }
            }
            foreach (var w in ConfigAndRoles.CustomWorkers(config))
            {
                var id = w["id"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                    continue;
                items.Add(new
                {
                    id,
                    @object = "model",
                    owned_by = "agent-orchestrator",
                    name = w["title"]?.ToString() ?? id,
                    kind = "chat"
                });
            }
        }

        if (imageModels is not null)
        {
            foreach (var (id, name) in imageModels)
            {
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                    continue;
                items.Add(new
                {
                    id,
                    @object = "model",
                    owned_by = "agent-orchestrator",
                    name = string.IsNullOrWhiteSpace(name) ? id : name,
                    kind = "image"
                });
            }
        }

        return new { @object = "list", data = items };
    }

    public static bool IsAllowedImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        var trimmed = url.Trim();
        if (!trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return false;

        var comma = trimmed.IndexOf(',');
        if (comma <= 0)
            return false;
        var header = trimmed[..comma];
        if (!header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            return false;

        var media = header["data:".Length..^";base64".Length].ToLowerInvariant();
        if (media is not ("image/png" or "image/jpeg" or "image/jpg" or "image/webp" or "image/gif"))
            return false;

        var payload = trimmed.AsSpan(comma + 1);
        var seenBase64 = 0;
        for (var i = 0; i < payload.Length; i++)
        {
            var c = payload[i];
            if (char.IsWhiteSpace(c))
                continue;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '+' or '/' or '=')
            {
                seenBase64++;
                continue;
            }
            return false;
        }
        return seenBase64 > 0;
    }

    public static (string Text, List<string> Images) ExtractContentAndImages(JsonNode? contentNode)
    {
        if (contentNode is null)
            return ("", []);
        if (contentNode is JsonValue val)
            return (val.TryGetValue<string>(out var s) ? s : val.ToString(), []);
        if (contentNode is not JsonArray arr)
            return (contentNode.ToJsonString(WireJson), []);

        var textParts = new List<string>();
        var images = new List<string>();

        foreach (var part in arr)
        {
            if (part is JsonValue pv)
            {
                var text = pv.TryGetValue<string>(out var ps) ? ps : pv.ToString();
                if (!string.IsNullOrEmpty(text))
                    textParts.Add(text);
                continue;
            }
            if (part is not JsonObject obj)
                continue;

            var kind = obj["type"]?.ToString() ?? "";
            if (kind is "text" or "input_text" || (string.IsNullOrEmpty(kind) && obj["text"] is not null))
            {
                var t = obj["text"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : obj["text"]?.ToString() ?? "";
                if (!string.IsNullOrEmpty(t))
                    textParts.Add(t);
            }
            else if (kind is "image_url" or "input_image" || obj["image_url"] is not null)
            {
                var imgNode = obj["image_url"];
                var rawUrl = imgNode is JsonObject io
                    ? (io["url"] is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : io["url"]?.ToString())
                    : (imgNode is JsonValue iv && iv.TryGetValue<string>(out var isStr) ? isStr : imgNode?.ToString());

                if (rawUrl is null)
                    continue;
                if (!IsAllowedImageUrl(rawUrl))
                    throw new WorkflowException("Unsupported or unsafe image_url: only base64 data:image/(png|jpeg|webp|gif) URLs are allowed");
                images.Add(rawUrl.Trim());
            }
        }

        return (string.Join("\n", textParts), images);
    }

    public static ParsedOpenAiRequest ParseRequestMessages(JsonObject requestBody)
    {
        if (requestBody["messages"] is not JsonArray rawMessages || rawMessages.Count == 0)
            throw new WorkflowException("messages must be a non-empty array");

        var systemPrompts = new List<string>();
        var messages = new List<EngineMessage>();
        var lastUserText = "";
        var hasImages = false;

        foreach (var item in rawMessages)
        {
            if (item is not JsonObject msgObj)
                continue;

            var role = (msgObj["role"]?.ToString() ?? "user").Trim().ToLowerInvariant();
            var (text, images) = ExtractContentAndImages(msgObj["content"]);
            if (images.Count > 0)
                hasImages = true;

            if (role is "system" or "developer")
            {
                if (!string.IsNullOrWhiteSpace(text))
                    systemPrompts.Add(text.Trim());
                continue;
            }

            if (role is not ("user" or "assistant" or "tool"))
                role = "user";

            if (role == "user" && !string.IsNullOrWhiteSpace(text))
                lastUserText = text;

            List<ToolCallRecord>? toolCalls = null;
            if (msgObj["tool_calls"] is JsonArray tcArr && tcArr.Count > 0)
            {
                toolCalls = [];
                foreach (var tcNode in tcArr)
                {
                    if (tcNode is not JsonObject tcObj)
                        continue;
                    var fnObj = tcObj["function"] as JsonObject;
                    toolCalls.Add(new ToolCallRecord
                    {
                        Id = tcObj["id"]?.ToString() ?? "",
                        Type = tcObj["type"]?.ToString() ?? "function",
                        Function = new ToolCallFunction
                        {
                            Name = fnObj?["name"]?.ToString() ?? "",
                            Arguments = fnObj?["arguments"]?.ToString() ?? "{}"
                        }
                    });
                }
            }

            messages.Add(new EngineMessage
            {
                Role = role,
                Content = text,
                Images = images.Count > 0 ? images : null,
                ToolCalls = toolCalls,
                ToolCallId = msgObj["tool_call_id"]?.ToString()
            });
        }

        if (messages.Count == 0)
            throw new WorkflowException("messages contains no user or assistant turns");

        return new ParsedOpenAiRequest(systemPrompts, messages, lastUserText, hasImages);
    }

    public static HubContract AnalyzeContract(IReadOnlyList<string> systemPrompts, string userText = "")
    {
        var combined = string.Join("\n\n", systemPrompts.Append(userText));
        if (string.IsNullOrWhiteSpace(combined))
            return new HubContract(false, [], []);

        var lower = combined.ToLowerInvariant();
        var jsonFields = HubJsonFieldNames
            .Where(f => combined.Contains(f, StringComparison.Ordinal))
            .ToList();

        var forbidsFences =
            lower.Contains("no markdown fence", StringComparison.Ordinal) ||
            lower.Contains("no markdown", StringComparison.Ordinal) ||
            lower.Contains("without markdown", StringComparison.Ordinal) ||
            lower.Contains("без markdown", StringComparison.Ordinal) ||
            lower.Contains("без оберт", StringComparison.Ordinal) ||
            lower.Contains("без обёрт", StringComparison.Ordinal);

        var requiredFences = new List<string>();
        if (!forbidsFences)
        {
            foreach (var fence in HubFenceNames)
            {
                if (combined.Contains("```" + fence, StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(combined, $@"\b{Regex.Escape(fence)}\s*(?:block|code\s+block|fenced|блок)\b", RegexOptions.IgnoreCase))
                {
                    requiredFences.Add(fence);
                }
            }
        }

        var hasJsonInstruction =
            lower.Contains("strict json", StringComparison.Ordinal) ||
            lower.Contains("json only", StringComparison.Ordinal) ||
            lower.Contains("only valid json", StringComparison.Ordinal) ||
            lower.Contains("single valid json", StringComparison.Ordinal) ||
            lower.Contains("valid json", StringComparison.Ordinal) ||
            lower.Contains("return json", StringComparison.Ordinal) ||
            lower.Contains("respond with json", StringComparison.Ordinal) ||
            lower.Contains("output json", StringComparison.Ordinal) ||
            lower.Contains("строгий json", StringComparison.Ordinal) ||
            lower.Contains("только json", StringComparison.Ordinal) ||
            lower.Contains("формате json", StringComparison.Ordinal) ||
            jsonFields.Any(f => f is "targetTool" or "scriptCode" or "boneMappingSuggestions") ||
            (jsonFields.Contains("action") && jsonFields.Contains("comment"));

        return new HubContract(hasJsonInstruction && requiredFences.Count == 0, jsonFields, requiredFences);
    }

    public static string CleanFinalReply(string rawReply, HubContract contract, string? fallbackReply = null)
    {
        var text = ReasoningUtils.AnswerText(rawReply);
        if (string.IsNullOrWhiteSpace(text))
            text = ReasoningUtils.ReplyText(rawReply);

        text = StripReviewChatter(text);

        if (contract.RequiresJson)
        {
            if (TryExtractJsonString(text, out var json))
                return json;
            if (!string.IsNullOrWhiteSpace(fallbackReply))
            {
                var cleanFallback = StripReviewChatter(ReasoningUtils.AnswerText(fallbackReply));
                if (TryExtractJsonString(cleanFallback, out var fallbackJson))
                    return fallbackJson;
            }
        }

        return text.Trim();
    }

    private static string StripReviewChatter(string text)
    {
        var cleaned = ReviewPassPrefixRegex.Replace(text.Trim(), "");
        cleaned = ReviewPassSuffixRegex.Replace(cleaned, "");
        return cleaned.Trim();
    }

    private static bool TryExtractJsonString(string text, out string json)
    {
        json = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var candidate = text.Trim();
        var fenceMatch = OuterFenceRegex.Match(candidate);
        if (fenceMatch.Success)
            candidate = fenceMatch.Groups[1].Value.Trim();

        try
        {
            using var doc = JsonDocument.Parse(candidate);
            if (doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                json = candidate;
                return true;
            }
        }
        catch (JsonException) { }

        var objStart = candidate.IndexOf('{');
        while (objStart >= 0)
        {
            var scanned = JsonExtractor.ScanObject(candidate, objStart);
            if (scanned is null)
                break;
            var (end, fixedText) = scanned.Value;
            foreach (var slice in new[] { candidate[objStart..end], fixedText })
            {
                try
                {
                    using var doc = JsonDocument.Parse(slice);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        json = slice;
                        return true;
                    }
                }
                catch (JsonException) { }
            }
            objStart = candidate.IndexOf('{', end);
        }

        return false;
    }

    public static bool HasVisionCapability(JsonObject config, string role)
    {
        JsonObject? entry = ConfigAndRoles.BuiltInRoles.Contains(role) || role == "voice"
            ? ConfigAndRoles.RoleConfig(config, role)
            : (config["roles"] as JsonObject)?[role] as JsonObject;
        entry ??= ConfigAndRoles.CustomWorkers(config).FirstOrDefault(w =>
            string.Equals(w["id"]?.ToString(), role, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            return false;

        if (entry["vision"] is JsonValue vis && vis.TryGetValue<bool>(out var explicitVis))
            return explicitVis;

        if (entry["auto_load"] is JsonObject autoLoad)
            return !string.IsNullOrWhiteSpace(autoLoad["mmproj_path"]?.ToString());

        var baseUrl = entry["base_url"]?.ToString() ?? "";
        return !string.IsNullOrWhiteSpace(baseUrl);
    }

    public static string ResolveVisionRole(JsonObject config)
    {
        var customWorkers = ConfigAndRoles.CustomWorkers(config);

        var namedVision = customWorkers.FirstOrDefault(w =>
        {
            var id = w["id"]?.ToString() ?? "";
            var title = w["title"]?.ToString() ?? "";
            return (id.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("vlm", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("vlm", StringComparison.OrdinalIgnoreCase))
                   && HasVisionCapability(config, id);
        });
        if (namedVision?["id"]?.ToString() is { Length: > 0 } namedId)
            return namedId;

        if (HasVisionCapability(config, "planner"))
            return "planner";
        if (HasVisionCapability(config, "implementer"))
            return "implementer";

        var anyCustomVision = customWorkers.FirstOrDefault(w =>
            w["id"]?.ToString() is { Length: > 0 } id && HasVisionCapability(config, id));
        if (anyCustomVision?["id"]?.ToString() is { Length: > 0 } customId)
            return customId;

        if (HasVisionCapability(config, "reviewer"))
            return "reviewer";

        return "planner";
    }

    public static string? ResolveRoleName(JsonObject config, string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
            return null;
        var needle = requestedModel.Trim();

        if (ConfigAndRoles.BuiltInRoles.Contains(needle, StringComparer.OrdinalIgnoreCase) ||
            string.Equals(needle, "voice", StringComparison.OrdinalIgnoreCase))
            return needle.ToLowerInvariant();

        if (config["roles"] is JsonObject roles)
        {
            foreach (var kv in roles)
            {
                if (string.Equals(kv.Key, needle, StringComparison.OrdinalIgnoreCase))
                    return kv.Key;
            }
        }

        foreach (var w in ConfigAndRoles.CustomWorkers(config))
        {
            var id = w["id"]?.ToString() ?? "";
            var title = w["title"]?.ToString() ?? "";
            if (string.Equals(id, needle, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(title, needle, StringComparison.OrdinalIgnoreCase))
                return id;
        }

        return null;
    }

    public static async Task<OpenAiChatResult> ExecuteChatCompletionAsync(
        JsonObject config,
        JsonObject requestBody,
        string? workflowRoot = null,
        IWorkflowSink? sink = null,
        Func<string, bool, CancellationToken, Task>? onBeforeRoleLoad = null,
        CancellationToken ct = default)
    {
        sink ??= NullWorkflowSink.Instance;
        var requestedModel = requestBody["model"] is JsonValue mv && mv.TryGetValue<string>(out var ms)
            ? ms.Trim()
            : ModeAuto;

        var parsed = ParseRequestMessages(requestBody);
        var contract = AnalyzeContract(parsed.SystemPrompts, parsed.LastUserText);
        var callerOverrides = ExtractCallerSampling(requestBody);
        var mode = ResolveMode(requestedModel);
        var (mcpTools, mcpHandlers, mcpNote) = Mcp.McpManager.Shared.BuildToolsetForRequest(
            requestBody,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            sink,
            ct);

        var sessionId = requestBody["session"]?.ToString();
        var wsFolder = requestBody["folders"] is JsonArray fArr && fArr.Count > 0 ? fArr[0]?["path"]?.ToString() : null;
        var wsPath = (!string.IsNullOrWhiteSpace(sessionId) || !string.IsNullOrWhiteSpace(wsFolder))
            ? WorkingMemoryStore.ResolveStateFilePath(wsFolder, sessionId)
            : null;
        var runConfig = config;
        if (!string.IsNullOrEmpty(wsPath))
        {
            runConfig = config.DeepClone().AsObject();
            runConfig["_working_state_path"] = wsPath;
        }

        if (mode == ModeAuto)
            return await ExecuteAutoPipelineAsync(runConfig, requestedModel, parsed, contract, callerOverrides, mcpTools, mcpHandlers, mcpNote, workflowRoot, sink, onBeforeRoleLoad, ct).ConfigureAwait(false);

        var targetRole = mode switch
        {
            ModeFast => "implementer",
            ModeVision => ResolveVisionRole(runConfig),
            _ => ResolveRoleName(runConfig, requestedModel)
                 ?? throw new WorkflowException($"Unknown model or worker \"{requestedModel}\"")
        };

        var directive = BuildContractDirective(contract);
        if (!string.IsNullOrWhiteSpace(mcpNote))
            directive = string.IsNullOrEmpty(directive) ? mcpNote : $"{directive}\n\n{mcpNote}";

        var messages = BuildRoleMessages(parsed.SystemPrompts, parsed.Messages, extraSystemNote: directive);
        var (raw, promptTok, compTok) = await CompleteWithRoleAsync(
            runConfig, targetRole, messages, callerOverrides, includeImages: true, workflowRoot, sink, onBeforeRoleLoad, ct, mcpTools, mcpHandlers).ConfigureAwait(false);

        var finalContent = CleanFinalReply(raw, contract);
        return new OpenAiChatResult(requestedModel, finalContent, promptTok, compTok, [targetRole]);
    }

    private static async Task<OpenAiChatResult> ExecuteAutoPipelineAsync(
        JsonObject config,
        string requestedModel,
        ParsedOpenAiRequest parsed,
        HubContract contract,
        JsonObject callerOverrides,
        IReadOnlyList<JsonObject> mcpTools,
        IReadOnlyDictionary<string, ToolHandler> mcpHandlers,
        string mcpNote,
        string? workflowRoot,
        IWorkflowSink sink,
        Func<string, bool, CancellationToken, Task>? onBeforeRoleLoad,
        CancellationToken ct)
    {
        var executed = new List<string>();
        var totalPrompt = 0;
        var totalCompletion = 0;

        // 0. Optional VLM observation pass if images were attached in auto mode, while planner/implementer are text-only.
        var plannerVision = HasVisionCapability(config, "planner");
        var implementerVision = HasVisionCapability(config, "implementer");
        var visualSummary = "";
        if (parsed.HasImages && !plannerVision && !implementerVision)
        {
            var visionRole = ResolveVisionRole(config);
            if (!string.Equals(visionRole, "planner", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(visionRole, "implementer", StringComparison.OrdinalIgnoreCase) &&
                HasVisionCapability(config, visionRole))
            {
                var visionSys =
                    "You are the VISION INSPECTOR in a multi-agent pipeline.\n" +
                    "Inspect the attached viewport/screenshot images carefully and report concrete visual facts: " +
                    "pose, skeleton/bone alignment, mesh clipping, UV/texture defects, proportions, UI/scene errors.";
                var visionMessages = BuildRoleMessages([], parsed.Messages, visionSys, stripImages: false);
                var visionSampling = new JsonObject { ["temperature"] = 0.1, ["max_tokens"] = 800 };
                var (visRaw, vIn, vOut) = await CompleteWithRoleAsync(
                    config, visionRole, visionMessages, visionSampling, includeImages: true, workflowRoot, sink, onBeforeRoleLoad, ct).ConfigureAwait(false);
                executed.Add(visionRole);
                totalPrompt += vIn;
                totalCompletion += vOut;
                visualSummary = ReasoningUtils.AnswerText(visRaw).Trim();
            }
        }

        // 1. Planner stage: concise technical specification respecting user prompt, screenshots, and Hub format contract.
        var plannerNote = new StringBuilder();
        plannerNote.AppendLine("You are the PLANNER in a multi-agent pipeline (Planner -> Implementer -> Reviewer).");
        plannerNote.AppendLine("Produce a concise, actionable technical implementation plan for the Implementer.");
        plannerNote.AppendLine("Identify key steps, exact 3D/API symbols or JSON schema requirements, edge cases, and constraints.");
        if (!string.IsNullOrWhiteSpace(visualSummary))
        {
            plannerNote.AppendLine();
            plannerNote.AppendLine("=== VISUAL OBSERVATION FROM VLM ===");
            plannerNote.AppendLine(visualSummary);
            plannerNote.AppendLine("=== END VISUAL OBSERVATION ===");
        }
        if (contract.HasAnyConstraint)
            plannerNote.AppendLine("The Implementer must follow the caller's strict output format; do NOT invent incompatible fields or alter requested code block names.");

        var plannerMessages = BuildRoleMessages(parsed.SystemPrompts, parsed.Messages, plannerNote.ToString().Trim(), stripImages: !plannerVision);
        var plannerSampling = new JsonObject { ["temperature"] = 0.2 };
        if (callerOverrides["max_tokens"] is JsonNode maxTok)
            plannerSampling["max_tokens"] = Math.Min(1500, TryInt(maxTok) ?? 1500);

        var (planRaw, pIn, pOut) = await CompleteWithRoleAsync(
            config, "planner", plannerMessages, plannerSampling, includeImages: plannerVision, workflowRoot, sink, onBeforeRoleLoad, ct).ConfigureAwait(false);
        executed.Add("planner");
        totalPrompt += pIn;
        totalCompletion += pOut;
        var planText = ReasoningUtils.AnswerText(planRaw);

        // 2. Implementer stage: executes plan + full original system prompts + conversation history + images.
        var implNoteBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(visualSummary))
        {
            implNoteBuilder.AppendLine("=== VISUAL OBSERVATION FROM VLM ===");
            implNoteBuilder.AppendLine(visualSummary);
            implNoteBuilder.AppendLine("=== END VISUAL OBSERVATION ===");
        }
        if (!string.IsNullOrWhiteSpace(planText))
        {
            implNoteBuilder.AppendLine("=== EXECUTION PLAN FROM PLANNER ===");
            implNoteBuilder.AppendLine(planText.Trim());
            implNoteBuilder.AppendLine("=== END PLAN ===");
        }
        var contractDirective = BuildContractDirective(contract);
        if (!string.IsNullOrEmpty(contractDirective))
            implNoteBuilder.AppendLine(contractDirective);
        if (!string.IsNullOrWhiteSpace(mcpNote))
        {
            implNoteBuilder.AppendLine();
            implNoteBuilder.AppendLine(mcpNote);
        }

        var implMessages = BuildRoleMessages(parsed.SystemPrompts, parsed.Messages, implNoteBuilder.ToString().Trim(), stripImages: !implementerVision);
        var (draftRaw, iIn, iOut) = await CompleteWithRoleAsync(
            config, "implementer", implMessages, callerOverrides, includeImages: implementerVision, workflowRoot, sink, onBeforeRoleLoad, ct, mcpTools, mcpHandlers).ConfigureAwait(false);
        executed.Add("implementer");
        totalPrompt += iIn;
        totalCompletion += iOut;
        var draftText = CleanFinalReply(draftRaw, contract);

        // 3. Reviewer stage: validates correctness & contract compliance without adding chatter or corrupting fences/JSON.
        var reviewerSys = new StringBuilder();
        reviewerSys.AppendLine("You are the REVIEWER in a multi-agent pipeline verifying the Implementer's output before delivery.");
        reviewerSys.AppendLine("Check technical accuracy, 3D tool / scripting APIs, safety, completeness, and strict format compliance.");
        if (parsed.SystemPrompts.Count > 0)
        {
            reviewerSys.AppendLine();
            reviewerSys.AppendLine("Caller requirements:");
            reviewerSys.AppendLine(string.Join("\n\n", parsed.SystemPrompts));
        }
        reviewerSys.AppendLine();
        reviewerSys.AppendLine("Response rules:");
        reviewerSys.AppendLine("- If the draft is accurate and satisfies all requirements, reply ONLY with: AO_REVIEW_PASS");
        reviewerSys.AppendLine("- If there are real bugs, syntax errors, wrong bone mappings, or schema violations, reply starting with 'AO_REVIEW_FIX:' followed by concise fix instructions.");
        if (contract.HasAnyConstraint)
            reviewerSys.AppendLine("- NEVER wrap code or JSON in extra commentary or '**Review: PASS.**'.");

        var reviewerUser = new StringBuilder();
        reviewerUser.AppendLine("User request:");
        reviewerUser.AppendLine(parsed.LastUserText.Length > 0 ? parsed.LastUserText : "[see conversation]");
        reviewerUser.AppendLine();
        reviewerUser.AppendLine("Implementer draft:");
        reviewerUser.AppendLine(draftText);

        var reviewMessages = new List<EngineMessage>
        {
            new() { Role = "system", Content = reviewerSys.ToString().Trim() },
            new() { Role = "user", Content = reviewerUser.ToString().Trim() }
        };
        var reviewSampling = new JsonObject { ["temperature"] = 0.1 };
        var (reviewRaw, rIn, rOut) = await CompleteWithRoleAsync(
            config, "reviewer", reviewMessages, reviewSampling, includeImages: false, workflowRoot, sink, onBeforeRoleLoad, ct).ConfigureAwait(false);
        executed.Add("reviewer");
        totalPrompt += rIn;
        totalCompletion += rOut;

        var reviewAnswer = ReasoningUtils.AnswerText(reviewRaw).Trim();
        var finalText = draftText;

        if (IsReviewPass(reviewAnswer))
        {
            finalText = draftText;
        }
        else if (reviewAnswer.StartsWith("AO_REVIEW_FIX:", StringComparison.OrdinalIgnoreCase))
        {
            var critique = reviewAnswer["AO_REVIEW_FIX:".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(critique))
            {
                var repairMessages = implMessages.Select(m => m.Clone()).ToList();
                repairMessages.Add(new EngineMessage { Role = "assistant", Content = draftText });
                repairMessages.Add(new EngineMessage
                {
                    Role = "user",
                    Content = $"Reviewer found issues to fix:\n{critique}\n\nProvide the corrected final answer only." +
                              (contract.HasAnyConstraint ? "\n" + BuildContractDirective(contract) : "")
                });

                var (repairedRaw, fixIn, fixOut) = await CompleteWithRoleAsync(
                    config, "implementer", repairMessages, callerOverrides, includeImages: implementerVision, workflowRoot, sink, onBeforeRoleLoad, ct).ConfigureAwait(false);
                executed.Add("implementer");
                totalPrompt += fixIn;
                totalCompletion += fixOut;
                finalText = CleanFinalReply(repairedRaw, contract, fallbackReply: draftText);
            }
        }
        else if (!string.IsNullOrWhiteSpace(reviewAnswer))
        {
            // If Reviewer returned a valid direct replacement matching the Hub contract, accept it cleanly; otherwise trigger a repair pass or preserve draft.
            if (contract.RequiresJson && TryExtractJsonString(StripReviewChatter(reviewAnswer), out var directJson))
            {
                finalText = directJson;
            }
            else if (contract.RequiredFences.Count > 0 && contract.RequiredFences.Any(f => reviewAnswer.Contains("```" + f, StringComparison.OrdinalIgnoreCase)))
            {
                finalText = CleanFinalReply(reviewAnswer, contract, fallbackReply: draftText);
            }
        }

        return new OpenAiChatResult(requestedModel, finalText, totalPrompt, totalCompletion, executed);
    }

    private static bool IsReviewPass(string reviewAnswer)
    {
        if (string.IsNullOrWhiteSpace(reviewAnswer))
            return true;
        var norm = reviewAnswer.Trim();
        if (norm.Equals("AO_REVIEW_PASS", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("PASS", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("APPROVED", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("AO_REVIEW_PASS", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("VERDICT: PASS", StringComparison.OrdinalIgnoreCase))
            return true;

        return Regex.IsMatch(norm, @"^\*{0,2}Review:\s*(?:PASS|APPROVED)\.?\*{0,2}$", RegexOptions.IgnoreCase);
    }

    private static string BuildContractDirective(HubContract contract)
    {
        if (!contract.HasAnyConstraint)
            return "";

        var sb = new StringBuilder();
        sb.AppendLine("STRICT OUTPUT FORMAT CONTRACT:");
        if (contract.RequiresJson)
        {
            sb.AppendLine("- Return ONLY one valid JSON object. Do NOT add markdown prose, explanations, greetings, or review headers.");
            if (contract.JsonFields.Count > 0)
                sb.AppendLine($"- Preserve all requested JSON fields: {string.Join(", ", contract.JsonFields)}.");
        }
        if (contract.RequiredFences.Count > 0)
        {
            sb.AppendLine($"- When outputting scripts or agent tool calls, use the exact fenced block tags requested by the caller ({string.Join(", ", contract.RequiredFences.Select(f => $"```{f}"))}) with clean executable code and valid indentation.");
            sb.AppendLine("- Do NOT wrap or alter code blocks with review badges or commentary.");
        }
        return sb.ToString().Trim();
    }

    private static List<EngineMessage> BuildRoleMessages(
        IReadOnlyList<string> systemPrompts,
        IReadOnlyList<EngineMessage> conversation,
        string extraSystemNote = "",
        bool stripImages = false)
    {
        var result = new List<EngineMessage>();
        var sysParts = new List<string>();
        foreach (var s in systemPrompts)
        {
            if (!string.IsNullOrWhiteSpace(s))
                sysParts.Add(s.Trim());
        }
        if (!string.IsNullOrWhiteSpace(extraSystemNote))
            sysParts.Add(extraSystemNote.Trim());

        if (sysParts.Count > 0)
            result.Add(new EngineMessage { Role = "system", Content = string.Join("\n\n", sysParts) });

        foreach (var msg in conversation)
        {
            var copy = msg.Clone();
            if (stripImages)
                copy.Images = null;
            result.Add(copy);
        }

        return result;
    }

    private static async Task<(string Content, int PromptTokens, int CompletionTokens)> CompleteWithRoleAsync(
        JsonObject config,
        string role,
        List<EngineMessage> messages,
        JsonObject samplingOverrides,
        bool includeImages,
        string? workflowRoot,
        IWorkflowSink sink,
        Func<string, bool, CancellationToken, Task>? onBeforeRoleLoad,
        CancellationToken ct,
        IReadOnlyList<JsonObject>? mcpTools = null,
        IReadOnlyDictionary<string, ToolHandler>? mcpHandlers = null)
    {
        var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, sink, workflowRoot);
        foreach (var kv in samplingOverrides)
            sampling[kv.Key] = kv.Value?.DeepClone();

        if (!includeImages)
        {
            foreach (var msg in messages)
                msg.Images = null;
        }

        if (client.LlamaPort > 0)
        {
            var alreadyServing = await LlamaManager.LlamaServingAsync(client, role, sink, touch: true, ct).ConfigureAwait(false);
            if (alreadyServing is null && onBeforeRoleLoad is not null)
                await onBeforeRoleLoad(role, false, ct).ConfigureAwait(false);
        }

        var model = await LlamaManager.EnsureModelAsync(client, role, sink, ct).ConfigureAwait(false);

        JsonArray? toolsArr = null;
        if (mcpTools is { Count: > 0 } && mcpHandlers is { Count: > 0 })
        {
            toolsArr = new JsonArray();
            foreach (var t in mcpTools)
                toolsArr.Add(t.DeepClone());
        }

        var promptTokens = ContextAndHistory.EstimateTokens(messages);
        var completionTokens = 0;
        var working = messages.Select(m => m.Clone()).ToList();

        for (var step = 0; step < 8; step++)
        {
            var reply = await client.CompleteAsync(
                model,
                working,
                sampling,
                tools: toolsArr,
                eventsEnabled: false,
                ct: ct).ConfigureAwait(false);

            var content = !string.IsNullOrEmpty(reply.Content)
                ? reply.Content
                : ReasoningUtils.ReplyText(reply.Content, reply.ReasoningContent);
            completionTokens += Math.Max(1, content.Length / 4);

            if (toolsArr is null || reply.ToolCalls is not { Count: > 0 } replyCalls || mcpHandlers is null)
                return (content, promptTokens, completionTokens);

            working.Add(reply.Clone());
            var nCtx = await client.ContextSizeAsync(ct).ConfigureAwait(false);

            foreach (var tc in replyCalls)
            {
                var callId = string.IsNullOrEmpty(tc.Id) ? $"call_{Guid.NewGuid():N}"[..12] : tc.Id;
                var fnName = tc.Function.Name;
                var rawArgs = string.IsNullOrWhiteSpace(tc.Function.Arguments) ? "{}" : tc.Function.Arguments;
                JsonObject argsObj;
                try { argsObj = JsonNode.Parse(rawArgs) as JsonObject ?? new JsonObject(); }
                catch (JsonException) { argsObj = new JsonObject(); }

                string toolOut;
                IReadOnlyList<string>? toolImgs = null;
                if (mcpHandlers.TryGetValue(fnName, out var handler))
                {
                    try
                    {
                        var res = await handler(argsObj, ct).ConfigureAwait(false);
                        toolOut = CodeTools.CapResult(fnName, res.Text, argsObj, nCtx);
                        toolImgs = res.Images;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        toolOut = $"[MCP error] {ex.Message}";
                    }
                }
                else
                {
                    toolOut = $"[MCP error] Unknown tool '{fnName}'";
                }

                working.Add(new EngineMessage
                {
                    Role = "tool",
                    ToolCallId = callId,
                    Content = toolOut,
                    Images = toolImgs?.ToList(),
                });
            }
        }

        var fallback = await client.CompleteAsync(model, working, sampling, tools: null, eventsEnabled: false, ct: ct).ConfigureAwait(false);
        var fbText = !string.IsNullOrEmpty(fallback.Content)
            ? fallback.Content
            : ReasoningUtils.ReplyText(fallback.Content, fallback.ReasoningContent);
        completionTokens += Math.Max(1, fbText.Length / 4);
        return (fbText, promptTokens, completionTokens);
    }

    private static JsonObject ExtractCallerSampling(JsonObject requestBody)
    {
        var sampling = new JsonObject();
        foreach (var key in new[] { "temperature", "top_p", "max_tokens", "max_completion_tokens", "seed", "stop", "presence_penalty", "frequency_penalty" })
        {
            if (requestBody[key] is { } val)
            {
                var targetKey = key == "max_completion_tokens" ? "max_tokens" : key;
                sampling[targetKey] = val.DeepClone();
            }
        }
        return sampling;
    }

    private static int? TryInt(JsonNode? node)
    {
        if (node is not JsonValue v)
            return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static byte[] SerializeChatCompletion(OpenAiChatResult result)
    {
        var payload = new
        {
            id = $"chatcmpl-{Guid.NewGuid():N}"[..24],
            @object = "chat.completion",
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            model = result.Model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        content = result.Content
                    },
                    finish_reason = "stop"
                }
            },
            usage = new
            {
                prompt_tokens = result.PromptTokens,
                completion_tokens = result.CompletionTokens,
                total_tokens = result.PromptTokens + result.CompletionTokens
            }
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, WireJson);
    }

    public static async Task StreamChatCompletionAsync(HttpListenerResponse response, OpenAiChatResult result, CancellationToken ct = default)
    {
        var id = $"chatcmpl-{Guid.NewGuid():N}"[..24];
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        response.StatusCode = 200;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.SendChunked = true;

        async Task WriteChunkAsync(object deltaObj, string? finishReason)
        {
            var chunk = new
            {
                id,
                @object = "chat.completion.chunk",
                created,
                model = result.Model,
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = deltaObj,
                        finish_reason = finishReason
                    }
                }
            };
            var frame = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(chunk, WireJson)}\n\n");
            await response.OutputStream.WriteAsync(frame, ct).ConfigureAwait(false);
            await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
        }

        await WriteChunkAsync(new { role = "assistant", content = "" }, null).ConfigureAwait(false);

        const int sliceSize = 128;
        for (var i = 0; i < result.Content.Length; i += sliceSize)
        {
            var len = Math.Min(sliceSize, result.Content.Length - i);
            await WriteChunkAsync(new { content = result.Content.Substring(i, len) }, null).ConfigureAwait(false);
        }

        await WriteChunkAsync(new { }, "stop").ConfigureAwait(false);
        await response.OutputStream.WriteAsync("data: [DONE]\n\n"u8.ToArray(), ct).ConfigureAwait(false);
        await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> UnloadAllVramAsync(
        IWorkflowSink? sink = null,
        Func<CancellationToken, Task>? hostUnloadAsync = null,
        CancellationToken ct = default)
    {
        var before = LlamaManager.LlamaServers(live: true).Count;
        LlamaManager.UnloadModels(sink);
        var stoppedByFile = LlamaManager.LlamaStop();

        if (hostUnloadAsync is not null)
            await hostUnloadAsync(ct).ConfigureAwait(false);

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);

        var after = LlamaManager.LlamaServers(live: true).Count;
        var stoppedCount = Math.Max(0, before - after);
        if (stoppedByFile && stoppedCount == 0 && before > 0)
            stoppedCount = before;

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            ok = true,
            unloaded = true,
            stopped_servers = stoppedCount,
            remaining_servers = after
        }, WireJson);
    }
}
