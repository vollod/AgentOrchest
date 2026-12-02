namespace AgentOrchestrator;

// The phone's Settings > Models > Unload all models (web/js/settings.js): POST /api/unload runs the PC's own Unload all models
// (UnloadAllAsync, MainWindow.Chat.cs), refused while the PC greys that menu (a reply or a run working, a model loading).
public partial class MainWindow
{
    private async Task<(int, object)> WebUnload()
    {
        if (!LoadModelsButton.IsEnabled)
            return (409, new { error = "The PC is working (a reply, a run or a model loading); unload once it is done." });
        var (text, warn) = await UnloadAllAsync();
        return (200, new { text, warn });
    }

    // --strata-smoke, after WebStrataSmoke (its fake CLI): refused while a reply works; otherwise it runs Unload all, which
    // stops a running Strata.
    internal async Task<bool> WebUnloadSmoke()
    {
        bool Fail(string why) { Console.Error.WriteLine("strata-smoke (unload): " + why); return false; }
        var api = () => WebApi("POST", "/api/unload", new Dictionary<string, string>(), [], "application/json", null);
        _strataState = "running";
        var stub = _modelsLoadedStub;
        _modelsLoadedStub = () => false; // no chat model: Unload all is still offered for what else is loaded
        if (!AnythingLoaded)
            return Fail("Unload all greyed out with Strata running and no chat model");
        _chatBusy = true;
        RefreshChatInput();
        var busy = await api();
        _chatBusy = false;
        RefreshChatInput();
        if (busy.Item1 != 409 || _strataState != "running")
            return Fail($"while a reply works: {busy.Item1}, Strata {_strataState}");
        var done = await api();
        if (done.Item1 != 200 || !System.Text.Json.JsonSerializer.Serialize(done.Item2).Contains("Models unloaded") || _strataState != "off")
            return Fail($"Unload all: {done.Item1} {System.Text.Json.JsonSerializer.Serialize(done.Item2)}, Strata {_strataState}");
        var left = AnythingLoaded;
        _modelsLoadedStub = stub;
        if (left && _settings.ShareHost.Length == 0 && !Chatterbox.Loaded && !Tts.Loaded && !Speech.Loaded)
            return Fail("Unload all still offered with nothing loaded");
        return true;
    }
}
