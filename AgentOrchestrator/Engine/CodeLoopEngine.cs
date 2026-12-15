using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator.Engine;

public sealed class TurnInteractionBridge
{
    private readonly object _lock = new();
    private readonly List<(string Key, EngineMessage Message)> _pendingSteers = [];

    private CancellationTokenSource _cmdCts = new();
    public CancellationTokenSource CommandStopCts => _cmdCts;
    public string? LivePermissions { get; set; }
    public List<EngineMessage> Steered { get; } = [];
    public string PictureReply { get; set; } = "";
    public Func<string, JsonObject, CancellationToken, Task<JsonObject?>>? LauncherCallAsync { get; set; }

    public CancellationToken BeginCommandStop(CancellationToken turnCt)
    {
        lock (_lock)
        {
            _cmdCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt);
            return _cmdCts.Token;
        }
    }

    public void CancelCommand()
    {
        CancellationTokenSource cts;
        lock (_lock)
            cts = _cmdCts;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task<JsonObject?> CallLauncherAsync(string eventName, JsonObject payload, CancellationToken ct = default)
    {
        if (LauncherCallAsync is null)
            return null;
        return await LauncherCallAsync(eventName, payload, ct).ConfigureAwait(false);
    }

    public async Task<bool> AskUserAsync(string kind, string detail, string reason, string key = "", CancellationToken ct = default)
    {
        var answer = await CallLauncherAsync("approval", new JsonObject
        {
            ["kind"] = kind,
            ["detail"] = detail,
            ["reason"] = reason.Trim(),
            ["key"] = key,
        }, ct).ConfigureAwait(false);
        return answer is not null
               && answer["allow"] is JsonValue v
               && v.TryGetValue<bool>(out var allow)
               && allow;
    }

    public void EnqueueSteer(string key, string text, IReadOnlyList<string>? imagePaths = null, bool blind = false, IWorkflowSink? sink = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (imagePaths is { Count: > 0 } && blind)
            return;
        List<string>? urls = null;
        if (imagePaths is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var p in imagePaths)
                arr.Add(p);
            var resolved = ImageAndExtras.ImageUrls(arr, msg => sink?.Log(msg));
            if (resolved.Count > 0)
                urls = resolved;
        }
        var msg = new EngineMessage { Role = "user", Content = text, Images = urls };
        lock (_lock)
            _pendingSteers.Add((key, msg));
    }

    public List<(string Key, EngineMessage Message)> DrainSteers()
    {
        lock (_lock)
        {
            if (_pendingSteers.Count == 0)
                return [];
            var copy = _pendingSteers.ToList();
            _pendingSteers.Clear();
            return copy;
        }
    }
}

public static class TextToolCallRecovery
{
    public static List<ToolCallRecord> Extract(string text, IReadOnlySet<string>? allowedNames = null)
    {
        var calls = new List<ToolCallRecord>();
        if (string.IsNullOrEmpty(text))
            return calls;

        var pos = text.IndexOf('{');
        while (pos >= 0)
        {
            var scanned = JsonExtractor.ScanObject(text, pos);
            if (scanned is null)
            {
                pos = text.IndexOf('{', pos + 1);
                continue;
            }
            var (end, fixedJson) = scanned.Value;
            JsonObject? parsed = null;
            foreach (var candidate in new[] { text[pos..end], fixedJson })
            {
                try
                {
                    if (JsonNode.Parse(candidate) is JsonObject obj)
                    {
                        parsed = obj;
                        break;
                    }
                }
                catch (JsonException) { }
            }

            if (parsed is not null
                && parsed["name"] is JsonValue nv
                && nv.TryGetValue<string>(out var name)
                && (allowedNames is null || allowedNames.Contains(name))
                && parsed["arguments"] is JsonObject argsObj)
            {
                calls.Add(new ToolCallRecord
                {
                    Id = $"text{calls.Count}",
                    Function = new ToolCallFunction
                    {
                        Name = name,
                        Arguments = argsObj.ToJsonString()
                    }
                });
                pos = text.IndexOf('{', end);
            }
            else
            {
                pos = text.IndexOf('{', pos + 1);
            }
        }
        return calls;
    }

    public static bool HasValidObjectArguments(string? raw)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public static class BrowserAndComputerTools
{
    public static readonly string[] BrowserInput = ["click", "move", "drag", "scroll", "type", "key"];
    public static readonly string[] BrowserButtons = ["left", "right", "middle"];
    public static readonly string[] ComputerActions = ["apps", "open", "screenshot", "zoom", "click", "move", "drag", "scroll", "type", "key"];
    public const int ImageMaxCount = 20;

    private static readonly Regex HttpPrefixRegex = new(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FilePrefixRegex = new(@"^file:/{0,3}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ComputerAskedRegex = new(
        @"\bcomputer[- ]use\b|\buse (?:my|the) (?:computer|pc|desktop|mouse)\b|\bcomputer tool\b|" +
        @"\b(?:take over|control) (?:my|the) (?:computer|pc|desktop|mouse|screen)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PictureNotePrefixRegex = new(@"\A\[Your last picture: .*?\]\n\n", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> ImageStyleTips = new(StringComparer.Ordinal)
    {
        ["z-image-turbo"] = "Z-Image Turbo: write natural-language sentences describing the subject, setting, lighting, camera and style; put any text to render in quotes. Describe what you want to see, not what to leave out.",
        ["flux3-klein"] = "FLUX: write natural-language sentences describing the subject, setting, lighting, camera and style; put any text to render in quotes. Describe what you want to see, not what to leave out.",
        ["flux2-klein-4b"] = "FLUX: write natural-language sentences describing the subject, setting, lighting, camera and style; put any text to render in quotes. Describe what you want to see, not what to leave out.",
        ["qwen-image-2.1-omni"] = "Qwen-Image: write natural-language sentences describing the subject, setting, lighting, camera and style; it renders text well, so put any text to render in quotes.",
        ["qwen-image-2.1"] = "Qwen-Image: write natural-language sentences describing the subject, setting, lighting, camera and style; it renders text well, so put any text to render in quotes.",
        ["moss-image-sft"] = "MOSS-Image: write natural-language sentences describing the subject, setting, lighting, camera and style.",
        ["sdxl"] = "SDXL: write comma-separated tags, most important first, with quality tags (masterpiece, best quality, highly detailed); it follows short phrases better than long sentences.",
    };

    private const string ImageGenericTip = "Describe the subject, setting, lighting, camera and style in clear, concrete words.";
    private const string ImageFailedNote = "No picture was made. Briefly explain the failure to the user.";

    public static JsonObject BrowserToolSchema { get; } = ToolSchema.FunctionTool(
        "browser",
        "Look at a page in the app's own browser, which the user sees beside the chat (it opens there): use it " +
        "before anything else to view a local HTML file or a web page, never Chrome, Edge or another browser through " +
        "run_command. action 'open' loads `url` (a file in the granted folders, e.g. index.html, or an http(s) address when " +
        "web search or utilities are on) and returns its title, script errors and text (main content first), in the shown tab " +
        "or, with new_tab, a new one; 'read' returns the shown page again (after it changed), or tab N's, which it then shows. " +
        "Long text is cut: read on with `offset` as the reply says, or jump to a part with `find` (e.g. find 'README'). " +
        "'screenshot' returns an image of what the shown tab (or tab N) shows, scrolled to `find` when given. 'zoom' returns " +
        "a box at up to 4x detail. 'tabs' lists open tabs. Mouse/keyboard actions: 'click', 'move', 'drag', 'scroll', 'type', 'key'.",
        new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("open", "read", "screenshot", "zoom", "tabs", "click", "move", "drag", "scroll", "type", "key")
            },
            ["url"] = new JsonObject { ["type"] = "string" },
            ["new_tab"] = new JsonObject { ["type"] = "boolean" },
            ["tab"] = new JsonObject { ["type"] = "integer", ["description"] = "a tab number from 'tabs'" },
            ["offset"] = new JsonObject { ["type"] = "integer" },
            ["find"] = new JsonObject { ["type"] = "string" },
            ["x"] = new JsonObject { ["type"] = "number" },
            ["y"] = new JsonObject { ["type"] = "number" },
            ["to_x"] = new JsonObject { ["type"] = "number" },
            ["to_y"] = new JsonObject { ["type"] = "number" },
            ["dx"] = new JsonObject { ["type"] = "number" },
            ["dy"] = new JsonObject { ["type"] = "number" },
            ["button"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("left", "right", "middle") },
            ["clicks"] = new JsonObject { ["type"] = "integer" },
            ["text"] = new JsonObject { ["type"] = "string" },
            ["keys"] = new JsonObject { ["type"] = "string" },
            ["shot"] = new JsonObject { ["type"] = "boolean" },
        },
        "action");

    public static JsonObject ComputerToolSchema(IReadOnlyList<string> apps)
    {
        var actions = new JsonArray();
        foreach (var a in ComputerActions)
            actions.Add(a);
        return ToolSchema.FunctionTool(
            "computer",
            $"Use a desktop application on the user's computer with the real mouse and keyboard, as the user would. " +
            $"Only these applications the user approved: {string.Join(", ", apps)}; and only one window per reply: the first you open. " +
            "action 'apps', 'open', 'screenshot', 'zoom', 'click', 'move', 'drag', 'scroll', 'type', 'key'.",
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = actions },
                ["app"] = new JsonObject { ["type"] = "string" },
                ["window"] = new JsonObject { ["type"] = "integer" },
                ["x"] = new JsonObject { ["type"] = "number" },
                ["y"] = new JsonObject { ["type"] = "number" },
                ["to_x"] = new JsonObject { ["type"] = "number" },
                ["to_y"] = new JsonObject { ["type"] = "number" },
                ["dx"] = new JsonObject { ["type"] = "number" },
                ["dy"] = new JsonObject { ["type"] = "number" },
                ["button"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("left", "right", "middle") },
                ["clicks"] = new JsonObject { ["type"] = "integer" },
                ["text"] = new JsonObject { ["type"] = "string" },
                ["keys"] = new JsonObject { ["type"] = "string" },
                ["shot"] = new JsonObject { ["type"] = "boolean" },
                ["element"] = new JsonObject { ["type"] = "integer" },
                ["steps"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
            },
            "action");
    }

