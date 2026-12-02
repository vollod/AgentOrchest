using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentOrchestrator;

// The Text to Speech tab: a code-built WPF page in TtsView (no WebView2). Its actions go through one in-process TtsBridge, the
// command table the bridge handlers (RegisterStudio, RegisterTtsSettings, RegisterTtsVoices) fill; their pushed {event, data}
// re-render the matching panel (TtsOnEvent). Sub-tabs: studio, voices, reading, dictation (_ttsTab).
public partial class MainWindow
{
    private TtsBridge? _ttsBridge; // the page's command table, made on the first OpenTts
    private string _ttsTab = "studio"; // the sub-tab shown
    private readonly Dictionary<string, Panel> _ttsPanels = new();
    private readonly Dictionary<string, ToggleButton> _ttsTabButtons = new();

    // tab: "studio", "voices", "reading" or "dictation".
    private void OpenTts(string tab = "studio")
    {
        CloseRemoteApi();
        CloseModelHub();
        CloseModelSettings();
        CloseSkills();
        CloseLearning();
        CloseImages();
        CloseSystemMonitor();
        Reveal(CodeView, false);
        Reveal(ChatView, false);
        Reveal(TtsView, true);
        if (_ttsBridge is null)
            BuildTtsPage();
        ShowTtsTab(tab);
    }

