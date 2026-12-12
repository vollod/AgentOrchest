using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace AgentOrchestrator;

// Settings > Connections > Local API for my apps (LocalApi.cs): an OpenAI-compatible server on 127.0.0.1:AppSettings.LocalApiPort for
// this PC's own programs, with optional bearer key (ApiKeys under LocalApi.KeyName: read from the store, never left in the environment).
public partial class MainWindow
{
    private LocalApi.Server? _localApi;
    private Func<string> _localApiStateText = () => Loc.T("common.off");

    internal string? LocalApiKey() => ApiKeys.Get(LocalApi.KeyName);
    private volatile string? _localApiKey; // what the server checks: read from the store on start, replaced by New key
    private volatile CancellationTokenSource? _localApiCts; // the --api-target / orchestrator run now: StopLocalApi cancels it
    private bool _localApiLoading; // UI thread: an app's call is making its worker ready (LocalApiTargetAsync); turns and Load models wait

    // Test seams (--webapp-smoke): in place of the engine's --api-target run, and of the picture job.
    internal Func<string, bool, CancellationToken, Task<LocalApi.Target>>? _localApiTargetTest;
    internal Func<ImageSettings, CancellationToken, Task<List<ImageShare.Picture>>>? _localApiGenerateTest;
    private int _localApiStreams; // app streams to a local worker now (Interlocked): ChatModelsInUse

    private void InitLocalApi()
    {
        if (_settings.LocalApi)
            StartLocalApi();
        else
            RefreshLocalApi();
    }

    private void LocalApiToggle_Click(object sender, RoutedEventArgs e)
    {
        if (LocalApiToggle.IsChecked == true)
            StartLocalApi();
        else
        {
            StopLocalApi();
            _settings.LocalApi = false;
            _settings.Save();
            RefreshLocalApi();
        }
    }

    // The switch stays on when the port is taken (the state says why), so the next start tries again.
    private void StartLocalApi()
    {
        StopLocalApi();
        _localApiKey = LocalApiKey();
        if (_localApiKey is not { Length: > 0 })
            NewLocalApiKey();
        var port = _settings.LocalApiPort is > 0 and < 65536 ? _settings.LocalApiPort : LocalApi.DefaultPort;
        var server = new LocalApi.Server(port, () => _localApiKey, LocalApiRoute, () => _settings.LocalApiRequireKey);
        if (server.Start())
        {
            _localApi = server;
            _localApiStateText = () => Loc.T("local_api.listening", port);
        }
        else
            _localApiStateText = () => Loc.T("local_api.port_in_use", port);
        _settings.LocalApi = true;
        _settings.Save();
        RefreshLocalApi();
    }