    public static double FiniteDouble(string name, JsonNode? node)
    {
        if (node is not null && double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && double.IsFinite(val))
            return val;
        throw new WorkflowException($"{name} must be a finite number: pixels of the last screenshot");
    }

    public static JsonObject InputArgs(string action, bool vision, JsonObject args, bool findable = true)
    {
        var find = ToolSchema.Str(args, "find").Trim();
        var text = ToolSchema.Str(args, "text");
        var keys = ToolSchema.Str(args, "keys").Trim();
        var button = (ToolSchema.Str(args, "button", "left")).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(button)) button = "left";

        var hasX = args["x"] is not null;
        var hasY = args["y"] is not null;
        if (hasX ^ hasY)
            throw new WorkflowException("give both x and y");

        var hasPoint = hasX && hasY;
        if ((hasPoint || action == "drag") && !vision)
            throw new WorkflowException("this model's settings switch vision off, so x and y mean nothing; " +
                                        (findable ? "click by `find` text, or use the keyboard" : "use the keyboard"));

        var extra = new JsonObject();
        if (hasPoint)
        {
            extra["x"] = FiniteDouble("x", args["x"]);
            extra["y"] = FiniteDouble("y", args["y"]);
        }

        switch (action)
        {
            case "click":
                if (!hasPoint && !(find.Length > 0 && findable))
                    throw new WorkflowException("click needs x and y (pixels of the last screenshot)" + (findable ? " or `find` (a visible text to click)" : ""));
                if (!BrowserButtons.Contains(button))
                    throw new WorkflowException("button must be left, right or middle");
                var clicks = (int)FiniteDouble("clicks", args["clicks"] ?? JsonValue.Create(1));
                if (clicks < 1 || clicks > 3)
                    throw new WorkflowException("clicks must be 1, 2 or 3");
                extra["button"] = button;
                extra["clicks"] = clicks;
                if (find.Length > 0 && !hasPoint)
                    extra["find"] = find;
                break;
            case "move":
                if (!hasPoint)
                    throw new WorkflowException("move needs x and y (pixels of the last screenshot)");
                break;
            case "drag":
                if (!hasPoint)
                    throw new WorkflowException("drag needs x and y (pixels of the last screenshot)");
                if (args["to_x"] is null || args["to_y"] is null)
                    throw new WorkflowException("drag needs to_x and to_y: where to release");
                extra["to_x"] = FiniteDouble("to_x", args["to_x"]);
                extra["to_y"] = FiniteDouble("to_y", args["to_y"]);
                break;
            case "scroll":
                if (args["dx"] is null && args["dy"] is null)
                    throw new WorkflowException("scroll needs dy (down) and/or dx (right)");
                extra["dx"] = args["dx"] is not null ? FiniteDouble("dx", args["dx"]) : 0d;
                extra["dy"] = args["dy"] is not null ? FiniteDouble("dy", args["dy"]) : 0d;
                break;
            case "type":
                if (string.IsNullOrEmpty(text))
                    throw new WorkflowException("type needs text; click the field first");
                extra["text"] = text;
                break;
            case "key":
                if (string.IsNullOrEmpty(keys))
                    throw new WorkflowException("key needs keys, e.g. Enter or Ctrl+A");
                extra["keys"] = keys;
                break;
        }
        return extra;
    }

    public static ToolHandler CreateBrowserHandler(
        IReadOnlyList<FolderGrant> folders,
        JsonObject request,
        bool vision,
        TurnInteractionBridge bridge)
    {
        var webEnabled = ToolSchema.Bool(request, "search") || ToolSchema.Bool(request, "tools");

        return async (args, ct) =>
        {
            var action = ToolSchema.Str(args, "action", "open");
            var tab = ToolSchema.Int(args, "tab") ?? 0;

            if (BrowserInput.Contains(action))
            {
                var extra = InputArgs(action, vision, args, findable: true);
                var wantShot = ToolSchema.Bool(args, "shot", true) && vision;
                var payload = extra.DeepClone().AsObject();
                payload["action"] = action;
                payload["url"] = "";
                if (tab > 0)
                    payload["tab"] = (int)FiniteDouble("tab", JsonValue.Create(tab));
                payload["shot"] = wantShot;

                var ans = await bridge.CallLauncherAsync("browser", payload, ct).ConfigureAwait(false);
                if (ans is null)
                    return "ERROR: the in-app browser is only there when the app runs this turn";
                var res = ans["result"]?.ToString() ?? "";
                var img = ans["image"]?.ToString() ?? "";
                return wantShot && img.StartsWith("data:image/", StringComparison.Ordinal)
                    ? new ToolResult(res, [img])
                    : res;
            }

            if (action is not ("open" or "read" or "tabs" or "screenshot" or "zoom"))
                throw new WorkflowException("action must be 'open', 'read', 'screenshot', 'zoom', 'tabs', " + string.Join(", ", BrowserInput.Select(x => $"'{x}'")));
            if (action is "screenshot" or "zoom" && !vision)
                throw new WorkflowException("this model's settings switch vision off, so it cannot see a screenshot; use read");

            if (action == "zoom")
            {
                if (args["x"] is null || args["y"] is null || args["to_x"] is null || args["to_y"] is null)
                    throw new WorkflowException("zoom needs x, y (one corner) and to_x, to_y (the opposite corner): pixels of the last screenshot");
                var payload = new JsonObject
                {
                    ["action"] = "zoom",
                    ["url"] = "",
                    ["x"] = FiniteDouble("x", args["x"]),
                    ["y"] = FiniteDouble("y", args["y"]),
                    ["to_x"] = FiniteDouble("to_x", args["to_x"]),
                    ["to_y"] = FiniteDouble("to_y", args["to_y"]),
                };
                if (tab > 0)
                    payload["tab"] = (int)FiniteDouble("tab", JsonValue.Create(tab));
                var ans = await bridge.CallLauncherAsync("browser", payload, ct).ConfigureAwait(false);
                if (ans is null)
                    return "ERROR: the in-app browser is only there when the app runs this turn";
                var res = ans["result"]?.ToString() ?? "";
                var img = ans["image"]?.ToString() ?? "";
                return img.StartsWith("data:image/", StringComparison.Ordinal) ? new ToolResult(res, [img]) : res;
            }

            var target = "";
            if (action == "open")
            {
                var rawUrl = ToolSchema.Str(args, "url").Trim();
                if (string.IsNullOrEmpty(rawUrl))
                    throw new WorkflowException("open needs a url: a file in the granted folders or an http(s) address");
                if (HttpPrefixRegex.IsMatch(rawUrl))
                {
                    if (!webEnabled)
                        throw new WorkflowException("web addresses need web search or utilities switched on; local files work without");
                    target = rawUrl;
                }
                else
                {
                    var local = rawUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        ? Uri.UnescapeDataString(FilePrefixRegex.Replace(rawUrl, ""))
                        : rawUrl;
                    var path = CodeTools.CodePath(local, folders);
                    if (!File.Exists(path))
                        throw new WorkflowException($"No such file: {rawUrl}");
                    target = new Uri(path).AbsoluteUri;
                }
            }

            var find = ToolSchema.Str(args, "find").Trim();
            var reqPayload = new JsonObject { ["action"] = action, ["url"] = target };
            if (action == "open" && ToolSchema.Bool(args, "new_tab"))
                reqPayload["new_tab"] = true;
            else if (action is "read" or "screenshot" && tab > 0)
                reqPayload["tab"] = tab;
            if (action == "screenshot" && !string.IsNullOrEmpty(find))
                reqPayload["find"] = find;

            var answer = await bridge.CallLauncherAsync("browser", reqPayload, ct).ConfigureAwait(false);
            if (answer is null)
                return "ERROR: the in-app browser is only there when the app runs this turn";
            var result = answer["result"]?.ToString() ?? "";
            if (action == "screenshot")
            {
                var img = answer["image"]?.ToString() ?? "";
                return img.StartsWith("data:image/", StringComparison.Ordinal) ? new ToolResult(result, [img]) : result;
            }

            const string marker = "VISIBLE TEXT:\n";
            var markerIdx = result.IndexOf(marker, StringComparison.Ordinal);
            if (markerIdx < 0)
                return ContextAndHistory.Clip(result, 9000);

            var head = result[..markerIdx];
            var text = result[(markerIdx + marker.Length)..];
            var start = Math.Max(ToolSchema.Int(args, "offset") ?? 0, 0);
            if (!string.IsNullOrEmpty(find))
            {
                var at = start <= text.Length ? text.IndexOf(find, start, StringComparison.OrdinalIgnoreCase) : -1;
                if (at < 0)
                    return head + $"NOT FOUND: '{find}' is not in the page's text" + (start > 0 ? $" after character {start}" : "");
                var nl = text.LastIndexOf('\n', at);
                start = nl >= 0 ? nl + 1 : 0;
            }
            return head + $"TEXT FROM CHARACTER {start} OF {text.Length}:\n{(start < text.Length ? text[start..] : "")}";
        };
    }

    public static (List<JsonObject> Tools, Dictionary<string, ToolHandler> Handlers, string Note) CreateImageGenExtras(
        JsonObject request,
        bool vision,
        TurnInteractionBridge bridge,
        Action unloadModels)
    {
        if (request["image_gen"] is not JsonObject gen)
            return ([], new Dictionary<string, ToolHandler>(StringComparer.Ordinal), "");

        var size = $"{gen["width"]}x{gen["height"]}";
        var takesNeg = gen["negative"] is JsonValue nv && nv.TryGetValue<bool>(out var negBool) && negBool;
        var style = gen["style"]?.ToString() ?? "";
        var exact = !string.IsNullOrEmpty(style);
        var unloadChat = gen["unload_chat"] is JsonValue uv && uv.TryGetValue<bool>(out var uc) && uc;

        var props = new JsonObject
        {
            ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "The full picture description, written for this image model." },
            ["seed"] = new JsonObject { ["type"] = "integer", ["description"] = "To adjust an earlier picture, its seed; leave out for a new one." },
            ["count"] = new JsonObject { ["type"] = "integer", ["description"] = $"How many pictures of this prompt to make, 1 to {ImageMaxCount}, each with a new seed, one after another (default 1)." },
        };
        if (takesNeg)
            props["negative"] = new JsonObject { ["type"] = "string", ["description"] = "What to keep out of the picture." };

        var tool = ToolSchema.FunctionTool(
            "generate_image",
            $"Make a new picture for the user with the image model; the user sees it beside the chat. " +
            $"The picture is {(exact ? "always" : "about")} {size} pixels{(exact ? "" : " (the provider picks the exact size)")}. " +
            "To adjust an earlier picture, call it again with the revised full prompt and the same seed.",
            props,
            "prompt");

        async Task<ToolResult> GenerateImageAsync(JsonObject args, CancellationToken ct)
        {
            var prompt = ToolSchema.Str(args, "prompt").Trim();
            if (string.IsNullOrEmpty(prompt))
                throw new WorkflowException("prompt is empty: describe the picture");
            var negative = takesNeg ? ToolSchema.Str(args, "negative") : "";
            var seed = ToolSchema.Int(args, "seed");
            var count = Math.Min(Math.Max(ToolSchema.Int(args, "count") ?? 1, 1), ImageMaxCount);

            var lines = new List<string>();
            var images = new List<string>();
            for (var n = 0; n < count; n++)
            {
                if (unloadChat)
                    unloadModels();
                var payload = new JsonObject
                {
                    ["prompt"] = prompt,
                    ["negative"] = negative,
                };
                if (n == 0 && seed is int s)
                    payload["seed"] = s;

                var answer = await bridge.CallLauncherAsync("image", payload, ct).ConfigureAwait(false);
                if (answer is null)
                    return $"ERROR: image generation is only there when the app runs this turn\n{ImageFailedNote}";
                var res = answer["result"]?.ToString() ?? "";
                var img = answer["image"]?.ToString() ?? "";
                if (res.StartsWith("ERROR", StringComparison.Ordinal))
                {
                    if (lines.Count == 0)
                        return $"{res}\n{ImageFailedNote}";
                    lines.Add($"Picture {n + 1} of {count} was not made: {res}");
                    break;
                }
                lines.Add(res);
                if (vision && img.StartsWith("data:image/", StringComparison.Ordinal))
                    images.Add(img);
            }
            return new ToolResult(string.Join("\n", lines), images);
        }

        var tip = ImageStyleTips.GetValueOrDefault(style, ImageGenericTip);
        var modelName = gen["model"]?.ToString() ?? "a local image model";
        var note =
            $"\n\nIMAGE GENERATION\nYou can make pictures with generate_image, painted by {modelName} at {size} pixels " +
            $"({(exact ? "always that size" : "about that size, the provider picks the exact one")}). Use it when the user asks you to generate, create, draw or make a picture, " +
            $"or to change one you made. Write the prompt yourself, refined for this image model, rather than passing the user's words through. {tip}" +
            (takesNeg ? " Put what to keep out of the picture (such as blur, extra fingers, watermarks or text) in negative." : "") +
            " To adjust an earlier picture, call it again with the revised full prompt and the same seed. " +
            "To use an image file that already exists (in the project, or one made earlier), use that file: do not make a new picture unless the user asks for one. " +
            "Do not paste the prompt as a code block unless the user asks for it.";

        return ([tool], new Dictionary<string, ToolHandler>(StringComparer.Ordinal) { ["generate_image"] = GenerateImageAsync }, note);
    }

    public static List<string> ComputerApps(JsonObject request)
    {
        if (request["computer"] is not JsonArray arr)
            return [];
        return arr.Select(a => (a?.ToString() ?? "").Trim()).Where(s => s.Length > 0).ToList();
    }

    public static bool ComputerAsked(JsonObject request)
    {
        if (request["messages"] is not JsonArray arr)
            return false;
        var lastUser = arr.OfType<JsonObject>().LastOrDefault(m => m["role"]?.ToString() == "user");
        if (lastUser is null)
            return false;
        var text = PictureNotePrefixRegex.Replace(lastUser["content"]?.ToString() ?? "", "");
        return ComputerAskedRegex.IsMatch(text);
    }

    public static ToolHandler CreateComputerHandler(bool vision, bool permitted, TurnInteractionBridge bridge)
    {
        bool? allowed = permitted ? true : null;

        JsonObject Act(string action, JsonObject f)
        {
            if (f["element"] is null)
                return InputArgs(action, vision, f, findable: false);
            if (action is not ("click" or "move"))
                throw new WorkflowException("element goes with click or move");
            var number = (int)FiniteDouble("element", f["element"]);
            if (number < 1)
                throw new WorkflowException("element is a number from the last screenshot's ELEMENTS list");
            var checkedObj = InputArgs(action, true, new JsonObject
            {
                ["x"] = 0,
                ["y"] = 0,
                ["button"] = f["button"]?.DeepClone(),
                ["clicks"] = f["clicks"]?.DeepClone() ?? 1
            }, findable: false);
            checkedObj.Remove("x");
            checkedObj.Remove("y");
            checkedObj["element"] = number;
            return checkedObj;
        }

        return async (args, ct) =>
        {
            var action = ToolSchema.Str(args, "action", "apps");
            if (!ComputerActions.Contains(action))
                throw new WorkflowException("action must be " + string.Join(", ", ComputerActions.Select(a => $"'{a}'")));

            var extra = new JsonObject();
            var app = ToolSchema.Str(args, "app").Trim();
            var window = ToolSchema.Int(args, "window") ?? 0;

            if (action == "open")
            {
                if (string.IsNullOrEmpty(app) && window <= 0)
                    throw new WorkflowException("open needs `app` (an approved application's name) or `window` (a number from 'apps')");
                if (!string.IsNullOrEmpty(app))
                    extra["app"] = app;
                else
                    extra["window"] = window;
            }
            else if (action is "screenshot" or "zoom" && !vision)
            {
                throw new WorkflowException("this model's settings switch vision off, so it cannot see a screenshot");
            }
            else if (action == "zoom")
            {
                if (args["x"] is null || args["y"] is null || args["to_x"] is null || args["to_y"] is null)
                    throw new WorkflowException("zoom needs x, y (one corner) and to_x, to_y (the opposite corner): pixels of the last screenshot");
                extra["x"] = FiniteDouble("x", args["x"]);
                extra["y"] = FiniteDouble("y", args["y"]);
                extra["to_x"] = FiniteDouble("to_x", args["to_x"]);
                extra["to_y"] = FiniteDouble("to_y", args["to_y"]);
            }
            else if (BrowserInput.Contains(action))
            {
                extra = Act(action, args);
            }

            if (args["steps"] is JsonArray steps && steps.Count > 0)
            {
                if (!BrowserInput.Contains(action) || steps.Count > 19)
                    throw new WorkflowException("steps go with click, move, drag, scroll, type or key, and hold at most 19 more actions");
                var plan = new JsonArray();
                var first = extra.DeepClone().AsObject();
                first["action"] = action;
                plan.Add(first);
                for (var n = 0; n < steps.Count; n++)
                {
                    if (steps[n] is not JsonObject st || !BrowserInput.Contains(st["action"]?.ToString() ?? ""))
                        throw new WorkflowException($"step {n + 2} needs an action: click, move, drag, scroll, type or key");
                    var sAct = st["action"]!.ToString();
                    try
                    {
                        var checkedStep = Act(sAct, st);
                        checkedStep["action"] = sAct;
                        plan.Add(checkedStep);
                    }
                    catch (WorkflowException ex)
                    {
                        throw new WorkflowException($"step {n + 2}: {ex.Message}", ex);
                    }
                }
                action = "batch";
                extra = new JsonObject { ["steps"] = plan };
            }

            if (action != "apps" && allowed is null)
            {
                var what = action == "open" && !string.IsNullOrEmpty(app) ? $"open {app}"
                    : action == "open" ? $"{action} in window {window}"
                    : action;
                allowed = await bridge.AskUserAsync("computer", what, "The model wants to use your real mouse and keyboard on your desktop.", "", ct).ConfigureAwait(false);
            }

            if (action != "apps" && allowed != true)
                return "ERROR: the user did not allow computer use for this reply; do not use the computer tool again this reply. Use the in-app browser (browser tool) instead, or tell the user what you need done.";

            var wantShot = action != "apps" && (action is "screenshot" or "zoom" || ToolSchema.Bool(args, "shot", true)) && vision;
            var payload = extra.DeepClone().AsObject();
            payload["action"] = action;
            payload["shot"] = wantShot;

            var answer = await bridge.CallLauncherAsync("computer", payload, ct).ConfigureAwait(false);
            if (answer is null)
                return "ERROR: the computer tool is only there when the app runs this turn";
            var res = answer["result"]?.ToString() ?? "";
            var img = answer["image"]?.ToString() ?? "";
            return wantShot && img.StartsWith("data:image/", StringComparison.Ordinal)
                ? new ToolResult(res, [img])
                : res;
        };
    }

    public static IReadOnlyList<FolderGrant> ChatPcFolders(JsonObject request, string? workflowRoot = null)
    {
        if (request["sandbox"] is not JsonObject sb)
            return [];
        var full = sb["full_access"] is JsonValue fv && fv.TryGetValue<bool>(out var f) && f;
        var super = sb["super_access"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        if (!full && !super)
            return [];
        var home = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return CodeTools.WithSuperAccess([new FolderGrant { Path = home, Access = "write" }], true, workflowRoot);
    }

    public static (List<JsonObject> Tools, Dictionary<string, ToolHandler> Handlers, string Note) ChatPcAccess(
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string? workflowRoot = null)
    {
        var folders = ChatPcFolders(request, workflowRoot);
        if (folders.Count == 0)
            return ([], new Dictionary<string, ToolHandler>(StringComparer.Ordinal), "");

        var full = request["sandbox"] is JsonObject sb && sb["full_access"] is JsonValue fv && fv.TryGetValue<bool>(out var f) && f;
        var tools = new List<JsonObject>(ProjectToolsAndChecks.CodeTools);
        var handlers = ProjectToolsAndChecks.CodeHandlers(folders);
        foreach (var kv in ProjectToolsAndChecks.CodeWriteHandlers(folders))
            handlers[kv.Key] = kv.Value;

        if (full)
        {
            tools.Add(ProjectToolsAndChecks.PcCommandToolSchema);
            handlers["run_command"] = ProjectToolsAndChecks.CommandRunnerHandler(folders, request, bridge, sink, readOnly: false, workflowRoot: workflowRoot);
        }

        var reach = full ? "run commands as the user and read and write files" : "read and write files";
        var note =
            $"\n\nPC ACCESS: you can {reach} anywhere on this PC except Windows\\System32 (relative paths start in {folders[0].Path}). " +
            "Act only as the user asks, and say what you changed. Code you wrote earlier in this chat is in the messages above: " +
            "when it is needed as a file, write it out instead of asking the user for it; a generated picture is saved at the path its result gives (Saved: …).";

        return (tools, handlers, note);
    }
}

