using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed class FolderGrant
{
    public string Path { get; init; } = "";
    public string Access { get; init; } = "read"; // "read" | "write"
}

public sealed class SandboxCommandSettings
{
    public bool Network { get; init; }
    public string Home { get; init; } = "";
    public bool FullAccess { get; init; }
    public bool SuperAccess { get; init; }
    public string? PiHome { get; init; }
}

public sealed class CommandContext
{
    public required IReadOnlyList<FolderGrant> Folders { get; init; }
    public SandboxCommandSettings Sandbox { get; init; } = new();
    public string Session { get; init; } = "default";
    public string Permissions { get; init; } = "safe"; // "ask" | "safe" | "all"
    public Func<string>? LivePermissions { get; init; }
    public bool ReadOnly { get; init; }
    public string? WorkflowRoot { get; init; }
    public IWorkflowSink Sink { get; init; } = NullWorkflowSink.Instance;
    public Func<string, string, string, string, Task<bool>>? AskUserAsync { get; init; }
    public CancellationToken CommandStop { get; init; } = CancellationToken.None;
    public Func<CancellationToken, CancellationToken>? BeginCommandStop { get; init; }
}

/// <summary>
/// File, search, window-truncation, and sandboxed/unsandboxed command execution tools
/// (native C# port of orchestrator.py code_path, code_walk, code_handlers, cap_result, command_runner).
/// </summary>
public static class CodeTools
{
    public const int CodeMaxSearch = 2_000_000;
    public const int CodeMaxEntries = 250;
    public const int CodeMaxRead = 200_000;
    public const int CodeMaxHits = 75;
    public const int CodeReadLines = 300;
    public const int CommandMaxTimeout = 1800;
    public const int BackgroundWaitSeconds = 8;

