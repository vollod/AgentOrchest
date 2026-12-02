using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace AgentOrchestrator;

// System Monitoring (INTELLIGENCE LAB): live CPU, RAM and NVIDIA GPU stats for this PC and the account's other online PCs.
// This PC's machine stats are sampled at most every Sample (CPU from GetSystemTimes deltas, RAM from GlobalMemoryStatusEx, the
// first GPU from one nvidia-smi query) by one read at a time (Sampler): a caller that finds the sample stale awaits the read in progress.
// Another PC answers GET /system/stats (ImageShare.StatsPath) on its stats-only listener (ModelShare.StatsPort, bound to its Tailscale
// IPv4 while signed in, independent of model sharing), only to a caller whose Tailscale whois is this PC's own account
// (Tailscale.MayPair, as /share/pair); SystemMonitor polls every PC while the page is open.
internal static class SystemStats
{
    // Bytes for RAM and VRAM; the Gpu fields are null without an NVIDIA GPU (or a field nvidia-smi does not report).
    // Model: the llama-server models loaded on that PC ("a, b"), null = none; Busy: a chat/code turn, a run or a picture is in progress.
    // CpuPct is null for a sample taken after a gap of more than CpuGap (the delta would be an average over the gap), shown as "…".
    public sealed record Snapshot(string Pc, double? CpuPct, long RamUsed, long RamTotal, double? GpuPct, long? VramUsed, long? VramTotal, double? GpuTempC,
        string? Model, bool Busy, DateTime At);

    public sealed record Gpu(double? Pct, long? VramUsed, long? VramTotal, double? TempC);
    private sealed record Machine(double? CpuPct, long RamUsed, long RamTotal, Gpu? Gpu);

    // A PC on the page: this one (Self, read here) or one of the account's online PCs (asked over Tailscale at Ip).
    // Key: its card and history; "self" for this PC, so they survive the first Tailscale status read (which renames it and gives its IP).
    public sealed record Peer(string Name, IPAddress? Ip, bool Self)
    {
        public string Key => Self ? "self" : Ip?.ToString() ?? Name;
    }
    // Ok: Snapshot is set; Offline: nothing answers on the stats port (app closed, an older app without it, Tailscale off, or the PC
    // asleep: "offline or older version"); Outdated: a 401/404 or an unreadable 200 there ("update to see stats"); Denied: it refused this PC (another account, or its Tailscale status not read yet);
    // Connecting: a refusal in the first ConnectingWindow after the monitor started, or before this PC's own status is known (SystemMonitor sets it).
    public enum PeerStatus { Ok, Offline, Outdated, Denied, Connecting }
    public static readonly TimeSpan ConnectingWindow = TimeSpan.FromSeconds(90);

    // Denied reads as Connecting while this PC is still settling in: both sides read their Tailscale status only once a minute.
    public static PeerStatus Settle(PeerStatus status, TimeSpan sinceStart, bool ownKnown) =>
        status == PeerStatus.Denied && (sinceStart < ConnectingWindow || !ownKnown) ? PeerStatus.Connecting : status;

    public static readonly TimeSpan Sample = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(1.5);

    private static readonly Sampler<Machine> Now = new(ReadMachine, Sample);

    // This PC's snapshot: the machine sample (read now if stale, or the read already in progress) with the app's own state.
    public static async Task<Snapshot> CollectAsync(string? model, bool busy)
    {
        var m = await Now.GetAsync();
        return new(Environment.MachineName, m.CpuPct, m.RamUsed, m.RamTotal, m.Gpu?.Pct, m.Gpu?.VramUsed, m.Gpu?.VramTotal, m.Gpu?.TempC,
            model, busy, DateTime.UtcNow);
    }

    // ---- collectors ----

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    // A CPU delta over a longer gap (the first sample, or the page opened again) is not shown: it would be an average over hours.
    public static readonly TimeSpan CpuGap = TimeSpan.FromSeconds(10);
    private static (long Idle, long Total) _lastCpu;
    private static DateTime _lastCpuAt = DateTime.MinValue;