    private void BuildTtsPage()
    {
        // The web build's WebView2 profile, no longer used: free its disk space (it may be locked by a stray process: then later).
        try { System.IO.Directory.Delete(System.IO.Path.Combine(AppSettings.DataRoot, "tts-web"), true); } catch (Exception) { }
        var bridge = _ttsBridge = new TtsBridge(json =>
        {
            using var message = JsonDocument.Parse(json);
            if (message.RootElement.TryGetProperty("event", out var evt))
                TtsOnEvent(evt.GetString() ?? "", message.RootElement.GetProperty("data").Clone());
        });
        bridge.Register("ping", _ => Task.FromResult<object?>("pong"));
        RegisterStudio(bridge);
        RegisterTtsSettings(bridge);
        RegisterTtsVoices(bridge);

        var page = new StackPanel { MaxWidth = 1240, Margin = new Thickness(32, 28, 32, 20) };
        var title = new TextBlock { Text = "Text to Speech", FontSize = 28, FontWeight = FontWeights.Medium };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        var tag = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = TtsText("TTS", 11, muted: true) };
        ((TextBlock)tag.Child).FontWeight = FontWeights.SemiBold;
        tag.SetResourceReference(Border.BorderBrushProperty, "Border");
        page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { title, tag } });
        var sub = TtsText("Write something and hear it in your voices, and set how replies and calls are read. Everything that was in Settings › Voice now lives here.", 13, muted: true);
        sub.Margin = new Thickness(0, 6, 0, 14);
        page.Children.Add(sub);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        var strip = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 0, 0, 18), Child = tabs };
        strip.SetResourceReference(Border.BorderBrushProperty, "Border");
        page.Children.Add(strip);
        foreach (var (key, label) in new[] { ("studio", "Studio"), ("voices", "Voices"), ("reading", "Reading & playback"), ("dictation", "Dictation") })
        {
            var button = new ToggleButton { Content = label, Tag = "TtsTab:" + key, Margin = new Thickness(0, 0, 4, 0) };
            button.SetResourceReference(StyleProperty, "SegToggle");
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => ShowTtsTab(key);
            tabs.Children.Add(button);
            _ttsTabButtons[key] = button;
            var panel = new StackPanel { Tag = "TtsPanel:" + key, MaxWidth = key is "studio" ? double.PositiveInfinity : 860, HorizontalAlignment = key is "studio" ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
            _ttsPanels[key] = panel;
            page.Children.Add(panel);
        }
        BuildTtsStudio(_ttsPanels["studio"]);
        BuildTtsVoices(_ttsPanels["voices"]);
        BuildTtsReading(_ttsPanels["reading"]);
        BuildTtsDictation(_ttsPanels["dictation"]);
        TtsView.Children.Clear();
        TtsView.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Tag = "TtsPage" });
    }

    // Shows one sub-tab and loads what it shows (as the former web page did on a switch).
    private void ShowTtsTab(string tab)
    {
        var was = _ttsTab;
        _ttsTab = _ttsPanels.ContainsKey(tab) ? tab : "studio";
        if (was == "studio" && _ttsTab != "studio" && (_stPlaying || _stRunning)) // making: the first sentence may not play yet
            _ = StCall("studio.pause");
        else if (was != "studio" && _ttsTab == "studio")
            _ = StRefreshVoices(); // not while making or exporting
        foreach (var (key, panel) in _ttsPanels)
        {
            panel.Visibility = key == _ttsTab ? Visibility.Visible : Visibility.Collapsed;
            _ttsTabButtons[key].IsChecked = key == _ttsTab;
        }
        if (_ttsTab == "voices")
            _ = TtsLoadVoices();
        else if (_ttsTab == "reading")
            _ = TtsLoadReading();
        else if (_ttsTab == "dictation")
            _ = TtsLoadDictation();
    }

    // A pushed event: re-render its panel (the pushes are already on the Dispatcher; reading.changed is coalesced by PushReading).
    private void TtsOnEvent(string evt, JsonElement data)
    {
        switch (evt)
        {
            case "reading.changed":
                RenderReading(data, push: true);
                RenderVoicesGate(data);
                _ = StRefreshVoices(); // a voice or the speed changed elsewhere
                if (_blends.ValueKind == JsonValueKind.Object) // a blend saved, renamed or deleted elsewhere
                    _ = TtsRelistBlends();
                if (_cVoices.ValueKind == JsonValueKind.Array) // a Chatterbox voice saved, renamed or deleted elsewhere
                    _ = TtsRelistCb();
                break;
            case "studio.progress": StOnProgress(data); break;
            case "studio.note": StErr(S(data, "text")); break;
            case "studio.playing": StOnPlaying(data); break;
            case "dictation.progress": RenderDictation(data); break;
            case "kokoro.changed" or "kokoro.progress": RenderBuilds(data, push: true); break;
            case "cb.changed" or "cb.progress": RenderCb(data); break;
            case "cb.level": if (_cRecording) _cLevel.Value = data.GetProperty("level").GetDouble(); break;
            case "cb.recorded": CbRecorded(data); break;
        }
    }

    // The saved blends again after a push; a failure is ignored and leaves the status line alone, as the former web page did.
    private async Task TtsRelistBlends()
    {
        try { RenderBlends(await TtsCall("blend.list"), push: true); }
        catch (TtsCommandException) { }
    }

    // Hides the tab (the page itself stays built) and frees what it held: Studio playback stops (the take stays; an export in
    // flight lands) and Chatterbox drafts are dropped. Each step is a no-op when there is nothing to free, so it runs on every
    // close, shown or not (the bridge smokes close without the page).
    private void CloseTts()
    {
        Reveal(TtsView, false);
        StudioHalt(cancelMaking: false);
        DropChatterboxDrafts();
        if (_cEditor is not null) // the page is built
            CbReset(); // Record back, the Chatterbox editor closed
    }

    // A command on the page's table: args serialized, the handler's result as JSON; refusals throw TtsCommandException.
    private Task<JsonElement> TtsCall(string cmd, object? args = null) =>
        _ttsBridge!.Call(cmd, JsonSerializer.SerializeToElement(args ?? new { }));

    // TtsCall, with a refusal shown in status (or as a toast when the panel has none) and null returned.
    private async Task<JsonElement?> TtsTry(string cmd, object? args = null, TextBlock? status = null)
    {
        try
        {
            var result = await TtsCall(cmd, args);
            if (status is not null)
                status.Text = "";
            return result;
        }
        catch (TtsCommandException e)
        {
            if (status is not null)
                status.Text = e.Message;
            else
                Toast(e.Message);
            return null;
        }
    }

    // ---- helpers the panels share (the concept's look, themed by DynamicResource only)

    // The error colour: the TtsDanger resource ApplyAccent sets per theme (darker on Parchment), followed by reference.
    private Brush TtsRed => (Brush)FindResource("TtsDanger");

    private static TextBlock TtsText(string text, double size = 13, bool muted = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "TextPrimary");
        return block;
    }

    private TextBlock TtsError()
    {
        var error = TtsText("", 12);
        error.SetResourceReference(TextBlock.ForegroundProperty, "TtsDanger");
        error.Margin = new Thickness(0, 6, 0, 0);
        return error;
    }

    private static Border TtsCard()
    {
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16), Margin = new Thickness(0, 8, 0, 0) };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        return card;
    }

    // A card's caps heading (12px 600 muted).
    private static TextBlock TtsCaption(string text)
    {
        var caption = TtsText(text.ToUpperInvariant(), 12, muted: true);
        caption.FontWeight = FontWeights.SemiBold;
        return caption;
    }

    // A section heading above a card (Newsreader).
    private static TextBlock TtsHeading(string text)
    {
        var heading = TtsText(text, 18);
        heading.FontWeight = FontWeights.Medium;
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        heading.Margin = new Thickness(0, 22, 0, 2);
        return heading;
    }

    // A field in the concept's 8 px look: AppBackground fill, 1 px Border, the control inside without its own border.
    private static Border TtsField(Control inner, double width = double.NaN)
    {
        inner.BorderThickness = new Thickness(0);
        inner.Background = Brushes.Transparent;
        var field = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4, 0, 0, 0), Width = width, Child = inner, VerticalAlignment = VerticalAlignment.Center };
        field.SetResourceReference(Border.BackgroundProperty, "AppBackground");
        field.SetResourceReference(Border.BorderBrushProperty, "Border");
        return field;
    }

    private static Button TtsChip(string text)
    {
        var chip = new Button { Content = text, FontSize = 12.5, Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        chip.SetResourceReference(StyleProperty, "GhostButton");
        AutomationProperties.SetName(chip, text);
        return chip;
    }

    // A segmented switch: one ToggleButton per (key, label), Tag = key.
    private static StackPanel TtsSeg(params (string Key, string Label)[] options)
    {
        var seg = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (key, label) in options)
        {
            var button = new ToggleButton { Content = label, Tag = key };
            button.SetResourceReference(StyleProperty, "SegToggle");
            AutomationProperties.SetName(button, label);
            seg.Children.Add(button);
        }
        return seg;
    }

    // A slider with its value at the right (mono 12), the label shown by format.
    private static (FrameworkElement Box, Slider Slider, TextBlock Value) TtsSlider(string label, double min, double max, double step, Func<double, string> format)
    {
        var value = TtsText("", 12, muted: true);
        value.Width = 64;
        value.TextAlignment = TextAlignment.Right;
        value.VerticalAlignment = VerticalAlignment.Center;
        value.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        var slider = new Slider { Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(slider, label);
        slider.ValueChanged += (_, e) => value.Text = format(e.NewValue);
        DockPanel.SetDock(value, Dock.Right);
        return (new DockPanel { Children = { value, slider } }, slider, value);
    }

    // A settings row: the label left, the control right, a divider above all but the first.
    private static DockPanel TtsRow(string label, FrameworkElement control)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, Dock.Right);
        var text = TtsText(label);
        text.VerticalAlignment = VerticalAlignment.Center;
        return new DockPanel { Margin = new Thickness(0, 6, 0, 6), MinHeight = 30, Children = { control, text } };
    }

    // In use: focused, or being dragged. A push never resets such a control.
    private static bool TtsInUse(FrameworkElement e) => e.IsKeyboardFocusWithin || e.IsMouseCaptureWithin || FocusManager.GetFocusedElement(FocusManager.GetFocusScope(e)) is DependencyObject f && (f == e || e.IsAncestorOf(f));
}
