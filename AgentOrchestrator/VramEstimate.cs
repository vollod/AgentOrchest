using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace AgentOrchestrator;

// A rough GPU memory estimate for a GGUF model and its load options, as the worker's settings show it: the weights on the
// GPU, the KV cache for the context, the compute buffers and the vision projector. Sizes are bytes.
internal static class VramEstimate
{
    public sealed record Result(long Weights, long Kv, long Compute, long Vision)
    {
        public long Total => Weights + Kv + Compute + Vision;
    }

    public sealed record FullEstimate(Result Gpu, long Whole, long SystemRam);

    // Bytes per KV cache element for each cache_type_kv (the quantized types store 32 values per block).
    private static double KvBytes(string type) => type switch
    {
        "f32" => 4, "q8_0" => 34 / 32.0, "q4_0" or "iq4_nl" => 18 / 32.0, "q4_1" => 20 / 32.0, "q5_0" => 22 / 32.0, "q5_1" => 24 / 32.0,
        _ => 2, // f16, bf16, the default
    };

    // ponytail: CUDA context and scratch not tied to the model, a fixed guess; measure per GPU if it matters.
    private const long Overhead = 400L << 20;

    internal static bool HasCpuExpertsOverride(IReadOnlyDictionary<string, string> options)
    {
        var ot = options.GetValueOrDefault("moe_override_tensor", "").Trim();
        if (ot.Length == 0)
            return false;
        return ot.Equals("experts_cpu", StringComparison.OrdinalIgnoreCase) ||
               (ot.Contains("exps", StringComparison.OrdinalIgnoreCase) && ot.Contains("CPU", StringComparison.OrdinalIgnoreCase));
    }

