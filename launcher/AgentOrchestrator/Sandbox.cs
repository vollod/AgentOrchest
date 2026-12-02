using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AgentOrchestrator;

public sealed class SandboxException(string message) : Exception(message);

/// <summary>
/// Host-side Windows AppContainer command sandbox (native C# port of sandbox.py).
/// Every model-requested shell command runs inside an AppContainer with explicit folder ACLs,
/// optional outbound-only internet capability, no secret environment variables, and a kill-on-close Job Object.
/// </summary>
public static partial class Sandbox
{
    public const string Prefix = "AgentOrchestrator.";
    public const string CapabilityName = "agentOrchestratorCommandSandbox";
    public static readonly string[] NetworkCapabilities = ["S-1-15-3-1"]; // internetClient
    public const string WriteRights = "(OI)(CI)M";
    public const string ReadRights = "(OI)(CI)RX";
    public const uint ListRights = 0x001000A1; // FILE_LIST_DIRECTORY | FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE
    public const int OutputLimit = 100_000;

    public static readonly Regex SecretEnv = new(
        @"KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex NetworkBlocked = new(
        @"getaddrinfo|ENOTFOUND|EAI_AGAIN|No such host is known|WinError 10013|WSAEACCES|" +
        @"forbidden by its access permissions|Unable to connect to the remote server|network is unreachable|" +
        @"remote name could not be resolved|could not resolve host|Temporary failure in name resolution|" +
        @"NameResolutionError|Failed to establish a new connection|ECONNREFUSED",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex Blocked = new(
        @"access (is )?denied|permission denied|PermissionError|EACCES|EPERM|UnauthorizedAccess|" +
        @"not have permission|WinError 5\b|" + NetworkBlocked,
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ToolPrograms =
        ["python", "py", "node", "npm", "git", "dotnet", "java", "go", "cargo", "rustc", "pwsh", "uv", "deno", "bun"];

    private static readonly HashSet<string> GitSkip = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".venv", "venv", "__pycache__", "bin", "obj", "dist", "build", "target", ".tox", ".mypy_cache" };

    private static readonly Regex RiskyGitConfig = new(
        @"(?im)^\s*(fsmonitor|hookspath|sshcommand|pager|editor|askpass|program|helper|textconv|external|clean|smudge|process|worktree)\s*=|^\s*\[\s*(include|includeif|alias|filter|credential|diff|merge|gpg)\b",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private sealed class ContainerState
    {
        public Dictionary<string, string> Grants { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Git { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // ---- Container SIDs & Profiles

    public static string CapabilitySid()
    {
        EnsureWindows();
        if (!DeriveCapabilitySidsFromName(CapabilityName, out var groups, out var groupCount, out var caps, out var capCount) || capCount == 0)
            ThrowLastError("DeriveCapabilitySidsFromName");
        try
        {
            var firstCap = Marshal.ReadIntPtr(caps, 0);
            if (!ConvertSidToStringSidW(firstCap, out var sidPtr))
                ThrowLastError("ConvertSidToStringSidW");
            try
            {
                return Marshal.PtrToStringUni(sidPtr) ?? throw new SandboxException("ConvertSidToStringSidW returned null.");
            }
            finally
            {
                LocalFree(sidPtr);
            }
        }
        finally
        {
            FreeSidArray(groups, groupCount);
            FreeSidArray(caps, capCount);
        }
    }

    public static string ContainerName(string key)
    {
        var clean = Regex.Replace(key ?? "", @"[^A-Za-z0-9.-]", "");
        if (clean.Length > 40)
            clean = clean[..40];
        return Prefix + (clean.Length > 0 ? clean : "default");
    }

    public static (IntPtr Sid, string SidString) ContainerSid(string name)
    {
        EnsureWindows();
        var hr = CreateAppContainerProfile(name, name, "Agent Orchestrator command sandbox", IntPtr.Zero, 0, out var sid);
        if (hr == unchecked((int)0x800700B7)) // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
            hr = DeriveAppContainerSidFromAppContainerName(name, out sid);
        if (hr != 0)
            throw new SandboxException($"Cannot create the AppContainer {name} (HRESULT 0x{(uint)hr:x})");
        if (!ConvertSidToStringSidW(sid, out var sidPtr))
        {
            var err = Marshal.GetLastWin32Error();
            FreeSid(sid);
            throw new SandboxException($"ConvertSidToStringSidW failed (Windows error {err})");
        }
        try
        {
            var text = Marshal.PtrToStringUni(sidPtr) ?? throw new SandboxException("ConvertSidToStringSidW returned null.");
            return (sid, text);
        }
        finally
        {
            LocalFree(sidPtr);
        }
    }

    public static void DeleteContainer(string name)
    {
        if (OperatingSystem.IsWindows())
            _ = DeleteAppContainerProfile(name);
    }

    // ---- Folder Grants & .git Protection

    public static void SyncGrants(string name, string sid, IReadOnlyDictionary<string, string> wanted, string stateDir)
    {
        Directory.CreateDirectory(stateDir);
        var stateFile = Path.Combine(stateDir, $"{name}.json");

        var had = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var git = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(stateFile))
            {
                var loaded = JsonSerializer.Deserialize<ContainerState>(File.ReadAllText(stateFile, Encoding.UTF8), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (loaded is not null)
                {
                    foreach (var kv in loaded.Grants)
                        had[kv.Key] = kv.Value;
                    foreach (var kv in loaded.Git)
                        git[kv.Key] = kv.Value;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            had.Clear();
            git.Clear();
        }

        var want = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawPath, access) in wanted)
            want[NormalizeKey(Path.GetFullPath(rawPath))] = access;

        void Save(Dictionary<string, string> grants) =>
            File.WriteAllText(stateFile, JsonSerializer.Serialize(new { grants, git }, Json), Encoding.UTF8);

        var widest = new Dictionary<string, string>(want, StringComparer.OrdinalIgnoreCase);
        foreach (var (p, a) in had)
            widest[p] = string.Equals(widest.GetValueOrDefault(p), "write", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "write", StringComparison.OrdinalIgnoreCase)
                ? "write"
                : a;
        Save(widest);

        foreach (var (path, access) in had)
        {
            if (!string.Equals(want.GetValueOrDefault(path), access, StringComparison.OrdinalIgnoreCase))
            {
                var matchingGit = git.Keys.Where(g => string.Equals(Path.GetDirectoryName(g), path, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var dotgit in matchingGit)
                {
                    var savedAcl = git[dotgit];
                    git.Remove(dotgit);
                    RestoreGit(dotgit, savedAcl);
                    Save(widest);
                }
                if (Directory.Exists(path) || File.Exists(path))
                    Icacls(path, "/remove:g", $"*{sid}");
            }
        }

        foreach (var (path, access) in want)
        {
            if (!string.Equals(had.GetValueOrDefault(path), access, StringComparison.OrdinalIgnoreCase))
                Icacls(path, "/grant", $"*{sid}:{(string.Equals(access, "write", StringComparison.OrdinalIgnoreCase) ? WriteRights : ReadRights)}");

            if (string.Equals(access, "write", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var dotgit in FindGit(path))
                {
                    if (!git.ContainsKey(dotgit))
                    {
                        var aclFile = Path.Combine(stateDir, $"{name}.git-{git.Count}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.acl");
                        git[dotgit] = aclFile;
                        ProtectGit(dotgit, sid, aclFile, () => Save(widest));
                    }
                }
            }
        }

        Save(want);
    }

    public static List<string> FindGit(string folder, int limit = 20000)
    {
        var found = new List<string>();
        if (!Directory.Exists(folder))
            return found;

        var stack = new Stack<string>();
        stack.Push(folder);
        var seen = 0;

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            seen++;
            var dotgit = Path.Combine(current, ".git");
            if (Directory.Exists(dotgit) || File.Exists(dotgit))
                found.Add(NormalizeKey(dotgit));

            if (seen >= limit)
                break;

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    var dirName = Path.GetFileName(sub);
                    if (string.Equals(dirName, ".git", StringComparison.OrdinalIgnoreCase) || GitSkip.Contains(dirName))
                        continue;
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    stack.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    public static List<string> NewGitIn(Dictionary<string, string> wanted, HashSet<string> protectedGit) =>
        wanted.Where(kv => string.Equals(kv.Value, "write", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kv => FindGit(kv.Key))
            .Where(g => !protectedGit.Contains(g))
            .ToList();

    public static List<string> UnprotectedGit(string name, IReadOnlyDictionary<string, string> wanted, string stateDir)
    {
        var protectedGit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var stateFile = Path.Combine(stateDir, $"{name}.json");
            if (File.Exists(stateFile))
            {
                var loaded = JsonSerializer.Deserialize<ContainerState>(
                    File.ReadAllText(stateFile, Encoding.UTF8),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (loaded?.Git is not null)
                {
                    foreach (var key in loaded.Git.Keys)
                        protectedGit.Add(key);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return wanted
            .Where(kv => string.Equals(kv.Value, "write", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kv => FindGit(kv.Key))
            .Where(g => !protectedGit.Contains(g))
            .ToList();
    }

    public static string RiskyGit(string dotgit)
    {
        if (File.Exists(dotgit))
        {
            var target = File.ReadAllText(dotgit, Encoding.UTF8).Trim();
            if (target.Length > 200) target = target[..200];
            return $"it is a .git file pointing to another repository ({target})";
        }
        var hooksDir = Path.Combine(dotgit, "hooks");
        if (Directory.Exists(hooksDir))
        {
            var hooks = Directory.EnumerateFiles(hooksDir)
                .Select(Path.GetFileName)
                .Where(n => n is not null && !n.EndsWith(".sample", StringComparison.OrdinalIgnoreCase))
                .Take(5)
                .ToList();
            if (hooks.Count > 0)
                return $"it has hooks: {string.Join(", ", hooks)}";
        }
        var configPath = Path.Combine(dotgit, "config");
        if (File.Exists(configPath))
        {
            var match = RiskyGitConfig.Match(File.ReadAllText(configPath, Encoding.UTF8));
            if (match.Success)
                return $"its config sets {match.Value.Trim()}";
        }
        return "";
    }

    public static string QuarantineGit(string dotgit)
    {
        var target = $"{dotgit}.quarantined-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        if (Directory.Exists(dotgit))
            Directory.Move(dotgit, target);
        else
            File.Move(dotgit, target);
        return target;
    }

    public static void ProtectGit(string dotgit, string sid, string savedAclPath, Action recordBeforeFirstChange)
    {
        File.WriteAllText(savedAclPath, GetDacl(dotgit), Encoding.UTF8);
        recordBeforeFirstChange();
        Icacls(dotgit, "/inheritance:d");
        Icacls(dotgit, "/remove:g", $"*{sid}");
        Icacls(dotgit, "/grant", $"*{sid}:{(Directory.Exists(dotgit) ? ReadRights : "(RX)")}");
    }

    public static void RestoreGit(string dotgit, string savedAclPath)
    {
        if ((Directory.Exists(dotgit) || File.Exists(dotgit)) && File.Exists(savedAclPath))
            RestoreDacl(dotgit, File.ReadAllText(savedAclPath, Encoding.UTF8));
        try { if (File.Exists(savedAclPath)) File.Delete(savedAclPath); } catch (IOException) { }
    }

    // ---- Low-level ACL helpers

    public static string GetDacl(string path)
    {
        EnsureWindows();
        uint needed = 0;
        GetFileSecurityW(path, 4, IntPtr.Zero, 0, ref needed);
        if (needed == 0)
            ThrowLastError($"GetFileSecurity({path})");

        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetFileSecurityW(path, 4, buffer, needed, ref needed))
                ThrowLastError($"GetFileSecurity({path})");
            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(buffer, 1, 4, out var sddlPtr, IntPtr.Zero))
                ThrowLastError("ConvertSecurityDescriptorToStringSecurityDescriptorW");
            try
            {
                return Marshal.PtrToStringUni(sddlPtr) ?? throw new SandboxException("SD to SDDL returned null.");
            }
            finally
            {
                LocalFree(sddlPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static void SetFolderAce(string path, string sid, uint? rights)
    {
        EnsureWindows();
        var sddl = Regex.Replace(GetDacl(path), $@"\(A;[^;()]*;[^;()]*;;;{Regex.Escape(sid)}\)", "", RegexOptions.IgnoreCase);
        if (rights is uint r)
        {
            var ace = $"(A;;0x{r:x};;;{sid})";
            var m = Regex.Match(sddl, @"^(D:[A-Z]*)(.*)$", RegexOptions.Singleline);
            if (!m.Success)
                throw new SandboxException($"Unexpected DACL SDDL format for {path}");
            var head = m.Groups[1].Value;
            var aces = m.Groups[2].Value;
            var inherited = Regex.Match(aces, @"\([A-Z]+;[^;()]*ID[^;()]*;");
            sddl = head + (inherited.Success
                ? aces[..inherited.Index] + ace + aces[inherited.Index..]
                : aces + ace);
        }

        var sd = SddlToDescriptor(sddl);
        try
        {
            if (!SetFileSecurityW(path, 4, sd))
                ThrowLastError($"SetFileSecurity({path})");
        }
        finally
        {
            LocalFree(sd);
        }
    }

    public static void RestoreDacl(string path, string sddl)
    {
        EnsureWindows();
        var m = Regex.Match(sddl, @"^(D:[A-Z]*)(.*)$", RegexOptions.Singleline);
        if (!m.Success)
            throw new SandboxException($"Unexpected saved SDDL for {path}");
        var head = m.Groups[1].Value;
        var aces = m.Groups[2].Value;
        var explicitAces = string.Concat(
            Regex.Matches(aces, @"\([^()]*\)")
                .Select(x => x.Value)
                .Where(ace => ace.Split(';').Length > 1 && !ace.Split(';')[1].Contains("ID", StringComparison.Ordinal)));

        var sd = SddlToDescriptor("D:" + explicitAces);
        try
        {
            if (!GetSecurityDescriptorDacl(sd, out _, out var dacl, out _))
                ThrowLastError("GetSecurityDescriptorDacl");
            var flags = 4u | (head.Length > 2 && head[2..].Contains('P') ? 0x80000000u : 0x20000000u);
            var err = SetNamedSecurityInfoW(path, 1, flags, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero);
            if (err != 0)
                throw new SandboxException($"SetNamedSecurityInfo({path}) failed (Windows error {err})");
        }
        finally
        {
            LocalFree(sd);
        }
    }

    public static void ListAncestors(string folder)
    {
        var cap = CapabilitySid();
        var dir = new DirectoryInfo(Path.GetFullPath(folder)).Parent;
        while (dir is not null && dir.Parent is not null)
        {
            try { SetFolderAce(dir.FullName, cap, ListRights); }
            catch (SandboxException) { } // e.g. C:\Users covered by admin setup
            dir = dir.Parent;
        }
    }

    // ---- Setup, Tool Discovery & HKCU\Environment Protection

    public static List<string> ToolFolders()
    {
        var windows = Path.GetFullPath(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows");
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var found = new List<string>();

        foreach (var program in ToolPrograms)
        {
            var exe = FindOnPath(program);
            if (exe is null || exe.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || exe.Contains("windowsapps", StringComparison.OrdinalIgnoreCase))
                continue;

            var folder = Directory.GetParent(Path.GetFullPath(exe));
            if (folder is null)
                continue;

            var whole = folder.Name.ToLowerInvariant() is "bin" or "cmd" or "scripts"
                        && !IsWithin(folder.FullName, profile);
            var candidates = whole && folder.Parent is not null
                ? new[] { folder.FullName, folder.Parent.FullName }
                : new[] { folder.FullName };

            foreach (var candidate in candidates)
            {
                if (Directory.GetParent(candidate) is not null && !found.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    found.Add(candidate);
            }
        }
        return found;
    }

    public static List<string> FixedDrives()
    {
        EnsureWindows();
        var mask = GetLogicalDrives();
        var drives = new List<string>();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
                continue;
            var root = $"{(char)('A' + i)}:\\";
            if (GetDriveTypeW(root) == 3) // DRIVE_FIXED
                drives.Add(root);
        }
        return drives;
    }

    public static List<string> Setup(string stateDir, bool undo = false)
    {
        var cap = CapabilitySid();
        var done = new List<string>();
        var users = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + @"\Users";

        foreach (var folder in FixedDrives().Append(users))
        {
            if (!HasAcls(folder))
            {
                done.Add($"skipped {folder}: its file system (FAT32, exFAT) has no permissions, and the sandbox cannot open it");
                continue;
            }
            try
            {
                SetFolderAce(folder, cap, undo ? null : ListRights);
                done.Add($"{(undo ? "unlisted" : "list")}: {folder}");
            }
            catch (SandboxException ex)
            {
                done.Add($"FAILED {folder}: {ex.Message}");
            }
        }

        foreach (var folder in ToolFolders())
        {
            try
            {
                if (undo) Icacls(folder, "/remove:g", $"*{cap}");
                else Icacls(folder, "/grant", $"*{cap}:{ReadRights}");
                done.Add($"{(undo ? "unread" : "read")}: {folder}");
            }
            catch (SandboxException ex)
            {
                done.Add($"FAILED {folder}: {ex.Message}");
            }
        }

        _ = stateDir;
        return done;
    }

    public static string ProtectEnvironmentKey(bool undo, string stateDir)
    {
        EnsureWindows();
        const string keyLabel = @"HKCU:\Environment";
        var saved = Path.Combine(stateDir, "hkcu-environment.sddl");

        if (!undo && EnvironmentSecrets().Count == 0 && !File.Exists(saved))
            return $"{keyLabel}: no secret-looking variables, left readable (PowerShell needs it)";

        if (undo && !File.Exists(saved))
            return $"{keyLabel}: nothing to restore";

        Directory.CreateDirectory(stateDir);
        const uint readControlWriteDac = 0x00020000 | 0x00040000;
        var openErr = RegOpenKeyExW(HKEY_CURRENT_USER, "Environment", 0, readControlWriteDac, out var hKey);
        if (openErr != 0)
            return $"FAILED {keyLabel}: RegOpenKeyExW failed (Windows error {openErr})";

        try
        {
            if (undo)
            {
                var restoreSddl = File.ReadAllText(saved, Encoding.UTF8).Trim();
                var sd = SddlToDescriptor(restoreSddl);
                try
                {
                    var setErr = RegSetKeySecurity(hKey, 4, sd);
                    if (setErr != 0)
                        return $"FAILED {keyLabel}: RegSetKeySecurity failed (Windows error {setErr})";
                }
                finally
                {
                    LocalFree(sd);
                }
                File.Delete(saved);
                return $"{keyLabel}: AppContainer read restored";
            }
            else
            {
                var currentSddl = ReadRegistryDaclSddl(hKey);
                if (!File.Exists(saved))
                    File.WriteAllText(saved, currentSddl, Encoding.UTF8);

                var cleaned = Regex.Replace(
                    currentSddl,
                    @"\([^;()]*;[^;()]*;[^;()]*;[^;()]*;[^;()]*;(?:AC|S-1-15-[^)]*)\)",
                    "",
                    RegexOptions.IgnoreCase);

                var sd = SddlToDescriptor(cleaned);
                try
                {
                    var setErr = RegSetKeySecurity(hKey, 4, sd);
                    if (setErr != 0)
                        return $"FAILED {keyLabel}: RegSetKeySecurity failed (Windows error {setErr})";
                }
                finally
                {
                    LocalFree(sd);
                }
                return $"{keyLabel}: no longer readable by AppContainers";
            }
        }
        catch (Exception ex) when (ex is SandboxException or IOException or UnauthorizedAccessException)
        {
            return $"FAILED {keyLabel}: {ex.Message}";
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    public static bool HasAcls(string folder)
    {
        EnsureWindows();
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (string.IsNullOrEmpty(root))
            return false;
        return GetVolumeInformationW(root, null, 0, IntPtr.Zero, IntPtr.Zero, out var flags, null, 0) && (flags & 0x8u) != 0;
    }

    public static List<string> EnvironmentSecrets()
    {
        if (!OperatingSystem.IsWindows())
            return [];
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        if (key is null)
            return [];
        return key.GetValueNames().Where(n => SecretEnv.IsMatch(n)).ToList();
    }

    public static bool EnvironmentProtected()
    {
        EnsureWindows();
        var openErr = RegOpenKeyExW(HKEY_CURRENT_USER, "Environment", 0, 0x00020000, out var hKey);
        if (openErr == 2) // ERROR_FILE_NOT_FOUND: no user environment key
            return true;
        if (openErr != 0)
            throw new SandboxException($"RegOpenKeyExW failed (Windows error {openErr})");
        try
        {
            var sddl = ReadRegistryDaclSddl(hKey);
            return !Regex.IsMatch(sddl, @";;;(AC|S-1-15-[^)]*)\)", RegexOptions.IgnoreCase);
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    public static string FinalPath(string path)
    {
        EnsureWindows();
        var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            ThrowLastError($"cannot open {path}");
        try
        {
            var buffer = new char[32768];
            var len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (len == 0)
                ThrowLastError("GetFinalPathNameByHandleW");
            var real = new string(buffer, 0, (int)len);
            if (real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || !Regex.IsMatch(real, @"^\\\\\?\\[A-Za-z]:\\"))
                throw new SandboxException($"{path} is not on a local drive");
            return real[4..];
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static List<string> SecretValues(IEnumerable<string>? extra = null)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v && SecretEnv.IsMatch(k))
                values.Add(v);
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey("Environment");
                if (key is not null)
                {
                    foreach (var name in key.GetValueNames())
                    {
                        if (SecretEnv.IsMatch(name) && key.GetValue(name) is string val)
                            values.Add(val);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        if (extra is not null)
        {
            foreach (var item in extra)
            {
                if (!string.IsNullOrEmpty(item))
                    values.Add(item);
            }
        }
        return values.Select(v => v.Trim()).Where(v => v.Length >= 8).Distinct().OrderByDescending(v => v.Length).ToList();
    }

    public static string Redact(string text, IReadOnlyList<string> secrets)
    {
        foreach (var secret in secrets)
            text = text.Replace(secret, "[secret removed]", StringComparison.Ordinal);
        return text;
    }

    public static bool SetupDone()
    {
        var root = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + @"\";
        try
        {
            var (_, output) = RunSimpleProcess("icacls", [root]);
            return output.Contains(CapabilitySid(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or SandboxException)
        {
            return false;
        }
    }

    public static void RevokeAll(string name, string stateDir)
    {
        IntPtr sid = IntPtr.Zero;
        try
        {
            (sid, var sidText) = ContainerSid(name);
            SyncGrants(name, sidText, new Dictionary<string, string>(), stateDir);
        }
        finally
        {
            if (sid != IntPtr.Zero) FreeSid(sid);
            DeleteContainer(name);
            var stateFile = Path.Combine(stateDir, $"{name}.json");
            try { if (File.Exists(stateFile)) File.Delete(stateFile); } catch (IOException) { }
        }
    }

    // ---- Running one command inside AppContainer + JobObject

    public static Dictionary<string, string> CleanEnv(string tempDir)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v && !SecretEnv.IsMatch(k))
                env[k] = v;
        }
        env["TEMP"] = tempDir;
        env["TMP"] = tempDir;
        env["NPM_CONFIG_CACHE"] = Path.Combine(tempDir, "npm-cache");
        env["PIP_CACHE_DIR"] = Path.Combine(tempDir, "pip-cache");
        env["NUGET_PACKAGES"] = Path.Combine(tempDir, "nuget");
        env["DOTNET_CLI_HOME"] = tempDir;
        env["PYTHONPYCACHEPREFIX"] = Path.Combine(tempDir, "pycache");
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["CI"] = "1";
        env["npm_config_yes"] = "true";
        env["GIT_CONFIG_GLOBAL"] = Path.Combine(tempDir, "gitconfig");
        return env;
    }

    public static string ShellCommand(string command, string shell)
    {
        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        if (string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase))
            return $"\"{root}\\System32\\cmd.exe\" /d /s /c \"{command}\"";

        var script = "$ProgressPreference = 'SilentlyContinue'\n$global:LASTEXITCODE = 0\n$Error.Clear()\n" +
                     $"try {{ & {{\n{command}\n}} *>&1 | Out-String -Stream -Width 250; $ok = $? }} catch {{ $_ | Out-String; $ok = $false }}\n" +
                     "if ($global:LASTEXITCODE) { exit $global:LASTEXITCODE } elseif (-not $ok -or $Error.Count) { exit 1 } else { exit 0 }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return $"\"{root}\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";
    }

    public static (int? ExitCode, string Output) Run(
        string name,
        string command,
        string cwd,
        string tempDir,
        string shell = "powershell",
        bool network = false,
        double timeoutSeconds = 120.0,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        Directory.CreateDirectory(tempDir);

        var (containerSidPtr, _) = ContainerSid(name);
        var wantedCaps = new List<string> { CapabilitySid() };
        if (network)
            wantedCaps.AddRange(NetworkCapabilities);

        var capSidPointers = new List<IntPtr>();
        var capsMem = IntPtr.Zero;
        var attrList = IntPtr.Zero;
        var envBlock = IntPtr.Zero;
        var handlesMem = IntPtr.Zero;
        var secMem = IntPtr.Zero;
        var readPipe = IntPtr.Zero;
        var writePipe = IntPtr.Zero;
        var nullIn = IntPtr.Zero;
        var job = IntPtr.Zero;
        var procInfo = new PROCESS_INFORMATION();

        try
        {
            capsMem = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>() * wantedCaps.Count);
            for (var i = 0; i < wantedCaps.Count; i++)
            {
                if (!ConvertStringSidToSidW(wantedCaps[i], out var capSid))
                    ThrowLastError("ConvertStringSidToSidW");
                capSidPointers.Add(capSid);
                var item = new SID_AND_ATTRIBUTES { Sid = capSid, Attributes = 0x4 }; // SE_GROUP_ENABLED
                Marshal.StructureToPtr(item, IntPtr.Add(capsMem, i * Marshal.SizeOf<SID_AND_ATTRIBUTES>()), false);
            }

            var secCaps = new SECURITY_CAPABILITIES
            {
                AppContainerSid = containerSidPtr,
                Capabilities = capsMem,
                CapabilityCount = (uint)wantedCaps.Count,
                Reserved = 0,
            };
            secMem = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            Marshal.StructureToPtr(secCaps, secMem, false);

            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
            if (!CreatePipe(out readPipe, out writePipe, ref sa, 0))
                ThrowLastError("CreatePipe");
            if (!SetHandleInformation(readPipe, 1, 0)) // HANDLE_FLAG_INHERIT = 1 -> 0
                ThrowLastError("SetHandleInformation");

            nullIn = CreateFileW("NUL", 0x80000000u, 3, ref sa, 3, 0x80, IntPtr.Zero); // GENERIC_READ, SHARE R|W, OPEN_EXISTING
            if (nullIn == IntPtr.Zero || nullIn == new IntPtr(-1))
                ThrowLastError("CreateFileW(NUL)");

            var handleList = new[] { nullIn, writePipe };
            handlesMem = Marshal.AllocHGlobal(IntPtr.Size * handleList.Length);
            Marshal.Copy(handleList, 0, handlesMem, handleList.Length);

            var attrSize = UIntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attrSize);
            attrList = Marshal.AllocHGlobal((int)attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 2, 0, ref attrSize))
                ThrowLastError("InitializeProcThreadAttributeList");

            if (!UpdateProcThreadAttribute(attrList, 0, (UIntPtr)0x00020009, secMem, (UIntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                ThrowLastError("UpdateProcThreadAttribute(security capabilities)");

            if (!UpdateProcThreadAttribute(attrList, 0, (UIntPtr)0x00020002, handlesMem, (UIntPtr)(IntPtr.Size * handleList.Length), IntPtr.Zero, IntPtr.Zero))
                ThrowLastError("UpdateProcThreadAttribute(handle list)");

            var startup = new STARTUPINFOEXW
            {
                StartupInfo = new STARTUPINFOW
                {
                    cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>(),
                    dwFlags = 0x100, // STARTF_USESTDHANDLES
                    hStdInput = nullIn,
                    hStdOutput = writePipe,
                    hStdError = writePipe,
                },
                lpAttributeList = attrList,
            };

            var envText = string.Concat(CleanEnv(tempDir).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}\0")) + "\0";
            var envBytes = Encoding.Unicode.GetBytes(envText);
            envBlock = Marshal.AllocHGlobal(envBytes.Length);
            Marshal.Copy(envBytes, 0, envBlock, envBytes.Length);

            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                ThrowLastError("CreateJobObjectW");

            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = 0x2000 | 0x400; // KILL_ON_JOB_CLOSE | DIE_ON_UNHANDLED_EXCEPTION
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                ThrowLastError("SetInformationJobObject");

            const uint flags = 0x00080000 | 0x00000004 | 0x00000400 | 0x08000000; // EXTENDED_STARTUPINFO | SUSPENDED | UNICODE_ENV | NO_WINDOW
            var cmdLine = new StringBuilder(ShellCommand(command, shell));
            if (!CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, true, flags, envBlock, cwd, ref startup, out procInfo))
                ThrowLastError("CreateProcess in the AppContainer");

            if (!AssignProcessToJobObject(job, procInfo.hProcess))
                ThrowLastError("AssignProcessToJobObject");

            ResumeThread(procInfo.hThread);
            CloseHandle(writePipe);
            writePipe = IntPtr.Zero;

            var outputMs = new MemoryStream();
            var pipeToRead = readPipe;
            var reader = Task.Run(() =>
            {
                var buf = new byte[65536];
                while (ReadFile(pipeToRead, buf, (uint)buf.Length, out var bytesRead, IntPtr.Zero) && bytesRead > 0)
                    outputMs.Write(buf, 0, (int)bytesRead);
            });

            var sw = Stopwatch.StartNew();
            var finished = false;
            var timeoutMs = timeoutSeconds * 1000.0;
            while (!finished && sw.Elapsed.TotalMilliseconds < timeoutMs && !cancellationToken.IsCancellationRequested)
            {
                var remain = Math.Max(1, Math.Min(250, (int)(timeoutMs - sw.Elapsed.TotalMilliseconds)));
                finished = WaitForSingleObject(procInfo.hProcess, (uint)remain) == 0;
            }

            TerminateJobObject(job, 1);
            reader.Wait(5000);

            GetExitCodeProcess(procInfo.hProcess, out var exitCode);
            var output = Encoding.UTF8.GetString(outputMs.ToArray());
            if (output.Length > OutputLimit)
            {
                var headLen = OutputLimit / 3;
                var tailLen = 2 * OutputLimit / 3;
                output = $"{output[..headLen]}\n... {output.Length - OutputLimit} characters cut ...\n{output[^tailLen..]}";
            }
            return (finished ? (int?)exitCode : null, output);
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            if (procInfo.hThread != IntPtr.Zero) CloseHandle(procInfo.hThread);
            if (procInfo.hProcess != IntPtr.Zero) CloseHandle(procInfo.hProcess);
            if (job != IntPtr.Zero) CloseHandle(job);
            if (writePipe != IntPtr.Zero) CloseHandle(writePipe);
            if (readPipe != IntPtr.Zero) CloseHandle(readPipe);
            if (nullIn != IntPtr.Zero) CloseHandle(nullIn);
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            if (handlesMem != IntPtr.Zero) Marshal.FreeHGlobal(handlesMem);
            if (secMem != IntPtr.Zero) Marshal.FreeHGlobal(secMem);
            if (capsMem != IntPtr.Zero) Marshal.FreeHGlobal(capsMem);
            foreach (var capSid in capSidPointers)
                if (capSid != IntPtr.Zero) LocalFree(capSid);
            if (containerSidPtr != IntPtr.Zero)
                FreeSid(containerSidPtr);
        }
    }

    // ---- CLI entry point for elevated/non-elevated setup (replaces `python sandbox.py --setup ...`)

    public static int RunSetupCli(string[] args)
    {
        var setup = args.Contains("--setup", StringComparer.OrdinalIgnoreCase);
        var undoSetup = args.Contains("--undo-setup", StringComparer.OrdinalIgnoreCase);
        var protectEnv = args.Contains("--protect-environment", StringComparer.OrdinalIgnoreCase);
        var unprotectEnv = args.Contains("--unprotect-environment", StringComparer.OrdinalIgnoreCase);

        var logPath = ArgValue(args, "--log");
        var stateDir = ArgValue(args, "--state") ?? LauncherLogic.SandboxHome;

        List<string> lines;
        if (protectEnv || unprotectEnv)
            lines = [ProtectEnvironmentKey(unprotectEnv, stateDir)];
        else if (setup || undoSetup)
            lines = Setup(stateDir, undo: undoSetup);
        else
            lines = ["Usage: --sandbox-setup (--setup | --undo-setup | --protect-environment | --unprotect-environment) [--log <path>] [--state <dir>]"];

        var report = string.Join("\n", lines);
        if (!string.IsNullOrEmpty(logPath))
            File.WriteAllText(logPath, report, Encoding.UTF8);
        Console.WriteLine(report);
        return lines.Any(l => l.StartsWith("FAILED", StringComparison.Ordinal)) ? 1 : 0;
    }

    private static string? ArgValue(string[] args, string flag)
    {
        var idx = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
    }

    // ---- Internal utilities

    private static void Icacls(params string[] args)
    {
        var (code, output) = RunSimpleProcess("icacls", [.. args, "/Q", "/C"]);
        if (code != 0)
        {
            var tail = output.Trim();
            if (tail.Length > 400) tail = tail[^400..];
            throw new SandboxException($"icacls {string.Join(' ', args.Take(2))} failed: {tail}");
        }
    }

    private static (int Code, string Output) RunSimpleProcess(string file, string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new SandboxException($"Failed to start {file}");
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout + stderrTask.Result);
    }

    private static string? FindOnPath(string command)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleanDir = dir.Trim('"');
            if (cleanDir.Length == 0 || !Directory.Exists(cleanDir))
                continue;
            var direct = Path.Combine(cleanDir, command);
            if (File.Exists(direct))
                return direct;
            foreach (var ext in pathExt)
            {
                var candidate = Path.Combine(cleanDir, command + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static bool IsWithin(string inner, string outer)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inner));
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outer));
        return a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToLowerInvariant();

    private static IntPtr SddlToDescriptor(string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var sd, IntPtr.Zero))
            ThrowLastError("ConvertStringSecurityDescriptorToSecurityDescriptorW");
        return sd;
    }

    private static string ReadRegistryDaclSddl(IntPtr hKey)
    {
        uint needed = 0;
        var err = RegGetKeySecurity(hKey, 4, IntPtr.Zero, ref needed);
        if (err != 122 && err != 0) // ERROR_INSUFFICIENT_BUFFER = 122
            throw new SandboxException($"RegGetKeySecurity failed (Windows error {err})");
        var buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            err = RegGetKeySecurity(hKey, 4, buf, ref needed);
            if (err != 0)
                throw new SandboxException($"RegGetKeySecurity failed (Windows error {err})");
            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(buf, 1, 4, out var sddlPtr, IntPtr.Zero))
                ThrowLastError("ConvertSecurityDescriptorToStringSecurityDescriptorW");
            try
            {
                return Marshal.PtrToStringUni(sddlPtr) ?? throw new SandboxException("SD to SDDL returned null.");
            }
            finally
            {
                LocalFree(sddlPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void FreeSidArray(IntPtr arrayPtr, uint count)
    {
        if (arrayPtr == IntPtr.Zero) return;
        for (var i = 0; i < count; i++)
        {
            var sid = Marshal.ReadIntPtr(arrayPtr, i * IntPtr.Size);
            if (sid != IntPtr.Zero) LocalFree(sid);
        }
        LocalFree(arrayPtr);
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new SandboxException("The command sandbox needs Windows (AppContainer)");
    }

    private static void ThrowLastError(string what) =>
        throw new SandboxException($"{what} failed (Windows error {Marshal.GetLastWin32Error()})");

    // ---- Win32 P/Invoke

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW { public STARTUPINFOW StartupInfo; public IntPtr lpAttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernelbase.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeriveCapabilitySidsFromName(string capName, out IntPtr sidGroups, out uint sidGroupCount, out IntPtr capSids, out uint capSidCount);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string pszAppContainerName, string pszDisplayName, string pszDescription, IntPtr pCapabilities, uint dwCapabilityCount, out IntPtr ppSidAppContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string pszAppContainerName, out IntPtr ppsidAppContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string pszAppContainerName);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr Sid, out IntPtr StringSid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSidToSidW(string StringSid, out IntPtr Sid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(string lpFileName, uint RequestedInformation, IntPtr pSecurityDescriptor, uint nLength, ref uint lpnLengthNeeded);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurityW(string lpFileName, uint SecurityInformation, IntPtr pSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(IntPtr SecurityDescriptor, uint RequestedStringSDRevision, uint SecurityInformation, out IntPtr StringSecurityDescriptor, IntPtr StringSecurityDescriptorLen);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string StringSecurityDescriptor, uint StringSDRevision, out IntPtr SecurityDescriptor, IntPtr SecurityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(IntPtr pSecurityDescriptor, [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent, out IntPtr pDacl, [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(string pObjectName, int ObjectType, uint SecurityInfo, IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegGetKeySecurity(IntPtr hKey, uint SecurityInformation, IntPtr pSecurityDescriptor, ref uint lpcbSecurityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern int RegSetKeySecurity(IntPtr hKey, uint SecurityInformation, IntPtr pSecurityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string lpRootPathName, StringBuilder? lpVolumeNameBuffer, uint nVolumeNameSize, IntPtr lpVolumeSerialNumber, IntPtr lpMaximumComponentLength, out uint lpFileSystemFlags, StringBuilder? lpFileSystemNameBuffer, uint nFileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, ref SECURITY_ATTRIBUTES lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(IntPtr hFile, [Out] byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, uint dwAttributeCount, uint dwFlags, ref UIntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, UIntPtr Attribute, IntPtr lpValue, UIntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFOEXW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    // ---- SelfTest

    public static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        Check(ContainerName("chat: 123/abc") == "AgentOrchestrator.chat123abc", "ContainerName sanitize failed.");
        Check(ContainerName("!!!") == "AgentOrchestrator.default", "ContainerName empty fallback failed.");

        var cap = CapabilitySid();
        Check(cap.StartsWith("S-1-15-3-1024-", StringComparison.Ordinal), $"Unexpected CapabilitySid: {cap}");

        var secrets = SecretValues(["my-super-secret-value"]);
        Check(secrets.Contains("my-super-secret-value"), "SecretValues omitted extra secret.");
        Check(Redact("token=my-super-secret-value ok", secrets) == "token=[secret removed] ok", "Redact failed.");

        var env = CleanEnv(@"C:\Temp\ao-sandbox");
        Check(env["TEMP"] == @"C:\Temp\ao-sandbox" && !env.Keys.Any(k => SecretEnv.IsMatch(k)), "CleanEnv kept a secret or missed TEMP.");

        var ps = ShellCommand("Write-Output 'hi'", "powershell");
        var cmd = ShellCommand("echo hi", "cmd");
        Check(ps.Contains("-EncodedCommand ", StringComparison.Ordinal) && cmd.Contains("cmd.exe\" /d /s /c", StringComparison.Ordinal), "ShellCommand format failed.");

        var area = Path.Combine(Path.GetTempPath(), $"ao-sandbox-selftest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(area);
        try
        {
            var dotgit = Path.Combine(area, ".git");
            Directory.CreateDirectory(Path.Combine(dotgit, "hooks"));
            File.WriteAllText(Path.Combine(dotgit, "hooks", "post-checkout"), "#!/bin/sh\necho pwn");
            Check(RiskyGit(dotgit).Contains("post-checkout", StringComparison.Ordinal), "RiskyGit missed hook.");

            var real = FinalPath(area);
            Check(Directory.Exists(real) && !real.StartsWith(@"\\?\", StringComparison.Ordinal), $"FinalPath failed: {real}");
            Check(FixedDrives().Count > 0, "FixedDrives returned empty.");
            _ = EnvironmentProtected();
        }
        finally
        {
            try { Directory.Delete(area, true); } catch (IOException) { }
        }
    }
}