    public static readonly HashSet<string> CodeSkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "__pycache__", ".venv"
    };

    public static readonly HashSet<string> ToolProtectedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "config.json", "state.md", "handoff.md", "task.md", "result.md",
        "review.md", "issues.md", "contract.md", ".ao_checkpoint.json", ".ao_working_state.md"
    };

    public static readonly string[] OrchestratorMarkers =
    [
        "PROJECT.md", "STATE.md", WorkflowConstants.CheckpointFile
    ];

    public static readonly HashSet<string> ShellKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "python", "py", "node", "bash", "sh", "wsl", "wscript", "cscript", "mshta", "rundll32"
    };

    public static readonly Dictionary<string, double> ToolShare = new(StringComparer.Ordinal)
    {
        ["run_command"] = 0.13,
        ["read_file"] = 0.13,
        ["fetch_page"] = 0.10,
        ["browser"] = 0.10,
        ["search_files"] = 0.08,
        ["list_files"] = 0.08,
    };

    private static readonly Regex PageTextRegex = new(@"^TEXT FROM CHARACTER (\d+) OF \d+:\n", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex PromptedRegex = new(@"operation cancel+ed|\baborted\b|\? .+›|\(y/n\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevServerRegex = new(
        @"^(?:npx\s+)?(?:(?:npm|pnpm|yarn|bun)\s+(?:run\s+)?(?:dev|start|serve|preview)\b|vite(?!\s+build\b)(?:\s|$)|" +
        @"next\s+(?:dev|start)\b|serve(?:\s|$)|http-server\b|live-server\b|webpack\s+serve\b|webpack-dev-server\b|" +
        @"(?:python3?|py)\s+-m\s+http\.server\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StepSplitRegex = new(@"&&|\|\||;", RegexOptions.Compiled);
    private static readonly Regex CommandTokenRegex = new(@"'[^']*'|""[^""]*""|\S+", RegexOptions.Compiled);
    private static readonly Regex DrivePathRegex = new(@"^[A-Za-z]:\\[^\\].*", RegexOptions.Compiled);

    private const string PromptedNoteText =
        "\nNOTE: this command asked a question and got no answer (commands have no keyboard), so it did nothing. " +
        "Use its non-interactive flags, or write the files yourself.";

    private const string ServerRefusedText =
        "ERROR: this starts a server that never exits, so it would hold this reply until the timeout. Call run_command " +
        "again with background: true (and outside_sandbox: true with a reason, so localhost can reach it).";

    private static readonly SemaphoreSlim RunLock = new(1, 1);
    private static readonly object BgLock = new();
    private static readonly List<Process> BackgroundProcesses = [];

    // ---- Output window truncation (cap_result)

    public const double DefaultToolShare = 0.14;

    public static string CapResult(string tool, string result, JsonObject? arguments, int? nCtx)
    {
        if (tool == "save_working_state")
            return result;
        if (!ToolShare.TryGetValue(tool, out var share))
            share = DefaultToolShare;
        var limit = (int)(share * (nCtx ?? WorkflowConstants.DefaultWindow) * 3.5);
        if (result.Length <= limit)
            return result;

        if (tool == "browser")
        {
            var page = PageTextRegex.Match(result);
            if (page.Success)
            {
                if (page.Index > limit / 3)
                {
                    result = result[..(limit / 3)] + "\n... (cut)\n" + result[page.Index..];
                    page = PageTextRegex.Match(result);
                }
                var keptBrowser = result[..Math.Min(limit, result.Length)];
                var nlBrowser = keptBrowser.LastIndexOf('\n');
                if (nlBrowser > page.Index + page.Length)
                    keptBrowser = keptBrowser[..nlBrowser];
                var baseOffset = int.TryParse(page.Groups[1].Value, out var offVal) ? offVal : 0;
                var nextOffset = baseOffset + Math.Max(keptBrowser.Length - (page.Index + page.Length), 1);
                return keptBrowser +
                       $"\n... cut ({share:P0} of the context window); read on with offset={nextOffset} (without find), or jump with find";
            }
        }

        if (tool == "run_command")
        {
            var head = limit / 3;
            var tail = Math.Max(0, limit - head);
            return result[..head] + $"\n... {result.Length - limit} characters cut ...\n" + result[^tail..];
        }

        var slice = result[..limit];
        var lastNl = slice.LastIndexOf('\n');
        var kept = lastNl >= 0 ? slice[..lastNl] : slice;
        var note = $"\n... cut at {kept.Length} of {result.Length} characters ({share:P0} of the context window)";
        if (tool == "read_file")
        {
            var start = Math.Max(ParseInt(arguments?["offset"]) ?? 1, 1);
            if (slice.Contains('\n', StringComparison.Ordinal))
            {
                var lineCount = kept.Count(c => c == '\n');
                note += $"; read on with offset={start + lineCount + 1}";
            }
            else
            {
                note += $"; line {start} alone is longer than this, so use search_files or run_command for parts of it";
            }
        }
        return kept + note;
    }

    // ---- Path safety & Super access

    public static string System32Dir =>
        Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32");

    public static bool InSystem32(string path)
    {
        var a = NormalizeComparePath(path);
        var b = NormalizeComparePath(System32Dir);
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
               || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<FolderGrant> WithSuperAccess(
        IReadOnlyList<FolderGrant> folders,
        bool superAccess,
        string? workflowRoot = null)
    {
        if (!superAccess)
            return folders;

        var have = new HashSet<string>(
            folders.Select(f => NormalizeComparePath(f.Path)),
            StringComparer.OrdinalIgnoreCase);

        var result = new List<FolderGrant>(folders);
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType == DriveType.Network)
                continue;
            var root = drive.RootDirectory.FullName;
            if (!Directory.Exists(root))
                continue;
            var norm = NormalizeComparePath(root);
            if (have.Add(norm))
                result.Add(new FolderGrant { Path = root, Access = "write" });
        }

        var appRoot = ResolveRealPath(workflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory);
        if (have.Add(NormalizeComparePath(appRoot)))
            result.Add(new FolderGrant { Path = appRoot, Access = "read" });

        return result;
    }

    public static string CodePath(string raw, IReadOnlyList<FolderGrant> folders, bool write = false)
    {
        if (folders.Count == 0)
            throw new WorkflowException("No folders are granted here, so there are no local files to open");

        var trimmed = (raw ?? "").Trim();
        var rawCandidate = string.IsNullOrEmpty(trimmed) ? "." : trimmed;
        var combined = Path.IsPathRooted(rawCandidate)
            ? rawCandidate
            : Path.Combine(folders[0].Path, rawCandidate);
        var path = ResolveRealPath(combined);

        var inside = new List<(FolderGrant Grant, int Depth)>();
        foreach (var f in folders)
        {
            var fp = ResolveRealPath(f.Path);
            if (IsSameOrChild(path, fp))
                inside.Add((f, PathDepth(fp)));
        }
        if (inside.Count == 0)
            throw new WorkflowException($"Path is outside the granted folders: {raw}");

        var parts = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p.Equals("api_key.txt", StringComparison.OrdinalIgnoreCase)
                           || p.Equals(".git", StringComparison.OrdinalIgnoreCase))
            || InSystem32(path))
        {
            throw new WorkflowException($"Path is protected: {raw}");
        }

        if (write)
        {
            var deepest = inside.OrderByDescending(x => x.Depth).First().Grant;
            if (!string.Equals(deepest.Access, "write", StringComparison.OrdinalIgnoreCase))
                throw new WorkflowException($"Path is in a read-only folder: {raw}");
        }

        var root = ResolveRealPath(folders[0].Path);
        var parent = Path.GetDirectoryName(path);
        var fileName = Path.GetFileName(path);
        if (write && parent is not null
            && NormalizeComparePath(parent).Equals(NormalizeComparePath(root), StringComparison.OrdinalIgnoreCase)
            && ToolProtectedFiles.Contains(fileName)
            && OrchestratorMarkers.Any(m => File.Exists(Path.Combine(root, m))))
        {
            throw new WorkflowException($"{fileName} is managed by the workflow and cannot be edited with file tools: {raw}");
        }

        return path;
    }

    public static bool CodeSafe(string path, IReadOnlyList<FolderGrant> folders)
    {
        try
        {
            var resolved = CodePath(path, folders);
            return NormalizeComparePath(resolved).Equals(NormalizeComparePath(path), StringComparison.OrdinalIgnoreCase);
        }
        catch (WorkflowException)
        {
            return false;
        }
    }

    public static IEnumerable<(string Path, bool IsDir)> CodeWalk(string folder, IReadOnlyList<FolderGrant> folders)
    {
        var stack = new Stack<string>();
        stack.Push(folder);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            List<string> subdirs;
            List<string> files;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir)
                    .Where(d => !CodeSkipDirs.Contains(Path.GetFileName(d)) && CodeSafe(d, folders))
                    .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                    .ToList();
                files = Directory.EnumerateFiles(dir)
                    .Where(f => CodeSafe(f, folders))
                    .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sub in subdirs)
                yield return (sub, true);
            foreach (var file in files)
                yield return (file, false);

            for (var i = subdirs.Count - 1; i >= 0; i--)
                stack.Push(subdirs[i]);
        }
    }

    // ---- File tools (read + write)

    public static string ListFiles(IReadOnlyList<FolderGrant> folders, string path = "")
    {
        var baseDir = RequireFolder(path, folders);
        var root = ResolveRealPath(folders[0].Path);
        var entries = new List<string>();
        foreach (var (entry, isDir) in CodeWalk(baseDir, folders))
        {
            entries.Add(ShownPath(entry, root) + (isDir ? "/" : ""));
            if (entries.Count > CodeMaxEntries)
                return string.Join("\n", entries.Take(CodeMaxEntries)) + $"\n... truncated at {CodeMaxEntries} entries";
        }
        return entries.Count > 0 ? string.Join("\n", entries) : "(empty folder)";
    }

    public static string ReadFile(IReadOnlyList<FolderGrant> folders, string path, int offset = 1, int limit = CodeReadLines)
    {
        var target = CodePath(path, folders);
        if (!File.Exists(target))
            throw new WorkflowException($"file does not exist: {path}");

        var text = Encoding.UTF8.GetString(File.ReadAllBytes(target));
        var rawLines = text.Split('\n');
        var lineCount = text.EndsWith('\n') ? rawLines.Length - 1 : rawLines.Length;
        var start = Math.Max(offset, 1);
        var count = Math.Max(limit, 1);
        var end = Math.Min(start - 1 + count, lineCount);

        var window = start <= lineCount
            ? string.Join("\n", rawLines.Skip(start - 1).Take(end - (start - 1)))
            : $"(the file has {lineCount} lines)";

        var byteLen = Encoding.UTF8.GetByteCount(window);
        if (byteLen > CodeMaxRead)
        {
            var bytes = Encoding.UTF8.GetBytes(window);
            window = Encoding.UTF8.GetString(bytes, 0, CodeMaxRead) + $"\n... truncated at {CodeMaxRead} bytes of {byteLen}";
        }
        if (end < lineCount)
            window += $"\n... lines {start}-{end} of {lineCount}; read on with offset={end + 1}";
        return window;
    }

    public static string SearchFiles(IReadOnlyList<FolderGrant> folders, string pattern, string path = "")
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled);
        }
        catch (ArgumentException ex)
        {
            throw new WorkflowException($"invalid regex: {ex.Message}", ex);
        }

        var root = ResolveRealPath(folders[0].Path);
        var baseDir = RequireFolder(path, folders);
        var hits = new List<string>();

        foreach (var (file, isDir) in CodeWalk(baseDir, folders))
        {
            if (isDir)
                continue;
            string[] lines;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > CodeMaxSearch)
                    continue;
                var rawBytes = File.ReadAllBytes(file);
                if (Array.IndexOf(rawBytes, (byte)0) >= 0)
                    continue; // binary file guard
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                lines = strictUtf8.GetString(rawBytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                continue;
            }

            for (var i = 0; i < lines.Length; i++)
            {
                if (!regex.IsMatch(lines[i]))
                    continue;
                var trimmed = lines[i].Trim();
                if (trimmed.Length > 300)
                    trimmed = trimmed[..300];
                hits.Add($"{ShownPath(file, root)}:{i + 1}: {trimmed}");
                if (hits.Count >= CodeMaxHits)
                    return string.Join("\n", hits) + $"\n... truncated at {CodeMaxHits} hits";
            }
        }
        return hits.Count > 0 ? string.Join("\n", hits) : "no matches";
    }

    public static string WriteFile(IReadOnlyList<FolderGrant> folders, string path, string content)
    {
        var target = CodePath(path, folders, write: true);
        var parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        PromptLoader.SaveText(target, content ?? "");
        return "OK";
    }

    public static string ReplaceText(IReadOnlyList<FolderGrant> folders, string path, string oldText, string newText)
    {
        var target = CodePath(path, folders, write: true);
        var content = PromptLoader.LoadText(target);
        var count = string.IsNullOrEmpty(oldText) ? 0 : CountOccurrences(content, oldText);
        if (count != 1)
            return $"ERROR: expected exactly one match, found {count}";
        var idx = content.IndexOf(oldText, StringComparison.Ordinal);
        var updated = string.Concat(content.AsSpan(0, idx), newText, content.AsSpan(idx + oldText.Length));
        PromptLoader.SaveText(target, updated);
        return "OK";
    }

    // ---- Command execution & grant checks

    public static bool Overlaps(string pathA, string pathB)
    {
        var a = NormalizeComparePath(ResolveRealPath(pathA));
        var b = NormalizeComparePath(ResolveRealPath(pathB));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
               || IsSameOrChild(a, b)
               || IsSameOrChild(b, a);
    }

    public static bool OverlapsRoot(string path, string? workflowRoot = null)
    {
        var root = workflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory;
        return Overlaps(path, root);
    }

    public static List<string> NeverWritable(CommandContext ctx)
    {
        var root = ctx.WorkflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var winDir = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var progFiles = Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files";
        var progFiles86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
        var progData = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";

        var list = new List<string>
        {
            root,
            AppContext.BaseDirectory,
            winDir,
            progFiles,
            progFiles86,
            progData,
            Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs", "Startup"),
            Path.Combine(profile, "Documents", "WindowsPowerShell"),
            Path.Combine(profile, "Documents", "PowerShell"),
        };

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
                list.Add(part);
        }

        if (!string.IsNullOrWhiteSpace(ctx.Sandbox.Home))
            list.Add(Path.GetDirectoryName(Path.GetFullPath(ctx.Sandbox.Home)) ?? ctx.Sandbox.Home);
        if (!string.IsNullOrWhiteSpace(ctx.Sandbox.PiHome))
            list.Add(Path.GetDirectoryName(Path.GetFullPath(ctx.Sandbox.PiHome)) ?? ctx.Sandbox.PiHome);

        return list
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(ResolveRealPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? SkillsRoot(CommandContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.Sandbox.Home))
            return null;
        var parent = Directory.GetParent(Path.GetFullPath(ctx.Sandbox.Home));
        if (parent is null)
            return null;
        var root = Path.Combine(parent.FullName, "skills");
        if (!Directory.Exists(root))
            return null;
        if (!NormalizeComparePath(ResolveRealPath(root)).Equals(NormalizeComparePath(root), StringComparison.OrdinalIgnoreCase))
            return null;
        if (OverlapsRoot(root, ctx.WorkflowRoot))
            return null;
        return root;
    }

    public static string Grantable(string raw, CommandContext ctx)
    {
        var text = (raw ?? "").Trim();
        var slashNormalized = text.Replace('/', '\\');
        if (!DrivePathRegex.IsMatch(slashNormalized) || !Directory.Exists(slashNormalized))
            throw new WorkflowException($"request_write takes existing folders as plain absolute paths (C:\\...): {raw}");

        string real;
        try
        {
            real = OperatingSystem.IsWindows() ? Sandbox.FinalPath(slashNormalized) : ResolveRealPath(slashNormalized);
        }
        catch (SandboxException ex)
        {
            throw new WorkflowException($"request_write: {ex.Message}", ex);
        }

        var profile = NormalizeComparePath(ResolveRealPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var normal = NormalizeComparePath(real);
        if (normal.Equals(profile, StringComparison.OrdinalIgnoreCase) || IsSameOrChild(profile, normal))
            throw new WorkflowException($"{raw} is your user profile or holds it; name a folder inside it");

        if (IsSameOrChild(normal, profile))
        {
            var rel = Path.GetRelativePath(profile, normal);
            var first = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (first.Equals("appdata", StringComparison.OrdinalIgnoreCase)
                || first.Equals("desktop", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith('.'))
            {
                throw new WorkflowException($"{raw} is in AppData, Desktop or a dot-folder of your profile, where programs and settings live that run as you; commands can never be given write access there");
            }
        }

        var parent = Path.GetDirectoryName(real);
        if (string.IsNullOrEmpty(parent)
            || !normal.Equals(NormalizeComparePath(Path.GetFullPath(slashNormalized)), StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkflowException($"{raw} is a drive root, or a link to another folder: name the real folder");
        }

        foreach (var blocked in NeverWritable(ctx))
        {
            if (Overlaps(real, blocked))
                throw new WorkflowException($"{raw} can never be granted to commands: it is, holds or lies in {blocked}");
        }
        return real;
    }

    public static string CommandKey(string command)
    {
        var trimmed = (command ?? "").Trim().TrimStart('&').Trim();
        var m = CommandTokenRegex.Match(trimmed);
        if (!m.Success)
            return "";
        var first = m.Value.Trim('\'', '"');
        var last = first.Replace('\\', '/').Split('/').LastOrDefault() ?? "";
        return Path.GetFileNameWithoutExtension(last).ToLowerInvariant();
    }

    public static bool StartsServer(string command)
    {
        foreach (var step in StepSplitRegex.Split(command ?? ""))
        {
            if (DevServerRegex.IsMatch(step.Trim()))
                return true;
        }
        return false;
    }

    public static string PromptedNote(string output) =>
        PromptedRegex.IsMatch(output ?? "") ? PromptedNoteText : "";

    public static void StopBackgroundProcesses()
    {
        List<Process> snapshot;
        lock (BgLock)
        {
            snapshot = BackgroundProcesses.ToList();
            BackgroundProcesses.Clear();
        }
        foreach (var proc in snapshot)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public static async Task<(int? ExitCode, string Output)> RunUnsandboxedAsync(
        string command,
        string shell,
        string cwd,
        double timeoutSeconds,
        CancellationToken commandStop = default)
    {
        var file = string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase) ? "cmd" : "powershell";
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (file == "cmd")
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
        }

        foreach (var key in psi.Environment.Keys.Where(k => Sandbox.SecretEnv.IsMatch(k)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["CI"] = "1";
        psi.Environment["npm_config_yes"] = "true";

        using var proc = Process.Start(psi) ?? throw new WorkflowException($"Failed to start {file}");
        try { proc.StandardInput.Close(); } catch (IOException) { }

        var sb = new StringBuilder();
        var outLock = new object();
        void Append(string? line)
        {
            if (line is null) return;
            lock (outLock) sb.AppendLine(line);
        }

        proc.OutputDataReceived += (_, e) => Append(e.Data);
        proc.ErrorDataReceived += (_, e) => Append(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(commandStop);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        int? exitCode = null;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            exitCode = proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch (InvalidOperationException) { }
        }

        string output;
        lock (outLock) output = sb.ToString();
        if (output.Length > Sandbox.OutputLimit)
        {
            var head = Sandbox.OutputLimit / 3;
            var tail = 2 * Sandbox.OutputLimit / 3;
            output = $"{output[..head]}\n... {output.Length - Sandbox.OutputLimit} characters cut ...\n{output[^tail..]}";
        }
        return (exitCode, output);
    }

    public static async Task<string> RunBackgroundAsync(string command, string shell, string cwd, double waitSeconds)
    {
        var file = string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase) ? "cmd" : "powershell";
        var logFile = Path.Combine(Path.GetTempPath(), $"ao-background-{Guid.NewGuid():N}.log");

        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (file == "cmd")
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
        }

        foreach (var key in psi.Environment.Keys.Where(k => Sandbox.SecretEnv.IsMatch(k)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["CI"] = "1";
        psi.Environment["npm_config_yes"] = "true";

        var proc = Process.Start(psi) ?? throw new WorkflowException($"Failed to start {file}");
        try { proc.StandardInput.Close(); } catch (IOException) { }

        var logWriter = new StreamWriter(logFile, append: false, Encoding.UTF8) { AutoFlush = true };
        var logLock = new object();
        void WriteLine(string? line)
        {
            if (line is null) return;
            lock (logLock)
            {
                try { logWriter.WriteLine(line); } catch (ObjectDisposedException) { }
            }
        }
        proc.OutputDataReceived += (_, e) => WriteLine(e.Data);
        proc.ErrorDataReceived += (_, e) => WriteLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.Exited += (_, _) => { try { logWriter.Dispose(); } catch (ObjectDisposedException) { } };

        lock (BgLock) BackgroundProcesses.Add(proc);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(waitSeconds));
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        string rawOutput;
        lock (logLock)
        {
            rawOutput = File.Exists(logFile)
                ? Encoding.UTF8.GetString(ReadSharedBytes(logFile))
                : "";
        }
        if (rawOutput.Length > Sandbox.OutputLimit)
            rawOutput = rawOutput[^Sandbox.OutputLimit..];
        var output = rawOutput.Trim();
        if (output.Length == 0)
            output = "(no output yet)";

        if (proc.HasExited)
        {
            var code = proc.ExitCode;
            lock (BgLock) BackgroundProcesses.Remove(proc);
            proc.Dispose();
            return $"EXIT {code}: it ended within {waitSeconds:g}s, so nothing is running\n{output}";
        }

        return $"STARTED in the background (pid {proc.Id}) and still running; it is stopped when this reply ends. Output so far:\n{output}";
    }

    public static async Task<string> RunCommandAsync(
        CommandContext ctx,
        string command,
        string shell = "",
        double? timeoutSeconds = null,
        bool requestNetwork = false,
        IReadOnlyList<string>? requestWrite = null,
        string reason = "",
        bool outsideSandbox = false,
        bool background = false,
        CancellationToken ct = default)
    {
        command = (command ?? "").Trim();
        if (command.Length == 0)
            throw new WorkflowException("the command is empty");

        var fullAccess = ctx.Sandbox.FullAccess && !ctx.ReadOnly;
        if (background && !(outsideSandbox || fullAccess))
            return "ERROR: background commands run outside the sandbox (a server inside it cannot be reached on localhost): call again with outside_sandbox: true and a reason";

        if (shell is not ("" or "powershell" or "cmd"))
            throw new WorkflowException("shell must be 'powershell' or 'cmd'");

        if (!background && StartsServer(command))
            return ServerRefusedText;

        var timeout = Math.Min(Math.Max((int)(timeoutSeconds ?? 120), 1), CommandMaxTimeout);
        var startMode = ctx.Permissions is "ask" or "safe" or "all" ? ctx.Permissions : "safe";
        var live = ctx.LivePermissions?.Invoke();
        var mode = live is "ask" or "safe" or "all" ? live : startMode;

        var root = ctx.WorkflowRoot ?? LauncherLogic.FindWorkflowRoot() ?? AppContext.BaseDirectory;
        var keyFile = Path.Combine(root, "api_key.txt");
        var extraSecrets = new List<string>();
        if (File.Exists(keyFile))
            extraSecrets.Add(PromptLoader.LoadText(keyFile).Trim());
        try
        {
            var localKey = ApiKeys.Get(LocalApi.KeyName);
            if (!string.IsNullOrWhiteSpace(localKey))
                extraSecrets.Add(localKey);
        }
        catch (Exception) { }
        var secrets = Sandbox.SecretValues(extraSecrets);

        async Task<bool> AskAsync(string kind, string detail, string why, string key) =>
            ctx.AskUserAsync is not null && await ctx.AskUserAsync(kind, detail, (why ?? "").Trim(), key).ConfigureAwait(false);

        var cmdStop = ctx.BeginCommandStop?.Invoke(ct)
                      ?? (ctx.CommandStop.CanBeCanceled ? ctx.CommandStop : ct);

        string StoppedHead() =>
            cmdStop.IsCancellationRequested
                ? "STOPPED by the user: the command and its child processes were ended; the output so far is below"
                : $"TIMED OUT after {timeout}s: the command and its child processes were stopped";

        if (outsideSandbox || fullAccess)
        {
            if (ctx.ReadOnly)
                throw new WorkflowException("these commands are read-only and stay in the sandbox: leave it to the lead or the implementer");

            var key = CommandKey(command);
            if ((mode == "ask" || !fullAccess)
                && !await AskAsync("unsandboxed", command, reason, ShellKeys.Contains(key) ? "" : key).ConfigureAwait(false))
            {
                return "DENIED: the user did not allow this command" + (fullAccess ? "" : " outside the sandbox") + ".";
            }

            var chosenShell = string.IsNullOrEmpty(shell) ? "powershell" : shell;
            if (background)
            {
                var bgWait = timeoutSeconds is not null ? Math.Min(timeout, 30) : BackgroundWaitSeconds;
                var bgOut = await RunBackgroundAsync(command, chosenShell, ctx.Folders[0].Path, bgWait).ConfigureAwait(false);
                return Sandbox.Redact(bgOut, secrets);
            }

            await RunLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                cmdStop = ctx.BeginCommandStop?.Invoke(ct) ?? cmdStop;
                ctx.Sink.Emit("command", new JsonObject { ["state"] = "start", ["command"] = command });
                try
                {
                    var (code, outText) = await RunUnsandboxedAsync(command, chosenShell, ctx.Folders[0].Path, timeout, cmdStop).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var redacted = Sandbox.Redact(outText, secrets);
                    var head = code is int c ? $"EXIT {c}" : StoppedHead();
                    var body = string.IsNullOrWhiteSpace(redacted) ? "(no output)" : redacted.Trim();
                    return $"{head} (outside the sandbox)\n{body}{PromptedNote(redacted)}";
                }
                finally
                {
                    ctx.Sink.Emit("command", new JsonObject { ["state"] = "end" });
                }
            }
            finally
            {
                RunLock.Release();
            }
        }

        // Sandboxed path
        var home = string.IsNullOrWhiteSpace(ctx.Sandbox.Home)
            ? Path.Combine(Path.GetTempPath(), "agent-orchestrator-sandbox")
            : ctx.Sandbox.Home;
        var name = Sandbox.ContainerName($"{(string.IsNullOrWhiteSpace(ctx.Session) ? "default" : ctx.Session)}{(ctx.ReadOnly ? ".ro" : "")}");
        var temp = Path.Combine(home, "tmp", name);
        var stateDir = Path.Combine(home, "grants");

        var grants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in ctx.Folders)
        {
            var full = Path.GetFullPath(f.Path);
            var parent = Path.GetDirectoryName(full);
            if (!OverlapsRoot(f.Path, root) && !string.IsNullOrEmpty(parent))
                grants[f.Path] = ctx.ReadOnly ? "read" : f.Access;
        }
        grants[temp] = "write";
        if (SkillsRoot(ctx) is string skillsDir)
            grants[skillsDir] = "read";
        var bundledSkills = Path.Combine(root, "skills");
        if (Directory.Exists(bundledSkills) && (File.GetAttributes(bundledSkills) & FileAttributes.ReparsePoint) == 0)
            grants[bundledSkills] = "read";

        if (!grants.ContainsKey(ctx.Folders[0].Path))
            throw new WorkflowException("the project folder overlaps the Agent Orchestrator folder, so commands cannot run in it");

        var wanted = requestWrite ?? [];
        if (wanted.Count > 0 && ctx.ReadOnly)
            throw new WorkflowException("these commands are read-only and cannot write: leave writing to the lead or the implementer");

        var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in wanted)
            extra[Grantable(raw, ctx)] = "write";

        await RunLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cmdStop = ctx.BeginCommandStop?.Invoke(ct) ?? cmdStop;
            if (!Sandbox.EnvironmentProtected() && Sandbox.EnvironmentSecrets().Count > 0)
            {
                return "ERROR: commands are off until the user runs Settings > Command sandbox > Set up sandbox access: " +
                       "Windows lets sandboxed programs read their environment variables (API keys) until then.";
            }

            Directory.CreateDirectory(temp);
            var (_, containerSid) = Sandbox.ContainerSid(name);
            Sandbox.SyncGrants(name, containerSid, grants, stateDir);
            foreach (var folder in grants.Keys)
                Sandbox.ListAncestors(folder);
            var defaultShell = Sandbox.SetupDone() && !Sandbox.EnvironmentProtected() ? "powershell" : "cmd";

            if (shell == "powershell" && defaultShell != "powershell")
            {
                return "ERROR: PowerShell cannot start in this sandbox (it needs the administrator part of the setup, and " +
                       "reads the user's environment variables, which are hidden from it). Use shell 'cmd'.";
            }
            var chosenShell = string.IsNullOrEmpty(shell) ? defaultShell : shell;
            var network = ctx.Sandbox.Network;
            var key = CommandKey(command);

            if (mode == "ask" && !await AskAsync("command", command, reason, key).ConfigureAwait(false))
                return "DENIED: the user did not allow this command.";

            if (requestNetwork && !network)
            {
                if (mode != "all" && !await AskAsync("network", command, reason, key).ConfigureAwait(false))
                    return "DENIED: the user did not allow network access for this command.";
                network = true;
            }

            if (extra.Count > 0 && mode != "all")
            {
                var detail = string.Join("\n", extra.Keys) + "\n\n" + command;
                var extraKey = string.Join("\n", extra.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
                if (!await AskAsync("write", detail, reason, extraKey).ConfigureAwait(false))
                    return "DENIED: the user did not allow writing in those folders.";
            }

            if (extra.Count > 0)
            {
                var merged = new Dictionary<string, string>(grants, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in extra)
                    merged[kv.Key] = kv.Value;
                Sandbox.SyncGrants(name, containerSid, merged, stateDir);
            }

            int? code;
            string output;
            try
            {
                (code, output) = await RunInSandboxWithUiAsync(ctx, name, command, ctx.Folders[0].Path, temp, chosenShell, network, timeout, cmdStop).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (code != 0 && !network && !cmdStop.IsCancellationRequested && Sandbox.NetworkBlocked.IsMatch(output))
                {
                    if (mode == "all" || await AskAsync("network", command, "The command seems to have been stopped from using the network.", key).ConfigureAwait(false))
                    {
                        network = true;
                        (code, output) = await RunInSandboxWithUiAsync(ctx, name, command, ctx.Folders[0].Path, temp, chosenShell, network: true, timeout, cmdStop).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                }
            }
            finally
            {
                if (extra.Count > 0)
                    Sandbox.SyncGrants(name, containerSid, grants, stateDir);
            }

            var quarantined = new List<string>();
            foreach (var dotgit in Sandbox.UnprotectedGit(name, grants, stateDir))
            {
                var why = Sandbox.RiskyGit(dotgit);
                if (!string.IsNullOrEmpty(why)
                    && !await AskAsync("git", $"{dotgit}\n\n{why}", "A command made this git repository; git may run its hooks or programs as you when it is used.", "").ConfigureAwait(false))
                {
                    quarantined.Add(Sandbox.QuarantineGit(dotgit));
                }
            }
            Sandbox.SyncGrants(name, containerSid, grants, stateDir);

            output = Sandbox.Redact(output, secrets);
            var head = code is int c ? $"EXIT {c}" : StoppedHead();
            var note = code != 0 && !ctx.ReadOnly && Sandbox.Blocked.IsMatch(output)
                ? "\nNOTE: this looks blocked by the sandbox. If the task really needs it, call run_command again with request_write (the folders) or request_network and a reason; the user will be asked."
                : code is null && !ctx.ReadOnly && !cmdStop.IsCancellationRequested
                    ? "\nNOTE: if this hangs only in the sandbox (the same command works for the user), call run_command again with outside_sandbox true and a reason; the user will be asked."
                    : "";
            var moved = string.Concat(quarantined.Select(q => $"\nNOTE: the user did not accept the repository it made; it was renamed to {q}"));
            var body = string.IsNullOrWhiteSpace(output) ? "(no output)" : output.Trim();
            return $"{head}{(network ? " (network allowed)" : "")}\n{body}{note}{PromptedNote(output)}{moved}";
        }
        catch (SandboxException ex)
        {
            throw new WorkflowException($"sandbox: {ex.Message}", ex);
        }
        finally
        {
            RunLock.Release();
        }
    }

    private static async Task<(int? ExitCode, string Output)> RunInSandboxWithUiAsync(
        CommandContext ctx,
        string name,
        string command,
        string cwd,
        string tempDir,
        string shell,
        bool network,
        double timeoutSeconds,
        CancellationToken cmdStop)
    {
        ctx.Sink.Emit("command", new JsonObject { ["state"] = "start", ["command"] = command });
        try
        {
            return await Task.Run(
                () => Sandbox.Run(name, command, cwd, tempDir, shell, network, timeoutSeconds, cmdStop),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            ctx.Sink.Emit("command", new JsonObject { ["state"] = "end" });
        }
    }

    // ---- Internal helpers

    private static string RequireFolder(string raw, IReadOnlyList<FolderGrant> folders)
    {
        var path = CodePath(raw, folders);
        if (!Directory.Exists(path))
            throw new WorkflowException($"not a folder: {raw}");
        return path;
    }

    private static string ShownPath(string entry, string root)
    {
        if (IsSameOrChild(entry, root) && !NormalizeComparePath(entry).Equals(NormalizeComparePath(root), StringComparison.OrdinalIgnoreCase))
            return Path.GetRelativePath(root, entry).Replace('\\', '/');
        return entry;
    }

    private static string ResolveRealPath(string rawPath)
    {
        var full = Path.GetFullPath(rawPath);
        try
        {
            if (File.Exists(full))
            {
                var target = File.ResolveLinkTarget(full, returnFinalTarget: true);
                if (target is not null)
                    return Path.GetFullPath(target.FullName);
            }
            else if (Directory.Exists(full))
            {
                var target = Directory.ResolveLinkTarget(full, returnFinalTarget: true);
                if (target is not null)
                    return Path.GetFullPath(target.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
        return full;
    }

    private static string NormalizeComparePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSameOrChild(string candidate, string parent)
    {
        var a = NormalizeComparePath(candidate);
        var b = NormalizeComparePath(parent);
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
               || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static int PathDepth(string path) =>
        NormalizeComparePath(path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Length;

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var pos = 0;
        while ((pos = haystack.IndexOf(needle, pos, StringComparison.Ordinal)) >= 0)
        {
            count++;
            pos += needle.Length;
        }
        return count;
    }

    private static int? ParseInt(JsonNode? node)
    {
        if (node is not JsonValue val)
            return null;
        if (val.TryGetValue<int>(out var i))
            return i;
        if (val.TryGetValue<long>(out var l))
            return (int)l;
        if (val.TryGetValue<double>(out var d))
            return (int)d;
        return int.TryParse(val.ToString(), out var parsed) ? parsed : null;
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