    // meta: the GGUF header values (LauncherLogic.ReadGgufMetadata). files: the model's size (every split part) and its
    // vision projector's (0: none). options: the shown option values (ModelOptions keys, "" = default). Null when the header
    // lacks the layer count.
    // mtpHeadBytes: a separate MTP head beside the model (LauncherLogic.MtpHead, Gemma 4), which the engine loads with -md
    // -ngld 99 (all on the GPU) when Speculative decoding is auto, mtp or mtp+ngram and the model has no MTP layers of its own.
    public static Result? Estimate(IReadOnlyDictionary<string, string>? meta, long modelBytes, long visionBytes, IReadOnlyDictionary<string, string> options,
        long mtpHeadBytes = 0)
    {
        if (meta?.ContainsKey("strata.primary") == true)
            return EstimateStrata(meta, modelBytes, visionBytes, options, mtpHeadBytes);
        if (meta?.GetValueOrDefault("general.architecture") is not { } arch || Num(meta, arch + ".block_count") is not { } layersD || layersD < 1)
            return null;
        var layers = (int)layersD;
        long Option(string key, long fallback) => long.TryParse(options.GetValueOrDefault(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        var context = Option("max_seq_length", 0);
        if (context <= 0)
            context = Math.Min(ModelOptions.ModelContext(meta) ?? 4096, ModelOptions.ContextCap);
        var gpuLayers = options.GetValueOrDefault("gpu_memory_mode") == "auto" ? -1 : Option("gpu_layers", -1); // auto: the engine sends no -ngl (all, or the server's fit)
        var onGpu = gpuLayers < 0 || gpuLayers >= layers ? 1.0 : (double)gpuLayers / layers;

        // Weights: the file's share for the GPU layers, less the experts of the MoE layers kept on the CPU (via n_cpu_moe or -ot).
        // ponytail: experts taken as 85% of an MoE layer; the real split is in the tensor list, not the header.
        var weights = modelBytes * onGpu;
        if (Num(meta, arch + ".expert_count") is > 0)
        {
            var cpuMoeLayers = HasCpuExpertsOverride(options) ? layers : Math.Min(Option("n_cpu_moe", 0), layers);
            weights -= modelBytes * 0.85 * Math.Min(cpuMoeLayers, onGpu * layers) / layers;
        }
        if (mtpHeadBytes > 0 && options.GetValueOrDefault("speculative_type", "") is "" or "auto" or "mtp" or "mtp+ngram" && !ModelOptions.HasMtp(meta))
            weights += mtpHeadBytes; // orchestrator.llama_args: -md <head> -ngld 99

        // KV cache: per token, each attention layer's KV heads times the key and value widths. Hybrid models (a list of
        // per-layer KV head counts with zeros, or full_attention_interval) cache only their attention layers; sliding-window
        // layers (sliding_window_pattern) only the window plus a micro-batch, at their own widths.
        // ponytail: layers that share another layer's KV (Gemma 4 E-series) are counted as their own.
        var ubatch = Option("n_ubatch", 512);
        var heads = List(meta, arch + ".attention.head_count").DefaultIfEmpty(0).Max();
        var embd = Num(meta, arch + ".embedding_length") ?? 0;
        var keyWidth = Num(meta, arch + ".attention.key_length") ?? (heads > 0 ? embd / heads : 0);
        var valueWidth = Num(meta, arch + ".attention.value_length") ?? keyWidth;
        var kvHeads = List(meta, arch + ".attention.head_count_kv");
        var perLayer = kvHeads.Count == layers ? kvHeads : Enumerable.Repeat(kvHeads.DefaultIfEmpty(heads).First(), layers).ToList();
        if (kvHeads.Count != layers && Num(meta, arch + ".full_attention_interval") is >= 1 and var interval)
            perLayer = perLayer.Select((h, i) => (i + 1) % (int)interval == 0 ? h : 0).ToList();
        var window = Num(meta, arch + ".attention.sliding_window") ?? 0;
        var pattern = List(meta, arch + ".attention.sliding_window_pattern");
        var swaKey = Num(meta, arch + ".attention.key_length_swa") ?? keyWidth;
        var swaValue = Num(meta, arch + ".attention.value_length_swa") ?? valueWidth;
        // Looped layers (loop.start up to loop.end run loop.count times, Inkling 2): each pass caches its own KV.
        var (loopStart, loopEnd, loopCount) = (Num(meta, arch + ".loop.start") ?? 0, Num(meta, arch + ".loop.end") ?? 0, Num(meta, arch + ".loop.count") ?? 1);
        double Passes(int i) => i >= loopStart && i < loopEnd ? Math.Max(1, loopCount) : 1;
        var elements = perLayer.Select((h, i) => Passes(i) * (window > 0 && pattern.Count == layers && pattern[i] != 0
            ? h * (swaKey + swaValue) * Math.Min(context, window + ubatch)
            : h * (keyWidth + valueWidth) * context)).Sum();
        var kv = elements * KvBytes(options.GetValueOrDefault("cache_type_kv", "")) * onGpu;

        // Compute: the output logits for one micro-batch dominate (vocabulary x 4 bytes per token), plus the hidden states.
        // Relative-position attention (attention.relative_length, Inkling 2) adds a context x micro-batch x heads bias that
        // flash attention does not fold away: about 8 bytes each (measured on an RTX 5080: 6.5 GB at 65k context, 12 GB at 122k).
        var vocab = Num(meta, "tokenizer.ggml.tokens.count") ?? 32000;
        var compute = ubatch * (vocab + embd * 8) * 4 + Overhead + (Num(meta, arch + ".attention.relative_length") is > 0 ? context * ubatch * heads * 8 : 0);

        var vision = options.GetValueOrDefault("disable_vision") == "on" || options.GetValueOrDefault("mmproj_offload") != "on" ? 0 : visionBytes; // on the CPU unless Vision on GPU
        return new Result((long)Math.Max(0, weights), (long)kv, (long)compute, vision);
    }

    // Strata split-tier GPU budget estimation (dense trunk + KV cache + compute + optional Vision/MTP + dynamic expert cache).
    public static Result EstimateStrata(
        IReadOnlyDictionary<string, string> meta,
        long modelBytes,
        long visionBytes,
        IReadOnlyDictionary<string, string> options,
        long mtpHeadBytes = 0,
        long? gpuBytes = null)
    {
        long Option(string key, long fallback) =>
            long.TryParse(options.GetValueOrDefault(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        var context = Option("max_seq_length", 0);
        if (context <= 0)
            context = Math.Min(ModelOptions.ModelContext(meta) ?? 32768, ModelOptions.ContextCap);

        var denseTrunk = modelBytes > 0
            ? Math.Clamp((long)(modelBytes * 0.12), 1400L << 20, 2200L << 20)
            : (1800L << 20);

        var kvType = options.GetValueOrDefault("strata_kv_type", "int8").Trim().ToLowerInvariant();
        var kvBytesPerElem = kvType == "fp16" ? 2.0 : 1.0;
        var kv = (long)(context * 24576L * kvBytesPerElem);

        var enableMtp = !string.Equals(options.GetValueOrDefault("strata_enable_mtp", "on").Trim(), "off", StringComparison.OrdinalIgnoreCase);
        var mtp = enableMtp && mtpHeadBytes > 0 ? mtpHeadBytes : 0L;

        var disableVision = string.Equals(options.GetValueOrDefault("disable_vision", "").Trim(), "on", StringComparison.OrdinalIgnoreCase);
        var enableVision = !string.Equals(options.GetValueOrDefault("strata_enable_vision", "on").Trim(), "off", StringComparison.OrdinalIgnoreCase);
        var vision = !disableVision && enableVision && visionBytes > 0 ? Math.Min(visionBytes, 950L << 20) : 0L;

        var compute = Overhead + (128L << 20);
        var reserveMib = Math.Max(0L, Option("strata_vram_reserve_mib", 768));
        var targetGpu = gpuBytes is > 0 ? gpuBytes.Value : (8L << 30);
        var budget = Math.Max(0L, targetGpu - (reserveMib << 20));
        var fixedGpu = denseTrunk + mtp + kv + compute + vision;
        var expertCap = modelBytes > denseTrunk ? Math.Max(0L, modelBytes - denseTrunk) : 0L;
        var expertCache = Math.Min(expertCap, Math.Max(0L, budget - fixedGpu));

        return new Result(denseTrunk + mtp + expertCache, kv, compute, vision);
    }

    // Estimate, and the whole model wherever it runs (every layer counted, as if all were on the GPU) for the meter's Total.
    public static (Result Gpu, long Whole)? WithWhole(IReadOnlyDictionary<string, string>? meta, long modelBytes, long visionBytes,
        IReadOnlyDictionary<string, string> options, long mtpHeadBytes = 0)
    {
        if (meta?.ContainsKey("strata.primary") == true)
        {
            var strataGpu = EstimateStrata(meta, modelBytes, visionBytes, options, mtpHeadBytes);
            var pleBytes = long.TryParse(meta.GetValueOrDefault("strata.ple_bytes", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pb) ? pb : 0L;
            var wholeStrata = modelBytes + pleBytes + visionBytes + mtpHeadBytes;
            return (strataGpu, Math.Max(wholeStrata, strataGpu.Total));
        }
        return Estimate(meta, modelBytes, visionBytes, options, mtpHeadBytes) is { } gpu
            ? (gpu, Estimate(meta, modelBytes, visionBytes, options.ToDictionary(p => p.Key, p => p.Key is "gpu_layers" or "n_cpu_moe" or "moe_override_tensor" ? "" : p.Value), mtpHeadBytes)!.Total)
            : null;
    }

    // Full GPU + System RAM estimate: includes host-offloaded weights/MoE experts, host KV cache, CPU vision projector,
    // prompt cache (cache_ram) and llama.cpp / Strata host working memory.
    public static FullEstimate? EstimateWithRam(IReadOnlyDictionary<string, string>? meta, long modelBytes, long visionBytes,
        IReadOnlyDictionary<string, string> options, long mtpHeadBytes = 0)
    {
        if (WithWhole(meta, modelBytes, visionBytes, options, mtpHeadBytes) is not var (gpu, whole))
            return null;
        if (meta?.ContainsKey("strata.primary") == true)
        {
            var pleBytes = long.TryParse(meta.GetValueOrDefault("strata.ple_bytes", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pb) ? pb : 0L;
            var pleIo = options.GetValueOrDefault("strata_ple_io", "direct").Trim().ToLowerInvariant();
            var offloadedExperts = Math.Max(0L, modelBytes - gpu.Weights);
            var pleRam = pleIo == "ram" ? pleBytes : Math.Min(pleBytes, 2L << 30);
            var hostScratch = 512L << 20;
            return new FullEstimate(gpu, whole, offloadedExperts + pleRam + hostScratch);
        }
        var offloadedWeights = Math.Max(0L, modelBytes - gpu.Weights);
        var cpuVision = options.GetValueOrDefault("disable_vision") == "on" || options.GetValueOrDefault("mmproj_offload") == "on" ? 0L : visionBytes;
        var fullKv = Estimate(meta, modelBytes, visionBytes, options.ToDictionary(p => p.Key, p => p.Key is "gpu_layers" or "n_cpu_moe" or "moe_override_tensor" ? "" : p.Value), mtpHeadBytes)?.Kv ?? gpu.Kv;
        var hostKv = Math.Max(0L, fullKv - gpu.Kv);
        var cacheRamMib = long.TryParse(options.GetValueOrDefault("cache_ram", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cr) ? cr : 8192;
        var cacheRamBytes = cacheRamMib > 0 ? Math.Min(cacheRamMib << 20, Math.Max(512L << 20, modelBytes / 4)) : 0L;
        var hostCompute = offloadedWeights > 0 || hostKv > 0 ? (512L << 20) : (256L << 20);
        return new FullEstimate(gpu, whole, offloadedWeights + cpuVision + hostKv + cacheRamBytes + hostCompute);
    }

    // Computes balanced Solo heavy/MoE load options so weights + KV + compute fit inside ~82% of detected VRAM
    // while spilling MoE experts or upper layers safely to System RAM.
    public static Dictionary<string, string> RecommendSoloHeavyFit(IReadOnlyDictionary<string, string>? meta, long modelBytes, long visionBytes,
        long mtpHeadBytes, long? gpuBytes, long? systemRamBytes)
    {
        if (meta?.ContainsKey("strata.primary") == true)
        {
            var tightGpu = gpuBytes is > 0 && gpuBytes.Value <= (10L << 30);
            return new Dictionary<string, string>
            {
                ["engine_type"] = "strata",
                ["strata_ple_io"] = "direct",
                ["strata_vram_reserve_mib"] = tightGpu ? "768" : "512",
                ["strata_kv_type"] = tightGpu ? "int8" : "fp16",
                ["strata_enable_mtp"] = mtpHeadBytes > 0 ? "on" : "off",
                ["strata_enable_vision"] = visionBytes > 0 ? "on" : "off",
                ["max_seq_length"] = (tightGpu ? 32768L : 65536L).ToString(CultureInfo.InvariantCulture),
            };
        }
        var rec = new Dictionary<string, string>
        {
            ["cache_type_kv"] = "q8_0",
            ["mmproj_offload"] = "off",
            ["cpu_fallback"] = "on",
            ["ctx_checkpoints"] = "0",
            ["n_batch"] = "1024",
            ["n_ubatch"] = "256",
            ["fit_memory"] = "on",
        };
        if (meta?.GetValueOrDefault("general.architecture") is not { } arch || Num(meta, arch + ".block_count") is not { } layersD || layersD < 1)
            return rec;

        var layers = (int)layersD;
        var isMoe = Num(meta, arch + ".expert_count") is > 0;
        var modelCtx = ModelOptions.ModelContext(meta) ?? 32768;
        var vramBudget = gpuBytes is > 0 ? (long)(gpuBytes.Value * 0.82) : (6800L << 20); // ~6.6 GB safe ceiling for 8 GB cards
        var targetCtx = gpuBytes is > 0 && gpuBytes.Value <= (10L << 30) ? Math.Min(modelCtx, 16384L) : Math.Min(modelCtx, 32768L);
        rec["max_seq_length"] = targetCtx.ToString(CultureInfo.InvariantCulture);

        // If System RAM is modest (e.g. <= 16 GB), cap prompt cache to keep host memory safe.
        if (systemRamBytes is > 0 && systemRamBytes.Value <= (20L << 30))
            rec["cache_ram"] = "2048";

        var probe = new Dictionary<string, string>(rec);
        var fullEstimate = Estimate(meta, modelBytes, visionBytes, probe, mtpHeadBytes);
        if (fullEstimate is null || fullEstimate.Total <= vramBudget)
        {
            rec["gpu_memory_mode"] = "manual";
            rec["gpu_layers"] = "-1";
            rec["n_cpu_moe"] = "0";
            rec["moe_override_tensor"] = "";
            return rec;
        }

        // First try keeping dense layers/KV on GPU while pushing MoE experts to CPU via n_cpu_moe / -ot.
        if (isMoe)
        {
            for (var cpuMoe = 1; cpuMoe <= layers; cpuMoe++)
            {
                probe["gpu_memory_mode"] = "manual";
                probe["gpu_layers"] = layers.ToString(CultureInfo.InvariantCulture);
                probe["n_cpu_moe"] = cpuMoe.ToString(CultureInfo.InvariantCulture);
                probe["moe_override_tensor"] = "";
                if (Estimate(meta, modelBytes, visionBytes, probe, mtpHeadBytes)!.Total <= vramBudget)
                {
                    rec["gpu_memory_mode"] = "manual";
                    rec["gpu_layers"] = "-1";
                    rec["n_cpu_moe"] = cpuMoe.ToString(CultureInfo.InvariantCulture);
                    rec["moe_override_tensor"] = cpuMoe == layers ? "experts_cpu" : "";
                    return rec;
                }
            }
            rec["n_cpu_moe"] = layers.ToString(CultureInfo.InvariantCulture);
            rec["moe_override_tensor"] = "experts_cpu";
            probe["n_cpu_moe"] = layers.ToString(CultureInfo.InvariantCulture);
            probe["moe_override_tensor"] = "experts_cpu";
        }
        else
        {
            rec["n_cpu_moe"] = "0";
            rec["moe_override_tensor"] = "";
        }

        // Scale down gpu_layers until total GPU consumption fits inside vramBudget.
        var bestNgl = 0;
        for (var ngl = layers; ngl >= 0; ngl--)
        {
            probe["gpu_memory_mode"] = "manual";
            probe["gpu_layers"] = ngl.ToString(CultureInfo.InvariantCulture);
            if (Estimate(meta, modelBytes, visionBytes, probe, mtpHeadBytes)!.Total <= vramBudget)
            {
                bestNgl = ngl;
                break;
            }
        }
        if (bestNgl == 0 && targetCtx > 8192)
        {
            targetCtx = 8192;
            rec["max_seq_length"] = "8192";
            probe["max_seq_length"] = "8192";
            for (var ngl = layers; ngl >= 0; ngl--)
            {
                probe["gpu_layers"] = ngl.ToString(CultureInfo.InvariantCulture);
                if (Estimate(meta, modelBytes, visionBytes, probe, mtpHeadBytes)!.Total <= vramBudget)
                {
                    bestNgl = ngl;
                    break;
                }
            }
        }
        rec["gpu_memory_mode"] = "manual";
        rec["gpu_layers"] = bestNgl.ToString(CultureInfo.InvariantCulture);
        return rec;
    }

    // What Estimate needs from a model's GGUF or .strata bundle (null: none): header/metadata, sizes, and optional MTP sidecar.
    public static (Dictionary<string, string>? Meta, (long Model, long Vision) Files, long MtpHead) Read(string? modelPath)
    {
        if (Engine.StrataPackageResolver.IsStrataPath(modelPath) && Engine.StrataPackageResolver.ResolveFromPrimaryFile(modelPath!) is { } pkg)
        {
            var meta = Engine.StrataPackageResolver.ToMetaDictionary(pkg);
            meta["strata.ple_bytes"] = pkg.PleBytes.ToString(CultureInfo.InvariantCulture);
            return (meta, (pkg.PrimaryBytes, pkg.VisionBytes), pkg.MtpBytes);
        }
        return (LauncherLogic.ReadGgufMetadata(modelPath), modelPath is null ? (0L, 0L) : FileSizes(modelPath), modelPath is not null && LauncherLogic.MtpHead(modelPath) is { } h ? new FileInfo(h).Length : 0L);
    }

    private static double? Num(IReadOnlyDictionary<string, string> meta, string key) =>
        double.TryParse(meta.GetValueOrDefault(key, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    // A value that may be one number or a comma-separated per-layer list.
    private static List<double> List(IReadOnlyDictionary<string, string> meta, string key) =>
        meta.GetValueOrDefault(key, "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();

    private static readonly Regex SplitPart = new(@"-\d{5}-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);

    // The model's bytes (all parts of a split model) and the vision projector beside it (0: none).
    public static (long Model, long Vision) FileSizes(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            var name = Path.GetFileName(path);
            var model = SplitPart.Match(name) is { Success: true } m
                ? Directory.EnumerateFiles(dir, SplitPart.Replace(name, "") + "-*-of-" + m.Groups[1].Value + ".gguf").Sum(f => new FileInfo(f).Length)
                : new FileInfo(path).Length;
            var vision = LauncherLogic.VisionProjector(path) is { } projector ? new FileInfo(projector).Length : 0;
            return (model, vision);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return (0, 0); }
    }

    public static string Gb(long bytes) => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    internal static void SelfTest()
    {
        // A Llama-style 32-layer model with 8 KV heads of width 128: 128 KiB of f16 KV per token.
        var meta = new Dictionary<string, string>
        {
            ["general.architecture"] = "llama", ["llama.block_count"] = "32", ["llama.embedding_length"] = "4096", ["llama.attention.head_count"] = "32",
            ["llama.attention.head_count_kv"] = "8", ["llama.context_length"] = "131072", ["tokenizer.ggml.tokens.count"] = "128000",
        };
        var o = new Dictionary<string, string> { ["max_seq_length"] = "8192" };
        var r = Estimate(meta, 5L << 30, 0, o)!;
        if (r.Weights != 5L << 30 || r.Kv != 8192L * 32 * 8 * 256 * 2 || r.Compute != 512L * (128000 + 4096 * 8) * 4 + Overhead || r.Vision != 0)
            throw new InvalidOperationException("VramEstimate dense");
        o["cache_type_kv"] = "q8_0";
        o["gpu_layers"] = "16";
        o["disable_vision"] = "on";
        var half = Estimate(meta, 5L << 30, 1L << 30, o)!;
        if (half.Weights != 5L << 29 || half.Kv != (long)(r.Kv / 2 * (34 / 32.0) / 2) || half.Vision != 0 || Estimate(meta, 1, 1L << 30, new Dictionary<string, string> { ["mmproj_offload"] = "on" })!.Vision != 1L << 30 ||
            Estimate(meta, 1, 1L << 30, new Dictionary<string, string>())!.Vision != 0) // on the CPU by default
            throw new InvalidOperationException("VramEstimate options");
        // A separate MTP head (Gemma 4) is on the GPU while Speculative decoding uses MTP, and not when it is off.
        var plain = new Dictionary<string, string> { ["max_seq_length"] = "8192" };
        if (Estimate(meta, 5L << 30, 0, plain, 1L << 28)!.Weights != (5L << 30) + (1L << 28) ||
            Estimate(meta, 5L << 30, 0, new Dictionary<string, string>(plain) { ["speculative_type"] = "mtp+ngram" }, 1L << 28)!.Weights != (5L << 30) + (1L << 28) ||
            Estimate(meta, 5L << 30, 0, new Dictionary<string, string>(plain) { ["speculative_type"] = "off" }, 1L << 28)!.Weights != 5L << 30 ||
            Estimate(new Dictionary<string, string>(meta) { ["llama.nextn_predict_layers"] = "1" }, 5L << 30, 0, plain, 1L << 28)!.Weights != 5L << 30)
            throw new InvalidOperationException("VramEstimate MTP head");
        // Empty context: the model's own, capped at ContextCap.
        if (Estimate(meta, 0, 0, new Dictionary<string, string>())!.Kv != 32768L * 32 * 8 * 256 * 2)
            throw new InvalidOperationException("VramEstimate context");
        // Hybrid: KV only on every 4th layer; a per-layer list with zeros works the same.
        meta["llama.full_attention_interval"] = "4";
        var hybrid = Estimate(meta, 0, 0, new Dictionary<string, string> { ["max_seq_length"] = "8192" })!;
        meta.Remove("llama.full_attention_interval");
        meta["llama.attention.head_count_kv"] = string.Join(",", Enumerable.Range(0, 32).Select(i => (i + 1) % 4 == 0 ? "8" : "0"));
        if (hybrid.Kv != r.Kv / 4 || Estimate(meta, 0, 0, new Dictionary<string, string> { ["max_seq_length"] = "8192" })!.Kv != r.Kv / 4)
            throw new InvalidOperationException("VramEstimate hybrid");
        // Sliding window: pattern layers hold window + micro-batch tokens at the SWA widths.
        var swa = new Dictionary<string, string>
        {
            ["general.architecture"] = "g", ["g.block_count"] = "2", ["g.attention.head_count"] = "8", ["g.attention.head_count_kv"] = "2",
            ["g.attention.key_length"] = "512", ["g.attention.value_length"] = "512", ["g.attention.key_length_swa"] = "256", ["g.attention.value_length_swa"] = "256",
            ["g.attention.sliding_window"] = "512", ["g.attention.sliding_window_pattern"] = "1,0",
        };
        if (Estimate(swa, 0, 0, new Dictionary<string, string> { ["max_seq_length"] = "8192" })!.Kv != (2 * 512 * 1024 + 2 * 1024 * 8192) * 2)
            throw new InvalidOperationException("VramEstimate swa");
        // Inkling 2 (inkling2_loop): layers 6-17 run three times (48 passes) and attention is relative-position. llama-server's
        // own report for the Q2_K on an RTX 5080 (f16 KV, ub 512, flash attention): KV 536 + 240 MiB at 17,152 context (8 full
        // passes, 40 sliding at 1,536 cells), compute 1,846 MiB there and 11,969 MiB at 121,856.
        var inkling = new Dictionary<string, string>
        {
            ["general.architecture"] = "i", ["i.block_count"] = "24", ["i.embedding_length"] = "2304", ["i.attention.head_count"] = string.Join(",", Enumerable.Repeat("24", 24)),
            ["i.attention.head_count_kv"] = string.Join(",", Enumerable.Repeat("8", 24)), ["i.attention.key_length"] = "128", ["i.attention.value_length"] = "128",
            ["i.attention.sliding_window"] = "1024", ["i.attention.sliding_window_pattern"] = string.Join(",", Enumerable.Range(0, 24).Select(i => i % 6 == 5 ? "0" : "1")),
            ["i.loop.start"] = "6", ["i.loop.end"] = "18", ["i.loop.count"] = "3", ["i.attention.relative_length"] = "16", ["tokenizer.ggml.tokens.count"] = "201024",
        };
        // through a real header (LauncherLogic.ReadGgufMetadata keeps only the keys it knows): numbers as u32, lists as u32 or bool arrays
        var gguf = Path.Combine(Path.GetTempPath(), $"ao-vram-{Guid.NewGuid():N}.gguf");
        try
        {
            using (var w = new BinaryWriter(File.Create(gguf), System.Text.Encoding.UTF8))
            {
                void S(string v) { w.Write((ulong)System.Text.Encoding.UTF8.GetByteCount(v)); w.Write(System.Text.Encoding.UTF8.GetBytes(v)); }
                w.Write(0x46554747u); w.Write(3u); w.Write(0UL); w.Write((ulong)inkling.Count);
                foreach (var (key, value) in inkling)
                {
                    S(key == "tokenizer.ggml.tokens.count" ? "tokenizer.ggml.tokens" : key);
                    if (key == "general.architecture") { w.Write(8u); S(value); }
                    else if (key == "tokenizer.ggml.tokens.count") { w.Write(9u); w.Write(8u); w.Write(ulong.Parse(value)); for (var t = 0; t < int.Parse(value); t++) S("t"); }
                    else if (value.Contains(',')) { var bools = key.EndsWith("pattern"); w.Write(9u); w.Write(bools ? 7u : 4u); w.Write((ulong)value.Split(',').Length); foreach (var v in value.Split(',')) if (bools) w.Write((byte)int.Parse(v)); else w.Write(uint.Parse(v)); }
                    else { w.Write(4u); w.Write(uint.Parse(value)); }
                }
            }
            var read = LauncherLogic.ReadGgufMetadata(gguf);
            bool Near(long estimate, double real) => Math.Abs(estimate - real) <= real * 0.1;
            if (read is null || Estimate(read, 0, 0, new Dictionary<string, string> { ["max_seq_length"] = "17152" }) is not { } ink17 || ink17.Kv != (536L + 240) << 20 ||
                !Near(ink17.Compute, (1846L << 20) + Overhead) ||
                !Near(Estimate(read, 0, 0, new Dictionary<string, string> { ["max_seq_length"] = "121856" })!.Compute, (11969L << 20) + Overhead))
                throw new InvalidOperationException("VramEstimate looped, relative-position layers: " + string.Join(" ", read ?? new()));
        }
        finally { File.Delete(gguf); }
        // MoE: experts of CPU layers leave the GPU, and -ot experts_cpu offloads all experts to System RAM.
        meta["llama.expert_count"] = "128";
        if (Estimate(meta, 10L << 30, 0, new Dictionary<string, string> { ["n_cpu_moe"] = "16" })!.Weights != (long)((10L << 30) * (1 - 0.85 / 2)))
            throw new InvalidOperationException("VramEstimate moe");
        var otEst = EstimateWithRam(meta, 40L << 30, 1L << 30, new Dictionary<string, string> { ["max_seq_length"] = "8192", ["moe_override_tensor"] = "experts_cpu", ["cache_ram"] = "2048" })!;
        if (otEst.Gpu.Weights != (long)((40L << 30) * 0.15) || otEst.SystemRam <= (34L << 30))
            throw new InvalidOperationException("VramEstimate EstimateWithRam");
        var rec = RecommendSoloHeavyFit(meta, 40L << 30, 1L << 30, 0, 8L << 30, 64L << 30);
        var fitGpu = Estimate(meta, 40L << 30, 1L << 30, rec)!;
        if (rec.GetValueOrDefault("fit_memory") != "on" || rec.GetValueOrDefault("cpu_fallback") != "on" || fitGpu.Total > (long)((8L << 30) * 0.85))
            throw new InvalidOperationException("VramEstimate RecommendSoloHeavyFit");
        if (Estimate(new Dictionary<string, string> { ["general.architecture"] = "x" }, 1, 0, o) is not null || Gb(3L << 29) != "1.5 GB")
            throw new InvalidOperationException("VramEstimate missing");

        // Strata split-tier estimate: dense trunk + int8 KV + Vision + MTP + dynamic expert cache stays inside 8 GB - reserve.
        var strataMeta = new Dictionary<string, string>
        {
            ["general.architecture"] = "qwen4exp",
            ["qwen4exp.context_length"] = "262144",
            ["strata.primary"] = "Qwen4-35B-A3B-Compact.strata",
            ["strata.ple_bytes"] = (11L << 30).ToString(CultureInfo.InvariantCulture),
        };
        var strataFull = EstimateWithRam(strataMeta, 15L << 30, 872L << 20, new Dictionary<string, string>
        {
            ["strata_ple_io"] = "direct", ["strata_vram_reserve_mib"] = "768", ["strata_kv_type"] = "int8",
            ["strata_enable_mtp"] = "on", ["strata_enable_vision"] = "on", ["max_seq_length"] = "32768",
        }, 366L << 20)!;
        if (strataFull.Gpu.Total > ((8L << 30) - (768L << 20)) || strataFull.Whole < (26L << 30) || strataFull.Gpu.Vision == 0)
            throw new InvalidOperationException("VramEstimate Strata");
    }
}