    // Idempotent.
    private void StopLocalApi()
    {
        _localApi?.Dispose();
        _localApi = null;
        _localApiStateText = () => Loc.T("common.off");
        try { _localApiCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void RefreshLocalApi()
    {
        LocalApiToggle.IsChecked = _settings.LocalApi;
        LocalApiRequireKeyToggle.IsChecked = _settings.LocalApiRequireKey;
        if (!LocalApiPortBox.IsKeyboardFocusWithin)
        {
            var port = _settings.LocalApiPort is > 0 and < 65536 ? _settings.LocalApiPort : LocalApi.DefaultPort;
            LocalApiPortBox.Text = port.ToString(CultureInfo.InvariantCulture);
        }
        LocalApiStateText.Text = _localApiStateText();
        LocalApiKeyBox.Text = _localApi is not null ? _localApiKey ?? "" : "";
    }

    // ApiKeys.Save also sets the variable; this key stays out of the environment (the workers' processes inherit it).
    private void NewLocalApiKey()
    {
        var key = ModelShare.NewKey();
        ApiKeys.Save(LocalApi.KeyName, "Default", key);
        Environment.SetEnvironmentVariable(LocalApi.KeyName, null);
        _localApiKey = key;
    }

    private void LocalApiCopy_Click(object sender, RoutedEventArgs e) => CopyToClipboard(LocalApiKeyBox.Text, Loc.T("local_api.key_copied"), Loc.T("local_api.no_key_yet"));

    // The server checks _localApiKey: the old key stops working at once.
    private void LocalApiNewKey_Click(object sender, RoutedEventArgs e)
    {
        NewLocalApiKey();
        RefreshLocalApi();
        Toast(Loc.T("local_api.new_key_toast"));
    }

    private void LocalApiPortApply_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LocalApiPortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
        {
            Toast(Loc.T("local_api.port_invalid"), "#F7C873");
            RefreshLocalApi();
            return;
        }
        _settings.LocalApiPort = port;
        _settings.Save();
        if (_settings.LocalApi)
            StartLocalApi();
        else
            RefreshLocalApi();
        Toast(Loc.T("local_api.port_updated", port));
    }

    private void LocalApiRequireKey_Click(object sender, RoutedEventArgs e)
    {
        _settings.LocalApiRequireKey = LocalApiRequireKeyToggle.IsChecked == true;
        _settings.Save();
        RefreshLocalApi();
    }

    private async Task LocalApiRoute(HttpListenerContext ctx)
    {
        var (method, path) = (ctx.Request.HttpMethod, ctx.Request.Url?.AbsolutePath.TrimEnd('/') ?? "");
        if (method == "GET" && path == "/v1/models")
        {
            var payload = await Dispatcher.InvokeAsync(() =>
            {
                ScanImageFolder();
                return Engine.OpenAiOrchestratorService.BuildModelsPayload(
                    config: null,
                    cardRoles: _cards.Select(c => (c.Role, c.Title)),
                    imageModels: ImageShare.Models(_imgLocal).Select(m => (m.Id, m.Name)));
            });
            await LocalApiReply(ctx, 200, JsonSerializer.SerializeToUtf8Bytes(payload));
            return;
        }
        if (method == "POST" && path == "/v1/chat/completions")
            await LocalApiChat(ctx);
        else if (method == "POST" && path == "/v1/unload")
            await LocalApiUnloadAsync(ctx);
        else if (method == "POST" && path == "/v1/images/generations")
            await LocalApiImages(ctx);
        else
            await LocalApiReply(ctx, 404, LocalApi.Error("Unknown route"));
    }

    // The request's JSON object; null with the reply sent (413 over LocalApi.MaxBody, 400 not a JSON object).
    private static async Task<JsonObject?> LocalApiBody(HttpListenerContext ctx)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        for (int read; buffer.Length <= LocalApi.MaxBody && (read = await ctx.Request.InputStream.ReadAsync(chunk)) > 0;)
            buffer.Write(chunk, 0, read);
        if (buffer.Length > LocalApi.MaxBody)
        {
            await LocalApiReply(ctx, 413, LocalApi.Error("The body is over 25 MB"));
            return null;
        }
        buffer.Position = 0;
        try
        {
            if (JsonNode.Parse(buffer) is JsonObject body)
                return body;
        }
        catch (JsonException) { }
        await LocalApiReply(ctx, 400, LocalApi.Error("The body is not a JSON object"));
        return null;
    }

    private static readonly HttpClient LocalApiHttp = new(new SocketsHttpHandler { MaxResponseDrainSize = 0 }) { Timeout = Timeout.InfiniteTimeSpan }; // a stream has no overall cap; a hang-up closes the upstream at once (no drain)
    private readonly SemaphoreSlim _localApiTargets = new(1, 1); // one engine target at a time: two app calls never load at once

