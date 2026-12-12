using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOrchestrator.Engine;

/// <summary>
/// Handle to a single in-process engine execution (chat turn, code turn, or lead project run),
/// supporting interactive launcher calls (approvals, browser, image gen, computer use),
/// live steering, permission updates, per-command stop, and turn cancellation.
/// </summary>
public sealed class ActiveTurnHandle
{
    internal ActiveTurnHandle(TurnInteractionBridge bridge, CancellationTokenSource cts, IWorkflowSink sink)
    {
        Bridge = bridge;
        Cts = cts;
        Sink = sink;
    }

    public TurnInteractionBridge Bridge { get; }
    public CancellationTokenSource Cts { get; }
    public IWorkflowSink Sink { get; }
    public Task<int> Task { get; internal set; } = System.Threading.Tasks.Task.FromResult(0);
    public bool IsBlind { get; internal set; }
    public bool IsEnded => Task.IsCompleted;

    internal ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> PendingCalls { get; } = new(StringComparer.Ordinal);

    public void Cancel()
    {
        try { Cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void DispatchLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        JsonObject? obj;
        try { obj = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { return; }
        if (obj is null)
            return;

        var id = obj["id"]?.ToString();
        if (!string.IsNullOrEmpty(id) && PendingCalls.TryGetValue(id, out var tcs))
        {
            tcs.TrySetResult(obj);
            return;
        }

        if (obj["stop_command"] is JsonValue sc && sc.TryGetValue<bool>(out var stopCmd) && stopCmd)
        {
            Bridge.CancelCommand();
            return;
        }

        if (obj["permissions"]?.ToString() is "ask" or "safe" or "all")
        {
            Bridge.LivePermissions = obj["permissions"]!.ToString();
            return;
        }

        if (obj.ContainsKey("steer"))
        {
            var text = obj["steer"]?.ToString() ?? "";
            var key = obj["key"]?.ToString() ?? "";
            List<string>? images = null;
            if (obj["images"] is JsonArray arr)
            {
                images = arr
                    .Select(x => x?.ToString() ?? "")
                    .Where(s => s.Length > 0)
                    .ToList();
            }
            Bridge.EnqueueSteer(key, text, images, blind: IsBlind, sink: Sink);
        }
    }

    internal void CancelAllPending()
    {
        foreach (var (_, tcs) in PendingCalls)
            tcs.TrySetCanceled();
        PendingCalls.Clear();
    }
}

/// <summary>
/// In-process replacement for spawning `python orchestrator.py` from MainWindow.
/// </summary>
public static class InProcessRunner
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IWorkflowSink CreateLineSink(Action<string> onLine) =>
        new CallbackWorkflowSink(
            (eventName, data) =>
            {
                var wire = new JsonObject { ["e"] = eventName };
                foreach (var kv in data)
                {
                    if (kv.Key != "e")
                        wire[kv.Key] = kv.Value?.DeepClone();
                }
                onLine(LauncherLogic.EventPrefix + wire.ToJsonString(WireJson));
            },
            line =>
            {
                if (line is null)
                    return;
                foreach (var part in line.Split('\n'))
                    onLine(part.TrimEnd('\r'));
            });

    public static JsonObject LoadConfig(string projectFolder)
    {
        var path = Path.Combine(projectFolder, "config.json");
        if (!File.Exists(path))
            throw new WorkflowException($"Missing config.json in {projectFolder}");
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject()
                   ?? throw new WorkflowException($"Invalid config.json in {projectFolder}");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new WorkflowException($"Could not read config.json: {ex.Message}", ex);
        }
    }

