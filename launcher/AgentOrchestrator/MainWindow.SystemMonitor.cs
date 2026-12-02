using System.Net;

namespace AgentOrchestrator;

// System Monitoring's app side (SystemStats.cs): this PC's snapshot with the app's state, GET /system/stats on the stats-only listener
// (ModelShare.StatsPort, up while signed in to Tailscale, whether or not models are shared), and the monitor the page starts on open and stops on close.
public partial class MainWindow
{
    private SystemMonitor? _systemMonitor;
    internal SystemMonitor SystemMonitor => _systemMonitor ??= new(MonitoredPcs, LocalStatsAsync, SystemStats.FetchPeerStats, () => _tailnet is not null);

    // This PC, then the account's online Windows PCs (the last Tailscale status read, MainWindow.Tailnet.cs).
    internal IReadOnlyList<SystemStats.Peer> MonitoredPcs() => SystemStats.MonitoredPcs(_tailnet);

    // Model: the cards' models with a llama-server running (their ports from the engine's events); Busy: a chat/code turn, a run or a picture.
    private (string? Model, bool Busy) AppStats() =>
        (string.Join(", ", _cards.Where(c => _llamaPorts.ContainsKey(c.Role)).Select(c => c.ModelName).Distinct()) is { Length: > 0 } m ? m : null,
         _chatBusy || _process is not null || ImageBusy);

    // From any thread: the app's state is read on the UI thread, the machine sample off it.
    private async Task<SystemStats.Snapshot> LocalStatsAsync()
    {
        var (model, busy) = await Dispatcher.InvokeAsync(AppStats);
        return await SystemStats.CollectAsync(model, busy);
    }

    private ImageShare.Server? _statsServer;
    private IPAddress? _statsIp;

    // After each status read: the listener runs on this PC's Tailscale IPv4 while signed in, moves with the address, stops otherwise.
    private void SyncStatsListener()
    {
        var ip = _tailnet is { SignedIn: true, Self.Ip: { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } at } ? at : null;
        if (Equals(ip, _statsIp) && (ip is null || _statsServer is not null))
            return;
        StopStatsListener();
        if (ip is null)
            return;
        _statsIp = ip;
        try { _statsServer = SystemStats.StartListener(ip, ModelShare.StatsPort, SystemStats.CachedWhoIs, () => _tailnet is { SignedIn: true } t ? t.Self!.UserId : null, LocalStatsAsync); }
        catch (System.Net.Sockets.SocketException) { _statsServer = null; } // the port is taken: tried again at the next status read
    }

    private void StopStatsListener()
    {
        _statsServer?.Dispose();
        _statsServer = null;
        _statsIp = null;
    }
}
