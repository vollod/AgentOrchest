using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentOrchestrator.Engine;

public sealed record StrataBinaryCapabilities(
    bool SupportsDirectHttp,
    bool SupportsModelFlag,
    bool SupportsPleGguf,
    bool SupportsPleIo,
    bool SupportsVramReserveMib,
    bool SupportsVramReserve,
    bool SupportsKv,
    bool SupportsMaxCtx,
    bool SupportsMaxContext,
    bool SupportsMtp,
    bool SupportsSpec,
    bool SupportsVision,
    bool SupportsDevice,
    bool SupportsLoopAdapter,
    bool SupportsLoopPasses,
    bool SupportsBatch);

public sealed record StrataRuntimeInstall(
    string EngineExe,
    string? PythonExe,
    string? ServeScript,
    string? ServeWorkingDir,
    string RuntimeRoot);

/// <summary>
/// Manages Strata Engine processes (both standalone HTTP-capable Strata builds and Strata's serve/server.py HTTP wrapper
/// around strata-q4-lite.exe / strata.exe) behind a unified OpenAI-compatible HTTP endpoint.
/// </summary>
public sealed class StrataBackend : IInferenceBackend
{
    private static readonly ConcurrentDictionary<string, StrataBinaryCapabilities> CapCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient HealthHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    public EngineType Kind => EngineType.Strata;

    public bool CanReuse(LlamaServerEntry running, InferenceLaunchRequest request, out bool thinkingOff)
    {
        thinkingOff = false;
        if (!string.Equals(running.Engine, "strata", StringComparison.OrdinalIgnoreCase))
            return false;

        var pkg = StrataPackageResolver.ResolvePackage(request.AutoLoad)
            ?? StrataPackageResolver.ResolveFromPrimaryFile(request.ResolvedModelFile);
        if (pkg is null)
            return false;

        var install = FindRuntime(pkg.Directory);
        var caps = install is not null ? ProbeCapabilities(install.EngineExe) : DefaultCapabilities();
        var wantedArgs = BuildEngineArgs(pkg, request.AutoLoad, caps, NullWorkflowSink.Instance);
        var wantedSig = BuildSignature(pkg, wantedArgs, request.AutoLoad);
        return string.Equals(running.Signature, wantedSig, StringComparison.Ordinal);
    }