public static class ProjectToolsAndChecks
{
    public const int ChatDelegations = 3;
    public const int SubReportLimit = 4000;
    public const int ChecksLimit = 3000;
    public const int ResearchLimit = 8000;

    public static readonly List<JsonObject> CodeTools =
    [
        ToolSchema.FunctionTool("list_files", "List files and folders under a folder, recursively (default: the project root).",
            new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } }),
        ToolSchema.FunctionTool("read_file", $"Read one UTF-8 text file: {(global::AgentOrchestrator.Engine.CodeTools.CodeReadLines)} lines from `offset` by default; the reply says where to read on.",
            new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["offset"] = new JsonObject { ["type"] = "integer", ["description"] = "First line, from 1" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = $"Lines to read (default {(global::AgentOrchestrator.Engine.CodeTools.CodeReadLines)})" },
            }, "path"),
        ToolSchema.FunctionTool("search_files", "Search text files for a regular expression; returns file:line: text hits.",
            new JsonObject
            {
                ["pattern"] = new JsonObject { ["type"] = "string" },
                ["path"] = new JsonObject { ["type"] = "string" },
            }, "pattern"),
        ToolSchema.FunctionTool("write_file", "Create or replace one UTF-8 text file with complete content.",
            new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["content"] = new JsonObject { ["type"] = "string" },
            }, "path", "content"),
        ToolSchema.FunctionTool("replace_text", "Replace one exact, unique string in a UTF-8 text file.",
            new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["old"] = new JsonObject { ["type"] = "string" },
                ["new"] = new JsonObject { ["type"] = "string" },
            }, "path", "old", "new"),
    ];

    public static readonly JsonObject DelegateToolSchema = ToolSchema.FunctionTool(
        "delegate",
        "Optional: hand a self-contained piece of work to a worker that starts with a fresh context: 'reviewer' checks work " +
        "and reports problems without changing anything, 'implementer' makes a change (in Code it can edit files). " +
        "It gets your tools' access and the web results you read this turn, so fill in the fields. Returns the worker's final report.",
        new JsonObject
        {
            ["worker"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("implementer", "reviewer") },
            ["brief"] = new JsonObject { ["type"] = "string" },
            ["context"] = new JsonObject { ["type"] = "string" },
            ["files"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["acceptance"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        }, "worker", "brief");

    public static readonly JsonObject ReviewerDelegateToolSchema = ToolSchema.FunctionTool(
        "delegate",
        "Optional: hand a self-contained check to a 'reviewer' that starts with a fresh context and reports problems without changing anything.",
        new JsonObject
        {
            ["worker"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("reviewer") },
            ["brief"] = new JsonObject { ["type"] = "string" },
            ["context"] = new JsonObject { ["type"] = "string" },
            ["files"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["acceptance"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        }, "worker", "brief");

    public static readonly JsonObject TodoToolSchema = ToolSchema.FunctionTool(
        "todo",
        "Set your short checklist for this turn: pass the whole list each time, open items as '[ ] ...' and finished ones as '[x] ...'. Returns the list.",
        new JsonObject { ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } } },
        "items");

    public static readonly JsonObject ChecksToolSchema = ToolSchema.FunctionTool(
        "run_checks",
        "Run the project's available checks (syntax, configured validation commands) on the project root; returns a short result.",
        new JsonObject());

    public static readonly JsonObject RunCommandToolSchema = ToolSchema.FunctionTool(
        "run_command",
        "Run one cmd or PowerShell command in a sandbox, starting in the project root: build, test, run scripts, use git.",
        new JsonObject
        {
            ["command"] = new JsonObject { ["type"] = "string" },
            ["shell"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("powershell", "cmd") },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer" },
            ["request_network"] = new JsonObject { ["type"] = "boolean" },
            ["request_write"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["outside_sandbox"] = new JsonObject { ["type"] = "boolean" },
            ["background"] = new JsonObject { ["type"] = "boolean" },
            ["reason"] = new JsonObject { ["type"] = "string" },
        }, "command");

    public static readonly JsonObject PcCommandToolSchema = ToolSchema.FunctionTool(
        "run_command",
        "Run one cmd or PowerShell command on this PC as the user (Full access): no sandbox, user's rights, network, any folder.",
        new JsonObject
        {
            ["command"] = new JsonObject { ["type"] = "string" },
            ["shell"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("powershell", "cmd") },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer" },
            ["background"] = new JsonObject { ["type"] = "boolean" },
            ["reason"] = new JsonObject { ["type"] = "string" },
        }, "command");

    public static readonly JsonObject StartProjectToolSchema = ToolSchema.FunctionTool(
        "start_project",
        "Start the autonomous project run on PROJECT.md once this reply ends (the start-project skill). Only available when the user asked to start the project.",
        new JsonObject());

    public static readonly JsonObject ProgressToolSchema = ToolSchema.FunctionTool(
        "record_progress",
        "Record one finished PROJECT.md item in STATE.md, after you verified it: a short item name and its outcome (what now works, how you checked).",
        new JsonObject
        {
            ["item"] = new JsonObject { ["type"] = "string" },
            ["outcome"] = new JsonObject { ["type"] = "string" },
        }, "item", "outcome");

    public static readonly JsonObject FinishToolSchema = ToolSchema.FunctionTool(
        "finish",
        "End the project run: PROJECT.md's completion criteria are met, or nothing more can be done (say what is left and why). The summary is recorded in STATE.md.",
        new JsonObject { ["summary"] = new JsonObject { ["type"] = "string" } },
        "summary");

    public static Dictionary<string, ToolHandler> CodeHandlers(IReadOnlyList<FolderGrant> folders) => new(StringComparer.Ordinal)
    {
        ["list_files"] = ToolSchema.SyncText(args => global::AgentOrchestrator.Engine.CodeTools.ListFiles(folders, ToolSchema.Str(args, "path"))),
        ["read_file"] = ToolSchema.SyncText(args => global::AgentOrchestrator.Engine.CodeTools.ReadFile(
            folders,
            ToolSchema.Str(args, "path"),
            Math.Max(ToolSchema.Int(args, "offset") ?? 1, 1),
            Math.Max(ToolSchema.Int(args, "limit") ?? global::AgentOrchestrator.Engine.CodeTools.CodeReadLines, 1))),
        ["search_files"] = ToolSchema.SyncText(args => global::AgentOrchestrator.Engine.CodeTools.SearchFiles(folders, ToolSchema.Str(args, "pattern"), ToolSchema.Str(args, "path"))),
    };

    public static Dictionary<string, ToolHandler> CodeWriteHandlers(IReadOnlyList<FolderGrant> folders) => new(StringComparer.Ordinal)
    {
        ["write_file"] = ToolSchema.SyncText(args => global::AgentOrchestrator.Engine.CodeTools.WriteFile(folders, ToolSchema.Str(args, "path"), ToolSchema.Str(args, "content"))),
        ["replace_text"] = ToolSchema.SyncText(args => global::AgentOrchestrator.Engine.CodeTools.ReplaceText(folders, ToolSchema.Str(args, "path"), ToolSchema.Str(args, "old"), ToolSchema.Str(args, "new"))),
    };

    public static ToolHandler CommandRunnerHandler(
        IReadOnlyList<FolderGrant> folders,
        JsonObject request,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        bool readOnly = false,
        string? workflowRoot = null)
    {
        var sbObj = request["sandbox"] as JsonObject;
        var settings = new SandboxCommandSettings
        {
            Network = sbObj?["network"] is JsonValue nv && nv.TryGetValue<bool>(out var n) && n,
            Home = sbObj?["home"]?.ToString() ?? "",
            FullAccess = sbObj?["full_access"] is JsonValue fv && fv.TryGetValue<bool>(out var f) && f,
            SuperAccess = sbObj?["super_access"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s,
            PiHome = request["pi_home"]?.ToString(),
        };
        var perms = request["permissions"]?.ToString();
        var ctx = new CommandContext
        {
            Folders = folders,
            Sandbox = settings,
            Session = request["session"]?.ToString() ?? "default",
            Permissions = perms is "ask" or "safe" or "all" ? perms : "safe",
            LivePermissions = () => bridge.LivePermissions ?? (perms is "ask" or "safe" or "all" ? perms : "safe"),
            ReadOnly = readOnly,
            WorkflowRoot = workflowRoot,
            Sink = sink,
            AskUserAsync = (kind, detail, reason, key) => bridge.AskUserAsync(kind, detail, reason, key, CancellationToken.None),
            CommandStop = bridge.CommandStopCts.Token,
            BeginCommandStop = turnCt => bridge.BeginCommandStop(turnCt),
        };

        return async (args, ct) =>
        {
            List<string>? requestWrite = null;
            if (args["request_write"] is JsonArray arr)
                requestWrite = arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            else if (args["request_write"] is JsonValue jv && jv.ToString() is { Length: > 0 } single)
                requestWrite = [single];

            return await global::AgentOrchestrator.Engine.CodeTools.RunCommandAsync(
                ctx,
                ToolSchema.Str(args, "command"),
                ToolSchema.Str(args, "shell"),
                ToolSchema.Double(args, "timeout_seconds"),
                ToolSchema.Bool(args, "request_network"),
                requestWrite,
                ToolSchema.Str(args, "reason"),
                ToolSchema.Bool(args, "outside_sandbox"),
                ToolSchema.Bool(args, "background"),
                ct).ConfigureAwait(false);
        };
    }

    public static async Task<string> RunChecksAsync(
        JsonObject config,
        IReadOnlyList<FolderGrant> folders,
        ToolHandler? sandboxRunner = null,
        IWorkflowSink? sink = null,
        CancellationToken ct = default)
    {
        var root = Path.GetFullPath(folders[0].Path);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".py", ".js", ".mjs", ".cjs", ".json" };
        var files = global::AgentOrchestrator.Engine.CodeTools.CodeWalk(root, folders)
            .Where(x => !x.IsDir && extensions.Contains(Path.GetExtension(x.Path)))
            .Select(x => Path.GetRelativePath(root, x.Path).Replace('\\', '/'))
            .ToList();

        var lines = new List<string>();
        if (files.Count > 0)
        {
            var (defects, line) = await SyntaxGateAsync(root, files, sink, ct).ConfigureAwait(false);
            var extra = string.Concat(defects.Select(d => $"\n- {d.File}: {d.Evidence}"));
            lines.Add(line + extra);
        }

        if (config["validation_commands"] is JsonObject validations)
        {
            foreach (var kv in validations)
            {
                if (kv.Value is not JsonArray cmdArr || cmdArr.Count == 0)
                    continue;
                var argv = cmdArr.Select(a => a?.ToString() ?? "").Where(s => s.Length > 0).ToList();
                if (argv.Count == 0)
                    continue;

                string status;
                string output;
                if (sandboxRunner is not null)
                {
                    var cmdStr = string.Join(' ', argv.Select(QuoteCmdArg));
                    var res = await sandboxRunner(new JsonObject
                    {
                        ["command"] = cmdStr,
                        ["shell"] = "cmd",
                        ["timeout_seconds"] = 600,
                    }, ct).ConfigureAwait(false);
                    var nl = res.Text.IndexOf('\n');
                    var head = nl >= 0 ? res.Text[..nl] : res.Text;
                    output = nl >= 0 ? res.Text[(nl + 1)..] : "";
                    status = head.StartsWith("EXIT 0", StringComparison.Ordinal) ? "PASSED" : $"FAILED ({head})";
                }
                else
                {
                    (status, output) = await RunDirectValidationAsync(argv, root, ct).ConfigureAwait(false);
                }
                var tail = output.Length > 1500 ? output[^1500..] : output;
                lines.Add($"VALIDATION {kv.Key}: {status}\n{tail}".TrimEnd());
            }
        }

        var filtered = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var joined = string.Join("\n", filtered);
        return joined.Length == 0
            ? "No checks apply here (no Python, JavaScript or JSON files, no validation commands)."
            : ContextAndHistory.Clip(joined, ChecksLimit);
    }

    private static async Task<(List<(string File, string Evidence)> Defects, string Summary)> SyntaxGateAsync(
        string root,
        IReadOnlyList<string> files,
        IWorkflowSink? sink,
        CancellationToken ct)
    {
        var defects = new List<(string File, string Evidence)>();
        var checkedFiles = new List<string>();
        var hasNode = FindExecutableOnPath("node") is not null;
        var skippedJs = false;

        foreach (var rel in files)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            var ext = Path.GetExtension(rel).ToLowerInvariant();
            string? err = null;

            if (ext == ".json")
            {
                try
                {
                    var text = File.ReadAllText(full, Encoding.UTF8).TrimStart('\ufeff');
                    JsonNode.Parse(text);
                }
                catch (JsonException ex)
                {
                    err = $"JSONDecodeError: {ex.Message}";
                }
                checkedFiles.Add(rel);
            }
            else if (ext is ".js" or ".mjs" or ".cjs")
            {
                if (!hasNode)
                {
                    skippedJs = true;
                    continue;
                }
                err = await RunSyntaxProcessAsync("node", ["--check", full], root, ct).ConfigureAwait(false);
                checkedFiles.Add(rel);
            }
            else if (ext == ".py")
            {
                var py = FindExecutableOnPath("python") ?? FindExecutableOnPath("py");
                if (py is null)
                    continue;
                err = await RunSyntaxProcessAsync(py, ["-m", "py_compile", full], root, ct).ConfigureAwait(false);
                checkedFiles.Add(rel);
            }

            if (!string.IsNullOrEmpty(err))
                defects.Add((rel, err));
        }

        string summary;
        if (defects.Count > 0)
            summary = $"FAILED ({string.Join(", ", defects.Select(d => d.File))})";
        else if (checkedFiles.Count > 0)
            summary = $"passed ({string.Join(", ", checkedFiles)})";
        else
            summary = skippedJs ? "skipped (node not found)" : "skipped (no checkable files)";

        sink?.Log($"[syntax] {summary}");
        return (defects, $"SYNTAX CHECK: {summary}");
    }

    private static async Task<string?> RunSyntaxProcessAsync(string exe, string[] args, string cwd, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null)
                return null;
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode == 0)
                return null;
            var combined = (await stderrTask.ConfigureAwait(false) + "\n" + await stdoutTask.ConfigureAwait(false)).Trim();
            return combined.Length > 400 ? combined[^400..] : combined;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task<(string Status, string Output)> RunDirectValidationAsync(IReadOnlyList<string> argv, string cwd, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(argv[0])
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (var i = 1; i < argv.Count; i++)
                psi.ArgumentList.Add(argv[i]);
            using var proc = Process.Start(psi) ?? throw new WorkflowException($"Failed to start {argv[0]}");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(300));
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var output = (await stdoutTask.ConfigureAwait(false) + await stderrTask.ConfigureAwait(false));
            var status = proc.ExitCode == 0 ? "PASSED" : $"FAILED (exit_code={proc.ExitCode})";
            return (status, output);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception or WorkflowException)
        {
            return ($"FAILED ({ex.Message})", "");
        }
    }

    private static string QuoteCmdArg(string arg) =>
        arg.Any(c => char.IsWhiteSpace(c) || c == '"')
            ? "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : arg;

    private static string? FindExecutableOnPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var clean = dir.Trim('"');
            if (clean.Length == 0 || !Directory.Exists(clean)) continue;
            var direct = Path.Combine(clean, name);
            if (File.Exists(direct)) return direct;
            foreach (var ext in pathExt)
            {
                var cand = Path.Combine(clean, name + ext);
                if (File.Exists(cand)) return cand;
            }
        }
        return null;
    }
}