    public static JsonObject ParseRequest(string requestJson)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
            return new JsonObject();
        try
        {
            return JsonNode.Parse(requestJson)?.AsObject() ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            throw new WorkflowException($"Invalid request JSON: {ex.Message}", ex);
        }
    }

    public static ActiveTurnHandle StartTurn(
        Func<ActiveTurnHandle, CancellationToken, Task<int>> body,
        Action<string> onLine)
    {
        var cts = new CancellationTokenSource();
        var bridge = new TurnInteractionBridge();
        var sink = CreateLineSink(onLine);
        var handle = new ActiveTurnHandle(bridge, cts, sink);

        bridge.LauncherCallAsync = async (eventName, payload, callCt) =>
        {
            var id = Guid.NewGuid().ToString("N")[..12];
            var ev = payload.DeepClone().AsObject();
            ev["id"] = id;
            var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            handle.PendingCalls[id] = tcs;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, callCt);
            using var reg = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));
            sink.Emit(eventName, ev);
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                handle.PendingCalls.TryRemove(id, out _);
            }
        };

        handle.Task = Task.Run(async () =>
        {
            try
            {
                return await body(handle, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
            {
                return -1;
            }
            catch (Exception ex)
            {
                sink.Log($"ERROR: {ex.Message}");
                return 1;
            }
            finally
            {
                handle.CancelAllPending();
            }
        });

        return handle;
    }

    public static ActiveTurnHandle StartChatTurn(
        string workflowRoot,
        string folder,
        string requestJson,
        Action<string> onLine)
    {
        return StartTurn(async (handle, ct) =>
        {
            var config = LoadConfig(folder);
            var request = ParseRequest(requestJson);
            var role = request["worker"]?.ToString();
            if (string.IsNullOrWhiteSpace(role))
                role = "planner";
            handle.IsBlind = ImageAndExtras.VisionOff(config, role, workflowRoot: workflowRoot);
            return await ChatAndCodeWorkflow.RunChatAsync(config, request, handle.Bridge, handle.Sink, workflowRoot, ct).ConfigureAwait(false);
        }, onLine);
    }

    public static ActiveTurnHandle StartCodeTurn(
        string workflowRoot,
        string folder,
        string requestJson,
        Action<string> onLine)
    {
        return StartTurn(async (handle, ct) =>
        {
            var config = LoadConfig(folder);
            var request = ParseRequest(requestJson);
            var role = request["worker"]?.ToString();
            if (string.IsNullOrWhiteSpace(role))
                role = "planner";
            handle.IsBlind = ImageAndExtras.VisionOff(config, role, workflowRoot: workflowRoot);
            return await ChatAndCodeWorkflow.RunCodeAsync(config, request, handle.Bridge, handle.Sink, workflowRoot, ct).ConfigureAwait(false);
        }, onLine);
    }

    public static ActiveTurnHandle StartLeadProject(
        string workflowRoot,
        string projectRoot,
        bool once,
        string requestJson,
        Action<string> onLine)
    {
        return StartTurn(async (handle, ct) =>
        {
            var config = LoadConfig(projectRoot);
            var request = ParseRequest(requestJson);
            handle.IsBlind = ImageAndExtras.VisionOff(config, "planner", workflowRoot: workflowRoot);
            return await ChatAndCodeWorkflow.RunLeadProjectAsync(config, projectRoot, once, request, handle.Bridge, handle.Sink, workflowRoot, ct).ConfigureAwait(false);
        }, onLine);
    }

    public static Task LoadRoleAsync(
        string workflowRoot,
        string folder,
        string role,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var sink = CreateLineSink(onLine);
            var config = LoadConfig(folder);
            await ConfigAndRoles.LoadRoleAsync(config, role, sink, workflowRoot, ct).ConfigureAwait(false);
        }, ct);
    }

    internal static Task<LocalApi.Target> ApiTargetAsync(
        string workflowRoot,
        string folder,
        string role,
        bool onlyLoaded,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var sink = CreateLineSink(onLine);
            var config = LoadConfig(folder);
            var targetJson = await ConfigAndRoles.ApiTargetAsync(config, role, onlyLoaded, sink, workflowRoot, ct).ConfigureAwait(false);
            return LocalApi.ParseTarget(targetJson.ToJsonString(WireJson))
                   ?? throw new WorkflowException("The engine did not report the worker's target");
        }, ct);
    }

    internal static Task<OpenAiChatResult> ExecuteOpenAiChatAsync(
        string workflowRoot,
        string folder,
        JsonObject requestBody,
        Action<string> onLine,
        Func<string, bool, CancellationToken, Task>? onBeforeRoleLoad = null,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var sink = CreateLineSink(onLine);
            var config = LoadConfig(folder);
            return await OpenAiOrchestratorService.ExecuteChatCompletionAsync(
                config,
                requestBody,
                workflowRoot,
                sink,
                onBeforeRoleLoad,
                ct).ConfigureAwait(false);
        }, ct);
    }

    internal static Task<byte[]> UnloadAllVramAsync(
        Action<string> onLine,
        Func<CancellationToken, Task>? hostUnloadAsync = null,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var sink = CreateLineSink(onLine);
            return await OpenAiOrchestratorService.UnloadAllVramAsync(sink, hostUnloadAsync, ct).ConfigureAwait(false);
        }, ct);
    }
}