    // Only through Now, one read at a time: two deltas taken microseconds apart would read about 0 %.
    private static Machine ReadMachine()
    {
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user)) // kernel time includes idle time
        {
            var now = (idle, kernel + user);
            if (DateTime.UtcNow - _lastCpuAt <= CpuGap)
                cpu = CpuPct(_lastCpu, now);
            (_lastCpu, _lastCpuAt) = (now, DateTime.UtcNow);
        }
        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        var (used, total) = GlobalMemoryStatusEx(ref mem) ? ((long)(mem.TotalPhys - mem.AvailPhys), (long)mem.TotalPhys) : (0L, 0L);
        return new(cpu, used, total, ReadGpu());
    }

    internal static double CpuPct((long Idle, long Total) before, (long Idle, long Total) now) =>
        now.Total - before.Total is var total and > 0 ? Math.Clamp(100.0 * (total - (now.Idle - before.Idle)) / total, 0, 100) : 0;

    private static Gpu? ReadGpu()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("nvidia-smi",
                    "--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader,nounits")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            if (process.WaitForExit(5000))
                return ParseGpu(output.GetAwaiter().GetResult());
            try { process.Kill(entireProcessTree: true); } // hung (a wedged driver): not left running
            catch (InvalidOperationException) { } // it exited meanwhile
            return null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; } // no NVIDIA driver
    }

    // nvidia-smi's CSV (no header, no units): the first GPU's line; "[N/A]" or anything unreadable is null; null = no line or nothing read.
    internal static Gpu? ParseGpu(string csv)
    {
        var line = csv.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null)
            return null;
        var f = line.Split(',').Select(x => double.TryParse(x.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null).ToArray();
        double? At(int i) => i < f.Length ? f[i] : null;
        long? Mib(int i) => At(i) is { } mib ? (long)mib << 20 : null;
        var gpu = new Gpu(At(0), Mib(1), Mib(2), At(3));
        return gpu is { Pct: null, VramUsed: null, VramTotal: null, TempC: null } ? null : gpu;
    }

    // The last value read, kept for ttl; a stale one is read again, one read at a time: every caller that finds it stale meanwhile
    // awaits that read (TtlCache starts a read per waiting caller). A read that throws is not kept, and the next call reads again.
    internal sealed class Sampler<T>(Func<T> read, TimeSpan ttl)
    {
        private readonly object _gate = new();
        private T _value = default!;
        private DateTime _at = DateTime.MinValue;
        private Task<T>? _reading;

        public Task<T> GetAsync()
        {
            lock (_gate)
                return DateTime.UtcNow - _at < ttl ? Task.FromResult(_value) : _reading ??= Task.Run(Read);
        }

        private T Read()
        {
            try
            {
                var value = read();
                lock (_gate)
                    (_value, _at) = (value, DateTime.UtcNow);
                return value;
            }
            finally
            {
                lock (_gate)
                    _reading = null;
            }
        }
    }

    // ---- the wire: {"v":1,"pc":…,"cpuPct":…,…}; a newer v keeps these fields, so an older reader still reads them ----

    public const int Version = 1;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static string Json(Snapshot s)
    {
        var o = new JsonObject { ["v"] = Version };
        foreach (var (k, v) in JsonSerializer.SerializeToNode(s, Web)!.AsObject().ToList())
            o[k] = v?.DeepClone();
        return o.ToJsonString();
    }

    public static Snapshot? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<Snapshot>(json, Web) is { Pc.Length: > 0 } s ? s : null; }
        catch (JsonException) { return null; }
    }

    // ---- the endpoint and its client ----

    // tailscale whois per caller IP, so a 2 s poll does not start a process per request: an answer is kept 60 s, a refusal (null) 10 s.
    // One lookup per IP at a time (every request meanwhile awaits it), and at most MaxRunning at once across IPs: over that a request
    // is answered 503 at once (HttpError), and its IP is looked up again on its next request.
    public sealed class WhoIsCache(Func<IPAddress, Task<string?>> whois, Func<DateTime>? clock = null)
    {
        public static readonly TimeSpan Keep = TimeSpan.FromSeconds(60), KeepRefused = TimeSpan.FromSeconds(10);
        public const int MaxRunning = 4;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, Lazy<Task<(string? User, DateTime Until)>>> _seen = new();
        private readonly SemaphoreSlim _running = new(MaxRunning);
        private DateTime Now => clock?.Invoke() ?? DateTime.UtcNow;

        public async Task<string?> LookUpAsync(IPAddress ip)
        {
            var lookup = _seen.GetOrAdd(ip, New);
            if (lookup.Value is { IsCompletedSuccessfully: true } done && done.Result.Until <= Now) // expired: the first caller to see it replaces it
            {
                var fresh = New(ip);
                lookup = _seen.TryUpdate(ip, fresh, lookup) ? fresh : _seen.GetOrAdd(ip, New);
            }
            try { return (await lookup.Value).User; }
            catch
            {
                _seen.TryRemove(KeyValuePair.Create(ip, lookup)); // a failed (or over the cap) lookup is not kept
                throw;
            }
        }

        private Lazy<Task<(string? User, DateTime Until)>> New(IPAddress ip) => new(() => RunAsync(ip));

        private async Task<(string? User, DateTime Until)> RunAsync(IPAddress ip)
        {
            if (!_running.Wait(0))
                throw new ImageShare.HttpError(503, "Too many lookups in progress; try again");
            try
            {
                var user = await whois(ip);
                return (user, Now + (user is null ? KeepRefused : Keep));
            }
            finally { _running.Release(); }
        }
    }

    public static readonly WhoIsCache CachedWhoIs = new(Tailscale.WhoIsAsync);

    // The stats-only listener: GET /system/stats and nothing else (every other path 404), behind ServeAsync's gate. It is bound to ip only.
    public static ImageShare.Server StartListener(IPAddress ip, int port, WhoIsCache whois, Func<string?> ownUser, Func<Task<Snapshot>> snapshot) =>
        new(ip, port, 0, () => "", (_, _) => Task.FromResult(ImageShare.Error(404, "Not found")), statsOnly: true)
            { Stats = request => ServeAsync(request, whois.LookUpAsync, ownUser, snapshot) };

    // GET /system/stats: the snapshot for a caller on a Tailscale address whose whois is this PC's own account (ownUser: its id,
    // null while signed out or not read yet); 403 for anyone else. whois and ownUser are seams for the self-test.
    public static async Task<ImageShare.Response> ServeAsync(ImageShare.Request request, Func<IPAddress, Task<string?>> whois, Func<string?> ownUser,
        Func<Task<Snapshot>> snapshot)
    {
        var caller = request.Remote is { } ip && ModelShare.IsTailscale(ip) ? await whois(ip) : null;
        if (!Tailscale.MayPair(request.Remote, caller, ownUser()))
            return ImageShare.Error(403, "Only a PC signed in to this PC's Tailscale account can see its stats");
        return new(200, Json(await snapshot()));
    }

    private static readonly HttpClient Http = new() { Timeout = PeerTimeout };

    // One PC's stats. An app that answers 401 or 404 (or an unreadable 200) on the stats port is Outdated; a PC whose listener is not
    // up (an older app without it, Tailscale off): Offline. Other ports are not probed, so an older app reads as "offline or older version".
    public static async Task<(PeerStatus Status, Snapshot? Snapshot)> FetchPeerStats(Peer peer, CancellationToken ct)
    {
        if (peer.Ip is null)
            return (PeerStatus.Offline, null);
        try
        {
            using var reply = await Http.GetAsync(ModelShare.StatsUrl(peer.Ip.ToString()) + ImageShare.StatsPath, ct);
            return (int)reply.StatusCode switch
            {
                200 => Parse(await reply.Content.ReadAsStringAsync(ct)) is { } s ? (PeerStatus.Ok, s) : (PeerStatus.Outdated, null),
                401 or 404 => (PeerStatus.Outdated, null),
                403 => (PeerStatus.Denied, null),
                _ => (PeerStatus.Offline, null),
            };
        }
        catch (Exception x) when (x is HttpRequestException or TaskCanceledException) { return (PeerStatus.Offline, null); }
    }

    // This PC, then the account's online Windows PCs (the profile card's list, Tailscale.State.Mine); this PC alone without Tailscale.
    public static IReadOnlyList<Peer> MonitoredPcs(Tailscale.State? tailnet) =>
    [
        new(tailnet?.Self?.Name is { Length: > 0 } me ? me : Environment.MachineName, tailnet?.Self?.Ip, true),
        .. tailnet is { SignedIn: true } t ? t.MyWindowsPcs.Where(p => p.Online).OrderBy(p => p.Name).Select(p => new Peer(p.Name, p.Ip, false)) : [],
    ];

    // The ring: the newest at the end, at most capacity entries.
    public static void Push<T>(Queue<T> ring, T item, int capacity = SystemMonitor.History)
    {
        ring.Enqueue(item);
        while (ring.Count > capacity)
            ring.Dequeue();
    }

    public static void SelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException($"SystemStats self-test failed: {what}");
        }
        Check(ParseGpu("37, 5120, 24576, 61\r\n") == new Gpu(37, 5120L << 20, 24576L << 20, 61), "nvidia-smi: one GPU");
        Check(ParseGpu("[N/A], 812, 8192, [N/A]\n") == new Gpu(null, 812L << 20, 8192L << 20, null), "nvidia-smi: [N/A] fields are null");
        Check(ParseGpu("") is null && ParseGpu("\r\n") is null && ParseGpu("[N/A], [N/A], [N/A], [N/A]") is null, "nvidia-smi: nothing read");
        Check(ParseGpu("12, 1000, 8000, 50\n99, 7000, 7000, 90\n") == new Gpu(12, 1000L << 20, 8000L << 20, 50), "nvidia-smi: two GPUs, the first");
        Check(CpuPct((100, 1000), (150, 1200)) == 75 && CpuPct((0, 0), (0, 0)) == 0, "the CPU from two GetSystemTimes samples");

        var at = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        var full = new Snapshot("desk", 12.5, 8L << 30, 32L << 30, 40, 6L << 30, 24L << 30, 63, "Qwen3 8B", true, at);
        Check(Parse(Json(full)) == full && Json(full).StartsWith("{\"v\":1,", StringComparison.Ordinal), "the JSON round trip");
        var cpuOnly = full with { CpuPct = null, GpuPct = null, VramUsed = null, VramTotal = null, GpuTempC = null, Model = null, Busy = false };
        Check(Parse(Json(cpuOnly)) == cpuOnly, "the JSON round trip without a GPU or a model");
        var newer = Json(full).Replace("{\"v\":1,", "{\"v\":7,\"fans\":[1200,900],\"npuPct\":3,", StringComparison.Ordinal);
        Check(Parse(newer) == full, "a newer v still reads the known fields");
        Check(Parse("{}") is null && Parse("nope") is null, "not a snapshot");

        var ring = new Queue<double>();
        for (var i = 0; i < SystemMonitor.History + 15; i++)
            Push(ring, i);
        Check(SystemMonitor.History == 30 && ring.Count == 30 && ring.Peek() == 15 && ring.Last() == 44, "the ring keeps exactly the last 30 (60 s at 2 s)");

        // the gate: this account's PC gets the snapshot; another account's, an unknown one, a non-Tailscale address or a signed-out PC: 403
        Task<Snapshot> Snap() => Task.FromResult(full);
        int Status(string remote, string? callerUser, string? own) =>
            ServeAsync(new("GET", ImageShare.StatsPath, [], [], Remote: IPAddress.Parse(remote)), _ => Task.FromResult(callerUser), () => own, Snap).GetAwaiter().GetResult().Status;
        Check(Status("100.80.1.3", "111", "111") == 200, "stats: this account's PC");
        Check(Status("100.80.1.3", "222", "111") == 403, "stats: another account's PC is refused");
        Check(Status("100.80.1.3", null, "111") == 403 && Status("192.168.1.3", "111", "111") == 403 && Status("100.80.1.3", "111", null) == 403,
            "stats: an unknown caller, a non-Tailscale address, a signed-out PC");

        // Connecting: a refusal early on, or before this PC's own status is known; later it is Denied; other statuses are untouched
        var early = TimeSpan.FromSeconds(30);
        var late = TimeSpan.FromSeconds(91);
        Check(Settle(PeerStatus.Denied, early, true) == PeerStatus.Connecting && Settle(PeerStatus.Denied, late, false) == PeerStatus.Connecting &&
              Settle(PeerStatus.Denied, late, true) == PeerStatus.Denied && Settle(PeerStatus.Offline, early, false) == PeerStatus.Offline &&
              Settle(PeerStatus.Ok, early, false) == PeerStatus.Ok, "connecting: a refusal in the first 90 s or before this PC's status is known");

        // the whois cache: 60 s for an answer, 10 s for a refusal, per IP; a counting fake stands in for tailscale
        var clock = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        int runs = 0;
        var cache = new WhoIsCache(ip => { runs++; return Task.FromResult<string?>(ip.ToString() == "100.80.1.3" ? "111" : null); }, () => clock);
        var known = IPAddress.Parse("100.80.1.3");
        var stranger = IPAddress.Parse("100.80.1.9");
        Check(cache.LookUpAsync(known).GetAwaiter().GetResult() == "111" && cache.LookUpAsync(known).GetAwaiter().GetResult() == "111" && runs == 1, "whois: a second call within 60 s does not run it again");
        clock += TimeSpan.FromSeconds(59);
        cache.LookUpAsync(known).GetAwaiter().GetResult();
        Check(runs == 1, "whois: still cached at 59 s");
        clock += TimeSpan.FromSeconds(2);
        cache.LookUpAsync(known).GetAwaiter().GetResult();
        Check(runs == 2, "whois: asked again after 60 s");
        cache.LookUpAsync(stranger).GetAwaiter().GetResult();
        cache.LookUpAsync(stranger).GetAwaiter().GetResult();
        Check(runs == 3, "whois: a refusal is cached too, per IP");
        clock += TimeSpan.FromSeconds(11);
        cache.LookUpAsync(stranger).GetAwaiter().GetResult();
        Check(runs == 4, "whois: a refusal is kept only 10 s");

        // whois under load: 50 requests from one IP while its lookup runs share it; MaxRunning IPs in flight and a 5th is 503 at once
        var held = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var slow = new WhoIsCache(_ => { Interlocked.Increment(ref started); return held.Task; });
        static T Off<T>(Func<T> f) => Task.Run(f).Result; // off the dispatcher: the lookups' awaits must not need the blocked UI thread
        var waiting = Off(() => Enumerable.Range(0, 50).Select(_ => slow.LookUpAsync(known)).ToArray()); // all 50 in flight together
        var others = Off(() => Enumerable.Range(10, 3).Select(i => slow.LookUpAsync(IPAddress.Parse($"100.80.1.{i}"))).ToArray()); // 4 IPs in flight
        var over = Off(() => slow.LookUpAsync(IPAddress.Parse("100.80.1.20")));
        Check(over.IsFaulted && over.Exception!.InnerException is ImageShare.HttpError { Status: 503 }, "whois: over 4 lookups in flight is 503 at once");
        held.SetResult("111");
        Check(Task.WhenAll(waiting).Wait(5000) && waiting.All(t => t.Result == "111") && Task.WhenAll(others).Wait(5000) && started == 4,
            "whois: 50 requests from one IP run one lookup");
        Check(Off(() => slow.LookUpAsync(IPAddress.Parse("100.80.1.20"))).Wait(5000) && started == 5, "whois: the IP refused for load is looked up on its next request");

        // the sampler: 10 callers at once while it is stale run one read (one nvidia-smi, one CPU delta), and all get its value
        var reads = 0;
        var sampler = new Sampler<int>(() => { Thread.Sleep(200); return Interlocked.Increment(ref reads); }, TimeSpan.FromMinutes(1));
        var samples = Enumerable.Range(0, 10).Select(_ => Task.Run(sampler.GetAsync)).ToArray();
        Check(Task.WhenAll(samples).Wait(5000) && reads == 1 && samples.All(t => t.Result == 1), $"sampler: 10 callers at once ran {reads} reads, expected 1");
        Check(sampler.GetAsync().Result == 1 && reads == 1, "sampler: a fresh sample is not read again");

        // the stats-only listener's routing reads the head only: a stream that throws once the head is consumed stands in for the body
        ImageShare.Response Route(string head) =>
            ImageShare.Server.StatsOnlyAsync(new HeadOnly(head), IPAddress.Parse("100.80.1.3"), _ => Task.FromResult(new ImageShare.Response(200, "{}")), CancellationToken.None)
                .GetAwaiter().GetResult();
        Check(Route($"POST {ImageShare.StatsPath} HTTP/1.1\r\nContent-Length: 900000\r\n\r\n").Status == 405, "stats-only: a POST with a body is 405, the body not read");
        Check(Route($"GET {ImageShare.StatsPath} HTTP/1.1\r\nContent-Length: 5\r\n\r\n").Status == 413, "stats-only: a GET declaring a body is 413, the body not read");
        Check(Route($"PUT {ImageShare.PairPath} HTTP/1.1\r\nContent-Length: 10\r\n\r\n").Status == 404, "stats-only: another path is 404, the body not read");
        Check(Route($"GET {ImageShare.StatsPath} HTTP/1.1\r\nContent-Length: 0\r\n\r\n").Status == 200 && Route($"GET {ImageShare.StatsPath} HTTP/1.1\r\n\r\n").Status == 200,
            "stats-only: a GET without a body is served");

        // the stats-only listener: only GET /system/stats is routed (and gated: a loopback caller is not on Tailscale, so 403); the rest is 404
        using (var server = StartListener(IPAddress.Loopback, 0, new WhoIsCache(_ => Task.FromResult<string?>("111")), () => "111", Snap))
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
        {
            int Reply(HttpMethod method, string path) =>
                (int)http.Send(new HttpRequestMessage(method, $"http://127.0.0.1:{server.Port}{path}")).StatusCode;
            Check(Reply(HttpMethod.Get, ImageShare.StatsPath) == 403, "listener: /system/stats is gated (not a Tailscale caller)");
            Check(Reply(HttpMethod.Post, ImageShare.StatsPath) == 405, "listener: /system/stats takes GET");
            Check(Reply(HttpMethod.Get, ImageShare.PairPath) == 404 && Reply(HttpMethod.Get, "/") == 404 && Reply(HttpMethod.Get, ImageShare.ModelsPath) == 404 &&
                  Reply(HttpMethod.Get, "/v1/models") == 404 && Reply(HttpMethod.Get, ImageShare.UsagePath) == 404 && Reply(HttpMethod.Post, ImageShare.GeneratePath) == 404,
                  "listener: everything else is 404");
        }

        var tailnet = Tailscale.ParseStatus("""
            {"BackendState":"Running","Self":{"UserID":111,"HostName":"desk","OS":"windows","TailscaleIPs":["100.80.1.2"],"Online":true},
             "Peer":{"k1":{"UserID":111,"HostName":"laptop","OS":"windows","TailscaleIPs":["100.80.1.3"],"Online":true},
                     "k2":{"UserID":222,"HostName":"friend","OS":"windows","TailscaleIPs":["100.80.1.4"],"Online":true},
                     "k3":{"UserID":111,"HostName":"old","OS":"windows","TailscaleIPs":["100.80.1.5"],"Online":false},
                     "k4":{"UserID":111,"HostName":"phone","OS":"android","TailscaleIPs":["100.80.1.6"],"Online":true}}}
            """);
        Check(MonitoredPcs(tailnet).Select(p => (p.Name, p.Self)).SequenceEqual([("desk", true), ("laptop", false)]), "the PCs: this one and the account's online Windows PCs");
        Check(MonitoredPcs(null) is [{ Self: true }], "the PCs without Tailscale: this one");
        Check(MonitoredPcs(null)[0].Key == MonitoredPcs(tailnet)[0].Key && MonitoredPcs(tailnet)[1].Key == "100.80.1.3",
            "the PCs: this PC's key is the same before and after the Tailscale status read");
    }

    // A request's head, then a throw on any further read: routing that reads a body fails the self-test.
    private sealed class HeadOnly(string head) : System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes(head))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position < Length ? base.ReadAsync(buffer, ct) : throw new InvalidOperationException("the body was read");
    }
}