public static class DelegationService
{
    public static (Dictionary<string, ToolHandler> Handlers, List<string> Research) WithResearch(
        IReadOnlyDictionary<string, ToolHandler> handlers)
    {
        var research = new List<string>();
        var wrapped = new Dictionary<string, ToolHandler>(StringComparer.Ordinal);
        foreach (var kv in handlers)
        {
            if (kv.Key is "web_search" or "fetch_page")
            {
                var name = kv.Key;
                var inner = kv.Value;
                wrapped[name] = async (args, ct) =>
                {
                    var result = await inner(args, ct).ConfigureAwait(false);
                    research.Add($"{name} {args.ToJsonString()}\n{ContextAndHistory.Clip(result.Text, 3000)}");
                    return result;
                };
            }
            else
            {
                wrapped[kv.Key] = kv.Value;
            }
        }
        return (wrapped, research);
    }

    public static string BuildHandoff(
        string brief,
        string? context = null,
        IReadOnlyList<string>? files = null,
        IReadOnlyList<string>? acceptance = null,
        IReadOnlyList<string>? research = null)
    {
        var parts = new List<string> { $"OBJECTIVE\n{brief.Trim()}" };
        if (!string.IsNullOrWhiteSpace(context))
            parts.Add($"CONTEXT\n{context.Trim()}");
        if (files is { Count: > 0 })
            parts.Add("FILES\n" + string.Join("\n", files.Select(f => $"- {f}")));
        if (acceptance is { Count: > 0 })
            parts.Add("ACCEPTANCE\n" + string.Join("\n", acceptance.Select(a => $"- {a}")));
        if (research is { Count: > 0 })
        {
            var kept = new List<string>();
            var sum = 0;
            for (var i = research.Count - 1; i >= 0; i--)
            {
                var entry = research[i];
                if (kept.Count > 0 && sum + entry.Length > ProjectToolsAndChecks.ResearchLimit)
                    break;
                kept.Insert(0, entry);
                sum += entry.Length;
            }
            parts.Add($"RESEARCH FROM THE LEAD'S TURN (web results it already read)\n{string.Join("\n\n", kept)}");
        }
        return string.Join("\n\n", parts);
    }

