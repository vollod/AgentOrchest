using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOrchestrator;

// Strata (docs/superpowers/specs/2026-12-01-start-strata-design.md): a separate local inference server on the primary PC, run
// through its CLI. Commands run hidden, off the UI thread, one at a time; Runner is the self-test's and --strata-smoke's seam.
internal static class Strata
{
    public const string DefaultCommand = @"W:\Strata\terminal\current\bin\strata.cmd", KeyEnv = "STRATA_API_KEY", WorkerTitle = "Flash Next Fast",
        DefaultModel = "qwen3.8-flash-next-iq3_xxs", SharePath = "/share/strata", Prefix = "/strata/v1/";
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(2), GiveUp = TimeSpan.FromMinutes(40); // loads take up to 30

    // (command, STRATA_DATA_DIR or "", args, cancelled at the call's limit) -> (exit code, stdout). The real one runs the command
    // hidden; tests put a fake here.
    public static Func<string, string, string[], CancellationToken, Task<(int Code, string Output)>> Runner = RunHiddenAsync;

    // Unload all: the Strata engine processes still running after the CLI's stops (a server started some other way, or one a
    // stop missed): strata*.exe (strata, strata-vision, strata-hy4, strata-inkling); the CLI is python and never listed.
    // --strata-smoke replaces both.
    public static Func<IReadOnlyList<(int Pid, string Name)>> Leftovers = () =>
    {
        var found = new List<(int, string)>();
        foreach (var p in Process.GetProcesses())
            using (p)
                if (p.ProcessName.StartsWith("strata", StringComparison.OrdinalIgnoreCase))
                    found.Add((p.Id, p.ProcessName));
        return found;
    };
    public static Action<int> Kill = pid =>
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(5000);
        }
        catch (Exception x) when (x is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { } // gone already, or not ours to end
    };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Each call's limit (status and presets, stop, start; --strata-smoke shortens them): then it fails and the gate is free again.
    public static TimeSpan ShortTimeout = TimeSpan.FromSeconds(30), StopTimeout = TimeSpan.FromSeconds(90), StartTimeout = TimeSpan.FromSeconds(15);
    // How long a model about to load waits for Strata's stop; then it goes ahead.
    public static TimeSpan MakeWayBound = TimeSpan.FromSeconds(90);
    // The start (`launch --preset ... --no-tui`) returns only once the model is ready, minutes later (Strata's runtime.start waits
    // 10-30 min). It is never cancelled: the detached runtime host is still a child in its process tree, so a kill would take the
    // server with it. It skips the gate (a stop or a status runs meanwhile) and is waited on for StartTimeout, long enough for a
    // refusal (no such preset, say); then the start stops waiting (StillLoading) and the polls carry on. Launch: that call, set
    // before RunAsync's first await (the caller reads it before awaiting the StartTimeout window).
    public const int StillLoading = -2;
    public static Task<(int Code, string Output)>? Launch { get; private set; }

    public static async Task<(int Code, string Output)> RunAsync(string command, string dataDir, params string[] args)
    {
        if (args is ["launch", "--preset", ..])
        {
            var launch = Launch = Task.Run(() => Runner(command, dataDir, args, CancellationToken.None));
            return await Task.WhenAny(launch, Task.Delay(StartTimeout)).ConfigureAwait(false) == launch ? await launch.ConfigureAwait(false) : (StillLoading, "");
        }
        var limit = args is ["runtime", "stop", ..] or ["launch", "--stop"] ? StopTimeout : ShortTimeout;
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var cancel = new CancellationTokenSource();
            var run = Task.Run(() => Runner(command, dataDir, args, cancel.Token));
            if (await Task.WhenAny(run, Task.Delay(limit)).ConfigureAwait(false) == run)
                return await run.ConfigureAwait(false);
            cancel.Cancel(); // the real runner kills the process tree
            return (-1, JsonSerializer.Serialize(new { ok = false, error = new { message = $"strata {string.Join(' ', args.Take(2))} did not finish within {limit.TotalSeconds:0} s" } }));
        }
        finally { Gate.Release(); }
    }

    // Done when the process exits, not when its pipes close: a server it leaves running may hold them open. A failure's text is
    // stderr when stdout is not JSON (`launch` prints its steps on stdout and "strata: <why>" on stderr).
    private static async Task<(int, string)> RunHiddenAsync(string command, string dataDir, string[] args, CancellationToken ct)
    {
        if (args is ["launch", "--preset", ..])
            return await RunLaunchAsync(command, dataDir, args);
        var info = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        if (dataDir.Length > 0)
            info.Environment["STRATA_DATA_DIR"] = dataDir;
        try
        {
            using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            var (output, error) = (new StringBuilder(), new StringBuilder());
            var (exited, drained) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            process.OutputDataReceived += (_, a) => { if (a.Data is null) drained.TrySetResult(); else lock (output) output.AppendLine(a.Data); };
            process.ErrorDataReceived += (_, a) => { if (a.Data is not null) lock (error) error.AppendLine(a.Data); };
            process.Exited += (_, _) => exited.TrySetResult();
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using (ct.Register(() => exited.TrySetCanceled()))
            {
                try { await exited.Task; }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
                    return (-1, "");
                }
            }
            await Task.WhenAny(drained.Task, Task.Delay(2000)); // the last lines, unless a child keeps the pipe
            string Text(StringBuilder b) { lock (b) return b.ToString(); }
            var stdout = Text(output);
            return (process.ExitCode, stdout.Trim().Length > 0 && (process.ExitCode == 0 || stdout.TrimStart().StartsWith('{') || Text(error).Trim().Length == 0) ? stdout : Text(error));
        }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, JsonSerializer.Serialize(new { ok = false, error = new { message = $"Could not run {command}: {x.Message}" } }));
        }
    }

    // The launch runs for minutes and outlives AO, so AO holds none of its pipes (one that breaks when AO quits could kill it): cmd
    // sends its output to <data>\logs\strata-launch-<time>.log (one per start). The outcome is its exit code; a failure's text the log's
    // last line.
    private static async Task<(int, string)> RunLaunchAsync(string command, string dataDir, string[] args)
    {
        // a log of its own per start: the server an earlier launch started inherits that launch's log and may still hold it open
        var log = Path.Combine(MainWindow.LogsRoot, $"strata-launch-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        try
        {
            if (args.Prepend(command).Any(a => a.Contains('"')))
                throw new InvalidOperationException("an argument has a quote");
            Directory.CreateDirectory(MainWindow.LogsRoot);
            foreach (var old in Directory.GetFiles(MainWindow.LogsRoot, "strata-launch*.log"))
                try { File.Delete(old); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } // still held: kept
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), LaunchLine(command, args, log)) { UseShellExecute = false, CreateNoWindow = true };
            if (dataDir.Length > 0)
                info.Environment["STRATA_DATA_DIR"] = dataDir;
            using var process = Process.Start(info)!;
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
                return (0, "");
            using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); // the server it started may hold it
            var last = "";
            while (await reader.ReadLineAsync() is { } line)
                last = line.Trim().Length > 0 ? line.Trim() : last;
            return (process.ExitCode, last);
        }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return (-1, JsonSerializer.Serialize(new { ok = false, error = new { message = $"Could not run {command}: {x.Message}" } }));
        }
    }

    // cmd's arguments for the launch: /s drops only the outer quotes, so the quoted command, the arguments with spaces or cmd's
    // operators (a preset "Best Speed") and the log keep theirs. No argument holds a quote (RunLaunchAsync refuses one).
    public static string LaunchLine(string command, string[] args, string log)
    {
        static string Quote(string arg) => arg.Length == 0 || arg.IndexOfAny([' ', '\t', '&', '|', '<', '>', '^', '(', ')']) >= 0 ? $"\"{arg}\"" : arg;
        return $"/d /s /c \"\"{command}\" {string.Join(' ', args.Select(Quote))} > \"{log}\" 2>&1\"";
    }

    // The setting, else strata.cmd on PATH, else the default install.
    public static string Command(string setting) =>
        setting.Trim().Length > 0 ? setting.Trim()
        : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(d => d.Length > 0).Select(d => Path.Combine(d.Trim(), "strata.cmd")).FirstOrDefault(File.Exists)
          ?? DefaultCommand;

    // `strata profile list`: the first line's first word ("launch-iq3_xxs-128k  4a873be040381b8c").
    public static string? FirstProfile(string output) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)?.Split(' ', '\t')[0] is { Length: > 0 } p && !p.StartsWith('{') ? p : null;

    // STRATA_DATA_DIR: the setting, else the folder above the install's terminal\ (W:\Strata\terminal\current\bin\strata.cmd -> W:\Strata);
    // "" for a command of another shape (the environment's own STRATA_DATA_DIR, if any, stays).
    public static string DataDir(string setting, string command) =>
        setting.Trim() is { Length: > 0 } set ? set : Install(command)?.Root ?? "";

    // <root>\terminal\<x>\bin\strata.cmd -> (<root>, <root>\terminal\<x>); null for any other command (nothing is derived from it).
    private static (string Root, string Dir)? Install(string command)
    {
        static bool Is(string? path, string name) => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
        var bin = Path.GetDirectoryName(command);
        var dir = Path.GetDirectoryName(bin);
        var terminal = Path.GetDirectoryName(dir);
        return Is(command, "strata.cmd") && Is(bin, "bin") && Is(terminal, "terminal") && Path.GetDirectoryName(terminal) is { Length: > 0 } root ? (root, dir!) : null;
    }

    // The start, as dist/Strata.bat's: the preset, vision on the CPU or off, the experimental speed projection (layers 4-44) set
    // or its four settings turned off (an "off" --set removes the flag, also the one the preset itself carries), headless. The
    // projection's file is in the install (Install); a command of another shape sets nothing for it, as the preset has it.
    // The context sizes the Start Strata window offers (no lower than Strata's own 128k default); 0 = the preset's own.
    public static readonly int[] Contexts = [131072, 163840, 196608, 262144];

    public static string[] LaunchArgs(string command, string preset, bool vision, bool projection, int context = 0)
    {
        var args = new List<string> { "launch", "--preset", preset, "--vision", vision ? "cpu" : "off" };
        string[] sets = !projection ? ["control-vector-scaled=off", "control-vector-layer-range=off", "cvec-mode=off", "cvec-dir=off"]
            : Install(command) is { } install
            ? [$"control-vector-scaled={Path.Combine(install.Dir, "data", "experimental-speed-projection", "Qwen3.8-Flash-Next-experimental-speed-projection.gguf")}:1.0",
               "control-vector-layer-range=4-44", "cvec-mode=project", "cvec-dir=per-layer"]
            : [];
        foreach (var set in sets)
            args.AddRange(["--set", set]);
        args.AddRange(["--restart", "--no-tui"]);
        if (context > 0)
            args.AddRange(["--context", context.ToString()]);
        return [.. args];
    }

    // The preset to start: the setting, else from `launch --list-presets --output json` the one named "Best Speed", else the first.
    public static string? Preset(string setting, string listJson)
    {
        if (setting.Trim() is { Length: > 0 } set)
            return set;
        try
        {
            var names = JsonNode.Parse(listJson)?["presets"]?.AsArray().Select(p => (string?)p?["name"]).OfType<string>().ToList() ?? [];
            return names.FirstOrDefault(n => n.Equals("Best Speed", StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException) { return null; }
    }

    // `launch --status --output json`: the profiles of what launch runs (a start from here, dist/Strata.bat or Strata's app);
    // null when the reply is not that (the call failed).
    public static string[]? Running(string output)
    {
        try
        {
            return JsonNode.Parse(output) is { } json && json["ok"]?.GetValueKind() == JsonValueKind.True && json["running"] is JsonArray running
                ? running.Select(r => (string?)r?["profile"]).OfType<string>().Where(p => p.Length > 0).ToArray() : null;
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException) { return null; }
    }

    public sealed record Status(bool Ready, string State, int Port, string Error)
    {
        // Neither running nor on its way (stopped, failed, or the status call itself failed); "loading" and the like are on their way.
        public bool Down => !Ready && (Error.Length > 0 || State is "" or "stopped" or "failed");
    }

    // `runtime status --output json`: ready = generation_ready; the port from api_url (8080 when absent); Error from error.message.
    public static Status ParseStatus(int code, string output)
    {
        JsonNode? json = null;
        try { json = JsonNode.Parse(output); }
        catch (JsonException) { }
        var port = Uri.TryCreate((string?)json?["api_url"], UriKind.Absolute, out var url) ? url.Port : 8080;
        var error = Message(output) ?? (code == 0 ? "" : $"strata exited with code {code}");
        return new(json?["generation_ready"]?.GetValueKind() == JsonValueKind.True, (string?)json?["state"] ?? (error.Length > 0 ? "stopped" : ""), port, json?["ok"]?.GetValueKind() == JsonValueKind.True ? "" : error);
    }

    // error.message (or a string error) of a Strata JSON reply; null when none.
    public static string? Message(string output)
    {
        try
        {
            var error = JsonNode.Parse(output)?["error"];
            return error is JsonValue ? (string?)error : (string?)error?["message"];
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException) { return output.Trim().Length > 0 && !output.TrimStart().StartsWith('{') ? output.Trim() : null; }
    }

    // A request's head for Strata: /strata/v1/... becomes /v1/..., Connection: close in place of the client's, and the client's
    // Authorization (the share key) replaced by Strata's own key ("" = none sent). Null for a target that could leave /v1/ (a ".."
    // segment, an encoded dot, slash or backslash, a backslash): the share answers 400.
    public static string[]? ForwardHead(string[] lines, string key)
    {
        var first = lines[0].Split(' ');
        var target = first[1];
        if (target.Contains('\\') || target.Split('?')[0].Split('/').Contains("..") || new[] { "%2e", "%2f", "%5c" }.Any(e => target.Contains(e, StringComparison.OrdinalIgnoreCase)))
            return null;
        first[1] = target[Prefix.Length..].Insert(0, "/v1/");
        var head = new List<string> { string.Join(' ', first) };
        head.AddRange(lines.Skip(1).Where(l => l[..l.IndexOf(':')].Trim() is var name && !name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)));
        if (key.Length > 0)
            head.Add("Authorization: Bearer " + key);
        return [.. head];
    }

    // A share request that loads a router model: anything but GET/HEAD under /v1/ (router mode loads on chat, completions,
    // embeddings, messages, responses, rerank...); GET /v1/models does not.
    public static bool LoadsModel(string method, string path) =>
        method is not ("GET" or "HEAD") && path.StartsWith("/v1/", StringComparison.Ordinal);

    public static void SelfTest()
    {
        static void Assert(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("Strata: " + what);
        }
        Assert(FirstProfile("launch-iq3_xxs-128k  4a873be040381b8c\r\nother 1\r\n") == "launch-iq3_xxs-128k" && FirstProfile("\n") is null && FirstProfile("{\"ok\":false}") is null, "the profile");
        Assert(ParseStatus(0, """{"ok": true, "state": "ready", "generation_ready": true, "api_url": "http://127.0.0.1:8090"}""") is { Ready: true, State: "ready", Port: 8090, Error: "" }, "a ready status");
        Assert(ParseStatus(0, """{"ok": true, "state": "loading", "generation_ready": false}""") is { Ready: false, State: "loading", Port: 8080, Error: "" }, "a loading status");
        Assert(ParseStatus(3, """{"schema_version": 1, "ok": false, "error": {"code": 3, "message": "stopped by itself"}}""") is { Ready: false, State: "stopped", Error: "stopped by itself" }, "a failed status");
        Assert(Message("""{"error":"no profile"}""") == "no profile" && Message("plain text") == "plain text" && Message("{}") is null, "messages");
        var head = ForwardHead(["POST /strata/v1/chat/completions?x=1 HTTP/1.1", "Host: a", "authorization: Bearer share", "Content-Length: 2"], "sk");
        Assert(string.Join("|", head!) == "POST /v1/chat/completions?x=1 HTTP/1.1|Host: a|Content-Length: 2|Authorization: Bearer sk", "the forwarded head: " + string.Join("|", head!));
        foreach (var bad in new[] { "/strata/v1/../health", "/strata/v1/a/..", "/strata/v1/%2e%2e/health", "/strata/v1/%2E%2E/x", "/strata/v1/..%2fhealth", "/strata/v1/..%2Fx",
                     "/strata/v1/..%5chealth", "/strata/v1/..%5Cx", "/strata/v1/..\\health", "/strata/v1/models?x=%2f" })
            Assert(ForwardHead([$"GET {bad} HTTP/1.1", "Host: a"], "sk") is null, "a target that could leave /v1/ is refused: " + bad);
        Assert(LoadsModel("POST", "/v1/chat/completions") && LoadsModel("POST", "/v1/completions") && LoadsModel("POST", "/v1/embeddings") && LoadsModel("POST", "/v1/messages")
            && LoadsModel("POST", "/v1/responses") && LoadsModel("POST", "/v1/rerank") && LoadsModel("PUT", "/v1/x") && !LoadsModel("GET", "/v1/models")
            && !LoadsModel("HEAD", "/v1/models") && !LoadsModel("POST", "/share/strata"), "which share requests load a model");
        Assert(ParseStatus(0, """{"ok": true, "state": "loading", "generation_ready": false}""") is { Down: false } && ParseStatus(0, """{"ok": true, "state": "stopped"}""") is { Down: true }
            && ParseStatus(3, """{"ok": false, "error": {"message": "x"}}""") is { Down: true }, "which statuses are down");
        Assert(Command(" C:\\x\\strata.cmd ") == @"C:\x\strata.cmd", "the command setting wins");

        Assert(DataDir("", DefaultCommand) == @"W:\Strata" && DataDir(" D:\\S ", DefaultCommand) == @"D:\S" && DataDir("", "strata.cmd") == "", "the data folder");
        const string cmd = @"D:\St\terminal\current\bin\strata.cmd", tail = " --restart --no-tui";
        const string on = @" --set control-vector-scaled=D:\St\terminal\current\data\experimental-speed-projection\Qwen3.8-Flash-Next-experimental-speed-projection.gguf:1.0"
            + " --set control-vector-layer-range=4-44 --set cvec-mode=project --set cvec-dir=per-layer";
        const string off = " --set control-vector-scaled=off --set control-vector-layer-range=off --set cvec-mode=off --set cvec-dir=off";
        foreach (var (vision, projection, want) in new[] { (true, true, "cpu" + on), (true, false, "cpu" + off), (false, true, "off" + on), (false, false, "off" + off) })
        {
            var got = string.Join(' ', LaunchArgs(cmd, "Best Speed", vision, projection));
            Assert(got == "launch --preset Best Speed --vision " + want + tail, $"the launch for vision {vision}, projection {projection}: {got}");
        }
        Assert(LaunchArgs(cmd, "Best Speed", true, true)[2] == "Best Speed", "the preset is one argument");
        // Only an install's shape (<root>\terminal\<x>\bin\strata.cmd) gives the data folder and the projection's file.
        Assert(DataDir("", @"d:\st\Terminal\v2\BIN\Strata.CMD") == @"d:\st" && DataDir("", @"C:\a\b\c\strata.cmd") == "" && DataDir("", @"C:\tools\strata.cmd") == ""
            && DataDir("", @"C:\a\terminal\x\bin\other.cmd") == "", "the data folder only from an install's command");
        foreach (var other in new[] { @"C:\a\b\c\strata.cmd", @"C:\tools\strata.cmd", "strata.cmd" })
            Assert(string.Join(' ', LaunchArgs(other, "Best Speed", false, true)) == "launch --preset Best Speed --vision off" + tail
                && string.Join(' ', LaunchArgs(other, "Best Speed", false, false)) == "launch --preset Best Speed --vision off" + off + tail, "no projection file from " + other);
        // The launch through cmd: the quoted command, a preset and a path with spaces each one argument, the output to the log.
        var line = LaunchLine(@"C:\Program Files\S\terminal\current\bin\strata.cmd", ["launch", "--preset", "Best Speed", "--set", @"control-vector-scaled=C:\A B\p.gguf:1.0", "--set", "cvec-mode=off", "--no-tui"],
            @"C:\Users\A B\logs\strata-launch.log");
        Assert(line == @"/d /s /c """"C:\Program Files\S\terminal\current\bin\strata.cmd"" launch --preset ""Best Speed"" --set ""control-vector-scaled=C:\A B\p.gguf:1.0"" --set cvec-mode=off --no-tui > ""C:\Users\A B\logs\strata-launch.log"" 2>&1""",
            "the launch's cmd line: " + line);
        const string presets = """{"schema_version": 1, "ok": true, "presets": [{"name": "Office"}, {"name": "best speed"}]}""";
        Assert(Preset("", presets) == "best speed" && Preset("", """{"ok": true, "presets": [{"name": "Office"}, {"name": "Home"}]}""") == "Office"
            && Preset(" Home ", presets) == "Home" && Preset("", """{"ok": true, "presets": []}""") is null && Preset("", "") is null, "the preset");
        Assert(Running("""{"schema_version": 1, "ok": true, "running": [{"name": "best-speed", "profile": "launch-best-speed", "state": "starting", "port": 8080, "url": "http://127.0.0.1:8080"}]}""")
            is ["launch-best-speed"] && Running("""{"ok": true, "running": []}""") is [] && Running("") is null && Running("""{"ok": false}""") is null, "the launch status");
    }
}
