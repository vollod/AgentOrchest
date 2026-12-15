using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed class RoleEndpointConfig
{
    public string BaseUrl { get; set; } = "";
    public string ApiKeyEnv { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 600;
    public int? StallSeconds { get; set; }
    public bool SendExtraBody { get; set; }
    public JsonObject? AutoLoad { get; set; }
    public int LlamaPort { get; set; }
    public int LlamaBase { get; set; }
    public string Role { get; set; } = "";
    public string Title { get; set; } = "";
    public string? PonytailLevel { get; set; }
    public string? WorkflowRoot { get; set; }
    public double? CompactAt { get; set; }
    public string? WorkingStatePath { get; set; }
}

public sealed class CompletionResult
{
    public EngineMessage Message { get; init; } = new();
    public JsonObject? Usage { get; init; }
    public JsonObject? Timings { get; init; }
    public string? FinishReason { get; init; }
    public bool Streamed { get; init; }
}

/// <summary>
/// OpenAI-compatible HTTP + SSE streaming client (native C# port of orchestrator.py ApiClient).
/// </summary>
public sealed class ApiClient
{
    private static readonly ConcurrentDictionary<(int Port, string ModelPath), int?> LocalContextCache = new();
    private static readonly ConcurrentDictionary<(string BaseUrl, string ModelId), int?> RemoteContextCache = new();
    private static readonly ConcurrentDictionary<(int Port, string ModelPath), bool?> ThinkTemplateCache = new();
    private static readonly ConcurrentDictionary<int, string> LoadedNow = new();

    private static readonly Regex ContextLengthErrorRegex = new(
        @"length|exceed|too long|too many tokens",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly IWorkflowSink _sink;
    private readonly string? _ponytailLevel;
    private readonly string? _workflowRoot;

    public string BaseUrl { get; set; }
    public string ApiKey { get; }
    public string KeySource { get; }
    public string Model { get; set; }
    public int TimeoutSeconds { get; }
    public int StallSeconds { get; }
    public JsonObject? AutoLoad { get; }
    public bool Remote { get; }
    public bool SendExtraBody { get; }
    public string Role { get; set; }
    public string Title { get; set; }
    public int LlamaPort { get; set; }
    public int LlamaBase { get; set; }

    private int _lastPromptTokens;
    private int _lastCompletionTokens;
    private int _lastSentTextChars;
    private int _lastSentImageCount;
    private double _calibratedCharsPerToken = 3.2;
    private string? _lastFlushSignature;

    public bool ThinkingOff { get; set; }
    public bool CutOff { get; private set; }
    public int? CutLimit { get; private set; }
    public int? Slimmed { get; private set; }
    public double? CompactAt { get; set; }
    public string? WorkingStatePath { get; set; }
    public double CalibratedCharsPerToken => _calibratedCharsPerToken;
    public int LastPromptTokens => _lastPromptTokens;

    public ApiClient(RoleEndpointConfig settings, IWorkflowSink? sink = null, HttpClient? httpClient = null)
    {
        _sink = sink ?? NullWorkflowSink.Instance;
        _http = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _ponytailLevel = settings.PonytailLevel;
        _workflowRoot = settings.WorkflowRoot;

        BaseUrl = settings.BaseUrl.TrimEnd('/');
        if (!string.IsNullOrEmpty(settings.ApiKeyEnv))
        {
            ApiKey = Environment.GetEnvironmentVariable(settings.ApiKeyEnv)
                     ?? ApiKeys.Get(settings.ApiKeyEnv)
                     ?? "";
            KeySource = settings.ApiKeyEnv;
        }
        else
        {
            ApiKey = settings.ApiKey;
            KeySource = "api_key";
        }

        if (string.IsNullOrEmpty(ApiKey))
            throw new WorkflowException($"Missing API key for {BaseUrl}: set {KeySource}");

        Model = (settings.Model ?? "").Trim();
        TimeoutSeconds = settings.TimeoutSeconds > 0 ? settings.TimeoutSeconds : 600;
        AutoLoad = settings.AutoLoad;
        StallSeconds = settings.StallSeconds ?? (AutoLoad is not null ? TimeoutSeconds : Math.Min(TimeoutSeconds, 120));
        Remote = !string.IsNullOrEmpty(Model) && AutoLoad is null;
        SendExtraBody = settings.SendExtraBody;
        Role = settings.Role;
        Title = settings.Title;
        LlamaPort = settings.LlamaPort;
        LlamaBase = settings.LlamaBase;
        CompactAt = settings.CompactAt;
        WorkingStatePath = settings.WorkingStatePath;
    }

    private string Who => string.IsNullOrEmpty(Title) && string.IsNullOrEmpty(Role)
        ? ""
        : $"{(string.IsNullOrEmpty(Title) ? Role : Title)}: ";

    private (int Port, string ModelPath) ContextKey =>
        (LlamaPort, AutoLoad?["model_path"]?.ToString() ?? "");

    public async Task<JsonObject> RequestAsync(HttpMethod method, string route, JsonObject? body = null, CancellationToken ct = default) =>
        await RequestAtAsync(BaseUrl, method, route, body, ct).ConfigureAwait(false);

    public async Task<JsonObject> RequestAtAsync(string baseUrl, HttpMethod method, string route, JsonObject? body = null, CancellationToken ct = default)
    {
        var url = $"{baseUrl.TrimEnd('/')}{route}";
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WorkflowException($"{Who}Cannot reach {baseUrl}: timed out after {TimeoutSeconds}s");
        }
        catch (HttpRequestException ex)
        {
            throw new WorkflowException($"{Who}Cannot reach {baseUrl}: {ex.Message}", ex);
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw CreateHttpError(resp.StatusCode, url, text);

            return JsonNode.Parse(text)?.AsObject()
                   ?? throw new WorkflowException($"Unexpected JSON from {url}");
        }
    }

    private WorkflowException CreateHttpError(HttpStatusCode statusCode, string url, string rawBody)
    {
        var code = (int)statusCode;
        var detail = rawBody.Length > 4000 ? rawBody[..4000] : rawBody;
        if (!string.IsNullOrEmpty(ApiKey))
            detail = detail.Replace(ApiKey, "***", StringComparison.Ordinal);

        var hint = code switch
        {
            401 => $"check the key in {KeySource}",
            403 => $"check the key in {KeySource} and its access",
            404 => "check base_url and the model id",
            429 => "rate limited; retry later",
            >= 500 => "server error",
            _ => null
        };
        var suffix = hint is not null ? $" ({hint})" : "";
        return new WorkflowException($"{Who}API {code} from {url}{suffix}: {detail}");
    }

    public async Task<string> ModelIdAsync(CancellationToken ct = default)
    {
        var payload = await RequestAsync(HttpMethod.Get, "/models", null, ct).ConfigureAwait(false);
        var data = payload["data"]?.AsArray() ?? [];
        foreach (var item in data)
        {
            if (item is not JsonObject obj) continue;
            if (obj["loaded"] is JsonValue lv && lv.TryGetValue<bool>(out var loaded) && !loaded)
                continue;
            var id = obj["id"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(id))
                return id;
        }
        throw new WorkflowException("The API returned no loaded models");
    }

    public int? WindowBeforeLoad()
    {
        if (Remote)
            return null;
        if (AutoLoad?["max_seq_length"] is JsonValue mv && mv.TryGetValue<int>(out var maxSeq) && maxSeq > 0)
            return maxSeq;
        var (port, path) = ContextKey;
        if (LoadedNow.TryGetValue(port, out var loaded) && loaded == path)
            return ContextSizeAsync().GetAwaiter().GetResult();
        return null;
    }

    public async Task<int?> ContextSizeAsync(CancellationToken ct = default)
    {
        if (Remote)
        {
            var rKey = (BaseUrl, Model);
            if (!RemoteContextCache.TryGetValue(rKey, out var cached))
            {
                cached = await FetchRemoteContextAsync(ct).ConfigureAwait(false);
                RemoteContextCache[rKey] = cached;
            }
            return cached;
        }

        var lKey = ContextKey;
        if (!LocalContextCache.TryGetValue(lKey, out var localCached))
        {
            int? size = null;
            if (LlamaPort > 0)
            {
                try
                {
                    var props = await RequestAtAsync($"http://127.0.0.1:{LlamaPort}", HttpMethod.Get, "/props", null, ct).ConfigureAwait(false);
                    size = TryInt(props["default_generation_settings"]?["n_ctx"])
                           ?? TryInt(props["n_ctx"]);
                }
                catch (Exception ex) when (ex is WorkflowException or JsonException or InvalidOperationException) { }
            }
            if (size is not > 0 && AutoLoad?["max_seq_length"] is JsonValue mv && mv.TryGetValue<int>(out var maxSeq) && maxSeq > 0)
                size = maxSeq;

            localCached = size is > 0 ? size : null;
            LocalContextCache[lKey] = localCached;
        }
        return localCached;
    }

    private async Task<int?> FetchRemoteContextAsync(CancellationToken ct)
    {
        try
        {
            var payload = await RequestAsync(HttpMethod.Get, "/models", null, ct).ConfigureAwait(false);
            foreach (var node in payload["data"]?.AsArray() ?? [])
            {
                if (node is not JsonObject entry || entry["id"]?.GetValue<string>() != Model)
                    continue;

                if (entry["meta"]?["n_ctx"] is JsonValue nv && nv.TryGetValue<int>(out var nCtx) && nCtx > 0)
                    return nCtx;

                if (entry["status"]?["args"] is JsonArray argsArr)
                {
                    var args = argsArr.Select(a => a?.ToString() ?? "").ToList();
                    foreach (var flag in new[] { "--ctx-size", "-c" })
                    {
                        var idx = args.IndexOf(flag);
                        if (idx >= 0 && idx + 1 < args.Count && int.TryParse(args[idx + 1], out var val) && val > 0)
                            return val;
                    }
                }

                foreach (var field in new[] { "context_length", "max_model_len", "context_window" })
                {
                    if (entry[field] is JsonValue fv && fv.TryGetValue<int>(out var val) && val > 0)
                        return val;
                }
            }
        }
        catch (Exception ex) when (ex is WorkflowException or JsonException or InvalidOperationException) { }
        return null;
    }

    public JsonObject RequestDefaults(JsonObject sampling)
    {
        var body = ReasoningBudget(sampling, Remote);
        if (Remote && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
            uri.Host.EndsWith("openrouter.ai", StringComparison.OrdinalIgnoreCase) &&
            body["enable_thinking"] is JsonValue et && et.TryGetValue<bool>(out var enabled) && !enabled)
        {
            body.Remove("reasoning_effort");
            body["reasoning"] = new JsonObject { ["effort"] = "none" };
        }

        if (Remote && !SendExtraBody)
        {
            foreach (var field in WorkflowConstants.LocalOnlyFields)
                body.Remove(field);
        }

        if (LlamaPort > 0 && body.ContainsKey("enable_thinking"))
        {
            var on = body["enable_thinking"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            body = WithThinking(body, on);
        }

        if (LlamaPort > 0 && body.ContainsKey("reasoning_effort"))
        {
            var effort = body["reasoning_effort"]?.DeepClone();
            body.Remove("reasoning_effort");
            var kwargs = body["chat_template_kwargs"]?.AsObject() ?? new JsonObject();
            kwargs["reasoning_effort"] = effort;
            body["chat_template_kwargs"] = kwargs;
        }

        if (ThinkingOff)
            body = WithThinking(body, false);

        return body;
    }

    public static JsonObject ReasoningBudget(JsonObject sampling, bool remote)
    {
        var copy = sampling.DeepClone().AsObject();
        if (!copy.ContainsKey("reasoning_max_tokens"))
            return copy;
        var tokensNode = copy["reasoning_max_tokens"];
        copy.Remove("reasoning_max_tokens");
        var thinkingOff = copy["enable_thinking"] is JsonValue v && v.TryGetValue<bool>(out var b) && !b;
        if (remote && !thinkingOff && !copy.ContainsKey("reasoning") && tokensNode is not null && int.TryParse(tokensNode.ToString(), out var tokens))
        {
            copy.Remove("reasoning_effort");
            copy["reasoning"] = new JsonObject { ["max_tokens"] = tokens };
        }
        return copy;
    }

    private JsonObject WithThinking(JsonObject body, bool on)
    {
        var copy = body.DeepClone().AsObject();
        if (LlamaPort <= 0)
        {
            copy["enable_thinking"] = on;
            return copy;
        }
        copy.Remove("enable_thinking");
        var kwargs = copy["chat_template_kwargs"]?.AsObject() ?? new JsonObject();
        kwargs["enable_thinking"] = on;
        copy["chat_template_kwargs"] = kwargs;
        return copy;
    }

    private bool IsThinkingOff(JsonObject body)
    {
        var field = LlamaPort > 0 ? body["chat_template_kwargs"]?["enable_thinking"] : body["enable_thinking"];
        return field is JsonValue v && v.TryGetValue<bool>(out var b) && !b;
    }

    private void RecordTokenUsage(CompletionResult result, IReadOnlyList<EngineMessage> sentMessages, JsonArray? tools)
    {
        var prompt = TryInt(result.Usage?["prompt_tokens"]) ?? 0;
        if (prompt <= 0)
            return;

        var completion = TryInt(result.Usage?["completion_tokens"]) ?? 0;
        var (textChars, imgCount) = ContextAndHistory.MeasureTextCharsAndImages(sentMessages, tools);

        _lastPromptTokens = prompt;
        _lastCompletionTokens = completion;
        _lastSentTextChars = textChars;
        _lastSentImageCount = imgCount;

        var textTokens = Math.Max(1, prompt - imgCount * WorkflowConstants.ImageTokens);
        if (textChars >= 200)
        {
            var observed = Math.Clamp((double)textChars / textTokens, 1.8, 4.2);
            _calibratedCharsPerToken = _calibratedCharsPerToken * 0.4 + observed * 0.6;
        }
    }

    public int EstimateEffectiveTokens(IReadOnlyList<EngineMessage> messages, JsonArray? tools = null)
    {
        var (textChars, imgCount) = ContextAndHistory.MeasureTextCharsAndImages(messages, tools);
        var calibrated = ContextAndHistory.EstimateTokens(messages, tools, _calibratedCharsPerToken);
        if (_lastPromptTokens > 0 && textChars >= _lastSentTextChars && imgCount >= _lastSentImageCount)
        {
            var deltaChars = textChars - _lastSentTextChars;
            var deltaImgs = imgCount - _lastSentImageCount;
            var deltaTokens = (int)(deltaChars / _calibratedCharsPerToken) + deltaImgs * WorkflowConstants.ImageTokens;
            return _lastPromptTokens + _lastCompletionTokens + deltaTokens;
        }
        return calibrated;
    }

    private string BuildFlushSignature(IReadOnlyList<EngineMessage> messages) =>
        messages.Count == 0
            ? ""
            : $"{messages.Count}:{messages[0].Content?.Length ?? 0}:{messages[^1].Content?.Length ?? 0}";

    public async Task<EngineMessage> CompleteAsync(
        string model,
        List<EngineMessage> messages,
        JsonObject sampling,
        JsonArray? tools = null,
        bool eventsEnabled = true,
        string turnImageText = "",
        IReadOnlyList<string>? turnImageUrls = null,
        bool allowAutoCompact = true,
        CancellationToken ct = default)
    {
        var urls = turnImageUrls ?? [];
        var nCtx = await ContextSizeAsync(ct).ConfigureAwait(false);
        var maxTokens = TryInt(sampling["max_tokens"]);

        if (allowAutoCompact && nCtx is int ctx && ctx > 0)
        {
            var slimmedPre = ContextAndHistory.SlimToolResults(messages, ctx);
            var limit = ContextAndHistory.CompactLimit(ctx, maxTokens, CompactAt);
            if (EstimateEffectiveTokens(slimmedPre, tools) > limit)
            {
                if (!string.IsNullOrEmpty(WorkingStatePath) && messages.Count >= 2)
                {
                    var sig = BuildFlushSignature(messages);
                    if (_lastFlushSignature != sig)
                    {
                        _lastFlushSignature = sig;
                        await WorkingMemoryStore.FlushAsync(this, model, slimmedPre, sampling, WorkingStatePath, null, _sink, ct).ConfigureAwait(false);
                    }
                }
                var hasWs = !string.IsNullOrEmpty(WorkingStatePath) && File.Exists(WorkingStatePath);
                var compacted = await CompactAsync(model, messages, sampling, tools, force: false, hasWorkingState: hasWs, ct: ct).ConfigureAwait(false);
                if (compacted && hasWs)
                    WorkingMemoryStore.RehydrateMessages(messages, WorkingStatePath);
            }
        }

        var compactedOnError = false;
        var sent = ContextAndHistory.SlimToolResults(messages, nCtx ?? WorkflowConstants.DefaultWindow);
        Slimmed = ContextAndHistory.SlimNotice(Slimmed, messages, sent, Role, _sink);

        JsonArray BuildApiMessages(IReadOnlyList<EngineMessage> msgs)
        {
            var prepared = ContextAndHistory.WithPonytail(
                ContextAndHistory.WithImages(msgs, turnImageText, urls),
                eventsEnabled,
                _ponytailLevel,
                _workflowRoot);
            var arr = new JsonArray();
            foreach (var m in prepared)
                arr.Add(m.ToApiJson(includeImagesAsParts: true));
            return arr;
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = BuildApiMessages(sent)
        };
        foreach (var (k, v) in RequestDefaults(sampling))
            body[k] = v?.DeepClone();

        if (tools is { Count: > 0 })
        {
            body["tools"] = tools.DeepClone();
            body["tool_choice"] = "auto";
        }

        var fellBack = false;
        while (true)
        {
            var started = Stopwatch.StartNew();
            CompletionResult result;
            try
            {
                result = eventsEnabled
                    ? await StreamChatAsync(body, ct).ConfigureAwait(false)
                    : await NonStreamChatAsync(body, ct).ConfigureAwait(false);
            }
            catch (WorkflowException ex)
            {
                var lower = ex.Message.ToLowerInvariant();
                if (lower.Contains("api 400 ", StringComparison.Ordinal) && lower.Contains("reasoning", StringComparison.Ordinal) && body.ContainsKey("reasoning"))
                {
                    _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] this model cannot turn thinking off; retrying with its default");
                    body.Remove("reasoning");
                    continue;
                }

                if (allowAutoCompact && lower.Contains("api 400 ", StringComparison.Ordinal) && lower.Contains("context", StringComparison.Ordinal) && ContextLengthErrorRegex.IsMatch(lower))
                {
                    if (!compactedOnError)
                    {
                        if (!string.IsNullOrEmpty(WorkingStatePath) && messages.Count >= 2)
                        {
                            var sig = BuildFlushSignature(messages);
                            if (_lastFlushSignature != sig)
                            {
                                _lastFlushSignature = sig;
                                await WorkingMemoryStore.FlushAsync(this, model, sent, sampling, WorkingStatePath, null, _sink, ct).ConfigureAwait(false);
                            }
                        }
                        var hasWs = !string.IsNullOrEmpty(WorkingStatePath) && File.Exists(WorkingStatePath);
                        if (await CompactAsync(model, messages, sampling, tools, force: true, hasWorkingState: hasWs, ct: ct).ConfigureAwait(false))
                        {
                            if (hasWs)
                                WorkingMemoryStore.RehydrateMessages(messages, WorkingStatePath);
                            compactedOnError = true;
                            sent = ContextAndHistory.SlimToolResults(messages, nCtx ?? WorkflowConstants.DefaultWindow);
                            body["messages"] = BuildApiMessages(sent);
                            continue;
                        }
                    }
                    throw new WorkflowException(
                        $"{(string.IsNullOrEmpty(Title) ? Role : Title)}: the conversation exceeded the model's context length. " +
                        (!Remote ? "Raise the role's auto_load.max_seq_length." : "Use a model with a larger context."), ex);
                }
                throw;
            }

            if (allowAutoCompact)
                RecordTokenUsage(result, sent, tools);

            var message = result.Message;
            if (result.FinishReason == "length" && !ReasoningUtils.HasOutput(message.Content, message.ReasoningContent, message.ToolCalls is { Count: > 0 }))
            {
                if (!Remote && !IsThinkingOff(body))
                {
                    _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] reply cut off while thinking; retrying without thinking");
                    body = WithThinking(body, false);
                    fellBack = true;
                    if (eventsEnabled)
                        _sink.Emit("done", new JsonObject { ["role"] = Role, ["final"] = false });
                    continue;
                }
                throw new WorkflowException(
                    $"{(string.IsNullOrEmpty(Title) ? Role : Title)}: the output limit was reached while thinking and the reply was empty. " +
                    "Raise sampling.max_tokens" + (!Remote ? " or lower the role's auto_load.reasoning_budget." : "."));
            }

            CutOff = result.FinishReason == "length";
            CutLimit = TryInt(body["max_tokens"]);
            if (CutOff)
                _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] reply cut off at the output limit (max_tokens={CutLimit?.ToString() ?? "?"})");

            if (eventsEnabled)
                await EmitTurnAsync(result, started.Elapsed.TotalSeconds, body, ct).ConfigureAwait(false);

            if (fellBack && !ThinkingOff)
            {
                ThinkingOff = true;
                _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] thinking disabled for the rest of this turn");
            }
            return message;
        }
    }

    public string FinalReply(EngineMessage message)
    {
        var text = ReasoningUtils.ReplyText(message.Content, message.ReasoningContent);
        return !string.IsNullOrEmpty(text) && CutOff ? text + ReasoningUtils.CutNote(CutLimit) : text;
    }

    private async Task<CompletionResult> NonStreamChatAsync(JsonObject body, CancellationToken ct)
    {
        var payload = await RequestAsync(HttpMethod.Post, "/chat/completions", body, ct).ConfigureAwait(false);
        return ParseCompletionPayload(payload, streamed: false);
    }

    private async Task<CompletionResult> StreamChatAsync(JsonObject body, CancellationToken ct)
    {
        var reqBody = body.DeepClone().AsObject();
        reqBody["stream"] = true;
        reqBody["stream_options"] = new JsonObject { ["include_usage"] = true };

        var url = $"{BaseUrl}/chat/completions";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = new StringContent(reqBody.ToJsonString(), Encoding.UTF8, "application/json");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(StallSeconds));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WorkflowException(StallMessage());
        }
        catch (HttpRequestException ex)
        {
            throw new WorkflowException($"{Who}Cannot reach {BaseUrl}: {ex.Message}", ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var errText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw CreateHttpError(resp.StatusCode, url, errText);
            }

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                var fullText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var json = JsonNode.Parse(fullText)?.AsObject()
                           ?? throw new WorkflowException($"Unexpected API response: {fullText}");
                return ParseCompletionPayload(json, streamed: false);
            }

            var startsThinking = await StartsThinkingAsync(body, ct).ConfigureAwait(false);
            var splitter = new ThinkSplitter(startsThinking);
            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var calls = new SortedDictionary<int, (string Id, StringBuilder Name, StringBuilder Args)>();
            JsonObject? usage = null;
            JsonObject? timings = null;
            string? finish = null;
            var seenContent = false;
            var tails = new Dictionary<string, string>(StringComparer.Ordinal);

            void Put(string kind, string text)
            {
                if (kind == "thinking") reasoning.Append(text);
                else content.Append(text);
                _sink.Emit("delta", new JsonObject { ["role"] = Role, ["kind"] = kind, ["text"] = text });
            }

            string? Watch(string kind, string text)
            {
                tails.TryGetValue(kind, out var prev);
                var next = (prev ?? "") + text;
                if (next.Length > WorkflowConstants.LoopSpan)
                    next = next[^WorkflowConstants.LoopSpan..];
                tails[kind] = next;
                return ReasoningUtils.Looping(next) ? kind : null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var quietSince = Stopwatch.StartNew();
            string? loopedKind = null;

            while (loopedKind is null)
            {
                string? line;
                using var lineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var remainingMs = Math.Max(100, StallSeconds * 1000.0 - quietSince.Elapsed.TotalMilliseconds);
                lineCts.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));

                try
                {
                    line = await reader.ReadLineAsync(lineCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new WorkflowException(StallMessage());
                }

                if (line is null)
                    break;
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
                    continue;
                var data = trimmed[5..].Trim();
                if (data == "[DONE]")
                    break;

                var chunk = JsonNode.Parse(data)?.AsObject();
                if (chunk is null)
                    continue;
                if (chunk["error"] is { } streamErr)
                    throw new WorkflowException($"API stream error: {streamErr.ToJsonString()}");

                if (chunk["usage"] is JsonObject u) usage = u;
                if (chunk["timings"] is JsonObject t) timings = t;

                if (chunk["choices"] is not JsonArray choices)
                    continue;

                foreach (var choiceNode in choices)
                {
                    if (choiceNode is not JsonObject choice) continue;
                    if (choice["finish_reason"]?.GetValue<string>() is { } fr)
                        finish = fr;
                    if (choice["delta"] is not JsonObject delta) continue;

                    var thought = delta["reasoning_content"]?.GetValue<string>() ?? delta["reasoning"]?.GetValue<string>();
                    var text = delta["content"]?.GetValue<string>() ?? "";
                    var progressed = !string.IsNullOrEmpty(thought) || !string.IsNullOrEmpty(text);

                    if (!string.IsNullOrEmpty(thought))
                    {
                        if (!seenContent)
                            splitter = new ThinkSplitter(false);
                        Put("thinking", thought);
                    }
                    seenContent = seenContent || !string.IsNullOrEmpty(text);

                    loopedKind ??= Watch("thinking", thought ?? "");
                    loopedKind ??= Watch("text", text);
                    if (loopedKind is not null) break;

                    foreach (var (kind, piece) in splitter.Feed(text))
                        Put(kind, piece);

                    if (delta["tool_calls"] is JsonArray deltaCalls)
                    {
                        foreach (var tcNode in deltaCalls)
                        {
                            if (tcNode is not JsonObject tc) continue;
                            var index = TryInt(tc["index"]) ?? 0;
                            if (!calls.TryGetValue(index, out var slot))
                                slot = ("", new StringBuilder(), new StringBuilder());

                            var newId = tc["id"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(newId))
                                slot.Id = newId;

                            var fn = tc["function"]?.AsObject();
                            var fnName = fn?["name"]?.GetValue<string>() ?? "";
                            var fnArgs = fn?["arguments"]?.GetValue<string>() ?? "";
                            if (fnName.Length > 0) slot.Name.Append(fnName);
                            if (fnArgs.Length > 0) slot.Args.Append(fnArgs);
                            progressed = progressed || fnName.Length > 0 || fnArgs.Length > 0;
                            calls[index] = slot;

                            _sink.Emit("delta", new JsonObject
                            {
                                ["role"] = Role,
                                ["kind"] = "tool",
                                ["index"] = index,
                                ["name"] = slot.Name.ToString(),
                                ["text"] = fnArgs
                            });

                            loopedKind ??= Watch($"tool{index}", fnArgs);
                            if (loopedKind is not null) break;
                        }
                    }

                    if (progressed)
                        quietSince.Restart();
                }
            }

            if (loopedKind is not null)
            {
                _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] stopped the model: it kept repeating the same text ({loopedKind})");
                calls.Clear();
                content.Append(WorkflowConstants.LoopNote);
                _sink.Emit("delta", new JsonObject { ["role"] = Role, ["kind"] = "text", ["text"] = WorkflowConstants.LoopNote });
                finish = "stop";
            }

            foreach (var (kind, piece) in splitter.Flush())
                Put(kind, piece);

            var msg = new EngineMessage
            {
                Role = "assistant",
                Content = content.ToString(),
                ReasoningContent = reasoning.Length > 0 ? reasoning.ToString() : null,
                ToolCalls = calls.Count > 0
                    ? calls.Select(kv => new ToolCallRecord
                    {
                        Id = string.IsNullOrEmpty(kv.Value.Id) ? $"call_{kv.Key}" : kv.Value.Id,
                        Type = "function",
                        Function = new ToolCallFunction
                        {
                            Name = kv.Value.Name.ToString(),
                            Arguments = kv.Value.Args.ToString()
                        }
                    }).ToList()
                    : null
            };

            return new CompletionResult
            {
                Message = msg,
                Usage = usage,
                Timings = timings,
                FinishReason = finish,
                Streamed = true
            };
        }
    }

    private string StallMessage() =>
        $"{Who}no reply from the model in {StallSeconds}s: the provider may be queued or overloaded " +
        "(free models often are). Try again, or pick another model or provider.";

    private async Task<bool?> StartsThinkingAsync(JsonObject body, CancellationToken ct)
    {
        if (Remote || IsThinkingOff(body))
            return false;
        var key = ContextKey;
        if (!ThinkTemplateCache.TryGetValue(key, out var cached))
        {
            string? template = null;
            if (LlamaPort > 0)
            {
                try
                {
                    var props = await RequestAtAsync($"http://127.0.0.1:{LlamaPort}", HttpMethod.Get, "/props", null, ct).ConfigureAwait(false);
                    template = props["chat_template"]?.GetValue<string>();
                }
                catch (Exception ex) when (ex is WorkflowException or JsonException or InvalidOperationException) { }
            }
            cached = !string.IsNullOrEmpty(template) ? ReasoningUtils.OpensThink(template) : null;
            ThinkTemplateCache[key] = cached;
        }
        return cached;
    }

    private async Task EmitTurnAsync(CompletionResult result, double elapsedSeconds, JsonObject body, CancellationToken ct)
    {
        var msg = result.Message;
        var hasTools = msg.ToolCalls is { Count: > 0 };
        if (result.Streamed)
        {
            _sink.Emit("done", new JsonObject { ["role"] = Role, ["final"] = !hasTools });
        }
        else
        {
            var (thinking, answer) = ReasoningUtils.SplitReasoning(msg.Content, msg.ReasoningContent);
            if (!string.IsNullOrEmpty(thinking))
                _sink.Emit("thinking", new JsonObject { ["role"] = Role, ["text"] = thinking.Length > 40_000 ? thinking[..40_000] : thinking });
            if (!string.IsNullOrEmpty(answer) || hasTools)
                _sink.Emit("message", new JsonObject { ["role"] = Role, ["text"] = answer.Length > 40_000 ? answer[..40_000] : answer, ["final"] = !hasTools });
        }

        var prompt = TryInt(result.Usage?["prompt_tokens"]) ?? 0;
        var completion = TryInt(result.Usage?["completion_tokens"]) ?? 0;
        var generating = TryDouble(result.Timings?["predicted_per_second"]);
        var reading = TryDouble(result.Timings?["prompt_per_second"]);
        var tps = generating is > 0 ? Math.Round(generating.Value, 2) : Math.Round(completion / Math.Max(elapsedSeconds, 1e-3), 2);

        var usageObj = new JsonObject
        {
            ["role"] = Role,
            ["prompt"] = prompt,
            ["completion"] = completion,
            ["tps"] = tps,
            ["prompt_tps"] = reading is > 0 ? Math.Round(reading.Value, 1) : null
        };
        _sink.Emit("usage", usageObj);

        if (body["messages"] is JsonArray msgsArr)
        {
            var nCtx = await ContextSizeAsync(ct).ConfigureAwait(false);
            _sink.Emit("context", new JsonObject
            {
                ["role"] = Role,
                ["n_ctx"] = nCtx,
                ["prompt_tokens"] = prompt,
                ["completion_tokens"] = completion,
                ["parts"] = ContextAndHistory.ContextParts(msgsArr, body["tools"] as JsonArray, prompt)
            });
        }
    }

    public async Task<bool> CompactAsync(
        string model,
        List<EngineMessage> messages,
        JsonObject sampling,
        JsonArray? tools,
        bool force = false,
        bool hasWorkingState = false,
        CancellationToken ct = default)
    {
        var first = messages.FindIndex(m => m.Role == "user");
        if (first < 0)
            return false;

        var starts = new List<int>();
        for (var i = first + 1; i < messages.Count; i++)
        {
            if (messages[i].Role == "assistant")
                starts.Add(i);
        }
        if (starts.Count == 0)
            return false;

        var before = ContextAndHistory.EstimateTokens(messages, tools, _calibratedCharsPerToken);
        var nCtx = await ContextSizeAsync(ct).ConfigureAwait(false);
        var maxTok = TryInt(sampling["max_tokens"]) ?? 0;
        var room = nCtx is int ctx && ctx > 0 ? Math.Max(ctx - maxTok, ctx / 2) : before;

        var firstContent = WorkingMemoryStore.StripRehydratedBlock(messages[first].Content);
        var markIdx = firstContent.IndexOf(WorkflowConstants.CompactMark, StringComparison.Ordinal);
        var task = markIdx >= 0 ? firstContent[..markIdx] : firstContent;
        var earlier = markIdx >= 0 ? firstContent[(markIdx + WorkflowConstants.CompactMark.Length)..] : "";

        var allowance = Math.Min(ContextAndHistory.SummaryTokens(room), room / 10);
        var headerMsgs = messages.Take(first).Append(new EngineMessage { Content = task }).ToList();
        var keepShare = hasWorkingState ? 0.35 : 0.50;
        var budget = (int)(room * keepShare) - ContextAndHistory.EstimateTokens(headerMsgs, tools, _calibratedCharsPerToken) - allowance;

        var cut = starts[^1];
        foreach (var idx in starts)
        {
            if (ContextAndHistory.EstimateTokens(messages.Skip(idx).ToList(), null, _calibratedCharsPerToken) <= budget)
            {
                cut = idx;
                break;
            }
        }

        var middle = messages.GetRange(first + 1, cut - (first + 1));
        if (middle.Count == 0 || (!force && ContextAndHistory.EstimateTokens(middle, null, _calibratedCharsPerToken) - allowance < 0.15 * room))
            return false;

        var head = $"TASK\n{ContextAndHistory.Clip(task)}\n\n" +
                   (!string.IsNullOrEmpty(earlier) ? $"EARLIER SUMMARY\n{earlier.Trim()}\n\n" : "") +
                   "STEPS SO FAR\n";
        var system = PromptLoader.PromptText("compactor.txt", _workflowRoot).Trim() + "\n\n" + WorkflowConstants.CompactPrompt;

        var summary = "";
        try
        {
            var render = ContextAndHistory.FitRender(ContextAndHistory.RenderHistory(middle), room, system.Length + head.Length);
            var prompt = new List<EngineMessage>
            {
                new() { Role = "system", Content = system },
                new() { Role = "user", Content = head + render }
            };
            var quiet = sampling.DeepClone().AsObject();
            quiet.Remove("reasoning_effort");
            quiet["max_tokens"] = ContextAndHistory.SummaryTokens(room);
            quiet["enable_thinking"] = false;

            var reply = await CompleteAsync(model, prompt, quiet, tools: null, eventsEnabled: false, allowAutoCompact: false, ct: ct).ConfigureAwait(false);
            summary = ReasoningUtils.AnswerText(reply.Content, reply.ReasoningContent);
        }
        catch (Exception ex) when (ex is WorkflowException or IOException or JsonException)
        {
            summary = "";
        }

        if (string.IsNullOrWhiteSpace(summary))
            summary = (!string.IsNullOrEmpty(earlier) ? earlier.Trim() + "\n\n" : "") + ContextAndHistory.ToolCallNote(middle);

        var updatedFirst = messages[first].Clone();
        updatedFirst.Content = task + WorkflowConstants.CompactMark + summary;

        var rebuilt = new List<EngineMessage>(messages.Take(first)) { updatedFirst };
        rebuilt.AddRange(messages.Skip(cut));
        messages.Clear();
        messages.AddRange(rebuilt);

        var after = ContextAndHistory.EstimateTokens(messages, tools, _calibratedCharsPerToken);
        _sink.Log($"[{(string.IsNullOrEmpty(Title) ? Role : Title)}] context compacted: {before} → {after} tokens");
        _sink.Emit("compacted", new JsonObject
        {
            ["role"] = Role,
            ["before"] = before,
            ["after"] = after
        });
        return true;
    }

    private static CompletionResult ParseCompletionPayload(JsonObject payload, bool streamed)
    {
        if (payload["choices"] is not JsonArray choices || choices.Count == 0 || choices[0] is not JsonObject choice)
            throw new WorkflowException($"Unexpected API response: {payload.ToJsonString()}");
        if (choice["message"] is not JsonObject msgObj)
            throw new WorkflowException($"Unexpected API response: {payload.ToJsonString()}");

        List<ToolCallRecord>? toolCalls = null;
        if (msgObj["tool_calls"] is JsonArray tcArr && tcArr.Count > 0)
        {
            toolCalls = [];
            foreach (var item in tcArr)
            {
                if (item is not JsonObject tc) continue;
                var fn = tc["function"]?.AsObject();
                toolCalls.Add(new ToolCallRecord
                {
                    Id = tc["id"]?.GetValue<string>() ?? "",
                    Type = tc["type"]?.GetValue<string>() ?? "function",
                    Function = new ToolCallFunction
                    {
                        Name = fn?["name"]?.GetValue<string>() ?? "",
                        Arguments = fn?["arguments"]?.GetValue<string>() ?? "{}"
                    }
                });
            }
        }

        var msg = new EngineMessage
        {
            Role = msgObj["role"]?.GetValue<string>() ?? "assistant",
            Content = msgObj["content"]?.ToString() ?? "",
            ReasoningContent = msgObj["reasoning_content"]?.GetValue<string>(),
            ToolCalls = toolCalls
        };

        return new CompletionResult
        {
            Message = msg,
            Usage = payload["usage"]?.AsObject(),
            Timings = payload["timings"]?.AsObject(),
            FinishReason = choice["finish_reason"]?.GetValue<string>(),
            Streamed = streamed
        };
    }

    private static int? TryInt(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return null;
    }

    private static double? TryDouble(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var p)) return p;
        }
        return null;
    }
}