    public sealed class DelegatorInstance
    {
        private readonly JsonObject _config;
        private readonly List<JsonObject> _extraTools;
        private readonly Dictionary<string, ToolHandler> _extraHandlers;
        private readonly string _extraNote;
        private readonly IReadOnlyList<FolderGrant>? _folders;
        private readonly int _cap;
        private readonly (string Role, string Stage, string Title) _back;
        private readonly IReadOnlyList<string>? _research;
        private readonly (ToolHandler Write, ToolHandler ReadOnly)? _runners;
        private readonly TurnInteractionBridge _bridge;
        private readonly IWorkflowSink _sink;
        private readonly string? _workflowRoot;
        private int _used;

        public DelegatorInstance(
            JsonObject config,
            List<JsonObject> extraTools,
            Dictionary<string, ToolHandler> extraHandlers,
            string extraNote,
            IReadOnlyList<FolderGrant>? folders,
            int cap,
            (string Role, string Stage, string Title) back,
            IReadOnlyList<string>? research,
            (ToolHandler Write, ToolHandler ReadOnly)? runners,
            TurnInteractionBridge bridge,
            IWorkflowSink sink,
            string? workflowRoot = null)
        {
            if (config.ContainsKey("_working_state_path"))
            {
                var subConfig = config.DeepClone().AsObject();
                subConfig.Remove("_working_state_path");
                _config = subConfig;
            }
            else
            {
                _config = config;
            }
            _extraTools = extraTools;
            _extraHandlers = extraHandlers;
            _extraNote = extraNote;
            _folders = folders;
            _cap = cap;
            _back = back;
            _research = research;
            _runners = runners;
            _bridge = bridge;
            _sink = sink;
            _workflowRoot = workflowRoot;
        }

