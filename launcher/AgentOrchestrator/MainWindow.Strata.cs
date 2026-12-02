using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AgentOrchestrator;

// Start Strata (docs/superpowers/specs/2026-12-01-start-strata-design.md): the sidebar button starts Strata on the primary PC,
// here or (on a connected PC) through the primary's GET/POST /share/strata. On the primary, Strata makes way for every other
// GPU model: a local chat model's load (FreeGpuForChat), a share request that loads a router model, an image server's start.
public partial class MainWindow
{
    private volatile string _strataState = "off"; // "off" | "starting" | "running"; a connected PC mirrors the primary's
    private string _strataError = "", _strataModel = Strata.DefaultModel;
    private volatile int _strataPort = 8080;
    private int _strataGen; // a new one for every start and stop: a stale poll is ignored
    private DateTime _strataSince;
    private DispatcherTimer? _strataTimer;
    private int _strataTicks;
    private bool _strataPolling;
    private int _strataDown; // polls in a row, while starting, that found Strata stopped or failed

    private Task<(int Code, string Output)>? _strataLaunch; // this start's `launch` call (Strata.Launch), until it stops or fails

    private string StrataCommand => Strata.Command(_settings.StrataCommand);

    private Task<(int Code, string Output)> StrataRunAsync(params string[] args) =>
        Strata.RunAsync(StrataCommand, Strata.DataDir(_settings.StrataDataDir, StrataCommand), args);

    // Strata's status: of the first thing `launch` runs (started here, by dist/Strata.bat or Strata's app), else of the profile
    // setting's (or the first profile's) runtime; null when there is no profile to ask. While a launch from here is at work and not
    // listed yet (stopping the old server), it is starting: another profile's runtime says nothing about it.
    private async Task<Strata.Status?> StrataStatusAsync()
    {
        var running = Strata.Running((await StrataRunAsync("launch", "--status", "--output", "json")).Output);
        if (running is not [_, ..] && _strataLaunch is { IsCompleted: false })
            return new(false, "starting", 8080, "");
        if ((running is [var first, ..] ? first : await StrataProfileAsync()) is not { } profile)
            return null;
        var (code, output) = await StrataRunAsync("runtime", "status", "--profile", profile, "--output", "json");
        return Strata.ParseStatus(code, output);
    }

    private void InitStrata()
    {
        _strataTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _strataTimer.Tick += (_, _) => StrataTick();
        _strataTimer.Start();
        RefreshStrata();
        if (_settings.ShareHost.Length == 0)
            Forget(StrataProbeAsync()); // Strata may be running from before AO started
    }

    private async Task StrataWatchAsync()
    {
        try { await StrataProbeAsync(); }
        finally { _strataPolling = false; }
    }

    private async Task StrataProbeAsync()
    {
        var gen = _strataGen;
        if (await StrataStatusAsync() is not { } status || gen != _strataGen)
            return;
        if (status.Ready)
            await StrataReadyAsync(status, gen);
        else if (!status.Down) // still loading: the button shows it and the polls carry on
        {
            (_strataState, _strataSince, _strataDown) = ("starting", DateTime.Now, 0);
            RefreshStrata();
        }
    }

    private async Task<string?> StrataProfileAsync()
    {
        if (_settings.StrataProfile.Trim() is { Length: > 0 } set)
            return set;
        var (_, output) = await StrataRunAsync("profile", "list");
        return Strata.FirstProfile(output);
    }

