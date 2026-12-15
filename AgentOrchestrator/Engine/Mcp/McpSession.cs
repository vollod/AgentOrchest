using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AgentOrchestrator.Engine.Mcp;

public sealed record McpToolInfo(
    string ServerId,
    string OriginalName,
    string ExposedName,
    string Description,
    JsonObject InputSchema);

public static class McpSchemaHelper
{
    private static readonly Regex UnsafeChars = new(@"[^a-zA-Z0-9_-]", RegexOptions.Compiled);

    public static string SanitizeExposedName(string serverId, string toolName, ISet<string> usedNames)
    {
        var srvPart = UnsafeChars.Replace(serverId.Trim(), "_").Trim('_');
        var toolPart = UnsafeChars.Replace(toolName.Trim(), "_").Trim('_');
        if (string.IsNullOrEmpty(srvPart)) srvPart = "srv";
        if (string.IsNullOrEmpty(toolPart)) toolPart = "tool";

        var baseName = $"mcp_{srvPart}_{toolPart}";
        if (baseName.Length > 64)
            baseName = baseName[..64];

        var candidate = baseName;
        var suffix = 2;
        while (usedNames.Contains(candidate))
        {
            var tag = $"_{suffix++}";
            var head = baseName.Length + tag.Length > 64 ? baseName[..(64 - tag.Length)] : baseName;
            candidate = head + tag;
        }
        usedNames.Add(candidate);
        return candidate;
    }

    // Preserves MCP server's full JSON Schema faithfully (arrays, anyOf/oneOf, nested objects, enums)
    // without passing through ToolSchema.FunctionTool (which forcibly injects additionalProperties: false).
    public static JsonObject ToOpenAiTool(McpToolInfo tool)
    {
        var schema = tool.InputSchema.DeepClone().AsObject();
        if (schema["type"] is null && schema["anyOf"] is null && schema["oneOf"] is null)
            schema["type"] = "object";
        if (schema["type"]?.ToString() == "object" && schema["properties"] is null)
            schema["properties"] = new JsonObject();

        var desc = string.IsNullOrWhiteSpace(tool.Description)
            ? $"MCP tool '{tool.OriginalName}' from server '{tool.ServerId}'."
            : $"[MCP: {tool.ServerId}] {tool.Description}";

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = tool.ExposedName,
                ["description"] = desc,
                ["parameters"] = schema,
            },
        };
    }
}

internal sealed class McpSession : IAsyncDisposable
{
    private const string ProtocolVersion = "2024-11-05";

    private readonly string _serverId;
    private readonly McpServerConfig _config;
    private readonly IMcpTransport _transport;

    public IReadOnlyList<McpToolInfo> Tools { get; private set; } = [];
    public string ServerTitle { get; private set; }
    public event Action<string>? Disconnected;

    public McpSession(string serverId, McpServerConfig config, Action<string>? log = null)
    {
        _serverId = serverId;
        _config = config;
        ServerTitle = serverId;
        _transport = config.IsHttp
            ? new HttpMcpTransport(serverId, config, log)
            : new StdioMcpTransport(serverId, config, log);
        _transport.Disconnected += reason => Disconnected?.Invoke(reason);
    }

