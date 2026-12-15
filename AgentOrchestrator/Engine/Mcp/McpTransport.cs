using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOrchestrator.Engine.Mcp;

public sealed class McpRpcException : Exception
{
    public int Code { get; }

    public McpRpcException(int code, string message) : base(message)
    {
        Code = code;
    }
}

internal interface IMcpTransport : IAsyncDisposable
{
    event Action<string>? Disconnected;
    IReadOnlyList<string> RecentErrors { get; }
    Task ConnectAsync(CancellationToken ct);
    Task<JsonObject> SendRequestAsync(string method, JsonNode? @params, CancellationToken ct);
    Task SendNotificationAsync(string method, JsonNode? @params, CancellationToken ct);
}

internal sealed class StdioMcpTransport : IMcpTransport
{
    private readonly string _serverId;
    private readonly McpServerConfig _config;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly Queue<string> _stderrRing = new();
    private readonly object _stderrLock = new();

    private Process? _process;
    private StreamWriter? _stdin;
    private CancellationTokenSource? _readCts;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private long _nextId;
    private int _disconnectedFired;

    public event Action<string>? Disconnected;

    public StdioMcpTransport(string serverId, McpServerConfig config, Action<string>? log = null)
    {
        _serverId = serverId;
        _config = config;
        _log = log;
    }

    public IReadOnlyList<string> RecentErrors
    {
        get
        {
            lock (_stderrLock)
                return _stderrRing.ToArray();
        }
    }

