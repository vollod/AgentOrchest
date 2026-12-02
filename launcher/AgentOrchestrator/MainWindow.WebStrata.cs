using System.Text.Json;
using System.Windows;

namespace AgentOrchestrator;

// The phone app's Start Strata button (web/js/strata.js): GET /api/strata = the title bar pill's state, POST {"action":"start"|"stop"}
// runs the pill's start or stop (MainWindow.Strata.cs) when the state calls for it, so the phone runs the desktop's own start and stop.
public partial class MainWindow
{
    // UI thread. A connected PC first asks the primary, since its mirror only refreshes every 10 s while the window shows.
    private async Task<(int, object)> WebStrata()
    {
        if (_settings.ShareHost.Length > 0 && !_strataPolling)
            await StrataPollAsync();
        return (200, WebStrataState());
    }

    private object WebStrataState() => new
    {
        state = _strataState,
        error = _strataError,
        seconds = _strataState == "starting" ? (int)(DateTime.Now - _strataSince).TotalSeconds : 0,
        vision = _settings.StrataVision, // the last choices, as the PC's Strata popover shows them
        projection = _settings.StrataProjection,
        context = _settings.StrataContext,
        contexts = Strata.Contexts,
    };

    private async Task<(int, object)> WebStrataSet(JsonElement body)
    {
        var action = WebField(body, "action");
        if (action is not ("start" or "stop"))
            return (400, new { error = "The body is not {\"action\":\"start\"|\"stop\"}" });
        if (action == "start" && _strataState == "off")
        {
            if (body.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var size) && Strata.Contexts.Contains(size))
                _settings.StrataContext = size; // saved with the toggles by StrataStartAsync, as the PC's window does; anything else: the saved one
            await StrataStartAsync(WebBool(body, "vision") ?? _settings.StrataVision, WebBool(body, "projection") ?? _settings.StrataProjection); // no popover on the PC
        }
        else if (action == "stop" && _strataState != "off")
            await StrataPressAsync(); // not off: the press stops it
        return action == "start" && _strataState == "off"
            ? (500, new { error = _strataError.Length > 0 ? _strataError : "Strata did not start" })
            : (200, WebStrataState());
    }

    // --strata-smoke, after StrataSmoke: the phone's GET and POST start and stop Strata through the pill's code (a fake CLI).
    internal async Task<bool> WebStrataSmoke()
    {
        bool Fail(string why) { Console.Error.WriteLine("strata-smoke (web): " + why); return false; }
        var fake = "stopped";
        var windows = 0;
        Strata.Runner = (_, _, args, _) =>
        {
            var line = string.Join(' ', args);
            if (line == "profile list")
                return Task.FromResult((0, "smoke-profile  0000\n"));
            if (line.StartsWith("launch --list-presets"))
                return Task.FromResult((0, """{"ok": true, "presets": [{"name": "Best Speed"}]}"""));
            if (line.StartsWith("launch --status"))
                return Task.FromResult((0, fake == "stopped" ? """{"ok": true, "running": []}"""
                    : """{"ok": true, "running": [{"name": "best-speed", "profile": "launch-best-speed", "state": "starting"}]}"""));
            if (line.StartsWith("launch --preset"))
            {
                fake = "loading";
                windows += Dispatcher.Invoke(() => OwnedWindows.OfType<DialogShell>().Count(w => w.IsVisible) + (_strataPopover is { IsOpen: true } ? 1 : 0)); // the phone's start opens nothing on the PC
            }
            if (line.StartsWith("launch --stop") || line.StartsWith("runtime stop"))
                fake = "stopped";
            return Task.FromResult(line.StartsWith("runtime status")
                ? fake == "stopped" ? (3, """{"ok": false, "error": {"code": 3, "message": "not running"}}""")
                : (0, $$"""{"ok": true, "state": "{{fake}}", "generation_ready": {{(fake == "ready" ? "true" : "false")}}, "api_url": "http://127.0.0.1:1"}""")
                : (0, """{"ok": true}"""));
        };
        string Json((int Status, object Body) r) => r.Status + " " + JsonSerializer.Serialize(r.Body);
        var api = (string method, object? body) => WebApi(method, "/api/strata", new Dictionary<string, string>(),
            body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body), "application/json", null);

        if (Json(await api("GET", null)) is var off && !off.StartsWith("200 {\"state\":\"off\""))
            return Fail("GET before a start: " + off);
        if (Json(await api("POST", new { action = "start" })) is var started && !started.StartsWith("200 {\"state\":\"starting\"") || !StrataText.Text.StartsWith("Strata 0:"))
            return Fail($"POST start: {started}, the pill shows \"{StrataText.Text}\"");
        await api("POST", new { action = "start" }); // already starting: no second press (it would stop Strata)
        if (_strataState != "starting")
            return Fail("a second start stopped Strata: " + _strataState);
        fake = "ready";
        for (var i = 0; i < 100 && _strataState != "running"; i++)
            await Task.Delay(100);
        if (Json(await api("GET", null)) is var running && !running.StartsWith("200 {\"state\":\"running\""))
            return Fail("GET once ready: " + running);
        if (Json(await api("POST", new { action = "stop" })) is var stopped && !stopped.StartsWith("200 {\"state\":\"off\"") || System.Windows.Automation.AutomationProperties.GetName(StrataPill) != "Strata: off")
            return Fail($"POST stop: {stopped}, the pill shows \"{StrataText.Text}\"");
        if (windows != 0)
            return Fail("the phone's start opened a window or the popover on the PC");

        // The phone's toggles: a start with them launches with them and saves them; GET shows the saved ones.
        (_settings.StrataVision, _settings.StrataProjection) = (true, true);
        var launched = "";
        var runner = Strata.Runner;
        Strata.Runner = (c, d, args, ct) => { if (string.Join(' ', args) is var l && l.StartsWith("launch --preset")) launched = l; return runner(c, d, args, ct); };
        if (Json(await api("POST", new { action = "start", vision = false, projection = true })) is var chosen && !chosen.StartsWith("200 {\"state\":\"starting\"")
            || _settings is not { StrataVision: false, StrataProjection: true } || !chosen.Contains("\"vision\":false,\"projection\":true"))
            return Fail($"POST start with toggles: {chosen}, saved {_settings.StrataVision}/{_settings.StrataProjection}");
        if (Json(await api("GET", null)) is var shown && !shown.Contains("\"vision\":false,\"projection\":true"))
            return Fail("GET after a start with toggles: " + shown);
        if (!launched.Contains("--vision off"))
            return Fail("Vision off did not reach the launch: " + launched);
        await api("POST", new { action = "stop" });

        // The phone's Context: a size from Strata.Contexts reaches the launch and is saved; GET shows it; another size is ignored.
        _settings.StrataContext = Strata.Contexts[0];
        if (Json(await api("POST", new { action = "start", context = 262144 })) is var big && !big.StartsWith("200 {\"state\":\"starting\"")
            || !launched.Contains("--context 262144") || AppSettings.Load().StrataContext != 262144)
            return Fail($"POST start with context 262144: {big}, launch [{launched}], saved {AppSettings.Load().StrataContext}");
        if (Json(await api("GET", null)) is var sized && !sized.Contains("\"context\":262144"))
            return Fail("GET after a start with context 262144: " + sized);
        await api("POST", new { action = "stop" });
        await api("POST", new { action = "start", context = 1000 });
        if (!launched.Contains("--context 262144"))
            return Fail("a context outside Strata.Contexts was used: " + launched);
        await api("POST", new { action = "stop" });
        Strata.Runner = runner;
        if ((await api("POST", new { action = "toggle" })).Item1 != 400)
            return Fail("an unknown action was not refused");
        return true;
    }
}