    // The title bar's pill: a dot (grey off, pulsing amber starting, green running) and "Strata", the start's clock or the last
    // reply's tok/s on a Strata worker; the open popover follows.
    private void RefreshStrata()
    {
        if (_strataState != "running")
            _strataTps = 0;
        if (_strataState == "off")
            _strataContextSize = 0;
        var since = DateTime.Now - _strataSince;
        var clock = $"{(int)since.TotalMinutes}:{since.Seconds:00}";
        var speed = _strataTps > 0 ? $"{_strataTps:0} tok/s" : "";
        StrataText.Text = _strataState switch { "starting" => "Strata " + clock, "running" when speed.Length > 0 => "Strata " + speed, _ => "Strata" };
        StrataDot.Fill = _strataState switch { "starting" => StrataAmber, "running" => StrataGreen, _ => StrataGrey };
        var pulse = _strataState == "starting" && SystemParameters.ClientAreaAnimation;
        if (pulse != _strataPulse)
        {
            _strataPulse = pulse;
            StrataDot.BeginAnimation(OpacityProperty, pulse ? new DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever } : null);
        }
        AutomationProperties.SetName(StrataPill, _strataState switch { "starting" => "Strata: starting " + clock, "running" => "Strata: running" + (speed.Length > 0 ? ", " + speed : ""), _ => "Strata: off" });
        StrataPill.ToolTip = _strataState == "off" ? "Start Strata on the primary PC" : "Strata on the primary PC: details and Stop";
        if (_strataPopover is { IsOpen: true })
            FillStrataPopover();
    }

    private static readonly SolidColorBrush StrataStopBrush = Frozen(0xFF, 0x66, 0x7A), StrataGrey = Frozen(0x66, 0x70, 0x85), StrataAmber = Frozen(0xF7, 0xC8, 0x73),
        StrataGreen = Frozen(0x4C, 0xC3, 0x8A);
    private static SolidColorBrush Frozen(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }
    private bool _strataPulse;
    private double _strataTps; // the last reply's tok/s on a Strata worker since it ran; 0 = none
    private int _strataContextSize; // the running Strata's context; 0 = unknown (started elsewhere)

    // A reply's usage (MainWindow.Chat.cs): on a Strata worker (Flash Next Fast, or a remote worker whose base_url is Strata's) the pill shows its speed.
    private void StrataReply(string role, double tps)
    {
        if (tps <= 0 || _strataState != "running" || !StrataWorker(role))
            return;
        _strataTps = tps;
        RefreshStrata();
    }

    private bool StrataWorker(string role)
    {
        var card = CardFor(role);
        if (card?.Title.Equals(Strata.WorkerTitle, StringComparison.OrdinalIgnoreCase) == true)
            return true;
        string? url = card?.Config.Remote?.BaseUrl;
        if (card is not { IsCustom: true })
            try { url = File.Exists(ActiveConfigPath()) ? LauncherLogic.ReadRemoteRole(ActiveConfigPath(), ConfigRole(role))?.BaseUrl : null; }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NullReferenceException) { }
        return url is not null && (url.Contains(Strata.Prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Port == _strataPort);
    }
    internal static bool NoStrataWatch; // smokes: no background looks for a Strata started elsewhere (App sets it)

    // Each second: the label's clock; every 2 s while starting, the state (here: Strata's status; a connected PC: the primary's);
    // a connected PC also looks every 10 s while the window shows; the primary, while off, every 15 s (a Strata started from
    // dist/Strata.bat, Strata's app or the command line shows as running, so the pill can stop it).
    private void StrataTick()
    {
        _strataTicks++;
        RefreshStrata();
        var connected = _settings.ShareHost.Length > 0;
        if (!connected && !NoStrataWatch && !_strataPolling && _strataState == "off" && _strataTicks % 15 == 0)
        {
            _strataPolling = true;
            Forget(StrataWatchAsync());
            return;
        }
        if (_strataPolling || !(_strataState == "starting" && _strataTicks % (int)Strata.Poll.TotalSeconds == 0 || connected && IsVisible && _strataTicks % 10 == 0))
            return;
        Forget(StrataPollAsync());
    }

    private async Task StrataPollAsync()
    {
        _strataPolling = true;
        var gen = _strataGen;
        try
        {
            if (_settings.ShareHost.Length > 0)
            {
                var reply = await StrataShareAsync(HttpMethod.Get, null);
                if (gen == _strataGen)
                    StrataFromPrimary(reply);
                return;
            }
            if (_strataState != "starting")
                return;
            if (DateTime.Now - _strataSince > Strata.GiveUp)
            {
                await StrataStopHereAsync();
                StrataFailed($"Strata was not ready after {Strata.GiveUp.TotalMinutes:0} minutes");
                return;
            }
            var status = await StrataStatusAsync() ?? new(false, "stopped", 8080, "");
            if (gen != _strataGen)
                return;
            if (status.Ready)
                await StrataReadyAsync(status, gen);
            else if (!status.Down || _strataLaunch is { IsCompleted: false }) // loading, or launch still at work (stopping the old one, a download)
                _strataDown = 0;
            else if (++_strataDown >= 2) // twice in a row: it stopped by itself (a failed load, say), not a moment before it starts
                StrataFailed(_strataLaunch is { IsCompletedSuccessfully: true, Result: var (c, o) } && c != 0 ? Strata.Message(o) ?? $"strata exited with code {c}"
                    : status.Error.Length > 0 ? status.Error : "Strata stopped while starting");
        }
        catch (InvalidOperationException) { } // a connected PC: the primary is out of reach; the next look tries again
        finally { _strataPolling = false; }
    }

    private async Task StrataReadyAsync(Strata.Status status, int gen)
    {
        _strataPort = status.Port;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            _strataModel = (string?)JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{status.Port}/health"))?["model"] is { Length: > 0 } model ? model : _strataModel;
        }
        catch (Exception x) when (x is HttpRequestException or TaskCanceledException or JsonException) { }
        if (gen != _strataGen)
            return; // stopped while /health answered
        var was = _strataState;
        (_strataState, _strataError) = ("running", "");
        RefreshStrata();
        if (was == "starting")
            Toast("Strata is ready");
    }

    private void StrataFailed(string message)
    {
        _strataGen++;
        (_strataState, _strataError, _strataLaunch) = ("off", message, null);
        RefreshStrata();
        Toast("Strata: " + message, "#FF667A");
    }

    // The pill: while off the popover offers the start (StrataPressAsync); otherwise it shows the details and Stop.
    private async void StrataPill_Click(object sender, RoutedEventArgs e)
    {
        if (DateTime.UtcNow - _strataPopoverClosedAt < TimeSpan.FromMilliseconds(400)) // the press that closed it: its release must not reopen it
            return;
        if (_strataState == "off")
            await StrataPressAsync();
        else
            OpenStrataPopover();
    }

    // Off: the popover's choices, then the start with them (nothing when it is dismissed); otherwise the stop (the phone's Stop too).
    internal async Task StrataPressAsync()
    {
        if (_strataState != "off")
            await StrataActAsync(null);
        else if (await ChooseStrataAsync() is { } chosen)
            await StrataStartAsync(chosen.Vision, chosen.Projection);
    }

    // The whole start without the popover (its Start, and the phone's web app): here, or on a connected PC through the primary.
    // A start (Strata off) saves the choices (AppSettings.StrataVision/StrataProjection) as the next ones shown.
    internal Task StrataStartAsync(bool vision, bool projection)
    {
        if (_strataState == "off")
        {
            (_settings.StrataVision, _settings.StrataProjection) = (vision, projection);
            _settings.Save();
        }
        return StrataActAsync((vision, projection));
    }

    // Start with the choices, or stop (null).
    private async Task StrataActAsync((bool Vision, bool Projection)? start)
    {
        var stop = start is null;
        var choice = start ?? default;
        StrataPill.IsEnabled = false;
        try
        {
            if (_settings.ShareHost.Length > 0)
            {
                try
                {
                    var reply = await StrataShareAsync(HttpMethod.Post, stop ? (object)new { action = "stop" } : new { action = "start", vision = choice.Vision, projection = choice.Projection, context = _settings.StrataContext });
                    _strataGen++;
                    StrataFromPrimary(reply);
                    if (!stop)
                    {
                        _strataContextSize = _settings.StrataContext;
                        EnsureStrataWorker();
                    }
                }
                catch (InvalidOperationException x) { Toast("Strata: " + x.Message, "#FF667A"); }
                return;
            }
            if ((stop ? await StrataStopHereAsync() : await StrataStartHereAsync(choice.Vision, choice.Projection)) is { } error)
                StrataFailed(error);
        }
        finally { StrataPill.IsEnabled = true; }
    }

    // ---- the popover under the pill (styled as the image chip's): built for the state it opens in, rebuilt when that changes

    private Popup? _strataPopover;
    private string? _strataPopoverState; // the state the content shows
    private TextBlock? _strataPopoverLive; // its clock, or the running details
    private string _strataVram = "";
    private DateTime _strataPopoverClosedAt;
    private TaskCompletionSource<(bool Vision, bool Projection)?>? _strataChoice; // the open start's answer: the choices, or null when dismissed

    // The popover's start: Vision and Projection from the last choices (StrataStartAsync saves them), Context (saved here); null when dismissed.
    private Task<(bool Vision, bool Projection)?> ChooseStrataAsync()
    {
        _strataChoice?.TrySetResult(null);
        var choice = (_strataChoice = new()).Task;
        OpenStrataPopover();
        return choice;
    }

    private void OpenStrataPopover()
    {
        if (_strataPopover is null)
        {
            var card = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 14), Width = 340 };
            card.SetResourceReference(Border.BackgroundProperty, "Card");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            card.SetResourceReference(Border.CornerRadiusProperty, "ControlRadius");
            AutomationProperties.SetName(card, "Strata");
            var popup = _strataPopover = new Popup { Child = card, PlacementTarget = StrataPill, Placement = PlacementMode.Bottom, VerticalOffset = 6, AllowsTransparency = true,
                StaysOpen = false, PopupAnimation = PopupAnimation.Fade };
            // the Context dropdown takes the mouse, and StaysOpen=false closes only while the popup holds it: a press in the window closes it (as the image chip)
            PreviewMouseDown += (_, _) =>
            {
                if (popup.IsOpen)
                    (_strataPopoverClosedAt, popup.IsOpen) = (DateTime.UtcNow, false);
            };
            KeyEventHandler esc = (_, e) =>
            {
                if (e.Key == Key.Escape && popup.IsOpen)
                    (popup.IsOpen, e.Handled) = (false, true);
            };
            PreviewKeyDown += esc;
            card.PreviewKeyDown += esc;
            popup.Closed += (_, _) =>
            {
                if (Mouse.LeftButton == MouseButtonState.Pressed)
                    _strataPopoverClosedAt = DateTime.UtcNow;
                var answer = _strataChoice;
                _strataChoice = null;
                answer?.TrySetResult(null);
            };
        }
        _strataPopoverState = null; // fresh controls, from the saved choices
        FillStrataPopover();
        _strataPopover.IsOpen = true;
    }

    private void FillStrataPopover()
    {
        var connected = _settings.ShareHost.Length > 0;
        if (_strataState == "running" && !connected)
            Forget(StrataVramAsync()); // the System Monitor's sample, read only while the popover is open
        var since = DateTime.Now - _strataSince;
        if (_strataPopoverState == _strataState)
        {
            if (_strataPopoverLive is { } live)
                live.Text = StrataLive(since);
            return;
        }
        _strataPopoverState = _strataState;
        var body = new StackPanel();
        TextBlock Line(string text, bool head = false, double top = 0)
        {
            var t = new TextBlock { Text = text, FontSize = head ? 13 : 11.5, FontWeight = head ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, head ? "TextPrimary" : "Muted");
            return t;
        }
        Button Action(string label, string name, bool primary)
        {
            var b = new Button { Content = label, Style = (Style)FindResource(primary ? "PrimaryButton" : "GhostButton"), Padding = new Thickness(14, 5, 14, 5), HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0) };
            if (!primary)
                b.Foreground = StrataStopBrush;
            AutomationProperties.SetName(b, name);
            body.Children.Add(b);
            return b;
        }
        _strataPopoverLive = null;
        if (_strataState == "off")
        {
            body.Children.Add(Line(connected ? "Start Strata on the primary PC" : "Start Strata", head: true));
            body.Children.Add(new Border { Height = 10 });
            var (vision, projection, context) = StrataChoices(body);
            var start = Action("Start", "Start Strata", primary: true);
            start.IsDefault = true;
            start.Click += (_, _) =>
            {
                _settings.StrataContext = (int)((ComboBoxItem)context.SelectedItem).Tag; // saved with the toggles by StrataStartAsync
                var answer = _strataChoice;
                _strataChoice = null;
                answer?.TrySetResult((vision.IsChecked == true, projection.IsChecked == true));
                _strataPopover!.IsOpen = false;
            };
        }
        else
        {
            body.Children.Add(Line(_strataState == "starting" ? "Strata is starting" : _strataModel, head: true));
            body.Children.Add(_strataPopoverLive = Line(StrataLive(since), top: 4));
            AutomationProperties.SetName(_strataPopoverLive, "Strata details");
            Action("Stop", "Stop Strata", primary: false).Click += async (_, _) =>
            {
                _strataPopover!.IsOpen = false;
                await StrataActAsync(null);
            };
        }
        ((Border)_strataPopover!.Child).Child = body;
    }

    // Starting: the clock; running: context, VRAM (the primary only: a connected PC's GPU is not Strata's) and the last reply's speed.
    private string StrataLive(TimeSpan since)
    {
        if (_strataState == "starting")
            return $"Loading the model… {(int)since.TotalMinutes}:{since.Seconds:00}" + (_settings.ShareHost.Length > 0 ? " on the primary PC" : "");
        var lines = new List<string>();
        if (_strataContextSize > 0)
            lines.Add($"Context {_strataContextSize / 1024}k");
        if (_settings.ShareHost.Length == 0 && _strataVram.Length > 0)
            lines.Add("VRAM " + _strataVram);
        lines.Add(_strataTps > 0 ? $"Last reply {_strataTps:0} tok/s" : "No reply yet");
        return string.Join("\n", lines);
    }

    private async Task StrataVramAsync()
    {
        var s = await SystemStats.CollectAsync(null, false);
        const double Gb = 1024.0 * 1024 * 1024;
        _strataVram = s is { VramUsed: { } used, VramTotal: { } total and > 0 } ? $"{used / Gb:0.0} / {total / Gb:0.0} GB" : "";
        if (_strataPopoverLive is { } live && _strataPopoverState == "running")
            live.Text = StrataLive(TimeSpan.Zero);
    }

    // Vision, Projection and Context, from the saved choices, added to rows.
    private (ToggleButton Vision, ToggleButton Projection, ComboBox Context) StrataChoices(StackPanel rows)
    {
        var first = rows.Children.Count;
        ToggleButton Row(string name, string on, string off, bool value)
        {
            var toggle = new ToggleButton { Style = (Style)FindResource("ToggleSwitch"), IsChecked = value, Tag = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            AutomationProperties.SetName(toggle, name);
            var hint = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            void Show() => hint.Text = toggle.IsChecked == true ? on : off;
            toggle.Checked += (_, _) => Show();
            toggle.Unchecked += (_, _) => Show();
            Show();
            DockPanel.SetDock(toggle, Dock.Right);
            rows.Children.Add(new DockPanel
            {
                Margin = new Thickness(0, rows.Children.Count == first ? 0 : 12, 0, 0),
                Children = { toggle, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = name, FontWeight = FontWeights.SemiBold }, hint } } },
            });
            return toggle;
        }
        var vision = Row("Vision", "On: pictures are read on the CPU", "Off: text only", _settings.StrataVision);
        var projection = Row("Projection", "On: experimental speed projection, layers 4-44", "Off", _settings.StrataProjection);
        var context = new ComboBox { Tag = "Context", MinWidth = 90, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        AutomationProperties.SetName(context, "Context");
        foreach (var size in Strata.Contexts)
            context.Items.Add(new ComboBoxItem { Content = $"{size / 1024}k", Tag = size, IsSelected = size == _settings.StrataContext });
        if (context.SelectedIndex < 0)
            context.SelectedIndex = 0;
        var contextHint = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Text = "How much text it remembers. More leaves less graphics memory for experts, so answers can be slower" };
        contextHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(context, Dock.Right);
        rows.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            Children = { context, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = "Context", FontWeight = FontWeights.SemiBold }, contextHint } } },
        });
        return (vision, projection, context);
    }

    // The primary PC: the other models leave the GPU (as Unload all), then Strata starts as dist/Strata.bat starts it (headless);
    // it polls until ready. The error or null.
    private async Task<string?> StrataStartHereAsync(bool vision, bool projection, int? context = null)
    {
        if (_strataState != "off")
            return null;
        var gen = ++_strataGen;
        (_strataState, _strataError, _strataSince, _strataDown, _strataLaunch) = ("starting", "", DateTime.Now, 0, null);
        RefreshStrata();
        UnloadLocalModels();
        await UnloadSharedChatModelsAsync(CancellationToken.None);
        var (code, output) = _settings.StrataPreset.Trim().Length > 0 ? (0, "") : await StrataRunAsync("launch", "--list-presets", "--output", "json");
        if (Strata.Preset(_settings.StrataPreset, output) is not { } preset)
            return code != 0 ? Strata.Message(output) ?? $"strata exited with code {code}" : "no Strata launch preset found (strata launch --list-presets)";
        if (gen != _strataGen)
            return null; // stopped meanwhile
        var size = context is { } c && Strata.Contexts.Contains(c) ? c : _settings.StrataContext; // a connected PC's choice, else this PC's
        var launch = StrataRunAsync(Strata.LaunchArgs(StrataCommand, preset, vision, projection, size));
        (_strataLaunch, _strataContextSize) = (Strata.Launch, size); // before the StartTimeout wait: the polls meanwhile know a launch is at work
        (code, output) = await launch;
        if (gen != _strataGen)
            return null;
        if (code is not (0 or Strata.StillLoading))
            return Strata.Message(output) ?? $"strata exited with code {code}";
        Log($"Strata starting (preset {preset}, vision {(vision ? "cpu" : "off")}, projection {(projection ? "on" : "off")}, context {size / 1024}k)");
        return null;
    }

    // `launch --stop`; when launch runs nothing and no launch from here is at work (it may not be listed yet), the runtime of the
    // profile setting (or the first profile): one started another way.
    private async Task<string?> StrataStopHereAsync()
    {
        var fromHere = _strataLaunch is { IsCompleted: false };
        _strataGen++;
        (_strataState, _strataLaunch) = ("off", null);
        RefreshStrata();
        var (code, output) = !fromHere && Strata.Running((await StrataRunAsync("launch", "--status", "--output", "json")).Output) is []
            ? await StrataRunAsync("runtime", "stop", "--profile", await StrataProfileAsync() ?? "", "--json")
            : await StrataRunAsync("launch", "--stop");
        Log("Strata stopped" + (code == 0 ? "" : $" (exit code {code})"));
        return code == 0 ? null : Strata.Message(output) ?? $"strata exited with code {code}";
    }

    // Strata makes way for another model on this GPU (the primary only: a connected PC's own models use its own GPU). Any thread.
    // Done when the stop is, or after Strata.MakeWayBound: a stuck stop never holds a load (or another PC's chat) for longer.
    private async Task StrataMakeWayAsync(string why)
    {
        if (_settings.ShareHost.Length > 0 || _strataState == "off")
            return;
        var stop = Dispatcher.InvokeAsync(async () =>
        {
            if (_strataState == "off")
                return;
            Log($"Strata stopped to make room for {why}");
            await StrataStopHereAsync();
        }).Task.Unwrap();
        if (await Task.WhenAny(stop, Task.Delay(Strata.MakeWayBound)) != stop)
            Dispatcher.Invoke(() => Log($"Strata had not stopped after {Strata.MakeWayBound.TotalSeconds:0} s; {why} goes ahead"));
    }

    // Unload all on the primary PC: Strata as the button knows it (StrataMakeWayAsync), then any launch Strata still lists
    // (`launch --stop`: one started from dist/Strata.bat, Strata's app or the command line), then any Strata engine process
    // still running, ended (Strata.Leftovers). A connected PC: nothing here (its Unload all asks the primary). Any thread.
    private async Task StrataSweepAsync(string why)
    {
        if (_settings.ShareHost.Length > 0)
            return;
        await StrataMakeWayAsync(why);
        if (Strata.Running((await StrataRunAsync("launch", "--status", "--output", "json")).Output) is [_, ..])
            await StrataRunAsync("launch", "--stop");
        var left = Strata.Leftovers();
        foreach (var (pid, _) in left)
            Strata.Kill(pid);
        await Dispatcher.InvokeAsync(() =>
        {
            if (left.Count > 0)
                Log($"{why}: ended {left.Count} Strata process(es) still running ({string.Join(", ", left.Select(l => $"{l.Name} {l.Pid}"))})");
            if (_strataState != "off")
            {
                _strataGen++;
                (_strataState, _strataLaunch) = ("off", null);
                RefreshStrata();
            }
        });
    }

    // Whether role runs on a local model: a remote API worker (Flash Next Fast, which is Strata itself) never makes Strata leave.
    private bool LocalWorker(string role)
    {
        if (CardFor(role) is { IsCustom: true } card)
            return card.Config.Remote is null;
        try
        {
            var path = ActiveConfigPath();
            return !File.Exists(path) || !LauncherLogic.IsRemote(JsonNode.Parse(File.ReadAllText(path))?["roles"]?[ConfigRole(role)]);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return true; }
    }

    // ---- the share: GET /share/strata = the state, POST {"action":"start"|"stop"} (on the primary PC)

    private string StrataJson() => JsonSerializer.Serialize(new { state = _strataState, error = _strataError, model = _strataModel });

    private async Task<ImageShare.Response> ServeStrataAsync(ImageShare.Request request)
    {
        if (request.Method == "GET")
            return new(200, await Dispatcher.InvokeAsync(StrataJson));
        string? action = null;
        bool? vision = null, projection = null; // the connected PC's choices; missing = this PC's last ones
        int? context = null;
        try
        {
            var body = JsonNode.Parse(Encoding.UTF8.GetString(request.Body));
            (action, vision, projection, context) = ((string?)body?["action"], (bool?)body?["vision"], (bool?)body?["projection"], (int?)body?["context"]);
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException or FormatException) { action = null; }
        if (action is not ("start" or "stop"))
            return ImageShare.Error(400, "The body is not {\"action\":\"start\"|\"stop\"}");
        return await await Dispatcher.InvokeAsync(async () =>
        {
            var error = action == "start" ? await StrataStartHereAsync(vision ?? _settings.StrataVision, projection ?? _settings.StrataProjection, context) : await StrataStopHereAsync();
            if (error is not null)
            {
                StrataFailed(error);
                return ImageShare.Error(500, error);
            }
            return new ImageShare.Response(200, StrataJson());
        });
    }

    private (int Port, string Key) StrataUpstream() => (_strataPort, ApiKeys.Get(Strata.KeyEnv) ?? "");

    // A connected PC's call to the primary's /share/strata; InvalidOperationException with the message when it fails.
    private async Task<string> StrataShareAsync(HttpMethod method, object? payload)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var request = new HttpRequestMessage(method, ModelShare.ImagesUrl(_settings.ShareHost) + Strata.SharePath);
        if (payload is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.Authorization = new("Bearer", Environment.GetEnvironmentVariable(ModelShare.KeyEnv) ?? "");
        try
        {
            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            return response.IsSuccessStatusCode ? body : throw new InvalidOperationException(ImageShare.ErrorText((int)response.StatusCode, body));
        }
        catch (Exception x) when (x is HttpRequestException or TaskCanceledException) { throw new InvalidOperationException(ImageShare.CannotReach, x); }
    }

    private void StrataFromPrimary(string json)
    {
        JsonNode? reply = null;
        try { reply = JsonNode.Parse(json); }
        catch (JsonException) { }
        var (was, state) = (_strataState, (string?)reply?["state"] is "starting" or "running" ? (string)reply!["state"]! : "off");
        if (state == "starting" && was != "starting")
            _strataSince = DateTime.Now;
        _strataState = state;
        _strataModel = (string?)reply?["model"] is { Length: > 0 } m ? m : _strataModel;
        RefreshStrata();
        if (was == "starting" && state == "running")
            Toast("Strata is ready on the primary PC");
        else if (was == "starting" && state == "off" && (string?)reply?["error"] is { Length: > 0 } error)
            Toast("Strata: " + error, "#FF667A");
    }

    // A connected PC: its custom worker "Flash Next Fast" goes to Strata through the primary's share (created when missing).
    private void EnsureStrataWorker()
    {
        var card = _cards.FirstOrDefault(c => c.IsCustom && c.Title.Equals(Strata.WorkerTitle, StringComparison.OrdinalIgnoreCase));
        if (card is null)
        {
            card = AddCustomWorker(select: false);
            card.Title = Strata.WorkerTitle;
        }
        var remote = new LauncherLogic.RemoteRole(ModelShare.ImagesUrl(_settings.ShareHost) + Strata.Prefix.TrimEnd('/'), _strataModel, ModelShare.KeyEnv, "600");
        if (card.Config.Remote == remote)
            return;
        SetCustomRemote(card, remote);
        SyncCustomWorkers();
        SaveWorkers();
        Log($"{Strata.WorkerTitle}: Strata on the primary PC at {remote.BaseUrl}");
    }

    // ---- --strata-smoke (App.xaml.cs): the off-screen window with a fake Strata CLI and a fake primary PC; nothing real starts.

    internal async Task<bool> StrataSmoke()
    {
        await Task.Delay(300);
        bool Fail(string why) { Console.Error.WriteLine("strata-smoke: " + why); return false; }
        _dialogsQuiet = true;
        const string cmd = @"X:\Smoke\terminal\current\bin\strata.cmd"; // a fixed path: the launch's argv is known
        (_settings.StrataCommand, _settings.StrataDataDir, _settings.StrataPreset, _settings.StrataProfile) = (cmd, "", "", "");
        const string off = " --set control-vector-scaled=off --set control-vector-layer-range=off --set cvec-mode=off --set cvec-dir=off --restart --no-tui";
        const string on = @" --set control-vector-scaled=X:\Smoke\terminal\current\data\experimental-speed-projection\Qwen3.8-Flash-Next-experimental-speed-projection.gguf:1.0"
            + " --set control-vector-layer-range=4-44 --set cvec-mode=project --set cvec-dir=per-layer --restart --no-tui";
        var calls = new List<string>();
        var (fakeState, launchEnv) = ("stopped", "");
        var (launched, hangPresets, stopDelay, stopDone, launchCancelled) = (false, false, 0, false, false);
        var quietLaunch = false; // set: `launch --preset` leaves Strata stopped and unlisted (still stopping the old server)
        TaskCompletionSource? hangLaunch = null; // set: `launch --preset` answers only when it completes, as a 10-30 minute load
        (Strata.ShortTimeout, Strata.StopTimeout, Strata.StartTimeout, Strata.MakeWayBound) = (TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        Strata.Runner = async (command, dataDir, args, ct) =>
        {
            lock (calls)
                calls.Add(string.Join(' ', args));
            switch (args)
            {
                case ["profile", "list"]:
                    return (0, "smoke-profile  0000\n");
                case ["launch", "--list-presets", ..]:
                    if (hangPresets)
                        await new TaskCompletionSource().Task; // never answers, and never looks at its cancel
                    return (0, """{"ok": true, "presets": [{"name": "Office"}, {"name": "Best Speed"}]}""");
                case ["launch", "--status", ..]:
                    return (0, launched && fakeState != "stopped" ? """{"ok": true, "running": [{"name": "best-speed", "profile": "launch-best-speed", "state": "starting"}]}""" : """{"ok": true, "running": []}""");
                case ["launch", "--preset", ..]:
                    launchEnv = command + "|" + dataDir;
                    if (!quietLaunch)
                        (launched, fakeState) = (true, "loading");
                    ct.Register(() => launchCancelled = true); // a kill would take the server with it
                    if (hangLaunch is { } loading)
                        await loading.Task;
                    return (0, "");
                case ["launch", "--stop"] or ["runtime", "stop", ..]:
                    stopDone = false;
                    await Task.Delay(stopDelay);
                    (fakeState, launched, stopDone) = ("stopped", false, true);
                    return (0, """{"ok": true}""");
                case ["runtime", "status", ..]:
                    return fakeState == "stopped" ? (3, """{"ok": false, "error": {"code": 3, "message": "not running"}}""")
                        : fakeState == "failed" ? (3, """{"ok": false, "error": {"code": 3, "message": "smoke load failed"}}""")
                        : (0, $$"""{"ok": true, "state": "{{fakeState}}", "generation_ready": {{(fakeState == "ready" ? "true" : "false")}}, "api_url": "http://127.0.0.1:1"}""");
                default:
                    return (0, """{"ok": true}""");
            }
        };
        int Count(string start) { lock (calls) return calls.Count(c => c.StartsWith(start)); }
        bool Saw(string start) { lock (calls) return calls.Any(c => c.StartsWith(start)); }
        string Calls() { lock (calls) return string.Join("|", calls); }
        void Clear() { lock (calls) calls.Clear(); }
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 100 && !done(); i++)
                await Task.Delay(100);
            return done();
        }
        // Answers the pill's popover the next press opens: the toggles (null = as shown), then Start or a dismissal. What it showed,
        // or null when no popover opened.
        Task<(bool Vision, bool Projection)?> Answer(bool start, bool? vision = null, bool? projection = null, int? context = null) => Dispatcher.InvokeAsync(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                if (_strataPopover is { IsOpen: true, Child: var dialog }
                    && SmokeFind<ToggleButton>(dialog, t => "Vision".Equals(t.Tag)) is { } v && SmokeFind<ToggleButton>(dialog, t => "Projection".Equals(t.Tag)) is { } p)
                {
                    (bool, bool) shown = (v.IsChecked == true, p.IsChecked == true);
                    v.IsChecked = vision ?? shown.Item1;
                    p.IsChecked = projection ?? shown.Item2;
                    if (context is { } size && SmokeFind<ComboBox>(dialog, c => "Context".Equals(c.Tag)) is { } box)
                        box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(i => (int)i.Tag == size);
                    if (start)
                        SmokeClick(SmokeFind<Button>(dialog, b => b.Content as string == "Start")!);
                    else
                        _strataPopover.IsOpen = false; // clicked away
                    return ((bool, bool)?)shown;
                }
                await Task.Delay(50);
            }
            return null;
        }).Task.Unwrap();
        async Task<(bool Vision, bool Projection)?> PressStart(bool start, bool? vision = null, bool? projection = null, int? context = null)
        {
            var answer = Answer(start, vision, projection, context);
            await StrataPressAsync();
            return await answer;
        }
        async Task<string?> Running()
        {
            fakeState = "loading";
            await StrataStartHereAsync(true, true);
            fakeState = "ready";
            if (!await Until(() => _strataState == "running"))
                return "Strata never came up";
            Clear();
            return null;
        }

        string Pill() => AutomationProperties.GetName(StrataPill);
        // The primary PC: the pill starts grey "Strata"; a press opens the popover with Vision, Projection and Context; a dismissal
        // starts nothing; Start launches with the popover's choices (shown from the saved ones) and saves them; starting (amber,
        // clock) -> running (green) -> the popover's Stop.
        if (StrataText.Text != "Strata" || StrataDot.Fill != StrataGrey || Pill() != "Strata: off")
            return Fail($"the pill starts as \"{StrataText.Text}\" ({Pill()})");
        SmokeClick(StrataPill);
        if (_strataPopover is not { IsOpen: true, Child: var offCard } || SmokeFind<ToggleButton>(offCard, t => "Vision".Equals(t.Tag)) is null
            || SmokeFind<ToggleButton>(offCard, t => "Projection".Equals(t.Tag)) is null || SmokeFind<ComboBox>(offCard, c => "Context".Equals(c.Tag)) is null
            || SmokeFind<Button>(offCard, b => b.Content as string == "Start") is null)
            return Fail("the pill's press while off did not open the popover with Vision, Projection, Context and Start");
        _strataPopover.IsOpen = false;
        (_settings.StrataVision, _settings.StrataProjection, _settings.StrataContext) = (true, true, Strata.Contexts[0]);
        if (await PressStart(false, false, false) is not (true, true) || Calls().Length > 0 || _strataState != "off" || _settings is not { StrataVision: true, StrataProjection: true })
            return Fail($"Cancel: state {_strataState}, calls [{Calls()}]");
        if (await PressStart(true, projection: false, context: 262144) is not (true, true) || !Saw("launch --preset Best Speed --vision cpu" + off + " --context 262144") || launchEnv != cmd + @"|X:\Smoke"
            || !StrataText.Text.StartsWith("Strata 0:0") || StrataDot.Fill != StrataAmber)
            return Fail($"after Start: \"{StrataText.Text}\", env {launchEnv}, calls [{Calls()}]");
        if (_settings is not { StrataVision: true, StrataProjection: false, StrataContext: 262144 } || AppSettings.Load() is not { StrataVision: true, StrataProjection: false, StrataContext: 262144 })
            return Fail("Start did not save the choices");
        fakeState = "ready";
        if (!await Until(() => Pill() == "Strata: running") || StrataText.Text != "Strata" || StrataDot.Fill != StrataGreen)
            return Fail($"never running: \"{StrataText.Text}\" ({Pill()})");
        Clear();
        SmokeClick(StrataPill);
        if (_strataPopover is not { IsOpen: true, Child: var runCard } || SmokeFind<TextBlock>(runCard, t => t.Text == _strataModel) is null
            || SmokeFind<TextBlock>(runCard, t => t.Text.Contains("Context 256k")) is null || SmokeFind<Button>(runCard, b => b.Content as string == "Stop") is not { } stopButton)
            return Fail("the pill's press while running did not open the popover with the model, context and Stop");
        SmokeClick(stopButton);
        if (!await Until(() => Saw("launch --stop")) || Saw("runtime stop") || StrataText.Text != "Strata" || Pill() != "Strata: off" || _strataPopover.IsOpen)
            return Fail($"after the popover's Stop: \"{StrataText.Text}\" ({Pill()}), calls [{Calls()}]");
        if (await PressStart(false) is not (true, false))
            return Fail("the popover did not show the saved choices");

        // StrataStartAsync (the phone's Start): no window; it launches with its choices and saves them.
        Clear();
        var popped = Answer(false); // dismisses a popover, should one open
        await StrataStartAsync(false, true);
        if (await popped is not null || !Saw("launch --preset Best Speed --vision off" + on) || _strataState != "starting"
            || AppSettings.Load() is not { StrataVision: false, StrataProjection: true })
            return Fail($"StrataStartAsync: state {_strataState}, calls [{Calls()}]");
        await StrataStartAsync(true, false); // already starting: nothing starts, nothing is saved
        if (_strataState != "starting" || AppSettings.Load() is not { StrataVision: false, StrataProjection: true })
            return Fail($"StrataStartAsync while starting: state {_strataState}, saved {AppSettings.Load().StrataVision}/{AppSettings.Load().StrataProjection}");
        await StrataPressAsync();
        if (_strataState != "off")
            return Fail("Stop after StrataStartAsync");

        // Strata started another way (launch runs nothing): Stop stops the profile's runtime.
        if (await Running() is { } e0) return Fail(e0);
        launched = false;
        await StrataPressAsync();
        if (!Saw("runtime stop --profile smoke-profile --json") || Saw("launch --stop") || _strataState != "off")
            return Fail($"the runtime stop fallback: calls [{Calls()}]");

        // A hung `launch --list-presets`: it fails at its limit with that message, and the next press works (the gate is free).
        hangPresets = true;
        var answered = Answer(true);
        var press = StrataPressAsync();
        if (await Task.WhenAny(press, Task.Delay(10000)) != press || await answered is null || _strataState != "off" || !_strataError.Contains("did not finish"))
            return Fail($"a hung strata call: done {press.IsCompleted}, state {_strataState}, error \"{_strataError}\"");
        hangPresets = false;
        Clear();
        answered = Answer(true);
        press = StrataPressAsync();
        if (await Task.WhenAny(press, Task.Delay(10000)) != press || await answered is null || !Saw("launch --preset") || _strataState != "starting")
            return Fail($"after a hung call the next start: state {_strataState}, calls [{Calls()}]");

        // Strata stops by itself while starting: its error is toasted within two polls, not after 20 minutes.
        fakeState = "failed";
        Clear();
        if (!await Until(() => _strataState == "off") || !ToastsOf("Strata: smoke load failed").Any() || Count("runtime status") > 2)
            return Fail($"a failed start: state {_strataState}, error \"{_strataError}\", status calls {Count("runtime status")}");

        // A launch still loading (it answers only when the model is ready): the press stops waiting for it, the polls and Stop run
        // meanwhile, and it is never cancelled (a kill would take the server with it).
        hangLaunch = new TaskCompletionSource();
        Clear();
        answered = Answer(true);
        press = StrataPressAsync();
        if (await Task.WhenAny(press, Task.Delay(10000)) != press || await answered is null || !Saw("launch --preset") || _strataState != "starting")
            return Fail($"a loading launch held the start: done {press.IsCompleted}, state {_strataState}, calls [{Calls()}]");
        if (!await Until(() => Saw("runtime status")) || _strataState != "starting")
            return Fail($"no status while the launch loads: state {_strataState}, calls [{Calls()}]");
        Clear();
        press = StrataPressAsync();
        if (await Task.WhenAny(press, Task.Delay(10000)) != press || !Saw("launch --stop") || _strataState != "off")
            return Fail($"Stop while the launch loads: done {press.IsCompleted}, state {_strataState}, calls [{Calls()}]");
        var cancelled = launchCancelled;
        hangLaunch.SetResult();
        hangLaunch = null;
        if (cancelled)
            return Fail("the loading launch was cancelled");

        // `launch --restart` still stopping the old server (launch --status lists nothing, the runtime is stopped) through several
        // polls, all inside the StartTimeout window: the start keeps waiting on the launch, then runs.
        (quietLaunch, hangLaunch, fakeState, launched, Strata.StartTimeout) = (true, new TaskCompletionSource(), "stopped", false, TimeSpan.FromSeconds(10));
        Clear();
        answered = Answer(true);
        press = StrataPressAsync();
        var shownUnlisted = await answered; // the popover answers after the press returns (the window answered inside it)
        for (var i = 0; i < 50 && _strataState == "starting"; i++)
            await Task.Delay(100);
        if (shownUnlisted is null || _strataState != "starting" || Count("launch --status") < 2)
            return Fail($"an unlisted launch failed the start: state {_strataState}, error \"{_strataError}\", calls [{Calls()}]");
        (launched, fakeState) = (true, "ready");
        if (!await Until(() => _strataState == "running"))
            return Fail($"the unlisted launch never ran: state {_strataState}");
        hangLaunch.SetResult();
        if (await Task.WhenAny(press, Task.Delay(10000)) != press)
            return Fail("the start never finished after its launch did");
        await StrataPressAsync();

        // Stop in that window stops the launch (`launch --stop`), never the first profile's runtime.
        (hangLaunch, fakeState, launched, Strata.StartTimeout) = (new TaskCompletionSource(), "stopped", false, TimeSpan.FromSeconds(2));
        Clear();
        answered = Answer(true);
        press = StrataPressAsync();
        if (!await Until(() => Saw("launch --preset")) || await answered is null)
            return Fail("no launch for the stop in the unlisted window");
        Clear();
        await StrataPressAsync();
        if (!Saw("launch --stop") || Saw("runtime stop") || _strataState != "off")
            return Fail($"Stop of an unlisted launch: state {_strataState}, calls [{Calls()}]");
        hangLaunch.SetResult();
        (hangLaunch, quietLaunch) = (null, false);
        if (await Task.WhenAny(press, Task.Delay(10000)) != press)
            return Fail("the stopped start never finished");

        // Unload all stops Strata.
        if (await Running() is { } e1) return Fail(e1);
        UnloadModels_Click(this, new RoutedEventArgs());
        if (!await Until(() => Saw("launch --stop")) || _strataState != "off")
            return Fail("Unload all did not stop Strata");

        // A Flash Next Fast turn (remote) keeps Strata; a local worker's turn and an image server's start stop it.
        var flash = new RoleCard("cw-smoke-flash", Strata.WorkerTitle, custom: true)
            { Config = new WorkerSetting { Id = "cw-smoke-flash", Title = Strata.WorkerTitle, Custom = true, Remote = new LauncherLogic.RemoteRole("http://127.0.0.1:8080/v1", Strata.DefaultModel, Strata.KeyEnv, "600") } };
        var local = new RoleCard("cw-smoke-local", "Smoke local", custom: true) { Config = new WorkerSetting { Id = "cw-smoke-local", Title = "Smoke local", Custom = true } };
        _cards.Add(flash);
        _cards.Add(local);
        try
        {
            if (await Running() is { } e2) return Fail(e2);
            FreeGpuForChat(flash.Role);
            await Task.Delay(300);
            if (Saw("launch --stop") || _strataState != "running")
                return Fail("a Flash Next Fast turn stopped Strata");
            // the pill shows the speed of the last reply on a Strata worker; a local worker's reply leaves it
            StrataReply(flash.Role, 41.2);
            StrataReply(local.Role, 99);
            if (StrataText.Text != "Strata 41 tok/s" || Pill() != "Strata: running, 41 tok/s")
                return Fail($"the pill after a Flash Next Fast reply: \"{StrataText.Text}\" ({Pill()})");
            FreeGpuForChat(local.Role);
            if (!await Until(() => Saw("launch --stop")) || _strataState != "off")
                return Fail("a local worker's turn did not stop Strata");
            if (await Running() is { } e3) return Fail(e3);
            try { await StartImageServerAsync([], CancellationToken.None); }
            catch (Exception) { } // no sd-server in the smoke's data folder: only the make-way before it matters
            if (!Saw("launch --stop") || _strataState != "off")
                return Fail("an image generation did not stop Strata");

            // A turn's engine starts after Strata's stop has finished (the callers await FreeGpuForChatAsync, then Start).
            if (await Running() is { } e4) return Fail(e4);
            stopDelay = 500;
            await FreeGpuForChatAsync(local.Role);
            stopDelay = 0;
            if (!stopDone || _strataState != "off")
                return Fail($"the engine would start before Strata stopped: stop done {stopDone}");

            // A project run led by a remote worker makes way when its Reviewer is local; Lead only (solo) does not.
            var (conv, mode) = (_codeConv, _settings.WorkflowMode);
            try
            {
                _codeConv = new ConversationStore.Conversation { Worker = flash.Role };
                _settings.WorkflowMode = "solo";
                if (await Running() is { } e5) return Fail(e5);
                StrataMakeWayForRun();
                await Task.Delay(300);
                if (Saw("launch --stop") || RunLead != flash.Role)
                    return Fail($"a solo run led by Flash Next Fast stopped Strata (lead {RunLead})");
                _settings.WorkflowMode = "dual";
                StrataMakeWayForRun();
                if (!await Until(() => Saw("launch --stop")) || _strataState != "off")
                    return Fail("a run with a remote Lead and a local Reviewer did not stop Strata");
            }
            finally { (_codeConv, _settings.WorkflowMode) = (conv, mode); }
        }
        finally
        {
            _cards.Remove(flash);
            _cards.Remove(local);
        }

        // A connected PC: the button asks the primary (a fake share server) with the window's choices and points its Flash Next Fast
        // worker there.
        var asked = new List<string>();
        var primaryState = "off";
        using var primary = new ImageShare.Server(System.Net.IPAddress.Loopback, ModelShare.ImagePort, 1, () => "smoke-key", (r, _) =>
        {
            lock (asked)
                asked.Add(r.Method + " " + r.Path + " " + Encoding.UTF8.GetString(r.Body));
            if (r.Method == "POST")
                primaryState = Encoding.UTF8.GetString(r.Body).Contains("start") ? "starting" : "off";
            return Task.FromResult(new ImageShare.Response(200, JsonSerializer.Serialize(new { state = primaryState, error = "", model = "smoke-model" })));
        });
        var (host, keyBefore) = (_settings.ShareHost, Environment.GetEnvironmentVariable(ModelShare.KeyEnv));
        var ownFlash = new RoleCard("cw-smoke-flash2", Strata.WorkerTitle, custom: true) { Config = new WorkerSetting { Id = "cw-smoke-flash2", Title = Strata.WorkerTitle, Custom = true } };
        _cards.Add(ownFlash);
        try
        {
            _settings.ShareHost = "127.0.0.1"; // the fake primary on loopback:ModelShare.ImagePort (a real share binds the Tailscale address)
            Environment.SetEnvironmentVariable(ModelShare.KeyEnv, "smoke-key");
            Clear();
            if (await PressStart(true, false, true) is null || asked.FirstOrDefault() is not { } first || first != "POST /share/strata {\"action\":\"start\",\"vision\":false,\"projection\":true,\"context\":262144}"
                || Saw("launch") || Saw("runtime"))
                return Fail($"the connected PC asked [{string.Join("|", asked)}], ran [{Calls()}]");
            if (ownFlash.Config.Remote is not { Model: "smoke-model", KeyEnv: ModelShare.KeyEnv } r || r.BaseUrl != $"http://127.0.0.1:{ModelShare.ImagePort}/strata/v1")
                return Fail($"the Flash Next Fast worker: {ownFlash.Config.Remote}");
            if (!StrataText.Text.StartsWith("Strata 0:"))
                return Fail($"the connected PC's pill: \"{StrataText.Text}\"");
            primaryState = "running";
            if (!await Until(() => Pill() == "Strata: running"))
                return Fail($"the connected PC never showed the primary's running Strata: \"{StrataText.Text}\"");
            await StrataPressAsync();
            if (!asked.Any(a => a.StartsWith("POST /share/strata {\"action\":\"stop\"}")) || Pill() != "Strata: off")
                return Fail($"the connected PC's Stop: asked [{string.Join("|", asked)}], \"{StrataText.Text}\"");
        }
        finally
        {
            _cards.Remove(ownFlash);
            _settings.ShareHost = host;
            Environment.SetEnvironmentVariable(ModelShare.KeyEnv, keyBefore);
        }

        // The primary serves a connected PC's start: with its choices when the body carries them (not saved here), else its own.
        (_settings.StrataVision, _settings.StrataProjection) = (true, false);
        ImageShare.Request Post(string body) => new("POST", Strata.SharePath, new(), Encoding.UTF8.GetBytes(body));
        foreach (var (body, want) in new[] { ("""{"action":"start","vision":false,"projection":true,"context":196608}""", "launch --preset Best Speed --vision off" + on + " --context 196608"), ("""{"action":"start"}""", "launch --preset Best Speed --vision cpu" + off) })
        {
            Clear();
            if ((await ServeStrataAsync(Post(body))).Status != 200 || !Saw(want) || _settings is not { StrataVision: true, StrataProjection: false })
                return Fail($"the share's start {body}: calls [{Calls()}], saved {_settings.StrataVision}/{_settings.StrataProjection}");
            if ((await ServeStrataAsync(Post("""{"action":"stop"}"""))).Status != 200 || !Saw("launch --stop") || _strataState != "off")
                return Fail($"the share's stop: state {_strataState}, calls [{Calls()}]");
        }

        // Unload all: a Strata the button never started (launch lists it, the button is off) is stopped, and an engine process
        // still running after that is ended.
        Clear();
        (launched, fakeState) = (true, "ready");
        var killed = new List<int>();
        var (leftovers, kill) = (Strata.Leftovers, Strata.Kill);
        (Strata.Leftovers, Strata.Kill) = (() => [(4242, "strata-vision")], killed.Add);
        try
        {
            await UnloadAllAsync();
            if (!Saw("launch --stop") || killed is not [4242] || _strataState != "off")
                return Fail($"Unload all with a Strata started elsewhere: calls [{Calls()}], killed [{string.Join(",", killed)}], state {_strataState}");
        }
        finally { (Strata.Leftovers, Strata.Kill) = (leftovers, kill); }
        return true;
    }
}