    public Task ConnectAsync(CancellationToken ct)
    {
        var rawCmd = _config.Command?.Trim() ?? "";
        if (string.IsNullOrEmpty(rawCmd))
            throw new InvalidOperationException($"MCP server '{_serverId}' is missing 'command'.");

        var args = _config.Args ?? [];
        var customPath = _config.Env?.FirstOrDefault(p => p.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase)).Value;
        var resolved = ResolveExecutable(rawCmd, customPath) ?? rawCmd;
        var isBatch = OperatingSystem.IsWindows() &&
                      (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                       resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

        var psi = new ProcessStartInfo
        {
            FileName = isBatch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : resolved,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (isBatch)
        {
            psi.Arguments = BuildCmdArguments(resolved, args);
        }
        else
        {
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
        }

        if (_config.Env is { Count: > 0 })
        {
            foreach (var (k, v) in _config.Env)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is not null)
                    psi.Environment[k] = Environment.ExpandEnvironmentVariables(v);
            }
        }

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start MCP command '{rawCmd}'.");
        _stdin = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false,
            NewLine = "\n",
        };

        _readCts = new CancellationTokenSource();
        var loopToken = _readCts.Token;
        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(loopToken), CancellationToken.None);
        _stderrTask = Task.Run(() => ReadStderrLoopAsync(loopToken), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task<JsonObject> SendRequestAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetCanceled(ct);
        });

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (@params is not null)
            payload["params"] = @params.DeepClone();

        try
        {
            await WriteLineAsync(payload.ToJsonString(), ct).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["error"] is JsonObject errObj)
        {
            var code = errObj["code"]?.GetValue<int?>() ?? -32000;
            var msg = errObj["message"]?.ToString() ?? "MCP JSON-RPC error";
            throw new McpRpcException(code, msg);
        }

        return response["result"] as JsonObject ?? new JsonObject();
    }

    public async Task SendNotificationAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (@params is not null)
            payload["params"] = @params.DeepClone();

        await WriteLineAsync(payload.ToJsonString(), ct).ConfigureAwait(false);
    }

    private async Task WriteLineAsync(string jsonLine, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new InvalidOperationException("MCP stdio transport is not connected.");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stdin.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(CancellationToken ct)
    {
        var reason = "process exited";
        try
        {
            var reader = _process!.StandardOutput;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] != '{')
                    continue;

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(trimmed) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (msg is null)
                    continue;

                if (TryGetRpcId(msg["id"], out var rpcId) && _pending.TryRemove(rpcId, out var tcs))
                    tcs.TrySetResult(msg);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            reason = ex.Message;
        }
        finally
        {
            if (_process is { HasExited: true } p)
            {
                var errTail = RecentErrors.Count > 0 ? $" ({RecentErrors[^1]})" : "";
                reason = $"process exited with code {p.ExitCode}{errTail}";
            }
            FailPendingAndNotify(reason);
        }
    }

    private async Task ReadStderrLoopAsync(CancellationToken ct)
    {
        try
        {
            var reader = _process!.StandardError;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                lock (_stderrLock)
                {
                    if (_stderrRing.Count >= 30)
                        _stderrRing.Dequeue();
                    _stderrRing.Enqueue(line);
                }
                _log?.Invoke($"[mcp:{_serverId}] {line}");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void FailPendingAndNotify(string reason)
    {
        var ex = new IOException($"MCP server '{_serverId}' {reason}");
        foreach (var key in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(key, out var tcs))
                tcs.TrySetException(ex);
        }
        if (Interlocked.Exchange(ref _disconnectedFired, 1) == 0)
            Disconnected?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        _readCts?.Cancel();
        try { _stdin?.Close(); } catch { }
        if (_process is { } p)
        {
            try
            {
                if (!p.HasExited && !p.WaitForExit(250))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1000);
                }
            }
            catch { }
            p.Dispose();
            _process = null;
        }
        if (_stdoutTask is not null)
        {
            try { await _stdoutTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
        }
        if (_stderrTask is not null)
        {
            try { await _stderrTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
        }
        _readCts?.Dispose();
        _writeLock.Dispose();
    }

    internal static string? ResolveExecutable(string command, string? extraPath = null)
    {
        var expanded = Environment.ExpandEnvironmentVariables(command.Trim().Trim('"'));
        if (string.IsNullOrEmpty(expanded))
            return null;

        var pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IEnumerable<string> Candidates(string basePath)
        {
            yield return basePath;
            if (OperatingSystem.IsWindows() && !Path.HasExtension(basePath))
            {
                foreach (var ext in pathExt)
                    yield return basePath + ext;
            }
        }

        if (Path.IsPathRooted(expanded) || expanded.Contains(Path.DirectorySeparatorChar) || expanded.Contains(Path.AltDirectorySeparatorChar))
        {
            foreach (var c in Candidates(expanded))
            {
                if (File.Exists(c))
                    return Path.GetFullPath(c);
            }
            return null;
        }

        var pathEnv = string.IsNullOrEmpty(extraPath)
            ? (Environment.GetEnvironmentVariable("PATH") ?? "")
            : $"{extraPath}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH") ?? ""}";

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleanDir = dir.Trim('"');
            if (cleanDir.Length == 0)
                continue;
            foreach (var c in Candidates(Path.Combine(cleanDir, expanded)))
            {
                try
                {
                    if (File.Exists(c))
                        return c;
                }
                catch { }
            }
        }
        return null;
    }

    internal static string BuildCmdArguments(string resolvedBatchPath, IReadOnlyList<string> args)
    {
        static string QuotePart(string s)
        {
            if (s.Length == 0) return "\"\"";
            return s.IndexOfAny([' ', '\t', '"', '&', '|', '(', ')', '<', '>', '^']) >= 0
                ? $"\"{s.Replace("\"", "\\\"")}\""
                : s;
        }

        var sb = new StringBuilder("/d /s /c \"");
        sb.Append(QuotePart(resolvedBatchPath));
        foreach (var arg in args)
        {
            sb.Append(' ');
            sb.Append(QuotePart(arg));
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static bool TryGetRpcId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out id))
                return true;
            if (v.TryGetValue<int>(out var i))
            {
                id = i;
                return true;
            }
            if (v.TryGetValue<string>(out var s) && long.TryParse(s, out id))
                return true;
        }
        return false;
    }
}

internal sealed class HttpMcpTransport : IMcpTransport
{
    private readonly string _serverId;
    private readonly McpServerConfig _config;
    private readonly Action<string>? _log;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _ssePending = new();
    private readonly Queue<string> _errorRing = new();
    private readonly object _errorLock = new();

    private Uri _baseUri = null!;
    private Uri? _legacyPostUri;
    private string? _sessionId;
    private long _nextId;
    private bool _useLegacySse;
    private CancellationTokenSource? _sseCts;
    private Task? _sseTask;
    private int _disconnectedFired;

    public event Action<string>? Disconnected;

