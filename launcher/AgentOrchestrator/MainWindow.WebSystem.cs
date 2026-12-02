using System.Diagnostics;
using System.Text.Json;

namespace AgentOrchestrator;

// The phone's System Monitoring page (web/js/system.js): GET /api/system is one round of the PC's own System Monitoring (SystemStats.cs):
// this PC's snapshot and each online PC's GET /system/stats, asked from here, so the phone needs no way to the other PCs. The phone
// asks every 2 s while its page shows and keeps its own 60 s history; nothing runs here between its requests.
public partial class MainWindow
{
    private static readonly JsonSerializerOptions WebStatsJson = new(JsonSerializerDefaults.Web);

    private async Task<(int, object)> WebSystem(Func<IReadOnlyList<SystemStats.Peer>>? pcs = null,
        Func<SystemStats.Peer, CancellationToken, Task<(SystemStats.PeerStatus, SystemStats.Snapshot?)>>? fetch = null)
    {
        var (list, known) = await Dispatcher.InvokeAsync(() => ((pcs ?? MonitoredPcs)(), _tailnet is not null));
        using var cut = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var results = await Task.WhenAll(list.Select(async pc => pc.Self ? (SystemStats.PeerStatus.Ok, await LocalStatsAsync()) : await (fetch ?? SystemStats.FetchPeerStats)(pc, cut.Token)));
        var since = DateTime.Now - Process.GetCurrentProcess().StartTime; // the app's start stands in for the page's (Settle: Denied reads as Connecting at first)
        return (200, new
        {
            pcs = list.Select((pc, i) => new
            {
                key = pc.Key,
                name = pc.Name,
                self = pc.Self,
                status = SystemStats.Settle(results[i].Item1, since, known).ToString().ToLowerInvariant(),
                now = results[i].Item1 == SystemStats.PeerStatus.Ok && results[i].Item2 is { } s ? JsonSerializer.SerializeToElement(s, WebStatsJson) : (JsonElement?)null,
            }),
        });
    }

    // --webapp-smoke: this PC's own numbers and another PC's, as asked from here; a PC that does not answer is offline.
    internal async Task<string?> WebSystemSmoke()
    {
        var other = new SystemStats.Snapshot("LAPTOP", 12, 4L << 30, 16L << 30, 30, 2L << 30, 8L << 30, 55, "smoke-model", true, DateTime.UtcNow);
        var peers = new List<SystemStats.Peer> { new("THIS", null, true), new("LAPTOP", System.Net.IPAddress.Parse("100.64.0.2"), false), new("ASLEEP", System.Net.IPAddress.Parse("100.64.0.3"), false) };
        var (status, body) = await WebSystem(() => peers, (pc, _) => Task.FromResult(pc.Name == "LAPTOP" ? (SystemStats.PeerStatus.Ok, (SystemStats.Snapshot?)other) : (SystemStats.PeerStatus.Offline, null)));
        var json = JsonSerializer.Serialize(body);
        var pcs = JsonDocument.Parse(json).RootElement.GetProperty("pcs").EnumerateArray().ToList();
        if (status != 200 || pcs.Count != 3)
            return "GET /api/system: " + json;
        var self = pcs[0];
        if (!self.GetProperty("self").GetBoolean() || self.GetProperty("status").GetString() != "ok" || self.GetProperty("now").GetProperty("ramTotal").GetInt64() <= 0)
            return "this PC's stats: " + pcs[0];
        if (pcs[1].GetProperty("now") is not { ValueKind: JsonValueKind.Object } laptop || laptop.GetProperty("model").GetString() != "smoke-model" || laptop.GetProperty("gpuTempC").GetDouble() != 55
            || !laptop.GetProperty("busy").GetBoolean())
            return "the other PC's stats: " + pcs[1];
        if (pcs[2].GetProperty("status").GetString() != "offline" || pcs[2].GetProperty("now").ValueKind != JsonValueKind.Null)
            return "a PC that does not answer: " + pcs[2];
        return null;
    }
}
