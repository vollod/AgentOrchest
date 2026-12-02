using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentOrchestrator;

/// <summary>
/// Built-in MCP stdio server for image generation (native C# port of mcp/ao_images.py).
/// Launched via `Agent Orchestrator.exe --mcp-images`.
/// </summary>
internal static class McpImages
{
    private const int SendLimit = 900_000;

    private static string OutputDir =>
        Environment.GetEnvironmentVariable("AO_IMAGES_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Agent Orchestrator");

    private static readonly JsonObject ToolsResponse = JsonNode.Parse("""
        {
          "tools": [
            {
              "name": "generate_image",
              "description": "Generate pictures on this PC with Agent Orchestrator's local image model and show them. Write a detailed visual prompt. Takes from seconds to a few minutes.",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "prompt": { "type": "string", "description": "What to draw: subject, style, lighting, composition." },
                  "negative_prompt": { "type": "string", "description": "What to keep out of the picture." },
                  "size": { "type": "string", "description": "WIDTHxHEIGHT, each 64-4096, e.g. 1024x1024 or 832x1216." },
                  "n": { "type": "integer", "minimum": 1, "maximum": 4, "description": "How many pictures (default 1)." },
                  "steps": { "type": "integer", "minimum": 1, "maximum": 150 },
                  "cfg_scale": { "type": "number", "minimum": 0, "maximum": 30 },
                  "seed": { "type": "integer", "description": "Fixed seed to repeat a picture; omit for a random one." },
                  "model": { "type": "string", "description": "An image model id from list_image_models; omit for AO's default." }
                },
                "required": ["prompt"]
              }
            },
            {
              "name": "list_image_models",
              "description": "List the image models Agent Orchestrator can generate with (ids for generate_image's model).",
              "inputSchema": { "type": "object", "properties": {} }
            }
          ]
        }
        """)!.AsObject();

