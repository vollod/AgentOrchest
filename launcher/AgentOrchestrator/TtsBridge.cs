using System.Text.Json;

namespace AgentOrchestrator;

// The Text to Speech page's in-process command table (MainWindow.TtsPage.cs calls it through Call; it holds no UI): a handler's
// exception or an unregistered cmd ("unknown command <cmd>") throws TtsCommandException; C# → page events go through Push as
// { event, data }. Receive is a JSON message transport ({ id, cmd, args } → { id, ok, result | error }, answered through post)
// that only the bridge smokes (MainWindow.TtsSmoke.cs) drive; the page itself uses Call.
internal sealed class TtsBridge(Action<string> post)
{
    private readonly Dictionary<string, Func<JsonElement, Task<object?>>> _handlers = new();

    public void Register(string cmd, Func<JsonElement, Task<object?>> handler) => _handlers[cmd] = handler;

    // In process (the WPF page): the handler's result as JSON; an unknown cmd or a handler's exception throws TtsCommandException.
    public async Task<JsonElement> Call(string cmd, JsonElement args)
    {
        if (!_handlers.TryGetValue(cmd, out var handler))
            throw new TtsCommandException("unknown command " + cmd);
        object? result;
        try { result = await handler(args); }
        catch (Exception e) { throw new TtsCommandException(e.Message); }
        return JsonSerializer.SerializeToElement(result);
    }

    public void Push(string evt, object data) => post(JsonSerializer.Serialize(new { @event = evt, data }));

    // One message from the page, answered through post.
    public async Task Receive(string json)
    {
        JsonElement? id = null;
        try
        {
            object reply;
            using var message = JsonDocument.Parse(json);
            var root = message.RootElement;
            id = root.GetProperty("id").Clone();
            var cmd = root.GetProperty("cmd").GetString() ?? "";
            var args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            reply = _handlers.TryGetValue(cmd, out var handler)
                ? new { id, ok = true, result = await handler(args) }
                : new { id, ok = false, error = "unknown command " + cmd };
            post(JsonSerializer.Serialize(reply));
        }
        catch (Exception e)
        {
            try { post(JsonSerializer.Serialize(new { id, ok = false, error = e.Message })); }
            catch (Exception) { } // the page is gone: nobody to tell
        }
    }
}

internal sealed class TtsCommandException(string message) : Exception(message);