    public async Task ConnectAndDiscoverAsync(CancellationToken ct)
    {
        await _transport.ConnectAsync(ct).ConfigureAwait(false);

        var initParams = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject(),
            },
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "AgentOrchestrator",
                ["version"] = "1.0.0",
            },
        };

        var initResult = await _transport.SendRequestAsync("initialize", initParams, ct).ConfigureAwait(false);
        if (initResult["serverInfo"]?["name"]?.ToString() is { Length: > 0 } sname)
            ServerTitle = sname;

        await _transport.SendNotificationAsync("notifications/initialized", new JsonObject(), ct).ConfigureAwait(false);
        await RefreshToolsAsync(ct).ConfigureAwait(false);
    }

    public async Task RefreshToolsAsync(CancellationToken ct)
    {
        var discovered = new List<(string Name, string Description, JsonObject Schema)>();
        string? cursor = null;

        for (var page = 0; page < 50; page++)
        {
            JsonObject? listParams = cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor };
            JsonObject listResult;
            try
            {
                listResult = await _transport.SendRequestAsync("tools/list", listParams, ct).ConfigureAwait(false);
            }
            catch (McpRpcException ex) when (ex.Code is -32601 or -32602)
            {
                // Method not found: server does not expose tools.
                break;
            }

            if (listResult["tools"] is JsonArray toolsArr)
            {
                foreach (var item in toolsArr.OfType<JsonObject>())
                {
                    var name = item["name"]?.ToString()?.Trim() ?? "";
                    if (string.IsNullOrEmpty(name))
                        continue;
                    var desc = item["description"]?.ToString() ?? "";
                    var schema = item["inputSchema"] as JsonObject ?? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(),
                    };
                    discovered.Add((name, desc, schema.DeepClone().AsObject()));
                }
            }

            cursor = listResult["nextCursor"]?.ToString();
            if (string.IsNullOrEmpty(cursor))
                break;
        }

        var localUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Tools = discovered
            .Select(t => new McpToolInfo(
                _serverId,
                t.Name,
                McpSchemaHelper.SanitizeExposedName(_serverId, t.Name, localUsed),
                t.Description,
                t.Schema))
            .ToList();
    }

    public async Task<ToolResult> CallToolAsync(string originalToolName, JsonObject args, CancellationToken ct)
    {
        var callParams = new JsonObject
        {
            ["name"] = originalToolName,
            ["arguments"] = args.DeepClone().AsObject(),
        };

        var result = await _transport.SendRequestAsync("tools/call", callParams, ct).ConfigureAwait(false);
        var isError = result["isError"] is JsonValue ev && ev.TryGetValue<bool>(out var errFlag) && errFlag;
        var textParts = new List<string>();
        var images = new List<string>();

        if (result["content"] is JsonArray contentArr)
        {
            foreach (var item in contentArr.OfType<JsonObject>())
            {
                var kind = item["type"]?.ToString() ?? "";
                switch (kind)
                {
                    case "text":
                        var txt = item["text"]?.ToString() ?? "";
                        if (txt.Length > 0)
                            textParts.Add(txt);
                        break;
                    case "image":
                        var data = item["data"]?.ToString() ?? "";
                        var mime = item["mimeType"]?.ToString() ?? "image/png";
                        if (data.Length > 0)
                        {
                            images.Add(data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                                ? data
                                : $"data:{mime};base64,{data}");
                            textParts.Add($"[image attached ({mime})]");
                        }
                        break;
                    case "resource":
                        if (item["resource"] is JsonObject resObj)
                        {
                            var uri = resObj["uri"]?.ToString() ?? "";
                            var rText = resObj["text"]?.ToString();
                            if (!string.IsNullOrEmpty(rText))
                                textParts.Add(string.IsNullOrEmpty(uri) ? rText : $"[{uri}]\n{rText}");
                            else if (!string.IsNullOrEmpty(uri))
                                textParts.Add($"[resource: {uri}]");
                        }
                        break;
                    case "resource_link":
                        var linkUri = item["uri"]?.ToString() ?? "";
                        var linkName = item["name"]?.ToString() ?? linkUri;
                        if (!string.IsNullOrEmpty(linkUri))
                            textParts.Add($"[{linkName}]({linkUri})");
                        break;
                    default:
                        textParts.Add(item.ToJsonString());
                        break;
                }
            }
        }
        else if (result["structuredContent"] is { } structured)
        {
            textParts.Add(structured.ToJsonString());
        }

        var combined = string.Join("\n\n", textParts);
        if (isError)
            combined = string.IsNullOrEmpty(combined)
                ? $"[MCP tool '{originalToolName}' returned an error]"
                : $"[MCP error] {combined}";
        else if (string.IsNullOrEmpty(combined) && images.Count == 0)
            combined = "OK (no output)";

        return new ToolResult(combined, images);
    }

    public IReadOnlyList<string> RecentErrors => _transport.RecentErrors;

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