// Polls every PC every Interval while started: this PC through local(), the others through fetch(); keeps the last History
// samples (CPU %, GPU %) per PC and raises Updated once per round on the UI thread. Start on the page's open, Stop on its close.
// ownKnown: this PC's own Tailscale status has been read (a refusal before that is Connecting, not Denied).
internal sealed class SystemMonitor(Func<IReadOnlyList<SystemStats.Peer>> pcs, Func<Task<SystemStats.Snapshot>> local,
    Func<SystemStats.Peer, CancellationToken, Task<(SystemStats.PeerStatus, SystemStats.Snapshot?)>> fetch, Func<bool> ownKnown)
{
    public const int History = 30; // samples per PC (one per round, Interval apart): 60 s at 2 s
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    // One PC in a round: Now is null unless Status is Ok; History is oldest first (GPU null without an NVIDIA GPU).
    public sealed record PcStats(SystemStats.Peer Pc, SystemStats.PeerStatus Status, SystemStats.Snapshot? Now, IReadOnlyList<(double Cpu, double? Gpu)> History);

    public event Action<IReadOnlyList<PcStats>>? Updated;
    public bool Running => _timer is not null;

    private readonly Dictionary<string, Queue<(double Cpu, double? Gpu)>> _rings = [];
    private DispatcherTimer? _timer;
    private CancellationTokenSource? _stop;
    private bool _busy;
    private DateTime _startedAt;

    // On the UI thread. Idempotent; the first round starts at once.
    public void Start()
    {
        if (_timer is not null)
            return;
        _stop = new();
        _startedAt = DateTime.UtcNow;
        _timer = new DispatcherTimer { Interval = Interval };
        _timer.Tick += async (_, _) => await RoundAsync();
        _timer.Start();
        _ = RoundAsync();
    }

    // On the UI thread. Idempotent; a round in flight is cancelled and raises nothing.
    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        _stop?.Cancel(); // not disposed: nothing is registered on it once the round's requests end
        _stop = null;
    }

    private async Task RoundAsync()
    {
        if (_busy || _stop is not { } stop)
            return;
        _busy = true;
        try
        {
            var ct = stop.Token;
            var list = pcs();
            var results = await Task.WhenAll(list.Select(async pc => pc.Self ? (SystemStats.PeerStatus.Ok, await local()) : await fetch(pc, ct)));
            if (ct.IsCancellationRequested)
                return;
            var since = DateTime.UtcNow - _startedAt;
            var known = ownKnown();
            var round = new List<PcStats>();
            for (var i = 0; i < list.Count; i++)
            {
                var (fetched, snap) = results[i];
                var status = SystemStats.Settle(fetched, since, known);
                if (!_rings.TryGetValue(list[i].Key, out var ring))
                    _rings[list[i].Key] = ring = new();
                if (status == SystemStats.PeerStatus.Ok && snap is { CpuPct: { } cpu }) // no CPU figure this round ("…"): no sample
                    SystemStats.Push(ring, (cpu, snap.GpuPct));
                round.Add(new(list[i], status, status == SystemStats.PeerStatus.Ok ? snap : null, ring.ToList()));
            }
            Updated?.Invoke(round);
        }
        finally { _busy = false; }
    }
}