    // POST /v1/chat/completions: routes agent-orchestrator-auto / fast / vision through multi-role Engine orchestration,
    // and direct worker names cleanly to their model endpoint.
    private async Task LocalApiChat(HttpListenerContext ctx)
    {
        if (await LocalApiBody(ctx) is not { } body)
            return;
        var model = body["model"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;
        if (Engine.OpenAiOrchestratorService.ResolveMode(model) is { } mode)
        {
            await LocalApiOrchestrateAsync(ctx, body, mode);
            return;
        }
        var (role, roles, timeout, autoLoad) = await Dispatcher.InvokeAsync(() =>
        {
            var role = LocalApi.ResolveWorker(model, _cards.Select(c => (c.Role, c.Title)));
            var config = role is null ? "" : ActiveConfigPath();
            string text;
            try { text = config.Length > 0 ? File.ReadAllText(config) : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = ""; }
            return (role, string.Join(", ", _cards.Select(c => c.Role)), role is null ? 0 : LocalApi.TimeoutSeconds(text, role), role is not null && LocalApi.AutoLoads(text, role));
        });
        if (role is null)
        {
            var available = string.Join(", ", Engine.OpenAiOrchestratorService.AllModes) + (roles.Length > 0 ? ", " + roles : "");
            await LocalApiReply(ctx, 400, LocalApi.Error($"No worker named \"{model}\": use one of {available}"));
            return;
        }
        LocalApi.Target target;
        try { target = await LocalApiTargetAsync(role, autoLoad); }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (e.Message.StartsWith("busy:", StringComparison.Ordinal))
            {
                ctx.Response.AddHeader("Retry-After", "10");
                await LocalApiReply(ctx, 503, LocalApi.Error("AO is busy with another model; retry when its turn ends", "server_error"));
            }
            else
                await LocalApiReply(ctx, 400, LocalApi.Error(e.Message)); // the engine's own text: a key name at most, never a value
            return;
        }
        // AO's own llama-server: no key. A remote's key comes from its variable; one written in config.json is not sent (its 401 comes back).
        var local = Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out var url) && url.IsLoopback && target.KeyEnv.Length == 0;
        var secret = local || target.KeyEnv.Length == 0 ? null : Environment.GetEnvironmentVariable(target.KeyEnv);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(LocalApi.MergeBody(target.Defaults, body, target.Model).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (local || secret is { Length: > 0 })
            request.Headers.Authorization = new("Bearer", local ? "no-key" : secret);
        if (local)
            Interlocked.Increment(ref _localApiStreams);
        try
        {
            HttpResponseMessage upstream;
            try
            {
                using var headers = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                upstream = await LocalApiHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                var why = e is TaskCanceledException ? $"no answer within {timeout} seconds" : LocalApi.Scrub(e.Message, secret);
                await Dispatcher.InvokeAsync(() => Log($"Local API: {role} failed: {why}"));
                await LocalApiReply(ctx, 502, LocalApi.Error($"The worker's API failed: {why}", "server_error"));
                return;
            }
            // disposing the upstream reply (on return, or the app hanging up) closes its connection: the worker stops. HttpListener reports
            // a hang-up only when a write fails, so one before the first chunk (the worker still loading or thinking) is seen only then
            using (upstream)
            {
                var response = ctx.Response;
                response.StatusCode = (int)upstream.StatusCode;
                response.ContentType = upstream.Content.Headers.ContentType?.ToString();
                await using var source = await upstream.Content.ReadAsStreamAsync();
                if (!upstream.IsSuccessStatusCode)
                {
                    var error = Encoding.UTF8.GetBytes(LocalApi.Scrub(await new StreamReader(source).ReadToEndAsync(), secret));
                    response.ContentLength64 = error.Length;
                    await response.OutputStream.WriteAsync(error);
                    return;
                }
                response.SendChunked = true;
                var buffer = new byte[16384];
                for (int read; (read = await source.ReadAsync(buffer)) > 0;)
                {
                    try
                    {
                        await response.OutputStream.WriteAsync(buffer.AsMemory(0, read));
                        await response.OutputStream.FlushAsync();
                    }
                    catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { return; } // the app hung up
                }
            }
        }
        catch (Exception e)
        {
            await Dispatcher.InvokeAsync(() => Log($"Local API: {role} failed: {LocalApi.Scrub(e.Message, secret)}"));
            throw;
        }
        finally
        {
            if (local)
                Interlocked.Decrement(ref _localApiStreams);
        }
    }