        public ToolHandler Handler => (args, ct) => RunAsync(
            ToolSchema.Str(args, "worker"),
            ToolSchema.Str(args, "brief"),
            ToolSchema.Str(args, "context"),
            ReadStringList(args["files"]),
            ReadStringList(args["acceptance"]),
            counted: true,
            ct);

        public Task<string> UncountedAsync(string worker, string brief, string context = "", CancellationToken ct = default) =>
            RunAsync(worker, brief, context, null, null, counted: false, ct).ContinueWith(t => t.Result.Text, ct);

        private async Task<ToolResult> RunAsync(
            string worker,
            string brief,
            string? context,
            List<string>? files,
            List<string>? acceptance,
            bool counted,
            CancellationToken ct)
        {
            if (worker is not ("implementer" or "reviewer"))
                throw new WorkflowException($"unknown worker '{worker}'; use 'implementer' or 'reviewer'");
            if (counted && _used >= _cap)
                throw new WorkflowException($"delegation limit reached ({_cap} per turn); finish the work yourself");
            if (string.IsNullOrWhiteSpace(brief))
                throw new WorkflowException("the brief is empty");
            if (counted)
                _used++;

            var tools = new List<JsonObject>(_extraTools);
            var handlers = new Dictionary<string, ToolHandler>(_extraHandlers, StringComparer.Ordinal);
            var note = _extraNote;

            if (_folders is { Count: > 0 })
            {
                var readHandlers = ProjectToolsAndChecks.CodeHandlers(_folders);
                if (worker == "implementer")
                {
                    tools = [.. ProjectToolsAndChecks.CodeTools, .. _extraTools];
                    handlers = new Dictionary<string, ToolHandler>(readHandlers, StringComparer.Ordinal);
                    foreach (var kv in ProjectToolsAndChecks.CodeWriteHandlers(_folders))
                        handlers[kv.Key] = kv.Value;
                    foreach (var kv in _extraHandlers)
                        handlers[kv.Key] = kv.Value;
                }
                else
                {
                    tools = [.. ProjectToolsAndChecks.CodeTools.Take(3), ProjectToolsAndChecks.ChecksToolSchema, .. _extraTools];
                    handlers = new Dictionary<string, ToolHandler>(readHandlers, StringComparer.Ordinal)
                    {
                        ["run_checks"] = (_, innerCt) => ProjectToolsAndChecks.RunChecksAsync(_config, _folders, _runners?.ReadOnly, _sink, innerCt)
                            .ContinueWith(t => new ToolResult(t.Result, []), innerCt)
                    };
                    foreach (var kv in _extraHandlers)
                        handlers[kv.Key] = kv.Value;
                }

                if (_runners is not null)
                {
                    tools.Add(ProjectToolsAndChecks.RunCommandToolSchema);
                    handlers["run_command"] = worker == "implementer" ? _runners.Value.Write : _runners.Value.ReadOnly;
                }

                note += $"\n\n{FoldersContext(_folders)}";
            }

            var system = PromptLoader.PromptText($"sub_{worker}.txt", _workflowRoot).Trim() + note;
            _sink.Emit("chat_stage", new JsonObject
            {
                ["role"] = worker,
                ["stage"] = "delegate",
                ["title"] = ConfigAndRoles.DisplayName(_config, worker)
            });

            try
            {
                var first = new EngineMessage
                {
                    Role = "user",
                    Content = BuildHandoff(brief, context, files, acceptance, _research)
                };
                var report = await AgentLoop.CodeLoopAsync(
                    _config,
                    worker,
                    system,
                    [first],
                    tools,
                    handlers,
                    _bridge,
                    _sink,
                    capKey: "max_tool_steps",
                    capDefault: 30,
                    workflowRoot: _workflowRoot,
                    ct: ct).ConfigureAwait(false);
                return ContextAndHistory.Clip(string.IsNullOrEmpty(report) ? "(the worker returned no report)" : report, ProjectToolsAndChecks.SubReportLimit);
            }
            finally
            {
                _sink.Emit("chat_stage", new JsonObject
                {
                    ["role"] = _back.Role,
                    ["stage"] = _back.Stage,
                    ["title"] = _back.Title
                });
            }
        }

