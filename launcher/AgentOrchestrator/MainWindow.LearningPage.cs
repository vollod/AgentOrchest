using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentOrchestrator;

// The Learning page (the sidebar's Learning, a third page of LearningView): Jordan's time setting (max_hours and work_hours in
// <learning>\settings.json; training is the rest), the --learn run (Start, and Stop through the STOP file), the student's builds
// (builds.py list / rollback), the newest night report and the training runtime.
public partial class MainWindow
{
    private Process? _learnRun; // the --learn run started here; its output goes to <learning>\learn-run.log
    private bool _installRunning;

    private void OpenLearningPage() => OpenLearning("learning");

    private static string LearningSettingsPath => Path.Combine(LauncherLogic.LearningFolder, "settings.json");

    // ---- pure helpers (self-tested)

    private static bool TryHours(string text, out double hours) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out hours) && double.IsFinite(hours);

    private static string Hours(double hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);

    // The maximum (1 to 168 hours) and working hours (0 to the maximum) as typed; training is the rest. Error: why it is refused.
    internal static (bool Ok, double Max, double Work, double Sleep, string? Error) TimeSplit(string maxText, string workText)
    {
        if (!TryHours(maxText, out var max) || max < 1 || max > 168)
            return (false, 0, 0, 0, "Maximum time must be a number of hours from 1 to 168.");
        if (!TryHours(workText, out var work) || work < 0 || work > max)
            return (false, max, 0, 0, $"Working hours must be a number from 0 to the maximum ({Hours(max)}).");
        return (true, max, work, max - work, null);
    }

    // Working hours for a new maximum, keeping the split's proportion (24 with 20 working, changed to 12: 10), to a tenth of an hour.
    internal static double RescaleWork(double oldMax, double oldWork, double newMax) =>
        oldMax <= 0 ? Math.Min(oldWork, newMax) : Math.Clamp(Math.Round(oldWork * newMax / oldMax, 1), 0, newMax);

    // settings.json with max_hours and work_hours set and every other key kept; throws JsonException on a file that is not a JSON object.
    internal static string MergeLearningSettings(string? json, double max, double work)
    {
        JsonObject settings = string.IsNullOrWhiteSpace(json) ? []
            : JsonNode.Parse(json) as JsonObject ?? throw new JsonException("settings.json is not a JSON object.");
        settings["max_hours"] = max;
        settings["work_hours"] = work;
        return settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static JsonObject ReadLearningSettings()
    {
        try { return JsonNode.Parse(File.ReadAllText(LearningSettingsPath)) as JsonObject ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // a settings number as the engine reads it (learning.time_split): the default when missing or not a number
    private static double SettingHours(JsonObject settings, string key, double fallback) =>
        settings[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v.GetValue<double>() : fallback;

    // the value at a path of property names, or null
    private static JsonElement? JsonAt(JsonElement e, params string[] path)
    {
        foreach (var name in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e))
                return null;
        return e;
    }

    private static string Score(JsonElement? e) => e is { ValueKind: JsonValueKind.Number } n ? Hours(n.GetDouble()) : "—";

    // ---- the page

    private async Task RefreshLearningPage(string? error = null, string? note = null)
    {
        var (builds, buildsError) = await RunLearningAsync("builds.py", LauncherLogic.LearningFolder, "list");
        RenderLearningPage(builds, buildsError, error, note);
    }

    private void RenderLearningPage(JsonElement? builds, string? buildsError, string? error, string? note)
    {
        if (_learningPage != "learning")
            return;
        var folder = LauncherLogic.LearningFolder;
        var settings = ReadLearningSettings();
        var page = LearningPage("Learning", "The local student works on tasks, then trains on what it got right while you are away.");
        LearningStatus(page, error, note);

        // Time: the maximum, working hours (slider and box), training hours (the rest)
        page.Children.Add(LearningHeading("TIME"));
        var (anchorMax, anchorWork) = (SettingHours(settings, "max_hours", 24), SettingHours(settings, "work_hours", 20));
        anchorMax = Math.Clamp(anchorMax, 1, 168);
        anchorWork = Math.Clamp(anchorWork, 0, anchorMax);
        var maxBox = LearningBox("LearningMax", "Hours, from 1 to 168", () => { }, Hours(anchorMax));
        var workBox = LearningBox("LearningWork", "Hours from 0 to the maximum", () => { }, Hours(anchorWork));
        maxBox.Width = workBox.Width = 90;
        var slider = new Slider { Tag = "LearningWorkSlider", Minimum = 0, Maximum = anchorMax, Value = anchorWork, SmallChange = 1, LargeChange = 1,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var sleep = new TextBlock { Tag = "LearningSleep", Text = Hours(anchorMax - anchorWork), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var timeError = LearningText("", 12, false);
        timeError.Foreground = LearningRed;
        var save = LearningButton("Save", "LearningTimeSave", () => { }, new Thickness(0, 10, 0, 0));
        save.HorizontalAlignment = HorizontalAlignment.Left;
        var quiet = false; // set while one control updates the others
        void Show()
        {
            var split = TimeSplit(maxBox.Text, workBox.Text);
            timeError.Text = split.Error ?? "";
            sleep.Text = split.Ok ? Hours(split.Sleep) : "—";
            save.IsEnabled = split.Ok;
            if (!split.Ok)
                return;
            quiet = true;
            slider.Maximum = split.Max;
            slider.Value = split.Work;
            quiet = false;
        }
        maxBox.TextChanged += (_, _) =>
        {
            if (quiet)
                return;
            if (TryHours(maxBox.Text, out var max) && max is >= 1 and <= 168)
            {
                quiet = true;
                workBox.Text = Hours(RescaleWork(anchorMax, anchorWork, max)); // from the split last set, so typing "1", "12" lands on 10
                quiet = false;
            }
            Show();
        };
        workBox.TextChanged += (_, _) =>
        {
            if (quiet)
                return;
            Show();
            if (TimeSplit(maxBox.Text, workBox.Text) is { Ok: true } s)
                (anchorMax, anchorWork) = (s.Max, s.Work);
        };
        slider.ValueChanged += (_, e) =>
        {
            if (!quiet)
                workBox.Text = Hours(Math.Round(e.NewValue));
        };
        save.Click += (_, _) =>
        {
            if (TimeSplit(maxBox.Text, workBox.Text) is not { Ok: true } s)
                return;
            try
            {
                Directory.CreateDirectory(folder);
                var path = LearningSettingsPath;
                File.WriteAllText(path, MergeLearningSettings(File.Exists(path) ? File.ReadAllText(path) : null, s.Max, s.Work));
                (anchorMax, anchorWork) = (s.Max, s.Work);
                timeError.Text = "";
                _ = RefreshLearningPage(note: $"Saved: {Hours(s.Work)} hours working, {Hours(s.Sleep)} training.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            { timeError.Text = "Not saved: " + e.Message; }
        };
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Row(int row, string label, UIElement? middle, UIElement value)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
            var name = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(name, row);
            grid.Children.Add(name);
            if (middle is not null)
            {
                Grid.SetRow(middle, row);
                Grid.SetColumn(middle, 1);
                grid.Children.Add(middle);
            }
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 2);
            grid.Children.Add(value);
        }
        Row(0, "Maximum time (hours)", null, maxBox);
        Row(1, "Working hours", slider, workBox);
        Row(2, "Training hours", null, sleep);
        page.Children.Add(grid);
        page.Children.Add(timeError);
        page.Children.Add(save);
        page.Children.Add(Spaced(LearningText("The maximum applies to each run of Start. Daily scheduling comes in a later phase.")));

        // Run
        page.Children.Add(LearningHeading("RUN"));
        var running = _learnRun is { HasExited: false };
        var start = LearningButton("Start", "LearningStart", StartLearnRun, new Thickness(0));
        start.IsEnabled = !running;
        var stop = LearningButton("Stop", "LearningStop", StopLearnRun);
        stop.IsEnabled = running;
        var status = LearningText(running ? "Running." : "Not running.", 13, false);
        status.Margin = new Thickness(12, 0, 0, 0);
        status.VerticalAlignment = VerticalAlignment.Center;
        page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { start, stop, status } });
        page.Children.Add(Spaced(LearningText($"Uses the GPU while running; chat may load other models. Output: {Path.Combine(folder, "learn-run.log")}")));

        // Builds
        page.Children.Add(LearningHeading("BUILDS"));
        LearningStatus(page, buildsError);
        if (builds is { ValueKind: JsonValueKind.Object } b)
        {
            var live = JsonAt(b, "live") is { ValueKind: JsonValueKind.String } l ? l.GetString() : null;
            var useBase = LearningButton("Use base model", "LearningUseBase", () => _ = Rollback("base"), new Thickness(0));
            useBase.IsEnabled = live is not null;
            var liveLine = LearningText(live is null ? "Live: the base model." : $"Live: {live}.", 12);
            liveLine.Margin = new Thickness(12, 0, 0, 0);
            liveLine.VerticalAlignment = VerticalAlignment.Center;
            page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Children = { useBase, liveLine } });
            var list = JsonAt(b, "builds") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];
            if (list.Count == 0)
                page.Children.Add(LearningText("No builds yet. The first night that passes the exam makes one."));
            else
                page.Children.Add(LearningCard(list.Select(BuildRow)));
        }

        // Last night's report
        page.Children.Add(LearningHeading("LAST NIGHT"));
        page.Children.Add(NightReport(Path.Combine(folder, "reports")));

        // Training runtime
        page.Children.Add(LearningHeading("TRAINING RUNTIME"));
        var trainer = settings["trainer_python"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? t.GetValue<string>() : "";
        var installed = trainer.Length > 0 && File.Exists(trainer);
        page.Children.Add(LearningText(installed ? $"Installed: {trainer}" : "Not installed. Training needs it: a night without it ends with an error.", 12, false));
        var install = LearningButton(_installRunning ? "Installing…" : "Install training runtime", "LearningInstall", InstallTrainingRuntime, new Thickness(0, 8, 0, 0));
        install.HorizontalAlignment = HorizontalAlignment.Left;
        install.IsEnabled = !_installRunning;
        page.Children.Add(install);
        LearningShow(page, "LearningPage");
    }

    private static T Spaced<T>(T element) where T : FrameworkElement
    {
        element.Margin = new Thickness(0, 8, 0, 0);
        return element;
    }

    private UIElement BuildRow(JsonElement build)
    {
        var id = JsonAt(build, "build_id")?.GetString() ?? "";
        var ready = JsonAt(build, "ready")?.ValueKind == JsonValueKind.True;
        var isLive = JsonAt(build, "live")?.ValueKind == JsonValueKind.True;
        var created = JsonAt(build, "created") is { ValueKind: JsonValueKind.String } c ? c.GetString()!.Replace('T', ' ') : id;
        var night = JsonAt(build, "night") is { ValueKind: JsonValueKind.Number } n ? $"night {n.GetRawText()}" : "";
        var hidden = JsonAt(build, "scores", "cand", "hidden") ?? JsonAt(build, "exam", "hidden") ?? JsonAt(build, "exam", "cand", "hidden") ?? JsonAt(build, "gate", "scores", "cand", "hidden");
        var gate = JsonAt(build, "gate", "pass") ?? JsonAt(build, "gate");
        var parts = new List<string> { created };
        if (night.Length > 0)
            parts.Add(night);
        if (hidden is not null)
            parts.Add($"hidden score {Score(hidden)}");
        if (JsonAt(build, "gate", "verdict") is { ValueKind: JsonValueKind.String } verdict) // sleep.run_night: "passed" or "rejected"
            parts.Add($"gate {verdict.GetString()}");
        else if (gate?.ValueKind is JsonValueKind.True or JsonValueKind.False)
            parts.Add(gate.Value.ValueKind == JsonValueKind.True ? "gate passed" : "gate rejected");
        if (!ready)
            parts.Add("incomplete (no READY)");
        var body = new StackPanel { Children = { new TextBlock { Text = id, FontSize = 13, TextWrapping = TextWrapping.Wrap }, LearningText(string.Join(" · ", parts), 11.5) } };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isLive)
            right.Children.Add(new TextBlock { Text = "Live", Tag = "BuildLive:" + id, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        else if (ready)
            right.Children.Add(LearningButton("Roll back to this", "BuildRollback:" + id, () => _ = Rollback(id)));
        DockPanel.SetDock(right, Dock.Right);
        return new DockPanel { Margin = new Thickness(14, 10, 14, 10), Children = { right, body } };
    }

    private async Task Rollback(string to)
    {
        LearningView.IsEnabled = false;
        var (_, error) = await RunLearningAsync("builds.py", LauncherLogic.LearningFolder, "rollback", to);
        await RefreshLearningPage(error, error is null ? (to == "base" ? "The base model is live." : $"{to} is live.") : null);
        LearningView.IsEnabled = true;
    }

    // the newest reports\night-*.json, summarised; its schema is still settling, so a missing key shows as "—"
    private static UIElement NightReport(string reports)
    {
        var file = Directory.Exists(reports) ? new DirectoryInfo(reports).GetFiles("night-*.json").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : null;
        if (file is null)
            return LearningText("No night has run yet.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
            var r = doc.RootElement;
            string Text(JsonElement? e) => e switch
            {
                { ValueKind: JsonValueKind.String } s => s.GetString()!,
                { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
                _ => "—",
            };
            var outcome = (JsonAt(r, "promoted") ?? JsonAt(r, "outcome", "promoted"))?.ValueKind switch
            {
                JsonValueKind.True => "promoted",
                JsonValueKind.False => "discarded",
                _ => Text(JsonAt(r, "outcome") ?? JsonAt(r, "decision")),
            };
            var live = JsonAt(r, "scores", "live", "hidden") ?? JsonAt(r, "gate", "scores", "live", "hidden") ?? JsonAt(r, "exam", "live", "hidden");
            var cand = JsonAt(r, "scores", "cand", "hidden") ?? JsonAt(r, "gate", "scores", "cand", "hidden") ?? JsonAt(r, "exam", "cand", "hidden");
            var errors = JsonAt(r, "errors") is { ValueKind: JsonValueKind.Array } list
                ? list.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()).ToList() : null;
            var lines = new[]
            {
                $"Date: {(JsonAt(r, "started") is { ValueKind: JsonValueKind.Number } t ? DateTimeOffset.FromUnixTimeSeconds((long)t.GetDouble()).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : Text(JsonAt(r, "date")))}",
                $"Outcome: {outcome}",
                $"Hidden score: live {Score(live)} → candidate {Score(cand)}",
                $"Errors: {(errors is null ? "—" : errors.Count == 0 ? "none" : string.Join("; ", errors))}",
            };
            return new StackPanel { Children = { LearningText(file.Name, 11), LearningText(string.Join("\n", lines), 12, false) } };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return new TextBlock { Text = $"{file.Name}: {e.Message}", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = LearningRed }; }
    }

    private void StartLearnRun()
    {
        if (_learnRun is { HasExited: false } || !RuntimeReady() || _workflowRoot is not { } root)
            return;
        var folder = LauncherLogic.LearningFolder;
        string? error = null;
        try
        {
            Directory.CreateDirectory(folder);
            File.Delete(Path.Combine(folder, "STOP")); // a STOP left from the last run would end this one at once
            var info = LauncherLogic.BuildLearningCliStartInfo(LauncherLogic.FindPython(), root, "orchestrator.py", "--learn", folder);
            ApplyRuntime(info);
            var log = TextWriter.Synchronized(new StreamWriter(Path.Combine(folder, "learn-run.log"), false, new UTF8Encoding(false)) { AutoFlush = true });
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) log.WriteLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) log.WriteLine(e.Data); };
            process.Exited += (_, _) =>
            {
                process.WaitForExit(); // the last output lines
                log.Dispose();
                Dispatcher.BeginInvoke(() =>
                {
                    if (_learningPage == "learning")
                        _ = RefreshLearningPage(note: $"The run ended (exit code {process.ExitCode}).");
                });
            };
            process.Start();
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _learnRun = process;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        { error = e.Message; }
        _ = RefreshLearningPage(error, error is null ? "Started." : null);
    }

    private void StopLearnRun()
    {
        string? error = null;
        try { File.WriteAllText(Path.Combine(LauncherLogic.LearningFolder, "STOP"), ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = e.Message; }
        _ = RefreshLearningPage(error, error is null ? "Stop asked: the run ends at its next step." : null);
    }

    // a download: only after the confirmation; never clicked by the tests
    private async void InstallTrainingRuntime()
    {
        if (_installRunning)
            return;
        DialogShell? dialog = null;
        var go = new Button { Content = "Install", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
        go.Click += (_, _) => dialog!.DialogResult = true;
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var text = "About 3.5 GB download: a Python 3.12 environment with PyTorch (CUDA 12.8), Unsloth, transformers and TRL, plus llama.cpp's " +
            $"LoRA converter. It goes into {Path.Combine(LauncherLogic.LearningFolder, "trainer-env")} and takes a while.";
        var panel = new StackPanel { Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, go } } } };
        dialog = new DialogShell(this, "Install training runtime", panel);
        if (dialog.ShowDialog() != true)
            return;
        _installRunning = true;
        await RefreshLearningPage();
        var (_, error) = await RunLearningAsync(@"trainer\install_runtime.py", Path.Combine(LauncherLogic.LearningFolder, "trainer-env"));
        _installRunning = false;
        await RefreshLearningPage(error, error is null ? "The training runtime is installed." : null);
    }

    internal static void LearningPageSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("Learning page self-test failed: " + what);
        }
        Check(TimeSplit("24", "20") is { Ok: true, Max: 24, Work: 20, Sleep: 4, Error: null }, "24 with 20 working leaves 4");
        Check(TimeSplit(" 12 ", "10") is { Ok: true, Sleep: 2 }, "12 with 10 working leaves 2");
        Check(TimeSplit("8", "0") is { Ok: true, Sleep: 8 } && TimeSplit("8", "8") is { Ok: true, Sleep: 0 }, "work from 0 to the maximum");
        Check(TimeSplit("168", "100") is { Ok: true } && TimeSplit("1", "1") is { Ok: true }, "1 and 168 are allowed");
        Check(TimeSplit("7.5", "2.5") is { Ok: true, Sleep: 5 }, "fractions of an hour");
        foreach (var max in new[] { "", " ", "abc", "0", "-5", "169", "1e9", "NaN", "Infinity", "0.5" })
            Check(TimeSplit(max, "0") is { Ok: false, Error: not null }, $"maximum \"{max}\" is refused");
        foreach (var work in new[] { "", "ten", "-1", "25", "24.5" })
            Check(TimeSplit("24", work) is { Ok: false, Error: not null }, $"working hours \"{work}\" with 24 is refused");
        Check(TimeSplit("12", "20") is { Ok: false }, "working hours above a lowered maximum are refused");

        Check(RescaleWork(24, 20, 12) == 10 && RescaleWork(24, 20, 24) == 20 && RescaleWork(24, 20, 48) == 40, "the split keeps its proportion");
        Check(RescaleWork(24, 20, 1) == 0.8 && RescaleWork(24, 0, 12) == 0 && RescaleWork(24, 24, 6) == 6, "rescaled to a tenth, within 0 and the maximum");
        Check(RescaleWork(24, 20, 7) is var w && TimeSplit("7", Hours(w)) is { Ok: true }, "a rescaled split is valid");

        var merged = JsonNode.Parse(MergeLearningSettings("{\"hours\": 24, \"trainer_python\": \"C:\\\\env\\\\python.exe\", \"max_hours\": 24, \"recheck_days\": [1, 7]}", 12, 10))!.AsObject();
        Check((double)merged["max_hours"]! == 12 && (double)merged["work_hours"]! == 10, "the two keys are written");
        Check((string?)merged["trainer_python"] == @"C:\env\python.exe" && (int)merged["hours"]! == 24 && merged["recheck_days"]!.AsArray().Count == 2 && merged.Count == 5,
            "every other key is kept");
        Check(!merged.ContainsKey("sleep_hours"), "training hours are never stored");
        Check(JsonNode.Parse(MergeLearningSettings(null, 24, 20))!.AsObject().Count == 2, "no file: just the two keys");
        Check(MergeLearningSettings("{}", 24, 20).Contains("\"max_hours\": 24,"), "whole hours are written as whole numbers");
        var refused = false;
        try { MergeLearningSettings("{not json", 24, 20); }
        catch (JsonException) { refused = true; }
        Check(refused, "a settings.json that is not JSON is never overwritten");
        foreach (var notObject in new[] { "[1, 2]", "42", "\"text\"", "null" })
        {
            refused = false;
            try { MergeLearningSettings(notObject, 24, 20); }
            catch (JsonException) { refused = true; }
            Check(refused, $"a settings.json of {notObject} (JSON, not an object) is never overwritten");
        }

        const string root = @"Y:\Engine", folder = @"Y:\Data\learning";
        string Args(string script, params string[] args) => string.Join("|", LauncherLogic.BuildLearningCliStartInfo(@"Y:\py\python.exe", root, script, args).ArgumentList);
        Check(Args("builds.py", folder, "list") == @"Y:\Engine\engine\builds.py|Y:\Data\learning|list", "builds list");
        Check(Args("builds.py", folder, "rollback", "20261129-020000-n1") == @"Y:\Engine\engine\builds.py|Y:\Data\learning|rollback|20261129-020000-n1", "builds rollback to a build");
        Check(Args("builds.py", folder, "rollback", "base") == @"Y:\Engine\engine\builds.py|Y:\Data\learning|rollback|base", "builds rollback to the base");
        Check(Args("orchestrator.py", "--learn", folder) == @"Y:\Engine\engine\orchestrator.py|--learn|Y:\Data\learning", "orchestrator --learn");
        Check(Args(@"trainer\install_runtime.py", folder + @"\trainer-env") == @"Y:\Engine\trainer\install_runtime.py|Y:\Data\learning\trainer-env", "install_runtime");
    }
}