    public async Task<InferenceServerHandle> StartAsync(InferenceLaunchRequest request, CancellationToken ct = default)
    {
        var pkg = StrataPackageResolver.ResolvePackage(request.AutoLoad)
            ?? StrataPackageResolver.ResolveFromPrimaryFile(request.ResolvedModelFile)
            ?? throw new WorkflowException($"{request.DisplayName}: could not resolve .strata bundle for {request.ResolvedModelFile}");

        var install = FindRuntime(pkg.Directory)
            ?? throw new WorkflowException(
                $"{request.DisplayName}: Strata Engine runtime was not found. " +
                $"Install Strata or place strata-q4-lite.exe + terminal\\serve\\server.py under {StrataFolder()} or set AGENT_ORCHESTRATOR_STRATA_BIN.");

        var caps = ProbeCapabilities(install.EngineExe);
        var engineArgs = BuildEngineArgs(pkg, request.AutoLoad, caps, request.Sink);
        var signature = BuildSignature(pkg, engineArgs, request.AutoLoad);
        var logPath = StrataPath($"-{request.Port}.log");

        ProcessStartInfo psi;
        string launchKind;

        if (caps.SupportsDirectHttp)
        {
            launchKind = Path.GetFileName(install.EngineExe);
            psi = new ProcessStartInfo(install.EngineExe)
            {
                WorkingDirectory = Path.GetDirectoryName(install.EngineExe) ?? pkg.Directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(request.Port.ToString(CultureInfo.InvariantCulture));
            foreach (var arg in engineArgs)
                psi.ArgumentList.Add(arg);
        }
        else if (!string.IsNullOrEmpty(install.PythonExe) && !string.IsNullOrEmpty(install.ServeScript))
        {
            launchKind = $"server.py ({Path.GetFileName(install.EngineExe)})";
            var runtimeCfgPath = StrataPath($"-{request.Port}.json");
            var cfgJson = BuildRuntimeConfigJson(install.EngineExe, pkg, engineArgs, request.AutoLoad, logPath);
            File.WriteAllText(runtimeCfgPath, cfgJson, Encoding.UTF8);

            psi = new ProcessStartInfo(install.PythonExe)
            {
                WorkingDirectory = install.ServeWorkingDir ?? Path.GetDirectoryName(Path.GetDirectoryName(install.ServeScript)!)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add("serve.server");
            psi.ArgumentList.Add("--engine");
            psi.ArgumentList.Add("strata");
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(runtimeCfgPath);
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(request.Port.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--no-api-key");
            var existingPyPath = Environment.GetEnvironmentVariable("PYTHONPATH");
            var terminalRoot = install.ServeWorkingDir ?? Path.GetDirectoryName(Path.GetDirectoryName(install.ServeScript)!)!;
            psi.Environment["PYTHONPATH"] = string.IsNullOrEmpty(existingPyPath)
                ? terminalRoot
                : $"{terminalRoot}{Path.PathSeparator}{existingPyPath}";
            psi.Environment["PYTHONUNBUFFERED"] = "1";
        }
        else
        {
            throw new WorkflowException(
                $"{request.DisplayName}: found {Path.GetFileName(install.EngineExe)}, which uses Strata's stdin protocol rather than HTTP, " +
                $"but Strata's serve/server.py + Python runtime were not found beside it.");
        }

        request.Sink.Log($"[{request.DisplayName}] loading {pkg.Name} ({Path.GetFileName(pkg.PrimaryPath)}) via {launchKind} on port {request.Port} ...");
        var proc = Process.Start(psi) ?? throw new WorkflowException($"{request.DisplayName}: failed to start Strata Engine ({launchKind})");
        proc.StandardInput.Close();

        _ = Task.Run(async () =>
        {
            try
            {
                await using var logFs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                await using var sw = new StreamWriter(logFs, Encoding.UTF8);
                var t1 = PumpStreamAsync(proc.StandardOutput, sw);
                var t2 = PumpStreamAsync(proc.StandardError, sw);
                await Task.WhenAll(t1, t2).ConfigureAwait(false);
            }
            catch (IOException) { }
        });

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(60, request.TimeoutSeconds));
        while (!await IsHealthyAsync(request.Port, ct).ConfigureAwait(false))
        {
            if (proc.HasExited)
            {
                var code = proc.ExitCode;
                KillProcessTree(proc.Id);
                var tail = File.Exists(logPath)
                    ? string.Join('\n', File.ReadAllLines(logPath, Encoding.UTF8).TakeLast(25))
                    : "";
                throw new WorkflowException($"{request.DisplayName}: Strata Engine exited (code {code}) while loading {pkg.Name}:\n{tail}");
            }
            if (DateTime.UtcNow > deadline)
            {
                KillProcessTree(proc.Id);
                throw new WorkflowException($"{request.DisplayName}: Strata Engine did not become ready within {request.TimeoutSeconds}s; see {logPath}");
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        return new InferenceServerHandle(
            Pid: proc.Id,
            Port: request.Port,
            Engine: EngineType.Strata,
            Signature: signature,
            Args: engineArgs,
            ModelFile: pkg.PrimaryPath,
            LogPath: logPath);
    }

    public async Task<bool> IsHealthyAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var resp = await HealthHttp.GetAsync($"http://127.0.0.1:{port}/health", ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.OK)
                return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { }

        try
        {
            using var resp = await HealthHttp.GetAsync($"http://127.0.0.1:{port}/v1/models", ct).ConfigureAwait(false);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    public bool Stop(LlamaServerEntry running) => KillProcessTree(running.Pid);

    public static string StrataFolder() => Path.Combine(AppSettings.DataRoot, "strata");

    public static string StrataPath(string suffix) =>
        Path.Combine(Path.GetTempPath(), $"agent-orchestrator-strata{suffix}");

    public static StrataRuntimeInstall? FindRuntime(string? modelDirHint = null)
    {
        var envBin = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_STRATA_BIN")?.Trim();
        var roots = new List<string>();
        if (!string.IsNullOrEmpty(envBin))
        {
            if (File.Exists(envBin))
                roots.Add(Path.GetDirectoryName(envBin)!);
            else if (Directory.Exists(envBin))
                roots.Add(envBin);
        }

        roots.Add(StrataFolder());
        if (!string.IsNullOrEmpty(modelDirHint))
        {
            var cur = Directory.Exists(modelDirHint) ? new DirectoryInfo(modelDirHint) : null;
            for (var i = 0; i < 4 && cur is not null; i++, cur = cur.Parent)
                roots.Add(cur.FullName);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            roots.Add(Path.Combine(localAppData, "Strata"));
            roots.Add(Path.Combine(localAppData, "Strata", "components"));
            roots.Add(Path.Combine(localAppData, "Programs", "Strata"));
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(docs))
            roots.Add(Path.Combine(docs, "Strata"));

        var envComponents = Environment.GetEnvironmentVariable("STRATA_COMPONENTS_DIR")?.Trim();
        if (!string.IsNullOrEmpty(envComponents))
            roots.Add(envComponents);

        string? FoundExe()
        {
            if (!string.IsNullOrEmpty(envBin) && File.Exists(envBin))
                return Path.GetFullPath(envBin);

            var exeNames = new[] { "strata-server.exe", "strata-q4-lite.exe", "strata.exe" };
            foreach (var r in roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var name in exeNames)
                {
                    var direct = Path.Combine(r, name);
                    if (File.Exists(direct))
                        return direct;
                    var bin = Path.Combine(r, "bin", name);
                    if (File.Exists(bin))
                        return bin;
                    var engineDir = Path.Combine(r, "engine", name);
                    if (File.Exists(engineDir))
                        return engineDir;
                    var comp = Path.Combine(r, "strata-q4-lite", name);
                    if (File.Exists(comp))
                        return comp;
                    var comp2 = Path.Combine(r, "strata-engine", name);
                    if (File.Exists(comp2))
                        return comp2;
                }
            }

            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var name in exeNames)
                {
                    var cand = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(cand))
                        return cand;
                }
            }
            return null;
        }

        var exe = FoundExe();
        if (exe is null)
            return null;

        var serveRoots = new List<string>(roots);
        var exeParent = Directory.GetParent(exe);
        for (var i = 0; i < 4 && exeParent is not null; i++, exeParent = exeParent.Parent)
            serveRoots.Add(exeParent.FullName);

        string? serveScript = null;
        string? serveRoot = null;
        foreach (var sr in serveRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var candidate in new[]
            {
                Path.Combine(sr, "terminal", "serve", "server.py"),
                Path.Combine(sr, "serve", "server.py"),
            })
            {
                if (File.Exists(candidate))
                {
                    serveScript = candidate;
                    serveRoot = Path.GetDirectoryName(Path.GetDirectoryName(candidate)!)!;
                    break;
                }
            }
            if (serveScript is not null)
                break;
        }

        string? pythonExe = null;
        foreach (var sr in serveRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var cand in new[]
            {
                Path.Combine(sr, "terminal", "python", "python.exe"),
                Path.Combine(sr, "python", "python.exe"),
                Path.Combine(sr, "terminal", ".venv", "Scripts", "python.exe"),
                Path.Combine(sr, ".venv", "Scripts", "python.exe"),
            })
            {
                if (File.Exists(cand))
                {
                    pythonExe = cand;
                    break;
                }
            }
            if (pythonExe is not null)
                break;
        }
        if (pythonExe is null && serveScript is not null)
        {
            try { pythonExe = LauncherLogic.FindPython(); }
            catch (FileNotFoundException) { }
        }