        private static List<string>? ReadStringList(JsonNode? node)
        {
            if (node is JsonArray arr)
                return arr.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToList();
            if (node is JsonValue v && v.ToString() is { Length: > 0 } s)
                return [s];
            return null;
        }
    }

    public static string FoldersContext(IReadOnlyList<FolderGrant> folders)
    {
        var lines = folders.Select((f, i) => $"- {f.Path} ({f.Access}{(i == 0 ? ", project root" : "")})");
        var exists = File.Exists(Path.Combine(folders[0].Path, "PROJECT.md")) ? "yes" : "no";
        return "FOLDERS\n" + string.Join("\n", lines) + $"\n\nPROJECT.md exists in the project root: {exists}\n";
    }
}

public static class AgentLoop
{
    public const int CallRepeats = 3;
    public const int CallWarnings = 3;

    private const string RepeatCommandNote =
        "\nNOTE: you ran this same command last time and it gave the same output, so repeating it changed nothing. " +
        "Do not run it again: find out why (read the output), or try a different approach.";

    public static string RepeatWarning(string tool, int times)
    {
        var left = CallRepeats + CallWarnings + 1 - times;
        return $"REPEATED CALL: you have now made this exact {tool} call {times} times in this reply and got the same result each " +
               $"time, so repeating it changes nothing. Stop repeating it: do something different, or write your answer now. " +
               $"Making it {left} more time{(left != 1 ? "s" : "")} ends your reply.";
    }

    public static string RepeatStop(string name, string tool) =>
        $"{name} kept repeating the same {tool} call after {CallWarnings} warnings, so the reply was stopped. Try a new conversation or another model; a strongly quantized or merged model loops more";