    public static async Task<int> RunStdioAsync()
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        while (await Console.In.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonObject? answer;
            try
            {
                var message = JsonNode.Parse(line)?.AsObject()
                    ?? throw new JsonException("Expected JSON object.");
                answer = await HandleAsync(message, http);
            }
            catch (JsonException)
            {
                answer = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "parse error" }
                };
            }

            if (answer is not null)
            {
                await Console.Out.WriteLineAsync(answer.ToJsonString());
                await Console.Out.FlushAsync();
            }
        }
        return 0;
    }

    internal static async Task<JsonObject?> HandleAsync(JsonObject message, HttpClient http)
    {
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];
        if (id is null) // notification
            return null;

        JsonNode result;
        if (method == "initialize")
        {
            var proto = message["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
            result = new JsonObject
            {
                ["protocolVersion"] = proto,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "agent-orchestrator-images", ["version"] = "1.0.0" }
            };
        }
        else if (method == "ping")
        {
            result = new JsonObject();
        }
        else if (method == "tools/list")
        {
            result = ToolsResponse.DeepClone();
        }
        else if (method == "tools/call")
        {
            var paramsObj = message["params"]?.AsObject() ?? new JsonObject();
            var name = paramsObj["name"]?.GetValue<string>();
            var args = paramsObj["arguments"]?.AsObject() ?? new JsonObject();
            try
            {
                if (name == "generate_image")
                {
                    result = new JsonObject { ["content"] = await GenerateAsync(args, http) };
                }
                else if (name == "list_image_models")
                {
                    result = new JsonObject { ["content"] = await ListModelsAsync(http) };
                }
                else
                {
                    return Error(id, -32602, $"unknown tool '{name}'");
                }
            }
            catch (Exception ex)
            {
                result = new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = $"Image generation failed: {ex.Message}" }
                    },
                    ["isError"] = true
                };
            }
        }
        else
        {
            return Error(id, -32601, $"method not found: {method}");
        }

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result
        };
    }

    private static JsonObject Error(JsonNode id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static string RequireApiKey()
    {
        var key = ApiKeys.Get(LocalApi.KeyName);
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("AO has no local API key yet: turn on Settings > Connections > Local API for my apps");
        return key;
    }

    private static string BaseUrl()
    {
        var settings = AppSettings.Load();
        if (!settings.LocalApi)
            throw new InvalidOperationException("AO's local API is off: turn on Settings > Connections > Local API for my apps");
        var port = settings.LocalApiPort > 0 ? settings.LocalApiPort : LocalApi.DefaultPort;
        return $"http://127.0.0.1:{port}";
    }

    private static async Task<JsonObject> CallAsync(HttpClient http, HttpMethod method, string path, JsonObject? body, TimeSpan timeout)
    {
        var url = BaseUrl() + path;
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RequireApiKey());
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var cts = new CancellationTokenSource(timeout);
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, cts.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"AO is not reachable at {BaseUrl()} (is Agent Orchestrator running?): {ex.Message}", ex);
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                string detail;
                try
                {
                    detail = JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>() ?? resp.ReasonPhrase ?? "error";
                }
                catch (JsonException)
                {
                    detail = resp.ReasonPhrase ?? "error";
                }
                throw new InvalidOperationException($"AO answered {(int)resp.StatusCode}: {detail}");
            }
            return JsonNode.Parse(text)?.AsObject() ?? throw new InvalidOperationException("AO returned invalid JSON");
        }
    }

    private static async Task<JsonArray> GenerateAsync(JsonObject args, HttpClient http)
    {
        var prompt = (args["prompt"]?.GetValue<string>() ?? "").Trim();
        if (prompt.Length == 0)
            throw new InvalidOperationException("the prompt is empty");

        var body = new JsonObject
        {
            ["prompt"] = prompt,
            ["response_format"] = "b64_json"
        };
        foreach (var name in new[] { "negative_prompt", "size", "n", "steps", "cfg_scale", "seed", "model" })
        {
            if (args[name] is { } node)
            {
                if (node is JsonValue val && val.TryGetValue<string>(out var s) && s.Length == 0)
                    continue;
                body[name] = node.DeepClone();
            }
        }

        var started = DateTime.UtcNow;
        var reply = await CallAsync(http, HttpMethod.Post, "/v1/images/generations", body, TimeSpan.FromMinutes(30));

        Directory.CreateDirectory(OutputDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var content = new JsonArray();
        var saved = new List<string>();
        var items = reply["data"]?.AsArray() ?? [];

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i]?.AsObject();
            var b64 = item?["b64_json"]?.GetValue<string>();
            if (string.IsNullOrEmpty(b64))
                continue;

            var png = Convert.FromBase64String(b64);
            var outPath = Path.Combine(OutputDir, $"{stamp}-{i + 1}.png");
            await File.WriteAllBytesAsync(outPath, png);
            var seed = item?["seed"]?.ToJsonString() ?? "null";
            saved.Add($"{outPath} (seed {seed})");

            var (data, mime) = ForClaude(png);
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = data,
                ["mimeType"] = mime
            });
        }

        if (content.Count == 0)
            throw new InvalidOperationException("AO returned no picture");

        var elapsed = (DateTime.UtcNow - started).TotalSeconds;
        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = $"Made {content.Count} picture(s) in {elapsed:0} s. Saved: {string.Join("; ", saved)}"
        });
        return content;
    }

    private static async Task<JsonArray> ListModelsAsync(HttpClient http)
    {
        var reply = await CallAsync(http, HttpMethod.Get, "/v1/models", null, TimeSpan.FromSeconds(60));
        var models = new JsonArray();
        foreach (var node in reply["data"]?.AsArray() ?? [])
        {
            if (node?["kind"]?.GetValue<string>() == "image")
            {
                models.Add(new JsonObject
                {
                    ["id"] = node["id"]?.DeepClone(),
                    ["name"] = node["name"]?.DeepClone()
                });
            }
        }
        var text = models.Count > 0
            ? models.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            : "AO has no image models.";
        return [new JsonObject { ["type"] = "text", ["text"] = text }];
    }

    internal static (string Base64, string MimeType) ForClaude(byte[] png)
    {
        if (png.Length <= SendLimit)
            return (Convert.ToBase64String(png), "image/png");

        using var input = new MemoryStream(png);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];

        var maxDim = Math.Max(frame.PixelWidth, frame.PixelHeight);
        if (maxDim > 1536)
        {
            var scale = 1536.0 / maxDim;
            frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }

        byte[] encoded = [];
        foreach (var quality in new[] { 90, 80, 70, 60 })
        {
            using var ms = new MemoryStream();
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(frame));
            encoder.Save(ms);
            encoded = ms.ToArray();
            if (encoded.Length <= SendLimit)
                break;
        }
        return (Convert.ToBase64String(encoded), "image/jpeg");
    }

    public static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        using var http = new HttpClient();
        var init = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(init?["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "agent-orchestrator-images", "MCP initialize failed.");

        var ping = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"ping"}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(ping?["result"] is JsonObject, "MCP ping failed.");

        var list = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(list?["result"]?["tools"]?.AsArray().Count == 2, "MCP tools/list failed.");

        var unknown = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"nope"}}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(unknown?["error"]?["code"]?.GetValue<int>() == -32602, "MCP unknown tool error code failed.");

        var missing = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":5,"method":"other"}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(missing?["error"]?["code"]?.GetValue<int>() == -32601, "MCP missing method error code failed.");

        var notif = HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")!.AsObject(), http).GetAwaiter().GetResult();
        Check(notif is null, "MCP notification returned response.");
    }
}
