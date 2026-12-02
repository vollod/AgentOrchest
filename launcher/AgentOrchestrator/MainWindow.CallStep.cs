using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentOrchestrator;

// A call's step bubble: during the call's own turn, a small bubble above the orb names what the model is doing ("Reading a
// file", "Asking Reviewer") with the step's main argument under it, a sliding track while it runs, and a check (or a warning)
// once it ran. It pops in from its tail, crossfades to a new step, and leaves when the model talks again, the turn ends, or
// the call stops thinking or speaking (MainWindow.Chat.cs and ShowCallState drive it).
public partial class MainWindow
{
    internal const string CallStepDoneGlyph = "\uE73E", CallStepFailedGlyph = "\uE7BA"; // check mark, warning
    private static readonly Brush CallStepDoneBrush = Frozen("#5BD6A2"), CallStepFailedBrush = Frozen("#F7C873"); // "Completed"'s green, the toasts' amber

    private static Brush Frozen(string color)
    {
        var brush = (Brush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    // What a tool step says: a Segoe Fluent Icons glyph, the title, and the tool's main argument from its arguments' JSON as far
    // as it has streamed (a value still being written shows what has arrived, escapes decoded).
    internal static (string Glyph, string Title, string Detail) CallStep(string tool, string args)
    {
        string Arg(string key) => Regex.Match(args, $"\"{key}\"\\s*:\\s*\\[?\\s*\"") is { Success: true } m // an array: its first item
            ? JsonPrefix(args, m.Index + m.Length).ReplaceLineEndings(" ") : "";
        static string LastTwo(string path) => string.Join("/", path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).TakeLast(2));
        static string Url(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host + u.AbsolutePath.TrimEnd('/') : url;
        return tool switch
        {
            "web_search" => ("\uE721", "Searching the web", Arg("query")),
            "fetch_page" => ("\uE7C3", "Reading a page", Url(Arg("url"))),
            "read_file" => ("\uE8A5", "Reading a file", LastTwo(Arg("path"))),
            "list_files" => ("\uE8B7", "Looking through files", LastTwo(Arg("path"))),
            "search_files" => ("\uE71E", "Searching files", Arg("pattern")),
            "write_file" or "replace_text" => ("\uE70F", "Editing a file", LastTwo(Arg("path"))),
            "run_command" => ("\uE756", "Running a command", Arg("command")),
            "run_checks" => ("\uE9D5", "Running checks", ""),
            "generate_image" => ("\uE91B", "Making a picture", Arg("prompt")),
            "delegate" => ("\uE716", Arg("worker") is { Length: > 0 } worker ? $"Handing off to the {worker}" : "Handing off", Arg("brief")),
            "browser" => ("\uE774", "Using the browser", Arg("url") is { Length: > 0 } url ? Url(url) : Arg("action")),
            "computer" => ("\uE7F4", "Using the computer", Arg("app") is { Length: > 0 } app ? app : Arg("action")),
            "load_skill" => ("\uE8F1", "Loading a skill", Arg("name")),
            "calculator" => ("\uE8EF", "Calculating", Arg("expression")),
            "current_time" => ("\uE917", "Checking the time", ""),
            "todo" => ("\uE9D5", "Updating the plan", Arg("items")),
            _ => ("\uE713", tool.Length > 0 ? char.ToUpperInvariant(tool[0]) + tool[1..].Replace('_', ' ') : "Using a tool",
                Regex.Match(args, "\"[^\"\\\\]*\"\\s*:\\s*\"") is { Success: true } first ? JsonPrefix(args, first.Index + first.Length).ReplaceLineEndings(" ") : ""),
        };
    }

    private bool CallTurnRunning => InCall && _chatBusy && _turn == _chat;

    // The bubble only while the call is in the turn: an interrupt (Listening) or a mute hides it for the rest of the turn,
    // which keeps streaming meanwhile.
    private bool CallStepAllowed => CallTurnRunning && _callNow is CallState.Thinking or CallState.Speaking && !_callMuted;

    private bool _callStepShown, _callStepRunning, _callStepFading, _callStepDelegating;
    private string _callStepTool = "";
    private (string Glyph, string Title, string Detail, Brush? Tint) _callStepShows;

    internal bool CallStepShown => _callStepShown;

    // AppendChatDelta, in the call's turn: a tool call as it streams (a new one pops or crossfades the bubble), or the model's
    // text once the last step ran (it talks again: the bubble leaves).
    // abandoned: text after a tool call that never ran (cut off): its step is over too.
    private void CallStepDelta(string kind, string name, string args, bool fresh, bool abandoned = false)
    {
        CallVisual.Writing();
        if (kind == "tool")
        {
            if (!CallStepAllowed)
                return;
            if (fresh)
                CallVisual.Ripple(1);
            if (fresh || name.Length > 0) // some engines stream the name only now and then: it sticks
                _callStepTool = name;
            var (glyph, title, detail) = CallStep(_callStepTool, args);
            ShowCallStep(glyph, title, detail, null, running: true, swap: fresh);
        }
        else if (kind == "text" && (!_callStepRunning || abandoned) && !_callStepDelegating)
            HideCallStep();
    }

    // The tool ran: a check, or a warning for a result that starts with ERROR.
    private void CallStepDone(string name, string args, string result)
    {
        if (!CallStepAllowed)
            return;
        if (name == "delegate")
            _callStepDelegating = false;
        CallVisual.Ripple(0.7);
        var (_, title, detail) = CallStep(name, args);
        if (result.StartsWith("ERROR", StringComparison.Ordinal))
            ShowCallStep(CallStepFailedGlyph, title, "Didn't work", CallStepFailedBrush, running: false, swap: false);
        else
            ShowCallStep(CallStepDoneGlyph, title, detail, CallStepDoneBrush, running: false, swap: false);
    }

    // chat_stage "delegate": the worker has the brief now.
    private void CallStepDelegated(string worker)
    {
        if (!CallStepAllowed)
            return;
        _callStepDelegating = true;
        CallVisual.Ripple(1.2);
        ShowCallStep("\uE716", $"Asking {worker}", _callStepShown ? _callStepShows.Detail : "", null, running: true, swap: true);
    }

    private void ShowCallStep(string glyph, string title, string detail, Brush? tint, bool running, bool swap)
    {
        _callStepShows = (glyph, title, detail, tint);
        CallStepTrack.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (_callStepRunning != running)
        {
            _callStepRunning = running;
            CallStepSlide.BeginAnimation(TranslateTransform.XProperty, running
                ? new DoubleAnimation(-0.35, 1, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever } : null);
        }
        if (!_callStepShown)
        {
            _callStepShown = true;
            ApplyCallStep();
            CallStepContent.BeginAnimation(OpacityProperty, null);
            _callStepFading = false;
            CallStepBubble.Visibility = Visibility.Visible;
            var pop = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
            CallStepBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            CallStepScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = pop });
            CallStepScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = pop });
        }
        else if (swap && !_callStepFading)
        {
            _callStepFading = true; // out, the newest content (deltas may arrive meanwhile), in
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(170));
            fadeOut.Completed += (_, _) =>
            {
                if (!_callStepFading)
                    return;
                _callStepFading = false;
                ApplyCallStep();
                CallStepContent.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(170)));
            };
            CallStepContent.BeginAnimation(OpacityProperty, fadeOut);
        }
        else if (!_callStepFading)
            ApplyCallStep();
    }

    private void ApplyCallStep()
    {
        var (glyph, title, detail, tint) = _callStepShows;
        CallStepGlyph.Text = glyph;
        if (tint is null)
            CallStepGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Accent");
        else
            CallStepGlyph.Foreground = tint;
        CallStepTitle.Text = title;
        CallStepDetail.Text = detail;
        CallStepDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideCallStep()
    {
        _callStepDelegating = false;
        _callStepTool = "";
        if (!_callStepShown)
            return;
        _callStepShown = _callStepFading = false;
        var time = TimeSpan.FromMilliseconds(180);
        var fade = new DoubleAnimation(0, time);
        fade.Completed += (_, _) =>
        {
            if (_callStepShown)
                return; // shown again meanwhile
            CallStepBubble.Visibility = Visibility.Collapsed;
            _callStepRunning = false;
            CallStepSlide.BeginAnimation(TranslateTransform.XProperty, null); // no frames while hidden
        };
        CallStepBubble.BeginAnimation(OpacityProperty, fade);
        CallStepScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, time));
        CallStepScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, time));
        CallStepContent.BeginAnimation(OpacityProperty, null);
    }

    // --self-test: CallStep's wording and its tolerant reading of streamed arguments.
    internal static void CallStepSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("CallStep self-test failed: " + what);
        }
        foreach (var (tool, title) in new[]
        {
            ("web_search", "Searching the web"), ("fetch_page", "Reading a page"), ("read_file", "Reading a file"), ("list_files", "Looking through files"),
            ("search_files", "Searching files"), ("write_file", "Editing a file"), ("replace_text", "Editing a file"), ("run_command", "Running a command"),
            ("run_checks", "Running checks"), ("generate_image", "Making a picture"), ("delegate", "Handing off"), ("browser", "Using the browser"),
            ("computer", "Using the computer"), ("load_skill", "Loading a skill"), ("calculator", "Calculating"), ("current_time", "Checking the time"),
            ("todo", "Updating the plan"),
        })
            Check(CallStep(tool, "{}").Title == title && CallStep(tool, "{}").Glyph != "\uE713", $"{tool}: \"{CallStep(tool, "{}").Title}\"");
        string Detail(string tool, string args) => CallStep(tool, args).Detail;
        // complete arguments: the main one, paths as their last two segments, URLs as host and path
        Check(Detail("read_file", """{"path":"C:\\Users\\me\\proj\\src\\a.js","offset":3}""") == "src/a.js", "a Windows path: " + Detail("read_file", """{"path":"C:\\Users\\me\\proj\\src\\a.js"}"""));
        Check(Detail("write_file", """{"path": "a.js", "content": "x"}""") == "a.js", "a short path, spaced JSON");
        Check(Detail("fetch_page", """{"url":"https://example.com/docs/page/?q=1"}""") == "example.com/docs/page", "a URL: " + Detail("fetch_page", """{"url":"https://example.com/docs/page/?q=1"}"""));
        Check(Detail("web_search", """{"query":"weather in Paris"}""") == "weather in Paris", "a query");
        Check(Detail("browser", """{"action":"screenshot"}""") == "screenshot" && Detail("browser", """{"action":"open","url":"https://a.org/x"}""") == "a.org/x", "the browser: its URL, else its action");
        Check(Detail("todo", """{"items":["[ ] first","[x] second"]}""") == "[ ] first", "an array: its first item");
        Check(CallStep("delegate", """{"worker":"reviewer","brief":"Check the fix"}""") is (_, "Handing off to the reviewer", "Check the fix"), "delegate names the worker");
        Check(Detail("current_time", "{}") == "" && Detail("run_checks", "") == "", "no argument: no detail");
        // partial arguments, as they stream
        Check(Detail("web_search", """{"query":"weather in Par""") == "weather in Par", "mid-value");
        Check(Detail("read_file", """{"path":"src/comp""") == "src/comp", "a path mid-value");
        Check(Detail("read_file", """{"pa""") == "" && Detail("read_file", "") == "", "the key not there yet");
        Check(Detail("web_search", """{"query":"a\""") == "a", "a cut-off escape held back");
        // escapes decoded, one line
        Check(Detail("run_command", """{"command":"echo \"hi\"\ndir C:\\x"}""") == "echo \"hi\" dir C:\\x", "escapes: " + Detail("run_command", """{"command":"echo \"hi\"\ndir C:\\x"}"""));
        Check(Detail("web_search", """{"query":"caf\u00e9"}""") == "café", "a \\u escape");
        // an unknown tool: its name tidied, its first string argument
        Check(CallStep("start_project", """{"note":"go","n":1}""") is ("\uE713", "Start project", "go"), "an unknown tool: " + CallStep("start_project", """{"note":"go"}""").Title);
        Check(CallStep("", "").Title == "Using a tool", "no name yet");
    }
}
