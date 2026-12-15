using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed record StrataModelPackage(
    string PrimaryPath,
    string Directory,
    string Name,
    string Display,
    string? PleGgufPath,
    string? MtpPath,
    string? VisionPath,
    string? LoopPath,
    string? TokenizerDir,
    string? ConfigJsonPath,
    string? StrataConfigPath,
    long TotalBytes,
    long PrimaryBytes,
    long PleBytes,
    long MtpBytes,
    long VisionBytes,
    int MaxContextLength,
    bool SupportsThinking,
    bool SupportsVision,
    bool SupportsMtp,
    string QuantHint);

/// <summary>
/// Resolves composite .strata model bundles (primary .strata weight file + PLE GGUF + MTP/Vision/Loop sidecars + tokenizer)
/// and extracts metadata without running the GGUF binary header parser on .strata archives.
/// </summary>
public static class StrataPackageResolver
{
    private static readonly Regex PleGgufRegex = new(
        @"[-_. ]PLE(?:[-_. ][A-Za-z0-9]+)*\.gguf$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuxiliaryStrataRegex = new(
        @"-(?:MTP|Vision|Draft|Loop)\.strata$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VariantSuffixRegex = new(
        @"-(?:Compact|Standard|Full|Lite|Pro|Base|Instruct|Chat|Thinking)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuantHintRegex = new(
        @"(?<![A-Za-z0-9])((?:UD-)?(?:I?Q\d+(?:_[A-Z0-9]+)*|BF16|F16|FP8|INT8))(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsStrataPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Trim().EndsWith(".strata", StringComparison.OrdinalIgnoreCase);

    public static bool IsPleSidecarGguf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var name = Path.GetFileName(path.Trim());
        return PleGgufRegex.IsMatch(name);
    }

    public static bool IsAuxiliaryStrataFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var name = Path.GetFileName(path.Trim());
        if (!name.EndsWith(".strata", StringComparison.OrdinalIgnoreCase))
            return false;
        return AuxiliaryStrataRegex.IsMatch(name);
    }

    public static bool IsPrimaryStrataFile(string? path) =>
        IsStrataPath(path) && !IsAuxiliaryStrataFile(path) && !IsTempOrPartial(path!);

    public static bool IsTempOrPartial(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".done", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith('.');
    }

    public static string? DefaultStrataModelsDir()
    {
        try
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docs))
            {
                var candidate = Path.Combine(docs, "Strata", "Models");
                if (Directory.Exists(candidate))
                    return candidate;
            }
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                var candidate = Path.Combine(profile, "Documents", "Strata", "Models");
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        return null;
    }

    public static IEnumerable<string> ScanRoots(string? modelsFolder, bool includeDefaultStrataDir = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in LauncherLogic.ModelFolders(modelsFolder))
        {
            if (Directory.Exists(raw) && seen.Add(Path.GetFullPath(raw)))
                yield return Path.GetFullPath(raw);
        }
        if (includeDefaultStrataDir && DefaultStrataModelsDir() is { } def && seen.Add(Path.GetFullPath(def)))
            yield return Path.GetFullPath(def);
    }

    public static List<StrataModelPackage> FindPackages(string? modelsFolder, bool includeDefaultStrataDir = true)
    {
        var results = new List<StrataModelPackage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in ScanRoots(modelsFolder, includeDefaultStrataDir))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.strata", SearchOption.AllDirectories)
                    .Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!IsPrimaryStrataFile(file))
                    continue;
                var full = Path.GetFullPath(file);
                if (!seen.Add(full))
                    continue;
                if (ResolveFromPrimaryFile(full) is { } pkg)
                    results.Add(pkg);
            }
        }

        return results;
    }

    public static StrataModelPackage? ResolvePackage(JsonObject? autoLoad, string? modelsFolder = null, string? hubCache = null, bool includeDefaultStrataDir = true)
    {
        if (autoLoad is null)
            return null;

        var ggufFile = autoLoad["gguf_file"]?.ToString()?.Trim();
        var modelPath = autoLoad["model_path"]?.ToString()?.Trim();

        if (!string.IsNullOrEmpty(ggufFile) && IsStrataPath(ggufFile) && File.Exists(ggufFile))
            return ResolveFromPrimaryFile(Path.GetFullPath(ggufFile));

        if (!string.IsNullOrEmpty(modelPath))
        {
            if (IsStrataPath(modelPath) && File.Exists(modelPath))
                return ResolveFromPrimaryFile(Path.GetFullPath(modelPath));

            var packages = FindPackages(modelsFolder, includeDefaultStrataDir);
            var byExact = packages.FirstOrDefault(p =>
                string.Equals(p.Name, modelPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(p.PrimaryPath), modelPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Display, modelPath, StringComparison.OrdinalIgnoreCase));
            if (byExact is not null)
                return byExact;
        }

        // Also check GGUF dirs if model_path is a relative path under one of the roots
        if (!string.IsNullOrEmpty(modelPath))
        {
            foreach (var root in ScanRoots(modelsFolder, includeDefaultStrataDir))
            {
                var candidate = Path.Combine(root, modelPath);
                if (IsStrataPath(candidate) && File.Exists(candidate))
                    return ResolveFromPrimaryFile(Path.GetFullPath(candidate));
                if (File.Exists(candidate + ".strata"))
                    return ResolveFromPrimaryFile(Path.GetFullPath(candidate + ".strata"));
            }
        }

        return null;
    }

    public static StrataModelPackage? ResolveFromPrimaryFile(string primaryFilePath)
    {
        if (string.IsNullOrWhiteSpace(primaryFilePath) || !File.Exists(primaryFilePath))
            return null;

        var fullPrimary = Path.GetFullPath(primaryFilePath);
        var dir = Path.GetDirectoryName(fullPrimary) ?? ".";
        var name = Path.GetFileNameWithoutExtension(fullPrimary);
        var familyPrefix = VariantSuffixRegex.Replace(name, "");
        if (string.IsNullOrWhiteSpace(familyPrefix))
            familyPrefix = name;

        var siblingFiles = SafeEnumerateDirectoryFiles(dir);
        var subdirFiles = new List<string>();
        foreach (var sub in new[] { "main", "mtp", "vision", "loop", "draft" })
        {
            var subPath = Path.Combine(dir, sub);
            if (Directory.Exists(subPath))
                subdirFiles.AddRange(SafeEnumerateDirectoryFiles(subPath));
        }

        var allCandidates = siblingFiles.Concat(subdirFiles)
            .Where(f => !IsTempOrPartial(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? PickMatching(IEnumerable<string> pool, Func<string, bool> predicate)
        {
            var matches = pool.Where(predicate).ToList();
            if (matches.Count == 0)
                return null;
            return matches
                .OrderByDescending(f => Path.GetFileName(f).StartsWith(name, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => Path.GetFileName(f).StartsWith(familyPrefix, StringComparison.OrdinalIgnoreCase))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        var pleGguf = PickMatching(allCandidates, f =>
            f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && IsPleSidecarGguf(f));

        var mtp = PickMatching(allCandidates, f =>
            f.EndsWith("-MTP.strata", StringComparison.OrdinalIgnoreCase));

        var vision = PickMatching(allCandidates, f =>
            f.EndsWith("-Vision.strata", StringComparison.OrdinalIgnoreCase))
            ?? PickMatching(allCandidates, f =>
                Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase));

        var loop = PickMatching(allCandidates, f =>
            f.EndsWith("-Loop.strata", StringComparison.OrdinalIgnoreCase));

        var tokenizerDir = FindTokenizerDir(dir);
        var configJson = FirstExisting(
            Path.Combine(dir, "config.json"),
            tokenizerDir is not null ? Path.Combine(tokenizerDir, "config.json") : null,
            Path.Combine(dir, "main", "config.json"));
        var strataConfig = allCandidates.FirstOrDefault(f =>
        {
            var fn = Path.GetFileName(f);
            return fn.StartsWith("strata", StringComparison.OrdinalIgnoreCase) && fn.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        });

        var primaryBytes = SafeLength(fullPrimary);
        var pleBytes = SafeLength(pleGguf);
        var mtpBytes = SafeLength(mtp);
        var visionBytes = SafeLength(vision);
        var totalBytes = primaryBytes + pleBytes + mtpBytes + visionBytes;

        var (maxCtx, supportsThinking) = ReadBundleMetadata(dir, tokenizerDir, configJson, strataConfig, name);
        var quantHint = DetectQuantHint(name, pleGguf);

        return new StrataModelPackage(
            PrimaryPath: fullPrimary,
            Directory: dir,
            Name: name,
            Display: name,
            PleGgufPath: pleGguf,
            MtpPath: mtp,
            VisionPath: vision,
            LoopPath: loop,
            TokenizerDir: tokenizerDir,
            ConfigJsonPath: configJson,
            StrataConfigPath: strataConfig,
            TotalBytes: totalBytes,
            PrimaryBytes: primaryBytes,
            PleBytes: pleBytes,
            MtpBytes: mtpBytes,
            VisionBytes: visionBytes,
            MaxContextLength: maxCtx,
            SupportsThinking: supportsThinking,
            SupportsVision: vision is not null,
            SupportsMtp: mtp is not null,
            QuantHint: quantHint);
    }

    public static Dictionary<string, string> ToMetaDictionary(StrataModelPackage pkg)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["general.architecture"] = "qwen4exp",
            ["general.name"] = pkg.Name,
            ["qwen4exp.context_length"] = pkg.MaxContextLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["tokenizer.ggml.model"] = "qwen4",
            ["strata.primary"] = pkg.PrimaryPath,
        };
        if (pkg.QuantHint.Length > 0)
            meta["strata.quant"] = pkg.QuantHint;
        if (pkg.PleGgufPath is not null)
            meta["strata.ple_gguf"] = pkg.PleGgufPath;
        if (pkg.MtpPath is not null)
            meta["strata.mtp"] = pkg.MtpPath;
        if (pkg.VisionPath is not null)
            meta["strata.vision"] = pkg.VisionPath;
        if (pkg.SupportsThinking)
            meta["strata.thinking"] = "1";
        return meta;
    }

    private static string? FindTokenizerDir(string dir)
    {
        foreach (var candidate in new[] { Path.Combine(dir, "main"), dir, Path.Combine(dir, "tokenizer") })
        {
            if (Directory.Exists(candidate) && (
                File.Exists(Path.Combine(candidate, "tokenizer.json")) ||
                File.Exists(Path.Combine(candidate, "tokenizer_config.json")) ||
                File.Exists(Path.Combine(candidate, "vocab.json"))))
            {
                return candidate;
            }
        }
        return Directory.Exists(Path.Combine(dir, "main")) ? Path.Combine(dir, "main") : null;
    }

    private static (int MaxContext, bool SupportsThinking) ReadBundleMetadata(
        string dir, string? tokenizerDir, string? configJsonPath, string? strataConfigPath, string modelName)
    {
        var maxCtx = 0;
        var thinking = false;

        foreach (var cfgPath in new[] { strataConfigPath, configJsonPath })
        {
            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath))
                continue;
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject;
                if (doc is null)
                    continue;
                foreach (var key in new[] { "max_position_embeddings", "max_seq_len", "seq_length", "n_ctx", "max_context" })
                {
                    if (doc[key] is JsonValue v && v.TryGetValue<int>(out var n) && n > maxCtx)
                        maxCtx = n;
                }
                if (doc["text_config"] is JsonObject tc)
                {
                    foreach (var key in new[] { "max_position_embeddings", "max_seq_len", "seq_length" })
                        if (tc[key] is JsonValue v && v.TryGetValue<int>(out var n) && n > maxCtx)
                            maxCtx = n;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        var tokDir = tokenizerDir ?? dir;
        foreach (var file in new[] { Path.Combine(tokDir, "tokenizer_config.json"), Path.Combine(tokDir, "chat_template.jinja"), Path.Combine(dir, "chat_template.jinja") })
        {
            if (!File.Exists(file))
                continue;
            try
            {
                var text = File.ReadAllText(file);
                if (text.Contains("<think>", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase))
                {
                    thinking = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        if (!thinking && (modelName.Contains("Qwen4", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("Thinking", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("Reasoning", StringComparison.OrdinalIgnoreCase)))
        {
            thinking = true;
        }

        if (maxCtx <= 0)
            maxCtx = modelName.Contains("Qwen4", StringComparison.OrdinalIgnoreCase) ? 262144 : 131072;

        return (maxCtx, thinking);
    }

    private static string DetectQuantHint(string name, string? pleGguf)
    {
        if (QuantHintRegex.Match(name) is { Success: true } m1)
            return m1.Groups[1].Value.ToUpperInvariant();
        if (!string.IsNullOrEmpty(pleGguf) && QuantHintRegex.Match(Path.GetFileNameWithoutExtension(pleGguf)) is { Success: true } m2)
            return m2.Groups[1].Value.ToUpperInvariant();
        if (name.Contains("Compact", StringComparison.OrdinalIgnoreCase) || name.Contains("Lite", StringComparison.OrdinalIgnoreCase))
            return "Q4_LITE";
        return "STRATA";
    }

    private static List<string> SafeEnumerateDirectoryFiles(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? FirstExisting(params string?[] paths) =>
        paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    private static long SafeLength(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return 0;
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