        return new StrataRuntimeInstall(exe, pythonExe, serveScript, serveRoot, Path.GetDirectoryName(exe)!);
    }

    public static StrataBinaryCapabilities ProbeCapabilities(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return DefaultCapabilities();

        long ticks = 0;
        try { ticks = File.GetLastWriteTimeUtc(exePath).Ticks; }
        catch (IOException) { }
        var key = $"{Path.GetFullPath(exePath)}|{ticks}";
        if (CapCache.TryGetValue(key, out var cached))
            return cached;

        var helpText = RunProbe(exePath, "--help") + "\n" + RunProbe(exePath, "-h");
        var caps = ParseCapabilities(helpText, Path.GetFileName(exePath));
        CapCache[key] = caps;
        return caps;
    }

    public static StrataBinaryCapabilities ParseCapabilities(string helpText, string exeFileName = "")
    {
        if (string.IsNullOrWhiteSpace(helpText))
        {
            var isDirectWrapper = exeFileName.Contains("server", StringComparison.OrdinalIgnoreCase);
            return new StrataBinaryCapabilities(
                SupportsDirectHttp: isDirectWrapper,
                SupportsModelFlag: true,
                SupportsPleGguf: true,
                SupportsPleIo: true,
                SupportsVramReserveMib: true,
                SupportsVramReserve: false,
                SupportsKv: true,
                SupportsMaxCtx: true,
                SupportsMaxContext: false,
                SupportsMtp: true,
                SupportsSpec: true,
                SupportsVision: true,
                SupportsDevice: true,
                SupportsLoopAdapter: false,
                SupportsLoopPasses: false,
                SupportsBatch: true);
        }

        bool Has(string flag) => helpText.Contains(flag, StringComparison.OrdinalIgnoreCase);
        return new StrataBinaryCapabilities(
            SupportsDirectHttp: Has("--host") && Has("--port"),
            SupportsModelFlag: Has("--model") || !Has("--native"),
            SupportsPleGguf: Has("--ple-gguf"),
            SupportsPleIo: Has("--ple-io"),
            SupportsVramReserveMib: Has("--vram-reserve-mib"),
            SupportsVramReserve: Has("--vram-reserve"),
            SupportsKv: Has("--kv"),
            SupportsMaxCtx: Has("--max-ctx"),
            SupportsMaxContext: Has("--max-context"),
            SupportsMtp: Has("--mtp"),
            SupportsSpec: Has("--spec"),
            SupportsVision: Has("--vision"),
            SupportsDevice: Has("--device"),
            SupportsLoopAdapter: Has("--loop-adapter"),
            SupportsLoopPasses: Has("--loop-passes"),
            SupportsBatch: Has("--batch") || Has("--slots"));
    }

    public static StrataBinaryCapabilities DefaultCapabilities() => ParseCapabilities("", "");

    public static List<string> BuildEngineArgs(
        StrataModelPackage pkg,
        JsonObject autoLoad,
        StrataBinaryCapabilities caps,
        IWorkflowSink sink)
    {
        var args = new List<string>();
        if (caps.SupportsModelFlag)
        {
            args.Add("--model");
            args.Add(pkg.PrimaryPath);
        }

        if (pkg.PleGgufPath is not null && caps.SupportsPleGguf)
        {
            args.Add("--ple-gguf");
            args.Add(pkg.PleGgufPath);
        }

        var pleIo = (autoLoad["strata_ple_io"]?.ToString() ?? "direct").Trim().ToLowerInvariant();
        if (pleIo is "direct" or "mmap" or "ram" && caps.SupportsPleIo)
        {
            args.Add("--ple-io");
            args.Add(pleIo);
        }

        var maxSeq = autoLoad["max_seq_length"] is JsonValue mv && mv.TryGetValue<int>(out var ctxVal) && ctxVal > 0
            ? ctxVal
            : Math.Min(pkg.MaxContextLength, 32768);
        if (maxSeq > 0)
        {
            if (caps.SupportsMaxCtx)
            {
                args.Add("--max-ctx");
                args.Add(maxSeq.ToString(CultureInfo.InvariantCulture));
            }
            else if (caps.SupportsMaxContext)
            {
                args.Add("--max-context");
                args.Add(maxSeq.ToString(CultureInfo.InvariantCulture));
            }
        }

        var reserve = autoLoad["strata_vram_reserve_mib"] is JsonValue rv && rv.TryGetValue<int>(out var resMib) && resMib >= 0
            ? resMib
            : 768;
        if (reserve > 0)
        {
            if (caps.SupportsVramReserveMib)
            {
                args.Add("--vram-reserve-mib");
                args.Add(reserve.ToString(CultureInfo.InvariantCulture));
            }
            else if (caps.SupportsVramReserve)
            {
                args.Add("--vram-reserve");
                args.Add(reserve.ToString(CultureInfo.InvariantCulture));
            }
        }

        var kv = (autoLoad["strata_kv_type"]?.ToString() ?? "int8").Trim().ToLowerInvariant();
        if (kv is "int8" or "fp16" && caps.SupportsKv)
        {
            args.Add("--kv");
            args.Add(kv);
        }

        var enableMtp = (autoLoad["strata_enable_mtp"]?.ToString() ?? "on").Trim().ToLowerInvariant() is not ("off" or "false" or "0");
        if (pkg.MtpPath is not null && enableMtp)
        {
            if (caps.SupportsMtp)
            {
                args.Add("--mtp");
                args.Add(pkg.MtpPath);
                if (caps.SupportsSpec)
                {
                    args.Add("--spec");
                    args.Add("2");
                }
            }
            else
            {
                sink.Log($"[strata] MTP sidecar found ({Path.GetFileName(pkg.MtpPath)}), but this Strata binary does not support --mtp; skipping.");
            }
        }

        var disableVision = (autoLoad["disable_vision"]?.ToString() ?? "").Trim().ToLowerInvariant() is "on" or "true" or "1";
        var enableVision = (autoLoad["strata_enable_vision"]?.ToString() ?? "on").Trim().ToLowerInvariant() is not ("off" or "false" or "0");
        if (pkg.VisionPath is not null && enableVision && !disableVision)
        {
            if (caps.SupportsVision)
            {
                args.Add("--vision");
                args.Add(pkg.VisionPath);
            }
            else
            {
                sink.Log($"[strata] Vision sidecar found ({Path.GetFileName(pkg.VisionPath)}), but this Strata binary does not support --vision; skipping.");
            }
        }

        if (pkg.LoopPath is not null && caps.SupportsLoopAdapter)
        {
            args.Add("--loop-adapter");
            args.Add(pkg.LoopPath);
            if (caps.SupportsLoopPasses)
            {
                args.Add("--loop-passes");
                args.Add("2");
            }
        }

        var gpuIds = autoLoad["gpu_ids"]?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(gpuIds) && caps.SupportsDevice)
        {
            args.Add("--device");
            args.Add(gpuIds.StartsWith("cuda", StringComparison.OrdinalIgnoreCase) ? gpuIds : $"cuda:{gpuIds.Split(',')[0].Trim()}");
        }

        return args;
    }

    public static string BuildRuntimeConfigJson(
        string engineExe,
        StrataModelPackage pkg,
        IReadOnlyList<string> engineArgs,
        JsonObject autoLoad,
        string logPath)
    {
        var kv = (autoLoad["strata_kv_type"]?.ToString() ?? "int8").Trim().ToLowerInvariant();
        var root = new JsonObject
        {
            ["exe"] = engineExe,
            ["cwd"] = pkg.Directory,
            ["model_name"] = pkg.Name,
            ["arch"] = "qwen4exp_q4_lite",
            ["tokenizer"] = pkg.TokenizerDir ?? pkg.Directory,
            ["log"] = logPath,
            ["kv"] = kv is "int8" or "fp16" ? kv : "int8",
            ["args"] = new JsonArray(engineArgs.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
        };
        if (autoLoad["n_parallel"] is JsonValue pv && pv.TryGetValue<int>(out var parallel) && parallel > 0)
            root["parallel"] = parallel;
        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static string BuildSignature(StrataModelPackage pkg, List<string> engineArgs, JsonObject autoLoad)
    {
        var tok = pkg.TokenizerDir ?? "";
        var parallel = autoLoad["n_parallel"]?.ToString() ?? "";
        return $"strata|{pkg.PrimaryPath}|{tok}|p={parallel}|{string.Join(' ', engineArgs)}";
    }

    private static string RunProbe(string exePath, string flag)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath, flag)
            {
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? ".",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return "";
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(8_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return "";
            }
            return outTask.GetAwaiter().GetResult() + "\n" + errTask.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return "";
        }
    }

    private static bool KillProcessTree(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return false;
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(10_000);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task PumpStreamAsync(StreamReader reader, StreamWriter writer)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (writer)
            {
                writer.WriteLine(line);
                writer.Flush();
            }
        }
    }
}
