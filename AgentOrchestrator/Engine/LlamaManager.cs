using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed class LlamaServerEntry
{
    public int Pid { get; set; }
    public int Port { get; set; }
    public string Engine { get; set; } = "llama_cpp";
    public string Signature { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public string ModelFile { get; set; } = "";
    public string Log { get; set; } = "";
    public double LastUsed { get; set; }
}

/// <summary>
/// Manages local llama-server.exe processes, GGUF metadata inspection, VRAM estimation,
/// vision projectors (mmproj), and MTP speculative decoding (port of orchestrator.py llama.*).
/// </summary>
public static class LlamaManager
{
    public const int DefaultPort = 8899;

    private static readonly Regex SplitPartRegex = new(@"-(\d{5})-of-\d{5}\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SplitCountRegex = new(@"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QuantTailRegex = new(@"[-_. ]+(?:UD-)?(?:I?Q\d\w*|BF16|F16|F32|MXFP4\w*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> DraftFlags = new(StringComparer.Ordinal) { "-md", "--spec-draft-model", "--model-draft" };
    private static readonly HashSet<string> ValidLoadModes = new(StringComparer.Ordinal) { "none", "mmap", "mlock", "mmap+mlock", "dio" };

    private static readonly Dictionary<string, string> SpecTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mtp"] = "draft-mtp",
        ["dspark"] = "draft-dspark",
        ["dflash"] = "draft-dflash",
        ["ngram"] = "ngram-simple",
        ["mtp+ngram"] = "draft-mtp,ngram-simple",
        ["off"] = "none",
    };

    private static readonly Dictionary<string, double> KvBytes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["f32"] = 4,
        ["f16"] = 2,
        ["bf16"] = 2,
        ["q8_0"] = 1.0625,
        ["q4_0"] = 0.5625,
    };

    private static readonly ConcurrentDictionary<string, ApiClient> LoadedByRun = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient HealthHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);
    private static readonly IInferenceBackend LlamaCppEngine = new LlamaCppBackend();
    private static readonly IInferenceBackend StrataEngineBackend = new StrataBackend();

    public static IInferenceBackend BackendFor(EngineType kind) =>
        kind == EngineType.Strata ? StrataEngineBackend : LlamaCppEngine;

    public static bool IsStrataModel(JsonObject? autoLoad, string? resolvedModelFile = null) =>
        ResolveEngineType(autoLoad, resolvedModelFile) == EngineType.Strata;

    public static EngineType ResolveEngineType(JsonObject? autoLoad, string? resolvedModelFile = null)
    {
        var configured = (autoLoad?["engine_type"]?.ToString() ?? "auto").Trim().ToLowerInvariant();
        if (configured is "strata" or "strata_engine")
            return EngineType.Strata;
        if (configured is "llama_cpp" or "llama.cpp" or "llamacpp")
            return EngineType.LlamaCpp;

        if (StrataPackageResolver.IsStrataPath(resolvedModelFile)
            || StrataPackageResolver.IsStrataPath(autoLoad?["gguf_file"]?.ToString())
            || StrataPackageResolver.IsStrataPath(autoLoad?["model_path"]?.ToString()))
            return EngineType.Strata;

        var dirs = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_GGUF_DIRS");
        if (StrataPackageResolver.ResolvePackage(autoLoad, dirs) is not null)
            return EngineType.Strata;

        if (!string.IsNullOrEmpty(resolvedModelFile) && File.Exists(resolvedModelFile) &&
            resolvedModelFile.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var arch = ReadGgufMetadata(resolvedModelFile).GetValueOrDefault("general.architecture")?.ToString() ?? "";
                if (arch.Contains("qwen4exp", StringComparison.OrdinalIgnoreCase) || arch.StartsWith("strata", StringComparison.OrdinalIgnoreCase))
                    return EngineType.Strata;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }

        return EngineType.LlamaCpp;
    }

    public static string LlamaPath(string suffix) =>
        Path.Combine(Path.GetTempPath(), $"agent-orchestrator-llama{suffix}");

    public static string MultiModelMode()
    {
        var mode = (Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_MULTI_MODEL") ?? "").Trim().ToLowerInvariant();
        return mode is "fit" or "always" ? mode : "never";
    }

    public static List<LlamaServerEntry> LlamaServers(bool live = true)
    {
        try
        {
            var path = LlamaPath(".json");
            if (!File.Exists(path))
                return [];
            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (node is not JsonObject obj)
                return [];

            List<LlamaServerEntry> list;
            if (obj["servers"] is JsonArray arr)
            {
                list = arr.Select(x => x.Deserialize<LlamaServerEntry>(JsonWeb)).Where(x => x is not null).Cast<LlamaServerEntry>().ToList();
            }
            else if (obj.Count > 0)
            {
                var single = obj.Deserialize<LlamaServerEntry>(JsonWeb);
                list = single is not null ? [single] : [];
            }
            else
            {
                list = [];
            }
            return live ? list.Where(IsServerAlive).ToList() : list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void LlamaSave(IReadOnlyList<LlamaServerEntry> servers)
    {
        var path = LlamaPath(".json");
        if (servers.Count > 0)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { servers }, JsonWeb), Encoding.UTF8);
        }
        else if (File.Exists(path))
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    public static bool IsServerAlive(LlamaServerEntry server)
    {
        if (string.Equals(server.Engine, "strata", StringComparison.OrdinalIgnoreCase))
            return StrataAlive(server.Pid);
        return LlamaAlive(server.Pid);
    }

    public static bool StrataAlive(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return false;
            var pname = proc.ProcessName;
            return pname.Contains("strata", StringComparison.OrdinalIgnoreCase)
                || pname.StartsWith("python", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static bool LlamaAlive(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && proc.ProcessName.Contains("llama-server", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static async Task<bool> LlamaHealthyAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var resp = await HealthHttp.GetAsync($"http://127.0.0.1:{port}/health", ct).ConfigureAwait(false);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    public static bool LlamaStop(int? port = null)
    {
        var servers = LlamaServers(live: false);
        var stopped = false;
        var kept = new List<LlamaServerEntry>();

        foreach (var server in servers)
        {
            if (port is not null && server.Port != port.Value)
            {
                kept.Add(server);
                continue;
            }
            if (IsServerAlive(server))
            {
                stopped = true;
                try
                {
                    using var proc = Process.GetProcessById(server.Pid);
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(10_000);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }

        LlamaSave(kept);
        return stopped;
    }

    public static bool PortFree(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public static int? GpuFreeMib()
    {
        try
        {
            var info = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.free --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(info);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(15_000))
            {
                try { proc.Kill(); } catch (InvalidOperationException) { }
                return null;
            }
            var first = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return int.TryParse(first, out var mib) ? mib : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    // ---- GGUF v2+ Binary Header Reader

    public static Dictionary<string, object?> ReadGgufMetadata(string path, List<string>? tensors = null)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != 'G' || magic[1] != 'G' || magic[2] != 'U' || magic[3] != 'F')
            throw new InvalidDataException($"{Path.GetFileName(path)} is not a GGUF v2+ file");
        var version = br.ReadUInt32();
        if (version < 2)
            throw new InvalidDataException($"{Path.GetFileName(path)} is not a GGUF v2+ file");

        var tensorCount = br.ReadUInt64();
        var kvCount = br.ReadUInt64();

        string ReadString()
        {
            var len = br.ReadUInt64();
            if (len > 16_000_000)
                throw new InvalidDataException("GGUF string length exceeds safety limit.");
            var bytes = br.ReadBytes((int)len);
            return Encoding.UTF8.GetString(bytes);
        }

        object? ReadValue(uint kind) => kind switch
        {
            0 => br.ReadByte(),
            1 => br.ReadSByte(),
            2 => br.ReadUInt16(),
            3 => br.ReadInt16(),
            4 => br.ReadUInt32(),
            5 => br.ReadInt32(),
            6 => br.ReadSingle(),
            7 => br.ReadBoolean(),
            8 => ReadString(),
            9 => ReadArray(),
            10 => br.ReadUInt64(),
            11 => br.ReadInt64(),
            12 => br.ReadDouble(),
            _ => throw new InvalidDataException($"Unknown GGUF metadata type {kind}")
        };

        List<object?> ReadArray()
        {
            var inner = br.ReadUInt32();
            var count = br.ReadUInt64();
            if (count > 2_000_000)
                throw new InvalidDataException("GGUF array count exceeds safety limit.");
            var list = new List<object?>((int)Math.Min(count, 4096));
            for (ulong i = 0; i < count; i++)
                list.Add(ReadValue(inner));
            return list;
        }

        var meta = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (ulong i = 0; i < kvCount; i++)
        {
            var key = ReadString();
            var kind = br.ReadUInt32();
            meta[key] = ReadValue(kind);
        }

        if (tensors is not null)
        {
            for (ulong i = 0; i < tensorCount; i++)
            {
                tensors.Add(ReadString());
                var nDims = br.ReadUInt32();
                fs.Seek(8L * nDims + 4 + 8, SeekOrigin.Current);
            }
        }
        return meta;
    }

    public static int EstimateVramMib(string modelFile, IReadOnlyList<string> args)
    {
        string Arg(string flag)
        {
            for (var i = 0; i < args.Count - 1; i++)
                if (args[i] == flag) return args[i + 1];
            return "";
        }

        var parts = new List<string> { modelFile };
        var splitMatch = SplitCountRegex.Match(Path.GetFileName(modelFile));
        if (splitMatch.Success && int.TryParse(splitMatch.Groups[2].Value, out var totalParts) && totalParts > 0)
        {
            var fileName = Path.GetFileName(modelFile);
            var stem = fileName[..splitMatch.Index];
            var dir = Path.GetDirectoryName(modelFile) ?? "";
            parts.Clear();
            for (var i = 1; i <= totalParts; i++)
                parts.Add(Path.Combine(dir, $"{stem}-{i:D5}-of-{totalParts:D5}.gguf"));
        }

        long size = parts.Where(File.Exists).Sum(p => new FileInfo(p).Length);
        long head = 0;
        var draftArg = Arg("-md");
        if (!string.IsNullOrEmpty(draftArg) && File.Exists(draftArg))
            head += new FileInfo(draftArg).Length;
        var projArg = Arg("--mmproj");
        if (!string.IsNullOrEmpty(projArg) && !args.Contains("--no-mmproj-offload") && File.Exists(projArg))
            head += new FileInfo(projArg).Length;

        try
        {
            var meta = ReadGgufMetadata(modelFile);
            var arch = meta["general.architecture"]?.ToString() ?? throw new KeyNotFoundException("general.architecture");
            object? Get(string key) => meta.TryGetValue($"{arch}.{key}", out var v) ? v : null;

            var layers = Convert.ToInt32(Get("block_count"));
            var headsObj = Get("attention.head_count");
            var heads = headsObj is List<object?> hl ? hl.Select(Convert.ToInt32).Max() : Convert.ToInt32(headsObj);
            var kvHeadsObj = Get("attention.head_count_kv") ?? headsObj;

            var perLayer = new int[layers];
            if (kvHeadsObj is List<object?> kvl && kvl.Count == layers)
            {
                for (var i = 0; i < layers; i++) perLayer[i] = Convert.ToInt32(kvl[i]);
            }
            else
            {
                var uniform = kvHeadsObj is List<object?> kvl2 ? kvl2.Select(Convert.ToInt32).Max() : Convert.ToInt32(kvHeadsObj);
                Array.Fill(perLayer, uniform);
                var every = Convert.ToInt32(Get("full_attention_interval") ?? 0);
                if (every >= 1)
                {
                    for (var i = 0; i < layers; i++)
                        if ((i + 1) % every != 0) perLayer[i] = 0;
                }
            }

            var embLen = Convert.ToInt32(Get("embedding_length") ?? 0);
            var width = heads > 0 ? embLen / heads : 0;
            var ctx = int.TryParse(Arg("-c"), out var argCtx) && argCtx > 0
                ? argCtx
                : Math.Min(Convert.ToInt32(Get("context_length") ?? 0), 32768);
            var ngl = int.TryParse(Arg("-ngl"), out var argNgl) && argNgl >= 0 ? argNgl : layers;
            var weights = (double)size * Math.Min(ngl, layers) / Math.Max(layers, 1);
            if (Convert.ToInt32(Get("expert_count") ?? 0) > 0)
            {
                var ot = Arg("-ot");
                var nCpuMoe = int.TryParse(Arg("--n-cpu-moe"), out var cm) && cm > 0 ? Math.Min(cm, layers) : 0;
                if (!string.IsNullOrEmpty(ot) && ot.Contains("exps", StringComparison.OrdinalIgnoreCase) && ot.Contains("CPU", StringComparison.OrdinalIgnoreCase))
                    nCpuMoe = layers;
                if (nCpuMoe > 0)
                {
                    var onGpuLayers = Math.Min(ngl, layers);
                    weights -= (double)size * 0.85 * Math.Min(nCpuMoe, onGpuLayers) / Math.Max(layers, 1);
                    if (weights < 0) weights = 0;
                }
            }

            var kBytes = KvBytes.GetValueOrDefault(Arg("--cache-type-k"), 2.0);
            var vBytes = KvBytes.GetValueOrDefault(Arg("--cache-type-v"), 2.0);
            var keyLen = Convert.ToInt32(Get("attention.key_length") ?? width);
            var valLen = Convert.ToInt32(Get("attention.value_length") ?? width);

            var window = Convert.ToInt32(Get("attention.sliding_window") ?? 0);
            var pattern = Get("attention.sliding_window_pattern") as List<object?>;
            var swaKey = Convert.ToInt32(Get("attention.key_length_swa") ?? keyLen);
            var swaVal = Convert.ToInt32(Get("attention.value_length_swa") ?? valLen);
            var ubatch = int.TryParse(Arg("-ub"), out var ub) && ub > 0 ? ub : 512;

            var sliding = new bool[layers];
            if (window > 0 && pattern is not null && pattern.Count == layers)
            {
                for (var i = 0; i < layers; i++) sliding[i] = Convert.ToBoolean(pattern[i]);
            }

            var loopStart = Convert.ToInt32(Get("loop.start") ?? 0);
            var loopEnd = Convert.ToInt32(Get("loop.end") ?? 0);
            var loopCount = Math.Max(1, Convert.ToInt32(Get("loop.count") ?? 1));

            double kv = 0;
            for (var i = 0; i < layers; i++)
            {
                var mult = (i >= loopStart && i < loopEnd) ? loopCount : 1;
                var h = perLayer[i];
                var perLayerBytes = sliding[i]
                    ? h * (swaKey * kBytes + swaVal * vBytes) * Math.Min(ctx, window + ubatch)
                    : h * (keyLen * kBytes + valLen * vBytes) * ctx;
                kv += mult * perLayerBytes;
            }

            var vocab = meta.TryGetValue("tokenizer.ggml.tokens", out var tokObj) && tokObj is List<object?> tl ? tl.Count : 32000;
            double compute = (double)ubatch * (vocab + embLen * 8L) * 4.0 + (400L << 20);
            if (Get("attention.relative_length") is not null)
                compute += (double)ctx * ubatch * heads * 8.0;

            return (int)((weights + head + kv + compute) * 1.1 / (1 << 20));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or KeyNotFoundException or FormatException or InvalidCastException or DivideByZeroException)
        {
            return (int)((size + head) * 1.25 / (1 << 20));
        }
    }

    public static bool NotWeights(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name.Contains("mmproj", StringComparison.Ordinal)
            || StrataPackageResolver.IsPleSidecarGguf(path)
            || StrataPackageResolver.IsAuxiliaryStrataFile(path))
            return true;
        if (!name.Contains("mtp", StringComparison.Ordinal) && !name.Contains("draft", StringComparison.Ordinal) && !name.Contains("imatrix", StringComparison.Ordinal))
            return false;
        try
        {
            var meta = ReadGgufMetadata(path);
            var genType = meta.GetValueOrDefault("general.type")?.ToString() ?? "";
            var arch = meta.GetValueOrDefault("general.architecture")?.ToString() ?? "";
            return genType is "mmproj" or "imatrix" || arch.EndsWith("-assistant", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return name.StartsWith("mtp-", StringComparison.Ordinal) || name.StartsWith("draft-", StringComparison.Ordinal);
        }
    }

    public static string ValidateModelFile(string modelFile)
    {
        if (string.IsNullOrWhiteSpace(modelFile) || !File.Exists(modelFile))
            throw new WorkflowException($"GGUF model file not found: {modelFile}");

        var normalized = Path.GetFullPath(modelFile);
        var fileName = Path.GetFileName(normalized);
        var match = SplitCountRegex.Match(fileName);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var partNo) && int.TryParse(match.Groups[2].Value, out var totalParts) && totalParts > 1)
        {
            var dir = Path.GetDirectoryName(normalized) ?? "";
            var stem = fileName[..match.Index];
            if (partNo != 1)
                normalized = Path.Combine(dir, $"{stem}-00001-of-{totalParts:D5}.gguf");

            var missing = new List<string>();
            for (var i = 1; i <= totalParts; i++)
            {
                var shardPath = Path.Combine(dir, $"{stem}-{i:D5}-of-{totalParts:D5}.gguf");
                if (!File.Exists(shardPath))
                    missing.Add(Path.GetFileName(shardPath));
            }
            if (missing.Count > 0)
            {
                var shown = string.Join(", ", missing.Take(4));
                var more = missing.Count > 4 ? $" (+{missing.Count - 4} more)" : "";
                throw new WorkflowException($"Incomplete split GGUF model '{fileName}': missing shard(s) {shown}{more}. Download all {totalParts} parts before loading.");
            }
        }

        try
        {
            var meta = ReadGgufMetadata(normalized);
            var genType = meta.GetValueOrDefault("general.type")?.ToString() ?? "";
            if (!string.IsNullOrEmpty(genType) && !genType.Equals("model", StringComparison.OrdinalIgnoreCase))
                throw new WorkflowException($"'{Path.GetFileName(normalized)}' is an auxiliary GGUF (general.type={genType}), not a runnable base model.");

            var arch = meta.GetValueOrDefault("general.architecture")?.ToString() ?? "";
            if (arch.EndsWith("-assistant", StringComparison.Ordinal))
                throw new WorkflowException($"'{Path.GetFileName(normalized)}' is an auxiliary draft/MTP head ({arch}), not a base model.");

            if (meta.TryGetValue("split.count", out var scObj) && scObj is not null)
            {
                var sc = Convert.ToInt32(scObj);
                if (sc > 1 && !SplitCountRegex.IsMatch(Path.GetFileName(normalized)))
                    throw new WorkflowException($"'{Path.GetFileName(normalized)}' declares split.count={sc} but does not match *-00001-of-{sc:D5}.gguf.");
            }
        }
        catch (WorkflowException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or InvalidCastException)
        {
            throw new WorkflowException($"Could not read GGUF header for '{Path.GetFileName(normalized)}': {ex.Message}");
        }

        return normalized;
    }

    public static string ResolveModelFile(JsonObject autoLoad)
    {
        var dirs = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_GGUF_DIRS");
        if (StrataPackageResolver.ResolvePackage(autoLoad, dirs) is { } strataPkg)
            return strataPkg.PrimaryPath;
        var explicitPath = autoLoad["gguf_file"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(explicitPath) && StrataPackageResolver.IsStrataPath(explicitPath))
        {
            if (File.Exists(explicitPath))
                return Path.GetFullPath(explicitPath);
            throw new WorkflowException($"Strata model file not found: {explicitPath}");
        }
        return GgufFile(autoLoad);
    }

    public static string GgufFile(JsonObject autoLoad)
    {
        var explicitPath = autoLoad["gguf_file"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(explicitPath) && !StrataPackageResolver.IsStrataPath(explicitPath) && File.Exists(explicitPath) && !NotWeights(explicitPath))
            return ValidateModelFile(explicitPath);

        var repo = autoLoad["model_path"]?.GetValue<string>() ?? throw new WorkflowException("auto_load.model_path is missing");
        var hub = Environment.GetEnvironmentVariable("HF_HUB_CACHE");
        if (string.IsNullOrEmpty(hub))
        {
            var hfHome = Environment.GetEnvironmentVariable("HF_HOME");
            hub = !string.IsNullOrEmpty(hfHome)
                ? Path.Combine(hfHome, "hub")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface", "hub");
        }

        var repoLast = repo.Split('/').Last().ToLowerInvariant();
        var key = Regex.Replace(repoLast, @"-gguf$", "", RegexOptions.IgnoreCase);

        var roots = new List<(string Dir, bool ByName)>();
        var extraDirs = Environment.GetEnvironmentVariable("AGENT_ORCHESTRATOR_GGUF_DIRS") ?? "";
        foreach (var raw in extraDirs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            roots.Add((raw, true));
        roots.Add((Path.Combine(hub, $"models--{repo.Replace('/', '-')}", "snapshots"), false));
        // Note: HF cache uses "--" for "/"
        roots[^1] = (Path.Combine(hub, $"models--{repo.Replace("/", "--")}", "snapshots"), false);

        var found = new List<string>();
        foreach (var (dir, byName) in roots)
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> ggufs;
            try { ggufs = Directory.EnumerateFiles(dir, "*.gguf", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var p in ggufs)
            {
                var fileName = Path.GetFileName(p);
                var part = SplitPartRegex.Match(fileName);
                if ((part.Success && part.Groups[1].Value != "00001") || NotWeights(p))
                    continue;
                var rel = Path.GetRelativePath(dir, p).ToLowerInvariant();
                if (!byName || rel.Contains(key, StringComparison.Ordinal))
                    found.Add(p);
            }
        }

        var variant = (autoLoad["gguf_variant"]?.GetValue<string>() ?? "").ToLowerInvariant();
        var preferred = string.IsNullOrEmpty(variant)
            ? []
            : found.Where(p => Path.GetFileName(p).ToLowerInvariant().Contains(variant, StringComparison.Ordinal)).ToList();

        if (preferred.Count > 0) return ValidateModelFile(preferred[0]);
        if (found.Count > 0) return ValidateModelFile(found[0]);

        throw new WorkflowException(
            $"No GGUF file for {repo} in {string.Join(", ", roots.Select(r => r.Dir))}. " +
            "Download the model from Hugging Face, or add its models folder in Options.");
    }

    public static string ModelStem(string name)
    {
        var noExt = Regex.Replace(name, @"\.gguf$", "", RegexOptions.IgnoreCase);
        var noSplit = Regex.Replace(noExt, @"-\d{5}-of-\d{5}$", "");
        var noQuant = QuantTailRegex.Replace(noSplit, "").ToLowerInvariant();
        return Regex.Replace(noQuant, @"[^a-z0-9]", "");
    }

    public static string? VisionProjector(string modelFile)
    {
        try
        {
            var dir = Path.GetDirectoryName(modelFile);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var files = Directory.GetFiles(dir, "*.gguf");
            var found = files.Where(p => Path.GetFileName(p).Contains("mmproj", StringComparison.OrdinalIgnoreCase)).ToList();
            var modelStems = files.Where(p => !found.Contains(p)).Select(p => ModelStem(Path.GetFileName(p))).Distinct().Count();
            if (modelStems > 1)
            {
                var own = ModelStem(Path.GetFileName(modelFile));
                found = found.Where(p => own.Length > 0 && Regex.Replace(Path.GetFileName(p).ToLowerInvariant(), @"[^a-z0-9]", "").Contains(own, StringComparison.Ordinal)).ToList();
            }
            return found.OrderBy(p => new FileInfo(p).Length).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool? BuiltinMtp(string modelFile)
    {
        try
        {
            var names = new List<string>();
            var meta = ReadGgufMetadata(modelFile, names);
            var arch = meta.GetValueOrDefault("general.architecture")?.ToString() ?? "";
            var count = Convert.ToInt32(meta.GetValueOrDefault($"{arch}.nextn_predict_layers") ?? 0);
            return count > 0 && names.Any(n => n.Contains(".nextn.eh_proj", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or InvalidCastException)
        {
            return null;
        }
    }

    public static string? MtpHead(string modelFile)
    {
        try
        {
            var dir = Path.GetDirectoryName(modelFile);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var files = Directory.GetFiles(dir, "*.gguf");
            var heads = files.Where(p => !string.Equals(p, modelFile, StringComparison.OrdinalIgnoreCase) &&
                                         Path.GetFileName(p).Contains("mtp", StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Where(p => !NotWeights(p)).Select(p => ModelStem(Path.GetFileName(p))).Distinct().Count() > 1)
            {
                var own = ModelStem(Path.GetFileName(modelFile));
                heads = heads.Where(p => own.Length > 0 && Regex.Replace(Path.GetFileName(p).ToLowerInvariant(), @"[^a-z0-9]", "").Contains(own, StringComparison.Ordinal)).ToList();
            }
            heads = heads.Where(p =>
            {
                try { return (ReadGgufMetadata(p).GetValueOrDefault("general.architecture")?.ToString() ?? "").EndsWith("-assistant", StringComparison.Ordinal); }
                catch { return false; }
            }).ToList();
            return heads.OrderBy(p => new FileInfo(p).Length).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? SpeculativeType(string modelFile, string? choiceRaw, IWorkflowSink? sink = null)
    {
        var choice = (choiceRaw ?? "auto").ToLowerInvariant();
        var builtin = BuiltinMtp(modelFile);
        var head = builtin == true ? null : MtpHead(modelFile);
        var hasMtp = builtin == true || head is not null || (builtin is null && choice != "auto");

        if (choice == "auto")
            return hasMtp ? "draft-mtp" : null;
        if (choice is "mtp" or "mtp+ngram" && !hasMtp)
        {
            sink?.Log($"warning: {Path.GetFileName(modelFile)} has no MTP layers; speculative decoding " +
                      (choice == "mtp+ngram" ? "uses ngram only" : "is off"));
            return choice == "mtp+ngram" ? "ngram-simple" : null;
        }
        return SpecTypes.GetValueOrDefault(choice);
    }

    public static List<string> LlamaArgs(string modelFile, JsonObject autoLoad, int port, IWorkflowSink? sink = null)
    {
        var layers = autoLoad["gpu_layers"]?.GetValue<int?>() ?? -1;
        var alias = autoLoad["model_path"]?.GetValue<string>() ?? Path.GetFileName(modelFile);
        var args = new List<string> { "-m", modelFile, "--host", "127.0.0.1", "--port", port.ToString(), "--alias", alias };

        if (autoLoad["max_seq_length"] is JsonValue maxSeq)
            args.AddRange(["-c", maxSeq.ToString()]);
        if (autoLoad["gpu_memory_mode"]?.GetValue<string>() != "auto")
            args.AddRange(["-ngl", (layers == -1 ? 999 : layers).ToString()]);
        args.Add("--jinja");

        var cacheKv = autoLoad["cache_type_kv"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(cacheKv))
            args.AddRange(["--cache-type-k", cacheKv, "--cache-type-v", cacheKv]);
        if (autoLoad["n_batch"] is JsonValue nb)
            args.AddRange(["-b", nb.ToString()]);
        if (autoLoad["n_ubatch"] is JsonValue nub)
            args.AddRange(["-ub", nub.ToString()]);

        var extraArgs = (autoLoad["llama_extra_args"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? [];
        var own = extraArgs.ToHashSet(StringComparer.Ordinal);

        void AddOpt(string key, string flag, Func<JsonNode, string?> formatIfValid)
        {
            if (own.Contains(flag) || autoLoad[key] is not { } node) return;
            var formatted = formatIfValid(node);
            if (formatted is not null)
                args.AddRange([flag, formatted]);
        }

        AddOpt("n_cpu_moe", "--n-cpu-moe", n => n is JsonValue v && v.TryGetValue<int>(out var i) && i > 0 ? i.ToString() : null);
        AddOpt("moe_override_tensor", "-ot", n =>
        {
            var raw = (n as JsonValue)?.ToString()?.Trim() ?? "";
            if (raw.Length == 0) return null;
            return raw.Equals("experts_cpu", StringComparison.OrdinalIgnoreCase) ? ".ffn_.*_exps.=CPU" : raw;
        });
        AddOpt("n_parallel", "-np", n => n is JsonValue v && v.TryGetValue<int>(out var i) && i > 0 ? i.ToString() : null);
        AddOpt("cache_ram", "-cram", n => n is JsonValue v && v.TryGetValue<int>(out var i) ? i.ToString() : null);
        AddOpt("ctx_checkpoints", "-ctxcp", n => n is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0 ? i.ToString() : null);
        AddOpt("load_mode", "-lm", n => n is JsonValue v && v.TryGetValue<string>(out var s) && ValidLoadModes.Contains(s) ? s : null);
        AddOpt("tensor_split", "-ts", n => n is JsonArray arr && arr.Count > 0 ? string.Join(",", arr.Select(x => x?.ToString())) : (n is JsonValue v && !string.IsNullOrEmpty(v.ToString()) ? v.ToString() : null));

        var tensorParallel = (autoLoad["tensor_parallel"]?.ToString() ?? "").ToLowerInvariant() is "on" or "true" or "1";
        if (tensorParallel && !own.Contains("-sm") && !own.Contains("--split-mode"))
            args.AddRange(["-sm", "row"]);

        var fitMem = (autoLoad["fit_memory"]?.ToString() ?? "").ToLowerInvariant() is "on" or "true" or "1";
        if (fitMem && !own.Contains("--fit"))
            args.AddRange(["--fit", "on"]);

        var loraPath = autoLoad["lora_path"]?.ToString()?.Trim() ?? "";
        if (!string.IsNullOrEmpty(loraPath) && File.Exists(loraPath) && !own.Contains("--lora"))
            args.AddRange(["--lora", loraPath]);

        var chatTpl = autoLoad["chat_template_override"]?.ToString()?.Trim() ?? "";
        if (!string.IsNullOrEmpty(chatTpl) && !own.Contains("--chat-template") && !own.Contains("--chat-template-file"))
        {
            if ((chatTpl.EndsWith(".jinja", StringComparison.OrdinalIgnoreCase) || chatTpl.Contains('\\') || chatTpl.Contains('/')) && File.Exists(chatTpl))
                args.AddRange(["--chat-template-file", chatTpl]);
            else
                args.AddRange(["--chat-template", chatTpl]);
        }

        if (autoLoad["reasoning_budget"] is JsonValue rb && rb.TryGetValue<int>(out var budget) && budget >= 0)
            args.AddRange(["--reasoning-budget", budget.ToString()]);
        var rbMsg = autoLoad["reasoning_budget_message"]?.ToString()?.Trim() ?? "";
        if (!string.IsNullOrEmpty(rbMsg) && !own.Contains("--reasoning-budget-message"))
            args.AddRange(["--reasoning-budget-message", rbMsg]);

        var spec = SpeculativeType(modelFile, autoLoad["speculative_type"]?.GetValue<string>(), sink);
        if (!string.IsNullOrEmpty(spec))
        {
            args.AddRange(["--spec-type", spec]);
            if (spec != "none" && autoLoad["spec_draft_n_max"] is JsonValue sdn)
                args.AddRange(["--spec-draft-n-max", sdn.ToString()]);
            var draftKv = autoLoad["spec_draft_cache_type"]?.GetValue<string>();
            if (spec != "none" && !string.IsNullOrEmpty(draftKv))
                args.AddRange(["-ctkd", draftKv, "-ctvd", draftKv]);
            if (spec.Contains("draft-mtp", StringComparison.Ordinal) && BuiltinMtp(modelFile) != true && !own.Overlaps(DraftFlags))
            {
                var head = MtpHead(modelFile);
                if (!string.IsNullOrEmpty(head))
                    args.AddRange(["-md", head, "-ngld", "99"]);
            }
        }

        var disableVision = (autoLoad["disable_vision"]?.ToString() ?? "").ToLowerInvariant() is "on" or "true" or "1";
        var projector = VisionProjector(modelFile);
        if (!disableVision && !string.IsNullOrEmpty(projector))
        {
            args.AddRange(["--mmproj", projector]);
            if (!own.Contains("--image-max-tokens"))
                args.AddRange(["--image-max-tokens", "1024"]);
            var offload = (autoLoad["mmproj_offload"]?.ToString() ?? "").ToLowerInvariant() is "on" or "true" or "1";
            if (!offload)
                args.Add("--no-mmproj-offload");
        }

        args.AddRange(extraArgs);
        return args;
    }

    public static void ApplyProcessEnvironment(ProcessStartInfo psi, JsonObject autoLoad)
    {
        if (autoLoad["gpu_ids"] is JsonArray arr && arr.Count > 0)
        {
            var ids = string.Join(",", arr.Select(x => x?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrEmpty(ids))
                psi.Environment["CUDA_VISIBLE_DEVICES"] = ids;
        }
        else if (autoLoad["gpu_ids"] is JsonValue v && !string.IsNullOrWhiteSpace(v.ToString()))
        {
            psi.Environment["CUDA_VISIBLE_DEVICES"] = v.ToString().Trim();
        }
    }

    public static (bool Usable, bool NoThinking) LlamaCompatible(IReadOnlyList<string> running, IReadOnlyList<string> wanted)
    {
        static (List<string> Remaining, int? Ctx, bool NoThinking) Split(IReadOnlyList<string> src)
        {
            var list = src.ToList();
            int? ctx = null;
            var noThinking = false;
            foreach (var flag in new[] { "-c", "--reasoning-budget" })
            {
                var idx = -1;
                for (var i = 0; i < list.Count - 1; i++)
                {
                    if (list[i] == flag) { idx = i; break; }
                }
                if (idx >= 0)
                {
                    var val = list[idx + 1];
                    list.RemoveRange(idx, 2);
                    if (flag == "-c") ctx = int.TryParse(val, out var c) ? c : null;
                    else noThinking = val == "0";
                }
            }
            return (list, ctx, noThinking);
        }

        var have = Split(running);
        var want = Split(wanted);
        if (!have.Remaining.SequenceEqual(want.Remaining))
            return (false, false);
        if (have.Ctx != want.Ctx && !(have.Ctx is int hc && want.Ctx is int wc && hc >= wc))
            return (false, false);
        if (have.NoThinking && !want.NoThinking)
            return (false, false);
        return (true, want.NoThinking && !have.NoThinking);
    }

    public static async Task<int?> LlamaServingAsync(ApiClient client, string role, IWorkflowSink sink, bool touch = true, CancellationToken ct = default)
    {
        if (client.AutoLoad is null)
            return null;
        var name = string.IsNullOrEmpty(client.Title) ? role : client.Title;
        var modelPath = client.AutoLoad["model_path"]?.GetValue<string>() ?? "";
        var modelFile = ResolveModelFile(client.AutoLoad);
        var engineKind = ResolveEngineType(client.AutoLoad, modelFile);
        var backend = BackendFor(engineKind);
        var servers = LlamaServers(live: false);

        foreach (var server in servers)
        {
            var probeReq = new InferenceLaunchRequest(role, name, modelPath, modelFile, client.AutoLoad, server.Port, client.TimeoutSeconds, sink);
            var usable = backend.CanReuse(server, probeReq, out var noThinking);

            if (usable && IsServerAlive(server) && await backend.IsHealthyAsync(server.Port, ct).ConfigureAwait(false))
            {
                sink.Log($"[{name}] keeping the loaded {modelPath}: its load settings also serve this role");
                client.ThinkingOff = client.ThinkingOff || noThinking;
                if (touch)
                {
                    server.LastUsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                    LlamaSave(servers);
                }
                return server.Port;
            }
        }
        return null;
    }

    public static async Task<string> EnsureModelAsync(ApiClient client, string role, IWorkflowSink sink, CancellationToken ct = default)
    {
        if (client.LlamaPort <= 0)
        {
            if (string.IsNullOrEmpty(client.Model))
                throw new WorkflowException($"{(string.IsNullOrEmpty(client.Title) ? role : client.Title)}: no model is set; pick a model for this role (a local GGUF/.strata model or a remote API model id)");
            var label = string.IsNullOrEmpty(client.Title) ? role : client.Title;
            sink.Log($"[{label}] {client.Model}");
            sink.Emit("model", new JsonObject { ["role"] = role, ["id"] = client.Model });
            return client.Model;
        }

        var name = string.IsNullOrEmpty(client.Title) ? role : client.Title;
        var autoLoad = client.AutoLoad ?? throw new WorkflowException($"{name}: auto_load is missing");
        var modelPath = autoLoad["model_path"]?.GetValue<string>() ?? "";
        var basePort = client.LlamaBase > 0 ? client.LlamaBase : client.LlamaPort;
        var modelFile = ResolveModelFile(autoLoad);
        var engineKind = ResolveEngineType(autoLoad, modelFile);
        var backend = BackendFor(engineKind);

        var port = await LlamaServingAsync(client, role, sink, touch: true, ct).ConfigureAwait(false);
        if (port is null)
        {
            var servers = LlamaServers(live: false);
            var inUse = LoadedByRun.Values.Where(c => !ReferenceEquals(c, client)).Select(c => c.LlamaPort).ToHashSet();
            foreach (var stale in servers.Where(s => string.Equals(s.ModelFile, modelFile, StringComparison.OrdinalIgnoreCase) && !inUse.Contains(s.Port)).ToList())
            {
                var alias = LlamaAlias(stale);
                sink.Log($"[{name}] unloading the copy of {Path.GetFileName(modelFile)} loaded with other settings");
                sink.Emit("unloading", new JsonObject { ["role"] = role, ["model"] = alias, ["port"] = stale.Port });
                LlamaStop(stale.Port);
                servers.Remove(stale);
            }

            var mode = MultiModelMode();
            var free = mode == "fit" ? GpuFreeMib() : null;
            if (mode == "fit" && free is null)
            {
                if (!LoadedByRun.IsEmpty)
                {
                    sink.Log($"[{name}] nvidia-smi reported no free GPU memory: loading beside the models this run uses");
                    mode = "always";
                }
                else
                {
                    sink.Log($"[{name}] nvidia-smi reported no free GPU memory: loading one model at a time");
                    mode = "never";
                }
            }

            int chosenPort;
            if (mode == "never")
            {
                LlamaStop();
                servers.Clear();
                chosenPort = basePort;
            }
            else
            {
                servers = servers.Where(IsServerAlive).ToList();
                if (free is int freeMib)
                {
                    var needMib = engineKind == EngineType.Strata
                        ? EstimateStrataVramMib(modelFile, autoLoad)
                        : EstimateVramMib(modelFile, LlamaArgs(modelFile, autoLoad, basePort, sink));
                    MakeRoom(name, role, needMib, freeMib, servers, sink);
                }
                var taken = servers.Select(s => s.Port).ToHashSet();
                chosenPort = Enumerable.Range(basePort, 1000).First(p => !taken.Contains(p) && PortFree(p));
            }

            port = chosenPort;
            sink.Emit("loading", new JsonObject { ["role"] = role, ["path"] = modelPath, ["port"] = chosenPort });
            var launchRequest = new InferenceLaunchRequest(role, name, modelPath, modelFile, autoLoad, chosenPort, client.TimeoutSeconds, sink);
            var handle = await backend.StartAsync(launchRequest, ct).ConfigureAwait(false);

            servers.Add(new LlamaServerEntry
            {
                Pid = handle.Pid,
                Port = handle.Port,
                Engine = engineKind == EngineType.Strata ? "strata" : "llama_cpp",
                Signature = handle.Signature,
                Args = handle.Args,
                ModelFile = handle.ModelFile,
                Log = handle.LogPath,
                LastUsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            LlamaSave(servers);
        }

        client.LlamaPort = port.Value;
        client.BaseUrl = $"http://127.0.0.1:{port.Value}/v1";
        // Recompute model id from server
        var key = !LoadedByRun.ContainsKey(modelPath) || LoadedByRun[modelPath].LlamaPort == port.Value
            ? modelPath
            : $"{modelPath}@{port.Value}";
        LoadedByRun[key] = client;

        var modelId = await client.RequestAtAsync(client.BaseUrl, HttpMethod.Get, "/models", null, ct).ConfigureAwait(false);
        var loadedId = modelId["data"]?.AsArray().FirstOrDefault(m => m?["loaded"]?.GetValue<bool?>() != false)?["id"]?.GetValue<string>()
                       ?? modelPath;

        sink.Log($"[{name}] {loadedId}");
        sink.Emit("model", new JsonObject { ["role"] = role, ["id"] = loadedId, ["port"] = port.Value });
        return loadedId;
    }

    private static int EstimateStrataVramMib(string modelFile, JsonObject autoLoad)
    {
        var (meta, files, mtp) = VramEstimate.Read(modelFile);
        if (meta is null)
            return 6800;
        var opts = ModelOptions.All
            .Where(o => autoLoad[o.Key] is not null)
            .ToDictionary(o => o.Key, o => autoLoad[o.Key]!.ToString());
        var est = VramEstimate.Estimate(meta, files.Model, files.Vision, opts, mtp);
        return est is not null ? (int)Math.Ceiling(est.Total / (1024.0 * 1024.0)) : 6800;
    }

    public static void UnloadModels(IWorkflowSink? sink = null)
    {
        foreach (var client in LoadedByRun.Values.ToList())
        {
            if (client.LlamaPort > 0 && LlamaStop(client.LlamaPort))
            {
                var who = string.IsNullOrEmpty(client.Title) ? client.Role : client.Title;
                sink?.Log($"[{who}] stopped inference server");
            }
        }
        LoadedByRun.Clear();
    }

    private static async Task PumpAsync(StreamReader reader, StreamWriter writer)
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

    private static void MakeRoom(string name, string role, int need, int free, List<LlamaServerEntry> servers, IWorkflowSink sink)
    {
        var used = LoadedByRun.Values.Select(c => c.LlamaPort).ToHashSet();
        int? currentFree = free;
        while (currentFree is int f && f < need)
        {
            var victim = servers.Where(s => !used.Contains(s.Port)).OrderBy(s => s.LastUsed).FirstOrDefault();
            if (victim is null)
            {
                sink.Log($"[{name}] warning: the model needs ~{need} MiB of GPU memory but {f} MiB are free; loading anyway");
                return;
            }
            var alias = LlamaAlias(victim);
            sink.Log($"[{name}] unloading {alias} to make room");
            sink.Emit("unloading", new JsonObject { ["role"] = role, ["model"] = alias, ["port"] = victim.Port });
            LlamaStop(victim.Port);
            servers.Remove(victim);
            currentFree = GpuFreeMib();
        }
    }

    private static string LlamaAlias(LlamaServerEntry server)
    {
        for (var i = 0; i < server.Args.Count - 1; i++)
            if (server.Args[i] == "--alias") return server.Args[i + 1];
        return Path.GetFileName(server.ModelFile);
    }
}