    // The worker's target from the engine (--api-target, at most 10 minutes), one at a time. While the models work (a turn, a run,
    // Load models) it may only reuse a loaded server ("busy:" otherwise); else _localApiLoading holds a turn or Load models back
    // until it is done, and the GPU is freed for a local (auto_load) worker's model as Load models does.
    private async Task<LocalApi.Target> LocalApiTargetAsync(string role, bool autoLoad)
    {
        await _localApiTargets.WaitAsync();
        string? temp = null;
        var loading = false;
        try
        {
            using var cap = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cap.Token);
            var (busy, folder) = await Dispatcher.InvokeAsync(() =>
            {
                var busy = ModelsWorking || _loadingRole is not null;
                _localApiLoading = loading = !busy;
                if (_localApiTargetTest is not null)
                    return (busy, "");
                if (_workflowRoot is null)
                    throw new InvalidOperationException("The engine folder is not set");
                var prepared = LauncherLogic.PrepareChatFolder(SelectedProjectPath(), _workflowRoot, CurrentWorkers(), out _);
                temp = prepared.IsTemp ? prepared.Path : null;
                if (!busy && autoLoad)
                    FreeGpuForChat();
                ApplyRuntimeEnvironment();
                return (busy, prepared.Path);
            });
            if (_localApiTargetTest is { } test)
                return await test(role, busy, cap.Token);
            _localApiCts = linked;
            try
            {
                return await Engine.InProcessRunner.ApiTargetAsync(_workflowRoot!, folder, role, busy, _ => { }, linked.Token);
            }
            catch (OperationCanceledException) when (cap.IsCancellationRequested)
            {
                throw new InvalidOperationException("The engine took over 10 minutes to make the worker ready");
            }
            catch (Engine.WorkflowException ex)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }
        }
        finally
        {
            _localApiCts = null;
            if (loading)
                _ = Dispatcher.BeginInvoke(() => _localApiLoading = false);
            _localApiTargets.Release();
            if (temp is not null)
                try { Directory.Delete(temp, true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task LocalApiOrchestrateAsync(HttpListenerContext ctx, JsonObject body, string mode)
    {
        var stream = body["stream"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb;
        await _localApiTargets.WaitAsync();
        string? temp = null;
        var loading = false;
        var counted = false;
        var freedOnce = false;
        try
        {
            using var cap = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cap.Token);
            var (busy, folder) = await Dispatcher.InvokeAsync(() =>
            {
                var busy = ModelsWorking || _loadingRole is not null;
                if (busy)
                    return (true, "");
                if (_workflowRoot is null)
                    throw new InvalidOperationException("The engine folder is not set");
                _localApiLoading = loading = true;
                var prepared = LauncherLogic.PrepareChatFolder(SelectedProjectPath(), _workflowRoot, CurrentWorkers(), out _);
                temp = prepared.IsTemp ? prepared.Path : null;
                ApplyRuntimeEnvironment();
                return (false, prepared.Path);
            });
            if (busy)
            {
                ctx.Response.AddHeader("Retry-After", "10");
                await LocalApiReply(ctx, 503, LocalApi.Error("AO is busy with another model; retry when its turn ends", "server_error"));
                return;
            }
            _localApiCts = linked;
            Interlocked.Increment(ref _localApiStreams);
            counted = true;
            var result = await Engine.InProcessRunner.ExecuteOpenAiChatAsync(
                _workflowRoot!,
                folder,
                body,
                line =>
                {
                    if (!line.StartsWith(LauncherLogic.EventPrefix, StringComparison.Ordinal))
                        _ = Dispatcher.BeginInvoke(() => Log($"Local API ({mode}): {line}"));
                },
                async (_, _, _) =>
                {
                    if (freedOnce)
                        return;
                    freedOnce = true;
                    await Dispatcher.InvokeAsync(FreeGpuForChat);
                },
                linked.Token);
            if (stream)
                await Engine.OpenAiOrchestratorService.StreamChatCompletionAsync(ctx.Response, result, linked.Token);
            else
                await LocalApiReply(ctx, 200, Engine.OpenAiOrchestratorService.SerializeChatCompletion(result));
        }
        catch (Engine.WorkflowException ex)
        {
            await LocalApiReply(ctx, 400, LocalApi.Error(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            await LocalApiReply(ctx, 400, LocalApi.Error(ex.Message));
        }
        catch (OperationCanceledException)
        {
            await LocalApiReply(ctx, 503, LocalApi.Error("The request was cancelled", "server_error"));
        }
        finally
        {
            _localApiCts = null;
            if (counted)
                Interlocked.Decrement(ref _localApiStreams);
            if (loading)
                _ = Dispatcher.BeginInvoke(() => _localApiLoading = false);
            _localApiTargets.Release();
            if (temp is not null)
                try { Directory.Delete(temp, true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }

    // POST /v1/unload: unloads all loaded GPU models (llama-server, image server, Chatterbox, shared models) for Universal 3D Hub VRAM handoff.
    private async Task LocalApiUnloadAsync(HttpListenerContext ctx)
    {
        try { _localApiCts?.Cancel(); } catch (ObjectDisposedException) { }
        var locked = await _localApiTargets.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            var payload = await Engine.InProcessRunner.UnloadAllVramAsync(
                line => _ = Dispatcher.BeginInvoke(() => Log($"Local API (unload): {line}")),
                async ct =>
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        StopLocalServer();
                        if (!ImageBusy)
                            StopImageServer();
                        if (_freeGpuChatterbox?.Loaded() ?? Chatterbox.Loaded)
                            _ = Task.Run(_freeGpuChatterbox?.Unload ?? Chatterbox.Unload);
                    });
                    if (_settings.ShareModels)
                        await UnloadSharedChatModelsAsync(ct);
                });
            await Dispatcher.InvokeAsync(() => Log("Local API: unloaded VRAM via POST /v1/unload"));
            await LocalApiReply(ctx, 200, payload);
        }
        finally
        {
            if (locked)
                _localApiTargets.Release();
        }
    }

    // POST /v1/images/generations: one picture job through the Images page (its status line, its GPU rule), in a temp folder; while
    // another picture is being made the call waits its turn. Local image models only; the page's own settings are left as they are.
    private async Task LocalApiImages(HttpListenerContext ctx)
    {
        if (await LocalApiBody(ctx) is not { } body)
            return;
        string? Text(string name) => body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        double? Number(string name) => body[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        var size = LocalApi.ParseSize(Text("size"));
        var refused = Text("response_format") is { } format && format != "b64_json" ? "Only response_format b64_json is supported"
            : string.IsNullOrWhiteSpace(Text("prompt")) ? "The prompt is empty"
            : body["size"] is not null && size is null ? "size must be \"WxH\", each from 64 to 4096" : null;
        if (refused is not null)
        {
            await LocalApiReply(ctx, 400, LocalApi.Error(refused));
            return;
        }
        // ponytail: HttpListener reports an app that hung up only when a write fails, so a waiting or running call is not given up early
        while (true)
        {
            var (done, status, reply) = await await Dispatcher.InvokeAsync(async () =>
            {
                if (ImageBusy) // checked and taken on the UI thread at once
                    return (false, 0, Array.Empty<byte>());
                ScanImageFolder();
                if (ImagesView.Children.Count == 0)
                    BuildImagesPage();
                var page = ReadImageSettings();
                var (pick, pickLocal) = ImageChoice(_imgRecipe.SelectedIndex); // the page's local pick, also while it shows a remote or shared model
                var id = Text("model") ?? (pickLocal.Length > 0 ? "local:" + Path.GetFileName(pickLocal) : pick.Id);
                if (ImageShare.Resolve(id, _imgLocal) is not var (recipe, local))
                    return (true, 400, LocalApi.Error($"No such image model: {id}"));
                var run = ImageShare.Run(new ImageSettings
                {
                    Prompt = Text("prompt")!, Negative = Text("negative_prompt") ?? "", Aspect = "Custom", Width = size?.W ?? page.Width, Height = size?.H ?? page.Height,
                    Steps = (int)Math.Clamp(Number("steps") ?? page.Steps, 1, 100), Cfg = Number("cfg_scale") ?? page.Cfg, Seed = (long)Math.Max(Number("seed") ?? -1, -1),
                    Batch = (int)Math.Clamp(Number("n") ?? 1, 1, ImageGen.MaxBatch), Sampler = page.Sampler, Scheduler = page.Scheduler, LowVram = page.LowVram,
                }, recipe, local);
                var pictures = _localApiGenerateTest is { } test ? await test(run, CancellationToken.None)
                    : await GenerateInTempAsync(run, "an app", ct => FreeGpuForImageAsync(run, ct), CancellationToken.None);
                return pictures is null ? (true, 500, LocalApi.Error(_imgStatus.Text, "server_error"))
                    : (true, 200, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        data = pictures.Select(p => new { b64_json = p.Png, revised_prompt = (string?)null, seed = p.Seed }),
                    }));
            });
            if (done)
            {
                await LocalApiReply(ctx, status, reply);
                return;
            }
            await Task.Delay(500);
        }
    }

    // Before a desktop turn or Load models: an app's call making its worker ready finishes first (it may stop the model in use).
    // Completes at once, without yielding, when none is.
    private async Task LocalApiLoadDone()
    {
        if (_localApiLoading)
            Toast(Loc.T("local_api.waiting_load"), "#F7C873");
        while (_localApiLoading)
            await Task.Delay(200);
    }

    private static async Task LocalApiReply(HttpListenerContext ctx, int status, byte[] body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = body.Length;
        await ctx.Response.OutputStream.WriteAsync(body);
    }

    // --webapp-smoke: the switch starts and stops the server on a free port with its key; /v1/models needs the key; New key replaces it;
    // a port in use is reported; the key never reaches the environment.
    internal async Task<bool> LocalApiSmoke()
    {
        static bool Fail(string what) { Console.Error.WriteLine($"webapp-smoke: local api: {what}"); return false; }
        void Click(bool on)
        {
            LocalApiToggle.IsChecked = on;
            LocalApiToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        static int FreePort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var (on, port, requireKey) = (_settings.LocalApi, _settings.LocalApiPort, _settings.LocalApiRequireKey);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        async Task<(int, string)> Get(int at, string? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{at}/v1/models");
            if (key is not null)
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            using var response = await http.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        HttpListener? blocker = null;
        try
        {
            _settings.LocalApiRequireKey = true;
            var p = _settings.LocalApiPort = FreePort();
            Click(true);
            var key = LocalApiKeyBox.Text;
            if (_localApi is null || LocalApiStateText.Text != $"Listening on http://127.0.0.1:{p}/v1" || key.Length != 43 || !AppSettings.Load().LocalApi ||
                Environment.GetEnvironmentVariable(LocalApi.KeyName) is not null || key != LocalApiKey())
                return Fail($"on: running {_localApi is not null}, state {LocalApiStateText.Text}, key length {key.Length}, env {Environment.GetEnvironmentVariable(LocalApi.KeyName) is not null}");
            if ((await Get(p, null)).Item1 != 401 || (await Get(p, "wrong")).Item1 != 401)
                return Fail("/v1/models without the key");
            var (status, body) = await Get(p, key);
            if (status != 200)
                return Fail($"/v1/models with the key: {status}");
            using (var doc = JsonDocument.Parse(body))
            {
                var data = doc.RootElement.GetProperty("data").EnumerateArray().ToList();
                var chat = data.Where(m => m.GetProperty("kind").GetString() == "chat").Select(m => m.GetProperty("id").GetString()).ToList();
                var orch = data.Where(m => m.GetProperty("kind").GetString() == "orchestrator").Select(m => m.GetProperty("id").GetString()).ToList();
                if (!_cards.Select(c => c.Role).All(chat.Contains) || chat.Count != _cards.Count)
                    return Fail($"the workers listed: {string.Join(",", chat)}");
                if (!Engine.OpenAiOrchestratorService.AllModes.All(orch.Contains))
                    return Fail($"the orchestrator modes listed: {string.Join(",", orch)}");
            }
            LocalApiRequireKeyToggle.IsChecked = false;
            LocalApiRequireKeyToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if ((await Get(p, null)).Item1 != 200)
                return Fail("optional Bearer key mode failed");
            LocalApiRequireKeyToggle.IsChecked = true;
            LocalApiRequireKeyToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if ((await Get(p, null)).Item1 != 401)
                return Fail("restoring required Bearer key mode failed");

            LocalApiNewKey_Click(this, new RoutedEventArgs());
            var fresh = LocalApiKeyBox.Text;
            if (fresh == key || fresh.Length != 43 || (await Get(p, key)).Item1 != 401 || (await Get(p, fresh)).Item1 != 200)
                return Fail("New key");
            if (!await LocalApiRoutesSmoke(p, fresh))
                return false;

            Click(false);
            if (_localApi is not null || LocalApiStateText.Text != "Off" || AppSettings.Load().LocalApi)
                return Fail($"off: {LocalApiStateText.Text}");
            try { await Get(p, fresh); return Fail("still answering when off"); } catch (HttpRequestException) { }

            var taken = _settings.LocalApiPort = FreePort();
            blocker = new HttpListener();
            blocker.Prefixes.Add($"http://127.0.0.1:{taken}/");
            blocker.Start();
            Click(true);
            if (_localApi is not null || LocalApiStateText.Text != $"Port {taken} is in use by another program")
                return Fail($"port in use: {LocalApiStateText.Text}");
            Click(false);
            if (LocalApiStateText.Text != "Off")
                return Fail($"off after in use: {LocalApiStateText.Text}");
            return true;
        }
        finally
        {
            blocker?.Close();
            StopLocalApi();
            (_settings.LocalApi, _settings.LocalApiPort, _settings.LocalApiRequireKey) = (on, port, requireKey);
            _settings.Save();
            RefreshLocalApi();
        }
    }

    // --webapp-smoke, while the server listens on port with key: chat through a fake upstream (streamed as it comes, the worker's key sent,
    // an error relayed scrubbed, the busy rule, an app hanging up), and pictures through a fake job.
    private async Task<bool> LocalApiRoutesSmoke(int port, string key)
    {
        static bool Fail(string what) { Console.Error.WriteLine($"webapp-smoke: local api: {what}"); return false; }
        string[] lines = ["data: {\"n\":1}\n\n", "data: {\"n\":2}\n\n", "data: [DONE]\n\n"];
        var (fakeAuth, fakeBody, fakeStatus, lastWritten, slow) = ("", "", 200, false, false);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var fakePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var fake = new HttpListener();
        fake.Prefixes.Add($"http://127.0.0.1:{fakePort}/");
        fake.Start();
        _ = Task.Run(async () =>
        {
            while (fake.IsListening)
            {
                HttpListenerContext c;
                try { c = await fake.GetContextAsync(); } catch (Exception) { return; }
                try
                {
                    fakeAuth = c.Request.Headers["Authorization"] ?? "";
                    fakeBody = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                    c.Response.StatusCode = fakeStatus;
                    if (fakeStatus != 200)
                    {
                        c.Response.ContentType = "application/json";
                        await c.Response.OutputStream.WriteAsync("bad key sk-smoke"u8.ToArray());
                        continue;
                    }
                    lastWritten = false;
                    c.Response.ContentType = "text/event-stream";
                    c.Response.SendChunked = true;
                    // slow: a 10 s stream of the first line every 100 ms (a long reply), to see the API stop reading when the app hangs up
                    var chunks = slow ? Enumerable.Repeat(lines[0], 100).ToArray() : lines;
                    for (var i = 0; i < chunks.Length; i++)
                    {
                        if (i > 0)
                            await Task.Delay(slow ? 100 : 200);
                        lastWritten = i == chunks.Length - 1;
                        await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(chunks[i]));
                        await c.Response.OutputStream.FlushAsync();
                    }
                }
                catch (Exception) { } // the API hung up
                finally { try { c.Response.Close(); } catch (Exception) { } }
            }
        });
        var target = new LocalApi.Target($"http://127.0.0.1:{fakePort}/v1", "real-id", "AO_SMOKE_KEY", JsonNode.Parse("""{"temperature":0.4}""")!.AsObject());
        var asked = new List<(string Role, bool OnlyLoaded)>();
        var loadingSeen = new List<bool>(); // _localApiLoading while the engine's target is asked for
        ImageSettings? generated = null;
        var settingsBefore = JsonSerializer.Serialize(_settings.ImageGen);
        _localApiTargetTest = (role, onlyLoaded, _) =>
        {
            asked.Add((role, onlyLoaded));
            loadingSeen.Add(_localApiLoading);
            return onlyLoaded ? throw new InvalidOperationException($"busy: {role} is not loaded and loading it would swap out another model") : Task.FromResult(target);
        };
        _localApiGenerateTest = (run, _) =>
        {
            generated = run;
            return Task.FromResult(new List<ImageShare.Picture> { new("cGljdHVyZQ==", 7) });
        };
        Environment.SetEnvironmentVariable("AO_SMOKE_KEY", "sk-smoke");
        using var http = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 }) { Timeout = TimeSpan.FromSeconds(20) }; // a disposed reply hangs up at once, not drained
        Task<HttpResponseMessage> Post(string path, string json)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }
        var planner = _cards.First().Role;
        var chat = $$"""{"model":"{{planner}}","stream":true,"temperature":1,"messages":[{"role":"user","content":"hi"}]}""";
        try
        {
            using (var response = await Post("/v1/chat/completions", chat))
            {
                if ((int)response.StatusCode != 200 || response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                    return Fail($"chat: {(int)response.StatusCode} {response.Content.Headers.ContentType} {await response.Content.ReadAsStringAsync()}");
                using var stream = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[4096];
                var first = await stream.ReadAsync(buffer);
                if (first == 0 || lastWritten)
                    return Fail("chat: the first chunk came only after the last was written");
                using var all = new MemoryStream();
                all.Write(buffer, 0, first);
                await stream.CopyToAsync(all);
                if (Encoding.UTF8.GetString(all.ToArray()) != string.Concat(lines))
                    return Fail($"chat: the stream changed: {Encoding.UTF8.GetString(all.ToArray())}");
            }
            var sent = JsonNode.Parse(fakeBody)!;
            if (fakeAuth != "Bearer sk-smoke" || sent["model"]?.GetValue<string>() != "real-id" || sent["temperature"]?.GetValue<double>() != 1 || asked.Count != 1 || asked[0] != (planner, false) ||
                loadingSeen[0] != true || _localApiLoading)
                return Fail($"chat upstream: {fakeAuth} {fakeBody} {string.Join(",", asked)}, loading {string.Join(",", loadingSeen)} then {_localApiLoading}");

            // a desktop turn and Load models wait while an app's call loads its worker (each then returns at once: busy)
            (_localApiLoading, _chatBusy) = (true, true);
            var turn = RunTurn(_chat, "hi", planner, _ => "{}", LauncherLogic.BuildChatStartInfo, "Chat");
            var load = LoadRoleAsync(planner, "Planner");
            await Task.Delay(400);
            var waited = !turn.IsCompleted && !load.IsCompleted;
            _localApiLoading = false;
            if (!waited || await turn || await Task.WhenAny(load, Task.Delay(2000)) != load)
                return Fail($"a turn while an app's model loads: waited {waited}");
            _chatBusy = false;

            using (var response = await Post("/v1/chat/completions", chat.Replace(planner, "nope")))
            {
                var text = await response.Content.ReadAsStringAsync();
                if ((int)response.StatusCode != 400 || !_cards.All(c => text.Contains(c.Role)))
                    return Fail($"unknown worker: {(int)response.StatusCode} {text}");
            }

            fakeStatus = 401;
            using (var response = await Post("/v1/chat/completions", chat))
            {
                var text = await response.Content.ReadAsStringAsync();
                if ((int)response.StatusCode != 401 || text != "bad key ***")
                    return Fail($"upstream error: {(int)response.StatusCode} {text}");
            }
            fakeStatus = 200;

            _chatBusy = true;
            using (var response = await Post("/v1/chat/completions", chat))
                if ((int)response.StatusCode != 503 || response.Headers.RetryAfter?.Delta != TimeSpan.FromSeconds(10) || asked[^1] != (planner, true) || loadingSeen[^1])
                    return Fail($"busy: {(int)response.StatusCode} {response.Headers.RetryAfter} {asked[^1]} loading {loadingSeen[^1]}");
            _chatBusy = false;

            target = target with { KeyEnv = "" }; // AO's own llama-server: a local stream
            slow = true;
            using (var response = await Post("/v1/chat/completions", chat))
            {
                using var stream = await response.Content.ReadAsStreamAsync();
                if ((int)response.StatusCode != 200 || await stream.ReadAsync(new byte[4096]) == 0 || Volatile.Read(ref _localApiStreams) != 1 || !ChatModelsInUse ||
                    fakeAuth != "Bearer no-key")
                    return Fail($"local stream: {(int)response.StatusCode}, streams {_localApiStreams}, {fakeAuth}");
            } // the app hangs up after the first chunk: within ~1 s (of the 10 s stream) the API's write fails and it stops
            var hungUp = DateTime.UtcNow;
            while (DateTime.UtcNow - hungUp < TimeSpan.FromSeconds(1.5) && Volatile.Read(ref _localApiStreams) != 0)
                await Task.Delay(50);
            if (Volatile.Read(ref _localApiStreams) != 0)
                return Fail($"a hang-up: still streaming {(DateTime.UtcNow - hungUp).TotalMilliseconds:0} ms later");
            slow = false;
            using (var response = await Post("/v1/chat/completions", chat))
                if ((int)response.StatusCode != 200 || await response.Content.ReadAsStringAsync() != string.Concat(lines))
                    return Fail($"after a hang-up: {(int)response.StatusCode}");
            for (var wait = 0; wait < 20 && Volatile.Read(ref _localApiStreams) != 0; wait++)
                await Task.Delay(100);
            if (Volatile.Read(ref _localApiStreams) != 0)
                return Fail($"streams left counted: {_localApiStreams}");

            using (var response = await Post("/v1/images/generations", """{"prompt":"a cat","size":"512x512","n":1}"""))
            {
                var text = await response.Content.ReadAsStringAsync();
                var picture = (int)response.StatusCode == 200 ? JsonNode.Parse(text)?["data"]?[0] : null;
                if (picture?["b64_json"]?.GetValue<string>() != "cGljdHVyZQ==" || generated is not { Width: 512, Height: 512, Batch: 1, Prompt: "a cat" })
                    return Fail($"images: {(int)response.StatusCode} {text}");
            }
            using (var response = await Post("/v1/images/generations", """{"prompt":"a cat","response_format":"url"}"""))
                if ((int)response.StatusCode != 400)
                    return Fail($"images as url: {(int)response.StatusCode}");
            using (var response = await Post("/v1/images/generations", """{"prompt":" "}"""))
                if ((int)response.StatusCode != 400)
                    return Fail($"images with no prompt: {(int)response.StatusCode}");
            if (JsonSerializer.Serialize(_settings.ImageGen) != settingsBefore)
                return Fail("images changed the page's settings");
            var prevStub = _stopServerStub;
            var stopCalls = 0;
            _stopServerStub = () => stopCalls++;
            try
            {
                using var unloadResp = await Post("/v1/unload", "{}");
                var unloadText = await unloadResp.Content.ReadAsStringAsync();
                if ((int)unloadResp.StatusCode != 200 || JsonNode.Parse(unloadText)?["unloaded"]?.GetValue<bool>() != true || stopCalls < 1)
                    return Fail($"unload: {(int)unloadResp.StatusCode} {unloadText} stops={stopCalls}");
            }
            finally
            {
                _stopServerStub = prevStub;
            }
            return true;
        }
        finally
        {
            (_localApiTargetTest, _localApiGenerateTest, _chatBusy) = (null, null, false);
            Environment.SetEnvironmentVariable("AO_SMOKE_KEY", null);
            fake.Stop();
        }
    }
}
