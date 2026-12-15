using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOrchestrator.Engine.Mcp;

public enum McpServerState
{
    Disabled,
    Disconnected,
    Connecting,
    Connected,
    Error,
}

public sealed record McpServerSnapshot(
    string Id,
    McpServerConfig Config,
    McpServerState State,
    int ToolCount,
    IReadOnlyList<McpToolInfo> Tools,
    string? Error,
    string ServerTitle);

public sealed class McpManager
{
    public static McpManager Shared { get; } = new();

    private readonly string? _configPathOverride;

    public McpManager(string? configPathOverride = null)
    {
        _configPathOverride = configPathOverride;
    }

    private sealed class Entry
    {
        public required string Id { get; init; }
        public required McpServerConfig Config { get; set; }
        public McpSession? Session { get; set; }
        public McpServerState State { get; set; } = McpServerState.Disconnected;
        public string? Error { get; set; }
        public IReadOnlyList<McpToolInfo> Tools { get; set; } = [];
        public string ServerTitle { get; set; } = "";
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public CancellationTokenSource? ConnectCts { get; set; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private McpConfigFile _config = new();

    public event Action? StateChanged;
    public event Action<string>? LogMessage;

    private void RaiseChanged() => StateChanged?.Invoke();
    private void EmitLog(string msg) => LogMessage?.Invoke(msg);

    public IReadOnlyList<McpServerSnapshot> GetSnapshots()
    {
        lock (_lock)
        {
            return _entries.Values
                .OrderBy(e => e.Config.Disabled ? 1 : 0)
                .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .Select(e => new McpServerSnapshot(
                    e.Id,
                    e.Config.Clone(),
                    e.Config.Disabled ? McpServerState.Disabled : e.State,
                    e.Tools.Count,
                    e.Tools,
                    e.Error,
                    string.IsNullOrEmpty(e.ServerTitle) ? e.Id : e.ServerTitle))
                .ToList();
        }
    }

    public List<string> EnabledIds()
    {
        lock (_lock)
        {
            return _entries.Values
                .Where(e => !e.Config.Disabled)
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .Select(e => e.Id)
                .ToList();
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var loaded = McpConfigStore.Load(_configPathOverride);
        await ApplyConfigAsync(loaded, ct).ConfigureAwait(false);
    }

    public async Task ReloadFromDiskAsync(CancellationToken ct = default)
    {
        var loaded = McpConfigStore.Load(_configPathOverride);
        await ApplyConfigAsync(loaded, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? Error)> SaveRawJsonAndReloadAsync(string rawJson, CancellationToken ct = default)
    {
        if (!McpConfigStore.TrySaveRawJson(rawJson, out var parsed, out var err, _configPathOverride) || parsed is null)
            return (false, err ?? "Invalid mcp.json");
        await ApplyConfigAsync(parsed, ct).ConfigureAwait(false);
        return (true, null);
    }

    public async Task<(int Added, int Updated, int Skipped)> ImportFromLmStudioAndReloadAsync(CancellationToken ct = default)
    {
        var cfg = McpConfigStore.ImportFromLmStudio(out var added, out var updated, out var skipped, targetPath: _configPathOverride);
        await ApplyConfigAsync(cfg, ct).ConfigureAwait(false);
        return (added, updated, skipped);
    }

    public async Task SetDisabledAsync(string id, bool disabled, CancellationToken ct = default)
    {
        Entry? entry;
        McpConfigFile snapshotCfg;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out entry))
                return;
            entry.Config.Disabled = disabled;
            _config.McpServers[entry.Id] = entry.Config.Clone();
            snapshotCfg = _config;
        }
        McpConfigStore.SaveAtomic(snapshotCfg, _configPathOverride);
        RaiseChanged();

        if (disabled)
            await DisconnectEntryAsync(entry).ConfigureAwait(false);
        else
            await ConnectEntryAsync(entry, ct).ConfigureAwait(false);
    }

