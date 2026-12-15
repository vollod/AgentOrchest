using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentOrchestrator.Engine;

/// <summary>
/// Manages local llama-server.exe instances behind IInferenceBackend.
/// </summary>
public sealed class LlamaCppBackend : IInferenceBackend
{
    public EngineType Kind => EngineType.LlamaCpp;

    public bool CanReuse(LlamaServerEntry running, InferenceLaunchRequest request, out bool thinkingOff)
    {
        thinkingOff = false;
        if (!string.Equals(running.Engine, "llama_cpp", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(running.Engine))
        {
            return false;
        }

        var args = LlamaManager.LlamaArgs(request.ResolvedModelFile, request.AutoLoad, running.Port, request.Sink);
        var sig = string.Join(' ', args);
        var (usable, noThinking) = running.Args.Count > 0
            ? LlamaManager.LlamaCompatible(running.Args, args)
            : (running.Signature == sig, false);

        thinkingOff = noThinking;
        return usable;
    }

    public async Task<InferenceServerHandle> StartAsync(InferenceLaunchRequest request, CancellationToken ct = default)
    {
        var exe = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_LLAMA_SERVER") ?? "";
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            throw new WorkflowException(
                $"{request.DisplayName}: llama-server.exe was not found ({(string.IsNullOrEmpty(exe) ? "AGENT_ORCHESTRATOR_LLAMA_SERVER is not set" : exe)}). Download llama-server in Options.");
        }

        var cpuFallback = (request.AutoLoad["cpu_fallback"]?.ToString() ?? "").ToLowerInvariant() is "on" or "true" or "1";
        var effectiveLoad = request.AutoLoad.DeepClone().AsObject();
        var attemptedCpuFallback = false;

        while (true)
        {
            var args = LlamaManager.LlamaArgs(request.ResolvedModelFile, effectiveLoad, request.Port, request.Sink);
            request.Sink.Log($"[{request.DisplayName}] loading {request.ModelPath} ({Path.GetFileName(request.ResolvedModelFile)}) on llama-server ...");
            var logPath = LlamaManager.LlamaPath($"-{request.Port}.log");

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            LlamaManager.ApplyProcessEnvironment(psi, effectiveLoad);
            foreach (var a in args)
                psi.ArgumentList.Add(a);

            var proc = Process.Start(psi) ?? throw new WorkflowException($"{request.DisplayName}: failed to start llama-server.exe");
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

            var handle = new InferenceServerHandle(
                Pid: proc.Id,
                Port: request.Port,
                Engine: EngineType.LlamaCpp,
                Signature: string.Join(' ', args),
                Args: args,
                ModelFile: request.ResolvedModelFile,
                LogPath: logPath);

            var deadline = DateTime.UtcNow.AddSeconds(request.TimeoutSeconds);
            while (!await IsHealthyAsync(request.Port, ct).ConfigureAwait(false))
            {
                if (proc.HasExited)
                {
                    var code = proc.ExitCode;
                    KillProcessTree(proc.Id);
                    var tail = File.Exists(logPath)
                        ? string.Join('\n', File.ReadAllLines(logPath, Encoding.UTF8).TakeLast(20))
                        : "";
                    var isOom = tail.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
                        || tail.Contains("CUDA error", StringComparison.OrdinalIgnoreCase)
                        || tail.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase)
                        || tail.Contains("vk::", StringComparison.OrdinalIgnoreCase)
                        || tail.Contains("GGML_ASSERT", StringComparison.OrdinalIgnoreCase);
                    var wasGpu = effectiveLoad["gpu_layers"]?.GetValue<int?>() is null or > 0 or -1;
                    if (cpuFallback && !attemptedCpuFallback && isOom && wasGpu)
                    {
                        attemptedCpuFallback = true;
                        request.Sink.Log($"[{request.DisplayName}] GPU out of memory; retrying {Path.GetFileName(request.ResolvedModelFile)} on CPU (cpu_fallback)");
                        effectiveLoad["gpu_memory_mode"] = "manual";
                        effectiveLoad["gpu_layers"] = 0;
                        effectiveLoad["n_cpu_moe"] = 0;
                        effectiveLoad.Remove("moe_override_tensor");
                        effectiveLoad.Remove("fit_memory");
                        break;
                    }
                    throw new WorkflowException($"{request.DisplayName}: llama-server exited (code {code}) while loading {Path.GetFileName(request.ResolvedModelFile)}:\n{tail}");
                }
                if (DateTime.UtcNow > deadline)
                {
                    KillProcessTree(proc.Id);
                    throw new WorkflowException($"{request.DisplayName}: llama-server did not load {Path.GetFileName(request.ResolvedModelFile)} within {request.TimeoutSeconds}s; see {logPath}");
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            if (await IsHealthyAsync(request.Port, ct).ConfigureAwait(false))
                return handle;
        }
    }

    public Task<bool> IsHealthyAsync(int port, CancellationToken ct = default) =>
        LlamaManager.LlamaHealthyAsync(port, ct);

    public bool Stop(LlamaServerEntry running) => KillProcessTree(running.Pid);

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