    public HttpMcpTransport(string serverId, McpServerConfig config, Action<string>? log = null)
    {
        _serverId = serverId;
        _config = config;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public IReadOnlyList<string> RecentErrors
    {
        get
        {
            lock (_errorLock)
                return _errorRing.ToArray();
        }
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (!Uri.TryCreate(_config.Url?.Trim() ?? "", UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"MCP server '{_serverId}' has invalid URL '{_config.Url}'.");
        _baseUri = uri;
        _useLegacySse = string.Equals(_config.Type, "sse", StringComparison.OrdinalIgnoreCase);

        if (_useLegacySse)
            await OpenLegacySseAsync(ct).ConfigureAwait(false);
    }

    public async Task<JsonObject> SendRequestAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (@params is not null)
            payload["params"] = @params.DeepClone();

        if (_useLegacySse)
            return await SendViaLegacySseAsync(id, payload, ct).ConfigureAwait(false);

        using var req = CreateRequest(HttpMethod.Post, _baseUri, payload);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (resp.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotAcceptable && _sseTask is null)
        {
            _log?.Invoke($"[mcp:{_serverId}] HTTP POST returned {(int)resp.StatusCode}; switching to legacy HTTP+SSE transport");
            _useLegacySse = true;
            await OpenLegacySseAsync(ct).ConfigureAwait(false);
            return await SendViaLegacySseAsync(id, payload, ct).ConfigureAwait(false);
        }

        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sessionVals))
        {
            var sid = sessionVals.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
                _sessionId = sid;
        }

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            RecordError($"HTTP {(int)resp.StatusCode}: {errBody}");
            throw new HttpRequestException($"MCP HTTP {(int)resp.StatusCode} from '{_serverId}': {errBody}");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        JsonObject? rpcResponse;
        if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            rpcResponse = await ReadFirstSseMatchAsync(stream, id, ct).ConfigureAwait(false);
        }
        else
        {
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            rpcResponse = string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw) as JsonObject;
        }

        if (rpcResponse is null)
            throw new IOException($"MCP HTTP server '{_serverId}' returned an empty response for {method}.");

        if (rpcResponse["error"] is JsonObject errObj)
            throw new McpRpcException(errObj["code"]?.GetValue<int?>() ?? -32000, errObj["message"]?.ToString() ?? "MCP JSON-RPC error");

        return rpcResponse["result"] as JsonObject ?? new JsonObject();
    }

    public async Task SendNotificationAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (@params is not null)
            payload["params"] = @params.DeepClone();

        var target = _useLegacySse ? (_legacyPostUri ?? _baseUri) : _baseUri;
        using var req = CreateRequest(HttpMethod.Post, target, payload);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sessionVals))
        {
            var sid = sessionVals.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
                _sessionId = sid;
        }
        if ((int)resp.StatusCode >= 400 && resp.StatusCode != HttpStatusCode.Accepted)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            RecordError($"HTTP {(int)resp.StatusCode} notification: {errBody}");
        }
    }

    private async Task OpenLegacySseAsync(CancellationToken ct)
    {
        _sseCts?.Cancel();
        _sseCts = new CancellationTokenSource();
        var endpointReady = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var reg = ct.Register(() => endpointReady.TrySetCanceled(ct));
        _sseTask = Task.Run(() => RunLegacySseLoopAsync(endpointReady, _sseCts.Token), CancellationToken.None);
        _legacyPostUri = await endpointReady.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> SendViaLegacySseAsync(long id, JsonObject payload, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ssePending[id] = tcs;
        using var reg = ct.Register(() =>
        {
            if (_ssePending.TryRemove(id, out var removed))
                removed.TrySetCanceled(ct);
        });

        try
        {
            using var req = CreateRequest(HttpMethod.Post, _legacyPostUri ?? _baseUri, payload);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"MCP SSE POST {(int)resp.StatusCode}: {body}");
            }

            // Some servers reply directly in HTTP response instead of streaming over SSE.
            var ctType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (ctType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(raw) && JsonNode.Parse(raw) is JsonObject directObj &&
                    StdioMcpTransport.TryGetRpcId(directObj["id"], out var did) && did == id)
                {
                    _ssePending.TryRemove(id, out _);
                    tcs.TrySetResult(directObj);
                }
            }
        }
        catch
        {
            _ssePending.TryRemove(id, out _);
            throw;
        }

        var response = await tcs.Task.ConfigureAwait(false);
        if (response["error"] is JsonObject errObj)
            throw new McpRpcException(errObj["code"]?.GetValue<int?>() ?? -32000, errObj["message"]?.ToString() ?? "MCP JSON-RPC error");

        return response["result"] as JsonObject ?? new JsonObject();
    }

    private async Task RunLegacySseLoopAsync(TaskCompletionSource<Uri> endpointReady, CancellationToken ct)
    {
        var reason = "SSE stream closed";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _baseUri);
            req.Headers.Accept.ParseAdd("text/event-stream");
            ApplyCustomHeaders(req);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"MCP SSE GET {(int)resp.StatusCode}: {err}");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string eventType = "message";
            var dataSb = new StringBuilder();

            void DispatchEvent()
            {
                var data = dataSb.ToString().TrimEnd('\r', '\n');
                dataSb.Clear();
                if (data.Length == 0)
                {
                    eventType = "message";
                    return;
                }
                if (eventType.Equals("endpoint", StringComparison.OrdinalIgnoreCase))
                {
                    if (Uri.TryCreate(_baseUri, data.Trim(), out var postUri))
                        endpointReady.TrySetResult(postUri);
                }
                else
                {
                    try
                    {
                        if (JsonNode.Parse(data) is JsonObject obj &&
                            StdioMcpTransport.TryGetRpcId(obj["id"], out var rpcId) &&
                            _ssePending.TryRemove(rpcId, out var tcs))
                        {
                            tcs.TrySetResult(obj);
                        }
                    }
                    catch (JsonException) { }
                }
                eventType = "message";
            }

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                if (line.Length == 0)
                {
                    DispatchEvent();
                    continue;
                }
                if (line.StartsWith(':'))
                    continue;
                if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                    eventType = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    dataSb.AppendLine(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
            endpointReady.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            RecordError(reason);
            endpointReady.TrySetException(ex);
        }
        finally
        {
            var err = new IOException($"MCP SSE server '{_serverId}' {reason}");
            foreach (var key in _ssePending.Keys.ToList())
            {
                if (_ssePending.TryRemove(key, out var tcs))
                    tcs.TrySetException(err);
            }
            if (Interlocked.Exchange(ref _disconnectedFired, 1) == 0)
                Disconnected?.Invoke(reason);
        }
    }

    private static async Task<JsonObject?> ReadFirstSseMatchAsync(Stream stream, long targetId, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var dataSb = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                break;
            if (line.Length == 0)
            {
                if (TryParseSseChunk(dataSb, targetId, out var found))
                    return found;
                continue;
            }
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                dataSb.AppendLine(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
        }
        return TryParseSseChunk(dataSb, targetId, out var tailFound) ? tailFound : null;
    }

    private static bool TryParseSseChunk(StringBuilder sb, long targetId, out JsonObject? match)
    {
        match = null;
        var raw = sb.ToString().Trim();
        sb.Clear();
        if (raw.Length == 0 || raw == "[DONE]")
            return false;
        try
        {
            if (JsonNode.Parse(raw) is JsonObject obj &&
                StdioMcpTransport.TryGetRpcId(obj["id"], out var rpcId) &&
                rpcId == targetId)
            {
                match = obj;
                return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, JsonObject payload)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (!string.IsNullOrEmpty(_sessionId))
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        ApplyCustomHeaders(req);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private void ApplyCustomHeaders(HttpRequestMessage req)
    {
        if (_config.Headers is not { Count: > 0 })
            return;
        foreach (var (k, v) in _config.Headers)
        {
            if (!string.IsNullOrWhiteSpace(k) && v is not null)
                req.Headers.TryAddWithoutValidation(k.Trim(), Environment.ExpandEnvironmentVariables(v));
        }
    }

    private void RecordError(string message)
    {
        lock (_errorLock)
        {
            if (_errorRing.Count >= 30)
                _errorRing.Dequeue();
            _errorRing.Enqueue(message);
        }
        _log?.Invoke($"[mcp:{_serverId}] {message}");
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(_sessionId) && _baseUri is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                using var req = new HttpRequestMessage(HttpMethod.Delete, _baseUri);
                req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
                ApplyCustomHeaders(req);
                await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        _sseCts?.Cancel();
        if (_sseTask is not null)
        {
            try { await _sseTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); } catch { }
        }
        _sseCts?.Dispose();
        _http.Dispose();
    }
}
