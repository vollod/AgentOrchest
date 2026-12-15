using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentOrchestrator.Engine.Mcp;

public sealed class McpServerConfig
{
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("args")]
    public List<string>? Args { get; set; }

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public bool IsHttp => !string.IsNullOrWhiteSpace(Url);

    [JsonIgnore]
    public bool IsStdio => !IsHttp && !string.IsNullOrWhiteSpace(Command);

    [JsonIgnore]
    public string TransportLabel
    {
        get
        {
            if (IsHttp)
                return string.Equals(Type, "sse", StringComparison.OrdinalIgnoreCase) ? "SSE" : "HTTP";
            return "stdio";
        }
    }

    public McpServerConfig Clone() => new()
    {
        Command = Command,
        Args = Args is null ? null : [.. Args],
        Env = Env is null ? null : new Dictionary<string, string>(Env, StringComparer.Ordinal),
        Url = Url,
        Headers = Headers is null ? null : new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
        Disabled = Disabled,
        Type = Type,
        Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra, StringComparer.Ordinal),
    };
}

public sealed class McpConfigFile
{
    [JsonPropertyName("mcpServers")]
    public Dictionary<string, McpServerConfig> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public static class McpConfigStore
{
    private static readonly object FileLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string ConfigPath => Path.Combine(AppSettings.DataRoot, "mcp.json");

    public static string LmStudioConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "mcp.json");

    public static string EmptyJsonTemplate => "{\n  \"mcpServers\": {}\n}\n";

    public static McpConfigFile Load(string? path = null)
    {
        var target = path ?? ConfigPath;
        lock (FileLock)
        {
            if (!File.Exists(target))
                return new McpConfigFile();
            try
            {
                var raw = File.ReadAllText(target, Encoding.UTF8);
                if (TryParseJson(raw, out var parsed, out _) && parsed is not null)
                    return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
            return new McpConfigFile();
        }
    }

    public static string ReadRawJson(string? path = null)
    {
        var target = path ?? ConfigPath;
        lock (FileLock)
        {
            if (!File.Exists(target))
                return EmptyJsonTemplate;
            try
            {
                var raw = File.ReadAllText(target, Encoding.UTF8);
                return string.IsNullOrWhiteSpace(raw) ? EmptyJsonTemplate : raw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return EmptyJsonTemplate;
            }
        }
    }

    public static string Format(McpConfigFile config)
    {
        Normalize(config);
        return JsonSerializer.Serialize(config, JsonOptions) + "\n";
    }

    public static void SaveAtomic(McpConfigFile config, string? path = null)
    {
        Normalize(config);
        var target = path ?? ConfigPath;
        var json = JsonSerializer.Serialize(config, JsonOptions) + "\n";
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(target));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir ?? Path.GetTempPath(), $"{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, target, overwrite: true);
        }
    }

    public static bool TrySaveRawJson(string rawJson, out McpConfigFile? parsed, out string? error, string? path = null)
    {
        if (!TryParseJson(rawJson, out parsed, out error) || parsed is null)
            return false;
        SaveAtomic(parsed, path);
        return true;
    }

    public static bool TryParseJson(string json, out McpConfigFile? parsed, out string? error, bool skipInvalidServers = false)
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "mcp.json cannot be empty.";
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }

        if (root is not JsonObject rootObj)
        {
            error = "Root value of mcp.json must be a JSON object with \"mcpServers\".";
            return false;
        }

        if (rootObj["mcpServers"] is { } serversNode && serversNode is not JsonObject)
        {
            error = "\"mcpServers\" must be a JSON object mapping server IDs to definitions.";
            return false;
        }

        try
        {
            parsed = JsonSerializer.Deserialize<McpConfigFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"Invalid MCP configuration: {ex.Message}";
            return false;
        }

        if (parsed is null)
        {
            error = "Could not deserialize mcp.json.";
            return false;
        }

        Normalize(parsed);

        if (!skipInvalidServers)
        {
            foreach (var (id, server) in parsed.McpServers)
            {
                if (!TryValidateServer(id, server, out error))
                {
                    parsed = null;
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryValidateServer(string id, McpServerConfig? server, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "MCP server name cannot be blank.";
            return false;
        }
        if (server is null)
        {
            error = $"Server '{id}' configuration cannot be null.";
            return false;
        }
        if (server.IsHttp)
        {
            if (!Uri.TryCreate(server.Url!.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                error = $"Server '{id}' has invalid HTTP/SSE url '{server.Url}'.";
                return false;
            }
            return true;
        }
        if (string.IsNullOrWhiteSpace(server.Command))
        {
            error = $"Server '{id}' must specify either \"command\" (stdio) or \"url\" (http/sse).";
            return false;
        }
        return true;
    }

    public static McpConfigFile ImportFromLmStudio(out int added, out int updated, out int skipped,
        string? sourcePath = null, string? targetPath = null)
    {
        added = 0;
        updated = 0;
        skipped = 0;

        var src = sourcePath ?? LmStudioConfigPath;
        if (!File.Exists(src))
            throw new FileNotFoundException($"LM Studio mcp.json was not found at {src}", src);

        var raw = File.ReadAllText(src, Encoding.UTF8);
        if (!TryParseJson(raw, out var incoming, out var error, skipInvalidServers: true) || incoming is null)
            throw new InvalidDataException($"Could not parse LM Studio mcp.json: {error}");

        var current = Load(targetPath);
        foreach (var (id, srv) in incoming.McpServers)
        {
            if (!TryValidateServer(id, srv, out _) || (!srv.IsHttp && !srv.IsStdio))
            {
                skipped++;
                continue;
            }
            if (current.McpServers.ContainsKey(id))
                updated++;
            else
                added++;
            current.McpServers[id] = srv.Clone();
        }

        SaveAtomic(current, targetPath);
        return current;
    }

    private static void Normalize(McpConfigFile config)
    {
        var map = new Dictionary<string, McpServerConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in config.McpServers)
        {
            if (value is null)
                continue;
            map[key.Trim()] = value;
        }
        config.McpServers = map;
    }
}