    public static async Task<string> CodeLoopAsync(
        JsonObject config,
        string role,
        string system,
        IReadOnlyList<EngineMessage> initialMessages,
        List<JsonObject> tools,
        IReadOnlyDictionary<string, ToolHandler> handlers,
        TurnInteractionBridge bridge,
        IWorkflowSink sink,
        string capKey = "max_tool_steps",
        int capDefault = 30,
        Func<bool>? stop = null,
        Func<string>? nudge = null,
        bool acceptSteers = false,
        string turnImageText = "",
        IReadOnlyList<string>? turnImageUrls = null,
        string? workflowRoot = null,
        CancellationToken ct = default)
    {
        var (client, sampling) = ConfigAndRoles.RoleSettings(config, role, sink, workflowRoot);
        var model = await LlamaManager.EnsureModelAsync(client, role, sink, ct).ConfigureAwait(false);

        var messages = new List<EngineMessage> { new() { Role = "system", Content = system } };
        messages.AddRange(initialMessages);
        if (!string.IsNullOrEmpty(client.WorkingStatePath)
            && File.Exists(client.WorkingStatePath)
            && !messages.Any(m => m.Content.Contains(WorkingMemoryStore.BlockStartMark, StringComparison.Ordinal)))
        {
            WorkingMemoryStore.RehydrateMessages(messages, client.WorkingStatePath);
        }

        var maxSteps = ConfigAndRoles.StepCap(config, role, capKey, capDefault, client.Remote);
        var name = ConfigAndRoles.DisplayName(config, role);
        List<(string Name, string Args)>? prevTextCalls = null;
        var cutoffs = 0;
        var nudges = 0;
        (string Command, string Result)? lastRun = null;
        var repeats = new Dictionary<(string Tool, string Args, string Result), int>();

        var allowedSet = handlers.Keys.ToHashSet(StringComparer.Ordinal);
        var printedCallRegex = handlers.Count > 0
            ? new Regex("\"name\"\\s*:\\s*\"(?:" + string.Join("|", handlers.Keys.Select(Regex.Escape)) + ")\"", RegexOptions.Compiled)
            : null;

        for (var step = 0; step < maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            JsonArray? toolsArray = null;
            if (tools.Count > 0)
            {
                toolsArray = new JsonArray();
                foreach (var t in tools)
                    toolsArray.Add(t.DeepClone());
            }

            EngineMessage response;
            try
            {
                response = await client.CompleteAsync(
                    model,
                    messages,
                    sampling,
                    toolsArray,
                    eventsEnabled: true,
                    turnImageText: turnImageText,
                    turnImageUrls: turnImageUrls,
                    ct: ct).ConfigureAwait(false);
            }
            catch (WorkflowException ex) when (tools.Count > 0 && ex.Message.Contains("\"param\":\"tools\"", StringComparison.Ordinal))
            {
                sink.Log($"[{name}] model template does not support tool calling; continuing without tools ...");
                tools = [];
                response = await client.CompleteAsync(
                    model,
                    messages,
                    sampling,
                    tools: null,
                    eventsEnabled: true,
                    turnImageText: turnImageText,
                    turnImageUrls: turnImageUrls,
                    ct: ct).ConfigureAwait(false);
            }

            messages.Add(response);
            var content = response.Content ?? "";
            var native = response.ToolCalls is { Count: > 0 };
            var calls = native ? response.ToolCalls! : TextToolCallRecovery.Extract(content, allowedSet);

            if (!native)
            {
                var sig = calls.Select(c => (c.Function.Name, c.Function.Arguments.Trim())).ToList();
                if (calls.Count > 0 && prevTextCalls is not null && sig.SequenceEqual(prevTextCalls))
                    calls = [];
                prevTextCalls = sig;
            }
            else
            {
                prevTextCalls = null;
            }

            var hasCutBrokenArgs = (calls.Count == 0 && printedCallRegex is not null && printedCallRegex.IsMatch(content))
                                   || calls.Any(c => !TextToolCallRecovery.HasValidObjectArguments(c.Function.Arguments));
            if (client.CutOff && hasCutBrokenArgs)
            {
                cutoffs++;
                if (cutoffs > 2)
                    throw new WorkflowException($"{name}: the reply was cut off at the output limit {cutoffs} times in a row. Raise this role's sampling.max_tokens");
                sink.Log($"[{name}] truncated tool call not executed; sending back ({cutoffs}/2) ...");
                messages[^1] = new EngineMessage { Role = "assistant", Content = content };
                messages.Add(new EngineMessage
                {
                    Role = "user",
                    Content = "Your reply was cut off at the output limit, so its tool call was NOT executed. Use replace_text for smaller edits, or write files in smaller pieces."
                });
                continue;
            }

            cutoffs = 0;
            if (calls.Count == 0 && handlers.ContainsKey("generate_image") && ImageAndExtras.FakePicture(content) && nudges < 1)
            {
                nudges++;
                messages.Add(new EngineMessage { Role = "user", Content = ImageAndExtras.FakePicturePrompt });
                continue;
            }

            if (calls.Count == 0 && nudge is null)
                return client.FinalReply(response);

            if (calls.Count == 0)
            {
                if (nudges >= 3)
                    throw new WorkflowException($"{name} replied {nudges + 1} times in a row without a tool call; stopping the run");
                nudges++;
                messages.Add(new EngineMessage { Role = "user", Content = nudge!() });
                continue;
            }

            nudges = 0;
            var results = new List<string>();
            var batchImages = new List<string>();
            var actedComputer = false;
            var picture = "";

            foreach (var call in calls)
            {
                var tool = call.Function.Name;
                var rawArgs = string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments;
                ToolResult toolResult;

                try
                {
                    if (JsonNode.Parse(rawArgs) is not JsonObject arguments)
                        throw new WorkflowException("arguments must be an object");
                    if (!handlers.TryGetValue(tool, out var handler))
                        throw new WorkflowException($"tool '{tool}' is unavailable");
                    if (tool == "computer" && actedComputer)
                        throw new WorkflowException("not run: one computer call per reply, since the screen changes after each; look at the screenshot the first one returned, then decide. To chain actions you are sure of, put them in `steps`");
                    actedComputer = actedComputer || tool == "computer";

                    var rawOut = await handler(arguments, ct).ConfigureAwait(false);
                    var nCtx = await client.ContextSizeAsync(ct).ConfigureAwait(false);
                    var cappedText = CodeTools.CapResult(tool, rawOut.Text, arguments, nCtx);
                    if (tool == "run_command")
                    {
                        var cmdKey = ToolSchema.Str(arguments, "command").Trim();
                        var ran = (cmdKey, cappedText);
                        if (lastRun is { } prev && prev == ran)
                            cappedText += RepeatCommandNote;
                        lastRun = ran;
                    }
                    toolResult = new ToolResult(cappedText, rawOut.Images);
                }
                catch (Exception ex) when (ex is WorkflowException or JsonException or IOException or FormatException)
                {
                    toolResult = new ToolResult($"ERROR: {ex.Message}", []);
                }

                var resultText = toolResult.Text;
                var repeatKey = (tool, rawArgs.Trim(), resultText);
                repeats[repeatKey] = repeats.GetValueOrDefault(repeatKey) + 1;
                if (repeats[repeatKey] > CallRepeats + CallWarnings)
                    throw new WorkflowException(RepeatStop(name, tool));
                if (repeats[repeatKey] > CallRepeats)
                    resultText = RepeatWarning(tool, repeats[repeatKey]);

                sink.Emit("tool", new JsonObject
                {
                    ["role"] = role,
                    ["name"] = tool,
                    ["args"] = rawArgs,
                    ["result"] = resultText.Length > 6000 ? resultText[..6000] : resultText
                });

                if (tool == "generate_image" && !resultText.StartsWith("ERROR", StringComparison.Ordinal))
                    picture = string.IsNullOrEmpty(picture) ? resultText : $"{picture}\n{resultText}";
                if (toolResult.Images.Count > 0)
                    batchImages.AddRange(toolResult.Images);

                if (native)
                {
                    messages.Add(new EngineMessage
                    {
                        Role = "tool",
                        ToolCallId = string.IsNullOrEmpty(call.Id) ? "tool" : call.Id,
                        Content = resultText
                    });
                }
                else
                {
                    results.Add($"{tool}: {resultText}");
                }
            }

            if (!string.IsNullOrEmpty(picture) && nudge is null)
            {
                bridge.PictureReply = picture;
                return picture;
            }

            if (!native)
                messages.Add(new EngineMessage { Role = "user", Content = "TOOL RESULTS\n" + string.Join("\n", results) });

            if (batchImages.Count > 0)
                messages.Add(new EngineMessage { Role = "user", Content = WorkflowConstants.ShotNote, Images = batchImages });

            if (acceptSteers)
            {
                foreach (var (sKey, sMsg) in bridge.DrainSteers())
                {
                    messages.Add(sMsg);
                    bridge.Steered.Add(sMsg);
                    sink.Emit("steered", new JsonObject { ["role"] = role, ["key"] = sKey });
                }
            }

            if (calls.Any(c => c.Function.Name is "delegate" or "generate_image"))
                model = await LlamaManager.EnsureModelAsync(client, role, sink, ct).ConfigureAwait(false);

            if (stop is not null && stop())
                return ReasoningUtils.ReplyText(response.Content, response.ReasoningContent);
        }

        throw new WorkflowException($"{name} exceeded {capKey}={maxSteps}");
    }
}