    public async Task RestartServerAsync(string id, CancellationToken ct = default)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out entry))
                return;
        }
        await DisconnectEntryAsync(entry).ConfigureAwait(false);
        if (!entry.Config.Disabled)
            await ConnectEntryAsync(entry, ct).ConfigureAwait(false);
    }

    public async Task RefreshToolsAsync(string id, CancellationToken ct = default)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out entry))
                return;
        }
        if (entry.Config.Disabled)
            return;

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        var holding = true;
        try
        {
            if (entry.Session is null || entry.State != McpServerState.Connected)
            {
                holding = false;
                entry.Gate.Release();
                await ConnectEntryAsync(entry, ct).ConfigureAwait(false);
                return;
            }
            await entry.Session.RefreshToolsAsync(ct).ConfigureAwait(false);
            entry.Tools = entry.Session.Tools;
            entry.Error = null;
            RaiseChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            entry.Error = ex.Message;
            entry.State = McpServerState.Error;
            RaiseChanged();
        }
        finally
        {
            if (holding)
                entry.Gate.Release();
        }
    }

    public async Task RemoveServerAsync(string id, CancellationToken ct = default)
    {
        Entry? entry;
        McpConfigFile snapshotCfg;
        lock (_lock)
        {
            if (!_entries.Remove(id, out entry))
                return;
            _config.McpServers.Remove(id);
            snapshotCfg = _config;
        }
        McpConfigStore.SaveAtomic(snapshotCfg, _configPathOverride);
        RaiseChanged();
        await DisconnectEntryAsync(entry).ConfigureAwait(false);
        entry.Gate.Dispose();
    }

    public void DisconnectAll()
    {
        List<Entry> snapshot;
        lock (_lock)
            snapshot = _entries.Values.ToList();

        foreach (var entry in snapshot)
        {
            try
            {
                entry.ConnectCts?.Cancel();
                entry.Session?.DisposeAsync().AsTask().Wait(TimeSpan.FromMilliseconds(800));
                entry.Session = null;
            }
            catch { }
        }
    }

    // Builds ONLY enabled servers' tools for a turn, filtering by request["mcp_servers"] when present.
    public (List<JsonObject> Tools, Dictionary<string, ToolHandler> Handlers, string Note) BuildToolsetForRequest(
        JsonObject? request,
        ISet<string> reservedNames,
        IWorkflowSink? sink = null,
        CancellationToken ct = default)
    {
        HashSet<string>? requestedIds = null;
        if (request?["mcp_servers"] is JsonArray explicitIds)
        {
            requestedIds = new HashSet<string>(
                explicitIds.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            if (requestedIds.Count == 0)
                return ([], new(StringComparer.Ordinal), "");
        }

        List<Entry> targets;
        lock (_lock)
        {
            targets = _entries.Values
                .Where(e => !e.Config.Disabled && (requestedIds is null || requestedIds.Contains(e.Id)))
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (targets.Count == 0)
            return ([], new(StringComparer.Ordinal), "");

        // Ensure enabled selected servers are connected (best-effort short bound if not yet connected).
        var needConnect = targets.Where(e => e.State is McpServerState.Disconnected or McpServerState.Connecting).ToList();
        if (needConnect.Count > 0)
        {
            try
            {
                using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                shortCts.CancelAfter(TimeSpan.FromSeconds(12));
                Task.WhenAll(needConnect.Select(e => EnsureConnectedAsync(e, shortCts.Token))).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                sink?.Log($"[mcp] timed out waiting for some MCP servers; proceeding with ready servers.");
            }
        }

        var usedNames = new HashSet<string>(reservedNames, StringComparer.OrdinalIgnoreCase);
        var toolSchemas = new List<JsonObject>();
        var handlers = new Dictionary<string, ToolHandler>(StringComparer.Ordinal);
        var serverSummaries = new List<string>();

        foreach (var entry in targets)
        {
            if (entry.State != McpServerState.Connected || entry.Tools.Count == 0)
                continue;

            var exposedForServer = new List<string>();
            foreach (var rawTool in entry.Tools)
            {
                var exposed = usedNames.Contains(rawTool.ExposedName)
                    ? McpSchemaHelper.SanitizeExposedName(entry.Id, rawTool.OriginalName, usedNames)
                    : rawTool.ExposedName;
                usedNames.Add(exposed);

                var tool = exposed == rawTool.ExposedName
                    ? rawTool
                    : rawTool with { ExposedName = exposed };

                toolSchemas.Add(McpSchemaHelper.ToOpenAiTool(tool));
                exposedForServer.Add(exposed);

                var capturedEntry = entry;
                var capturedToolName = rawTool.OriginalName;
                handlers[exposed] = async (args, callCt) =>
                {
                    return await InvokeToolWithReconnectAsync(capturedEntry, capturedToolName, args, callCt).ConfigureAwait(false);
                };
            }

            if (exposedForServer.Count > 0)
                serverSummaries.Add($"- {entry.Id}: {string.Join(", ", exposedForServer)}");
        }

        if (toolSchemas.Count == 0)
            return ([], new(StringComparer.Ordinal), "");

        var note = "MCP INTEGRATIONS\nConnected MCP servers and their tools (call these tools directly when the task benefits):\n" +
                   string.Join("\n", serverSummaries);
        return (toolSchemas, handlers, note);
    }

    private async Task<ToolResult> InvokeToolWithReconnectAsync(Entry entry, string toolName, JsonObject args, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (entry.Config.Disabled)
                throw new WorkflowException($"MCP server '{entry.Id}' was disabled.");

            await EnsureConnectedAsync(entry, ct).ConfigureAwait(false);
            var session = entry.Session;
            if (session is null || entry.State != McpServerState.Connected)
                throw new WorkflowException($"MCP server '{entry.Id}' is unavailable: {entry.Error ?? "not connected"}");

            try
            {
                return await session.CallToolAsync(toolName, args, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && ex is not OperationCanceledException and not McpRpcException)
            {
                EmitLog($"[mcp:{entry.Id}] call to '{toolName}' failed ({ex.Message}); reconnecting...");
                await DisconnectEntryAsync(entry).ConfigureAwait(false);
            }
        }
        throw new WorkflowException($"MCP call '{toolName}' on '{entry.Id}' failed after reconnect.");
    }

    private async Task ApplyConfigAsync(McpConfigFile nextConfig, CancellationToken ct)
    {
        List<Entry> toDisconnect = [];
        List<Entry> toConnect = [];

        lock (_lock)
        {
            _config = nextConfig;
            var removedIds = _entries.Keys.Where(k => !nextConfig.McpServers.ContainsKey(k)).ToList();
            foreach (var rid in removedIds)
            {
                if (_entries.Remove(rid, out var old))
                    toDisconnect.Add(old);
            }

            foreach (var (id, srvCfg) in nextConfig.McpServers)
            {
                var cloned = srvCfg.Clone();
                if (_entries.TryGetValue(id, out var existing))
                {
                    var changed = !ServerConfigEquals(existing.Config, cloned);
                    var wasDisabled = existing.Config.Disabled;
                    existing.Config = cloned;
                    if (cloned.Disabled)
                    {
                        toDisconnect.Add(existing);
                    }
                    else if (changed || wasDisabled || existing.State is McpServerState.Disconnected or McpServerState.Error)
                    {
                        if (changed)
                            toDisconnect.Add(existing);
                        toConnect.Add(existing);
                    }
                }
                else
                {
                    var entry = new Entry
                    {
                        Id = id,
                        Config = cloned,
                        State = cloned.Disabled ? McpServerState.Disabled : McpServerState.Disconnected,
                        ServerTitle = id,
                    };
                    _entries[id] = entry;
                    if (!cloned.Disabled)
                        toConnect.Add(entry);
                }
            }
        }

        RaiseChanged();

        foreach (var d in toDisconnect.Distinct())
            await DisconnectEntryAsync(d).ConfigureAwait(false);

        if (toConnect.Count > 0)
            await Task.WhenAll(toConnect.Distinct().Select(e => ConnectEntryAsync(e, ct))).ConfigureAwait(false);
    }

    private async Task EnsureConnectedAsync(Entry entry, CancellationToken ct)
    {
        if (entry.Config.Disabled)
            return;
        if (entry.State == McpServerState.Connected && entry.Session is not null)
            return;
        await ConnectEntryAsync(entry, ct).ConfigureAwait(false);
    }

    private async Task ConnectEntryAsync(Entry entry, CancellationToken ct)
    {
        if (entry.Config.Disabled)
            return;

        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (entry.Config.Disabled)
            {
                entry.State = McpServerState.Disabled;
                RaiseChanged();
                return;
            }
            if (entry.State == McpServerState.Connected && entry.Session is not null)
                return;

            entry.ConnectCts?.Cancel();
            entry.ConnectCts?.Dispose();
            entry.ConnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            entry.ConnectCts.CancelAfter(TimeSpan.FromSeconds(45));

            if (entry.Session is { } oldSession)
            {
                entry.Session = null;
                await oldSession.DisposeAsync().ConfigureAwait(false);
            }

            entry.State = McpServerState.Connecting;
            entry.Error = null;
            RaiseChanged();

            var session = new McpSession(entry.Id, entry.Config.Clone(), EmitLog);
            session.Disconnected += reason =>
            {
                if (!ReferenceEquals(entry.Session, session))
                    return;
                if (!entry.Config.Disabled && entry.State == McpServerState.Connected)
                {
                    entry.State = McpServerState.Error;
                    entry.Error = reason;
                    RaiseChanged();
                }
            };

            await session.ConnectAndDiscoverAsync(entry.ConnectCts.Token).ConfigureAwait(false);
            entry.Session = session;
            entry.Tools = session.Tools;
            entry.ServerTitle = session.ServerTitle;
            entry.State = McpServerState.Connected;
            entry.Error = null;
            EmitLog($"[mcp:{entry.Id}] connected ({entry.Tools.Count} tool(s))");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested == false)
        {
            entry.State = McpServerState.Error;
            entry.Error = ex is OperationCanceledException ? "Connection timed out" : ex.Message;
            entry.Tools = [];
            if (entry.Session is { } failed)
            {
                entry.Session = null;
                try { await failed.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            EmitLog($"[mcp:{entry.Id}] error: {entry.Error}");
        }
        finally
        {
            entry.Gate.Release();
            RaiseChanged();
        }
    }

    private async Task DisconnectEntryAsync(Entry entry)
    {
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            entry.ConnectCts?.Cancel();
            if (entry.Session is { } s)
            {
                entry.Session = null;
                await s.DisposeAsync().ConfigureAwait(false);
            }
            entry.Tools = [];
            entry.Error = null;
            entry.State = entry.Config.Disabled ? McpServerState.Disabled : McpServerState.Disconnected;
        }
        catch { }
        finally
        {
            entry.Gate.Release();
            RaiseChanged();
        }
    }

    private static bool ServerConfigEquals(McpServerConfig a, McpServerConfig b)
    {
        if (!string.Equals(a.Command, b.Command, StringComparison.Ordinal) ||
            !string.Equals(a.Url, b.Url, StringComparison.Ordinal) ||
            !string.Equals(a.Type, b.Type, StringComparison.OrdinalIgnoreCase))
            return false;

        var argsA = a.Args ?? [];
        var argsB = b.Args ?? [];
        if (!argsA.SequenceEqual(argsB, StringComparer.Ordinal))
            return false;

        return DictEquals(a.Env, b.Env) && DictEquals(a.Headers, b.Headers);
    }

    private static bool DictEquals(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        var da = a ?? [];
        var db = b ?? [];
        if (da.Count != db.Count)
            return false;
        foreach (var (k, v) in da)
        {
            if (!db.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
