using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AgentOrchestrator;

// The Text to Speech tab's Reading & playback and Dictation panels: the old Settings › Voice rows, acting through reading.* and
// dictation.* (MainWindow.TtsSettingsBridge.cs). Render* only set values with _ttsRendering on, so a push never echoes back as a set.
public partial class MainWindow
{
    private bool _ttsRendering;
    private JsonElement _readingState, _dictState;
    private StackPanel _readSeg = null!, _readWorkers = null!, _readBody = null!, _dictActs = null!;
    private TextBlock _readHint = null!, _readEngineHint = null!, _readAutoHint = null!, _readBargeHint = null!, _readWorkersHint = null!, _readErr = null!, _readMaxErr = null!, _dictStatus = null!, _dictErr = null!;
    private ComboBox _readVoice = null!, _readDevice = null!, _dictMic = null!;
    private readonly Dictionary<string, (Slider Slider, TextBlock Value, Func<double, string> Format)> _readSliders = new();
    private readonly Dictionary<string, ToggleButton> _readToggles = new();
    private TextBox _readMax = null!;
    private Border _readMaxBox = null!;
    private string _dictActsKey = "", _dictMicKey = "";

    private static string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private void BuildTtsReading(Panel p)
    {
        p.Children.Add(TtsHeading("Speech output"));
        p.Children.Add(_readEngineHint = TtsText("", 12.5, muted: true));
        p.Children.Add(_readHint = TtsText("", 11.5, muted: true));
        _readHint.Margin = new Thickness(0, 6, 0, 0);
        var card = TtsCard();
        var rows = new StackPanel();
        card.Child = rows;
        p.Children.Add(card);
        _readSeg = TtsSeg(("kokoro", "Kokoro"), ("chatterbox", "Chatterbox"));
        foreach (ToggleButton b in _readSeg.Children)
            b.Click += (_, _) =>
            {
                b.IsChecked = S(_readingState, "engine") == (string)b.Tag; // the push or the reply sets it
                if (!b.IsChecked.Value)
                    _ = ReadingSet("engine", (string)b.Tag);
            };
        AutomationProperties.SetName((ToggleButton)_readSeg.Children[0], "Read with Kokoro");
        AutomationProperties.SetName((ToggleButton)_readSeg.Children[1], "Read with Chatterbox");
        rows.Children.Add(TtsRow("Voice engine", _readSeg));
        _readBody = new StackPanel(); // everything but the engine switch: disabled without a voice model
        rows.Children.Add(_readBody);
        ToggleButton Toggle(string field, string label)
        {
            var t = new ToggleButton();
            t.SetResourceReference(StyleProperty, "ToggleSwitch");
            AutomationProperties.SetName(t, label);
            t.Click += (_, _) => _ = ReadingSet(field, t.IsChecked == true);
            _readToggles[field] = t;
            _readBody.Children.Add(TtsRow(label, t));
            return t;
        }
        TextBlock Note(Panel to)
        {
            var note = TtsText("", 11.5, muted: true);
            note.SetResourceReference(StyleProperty, "SettingHint");
            to.Children.Add(note);
            return note;
        }
        Toggle("autoRead", "Read replies aloud");
        _readAutoHint = Note(_readBody);
        _readVoice = new ComboBox { Width = 240 };
        AutomationProperties.SetName(_readVoice, "Voice");
        _readVoice.SelectionChanged += (_, _) => { if (!_ttsRendering && _readVoice.SelectedValue is string v) _ = ReadingSet("voice", v); };
        _readBody.Children.Add(TtsRow("Voice", _readVoice));
        foreach (var (field, label, format) in new (string, string, Func<double, string>)[]
        {
            ("speed", "Speed", v => $"{v:0.00}×"), ("volume", "Volume", v => $"{v * 100:0}%"), ("pauseMs", "Pause between sentences", v => $"{v:0} ms"),
        })
        {
            var (box, slider, value) = TtsSlider(label, 0, 1, 1, format); // the range comes with reading.get
            // saved once per committed change: a key or click change as it happens, a drag when released (the label follows live)
            var dragging = false;
            slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => dragging = true));
            slider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { dragging = false; _ = ReadingSet(field, Math.Round(slider.Value, 2)); }));
            slider.ValueChanged += (_, e) => { if (!_ttsRendering && !dragging) _ = ReadingSet(field, Math.Round(e.NewValue, 2)); };
            _readSliders[field] = (slider, value, format);
            _readBody.Children.Add(TtsRow(label, box));
        }
        var test = new TextBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(test, "Type something to hear it");
        var testHint = new TextBlock { Text = "Type something to hear it", IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0) };
        testHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        test.TextChanged += (_, _) => testHint.Visibility = test.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var play = TtsChip("Play");
        play.Margin = new Thickness(8, 0, 0, 0);
        play.Click += (_, _) => _ = TtsTry("reading.test", new { text = test.Text }, _readErr);
        DockPanel.SetDock(play, Dock.Right);
        _readBody.Children.Add(new DockPanel { Margin = new Thickness(0, 6, 0, 6), Children = { play, new Grid { Children = { TtsField(test), testHint } } } });
        _readDevice = new ComboBox { Width = 240 };
        AutomationProperties.SetName(_readDevice, "Speaker");
        _readDevice.DropDownOpened += async (_, _) => // listed afresh as it opens: one plugged in since shows up
        {
            if (await TtsTry("reading.get") is { } s)
                TtsFill(_readDevice, s.GetProperty("speakers"), _readDevice.SelectedValue as string ?? "");
        };
        _readDevice.SelectionChanged += (_, _) => { if (!_ttsRendering && _readDevice.SelectedValue is string v) _ = ReadingSet("device", v); };
        _readBody.Children.Add(TtsRow("Speaker", _readDevice));
        Toggle("callBargeIn", "Interrupt by talking (use headphones)");
        _readBargeHint = Note(_readBody);
        p.Children.Add(_readErr = TtsError());

        p.Children.Add(TtsHeading("What gets read"));
        card = TtsCard();
        var what = new StackPanel();
        card.Child = what;
        p.Children.Add(card);
        var body = _readBody;
        _readBody = what;
        Toggle("skipCode", "Skip code blocks");
        Toggle("readHeadings", "Read headings");
        Toggle("tableSummary", "Read tables as \"a table with N rows\"");
        Toggle("readThinking", "Read the thinking");
        _readMax = new TextBox { MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        AutomationProperties.SetName(_readMax, "Ask before reading more than");
        _readMax.LostFocus += (_, _) => _ = ReadingSet("maxChars", _readMax.Text, _readMaxErr);
        _readMax.KeyDown += (_, e) => { if (e.Key == Key.Enter) _ = ReadingSet("maxChars", _readMax.Text, _readMaxErr); };
        _readMaxBox = TtsField(_readMax, 120);
        _readMaxErr = TtsError();
        _readMaxErr.TextAlignment = TextAlignment.Right;
        what.Children.Add(TtsRow("Ask before reading more than (characters)", new StackPanel { Children = { _readMaxBox, _readMaxErr } }));
        _readBody = body;

        p.Children.Add(TtsHeading("Voice per worker"));
        p.Children.Add(_readWorkersHint = TtsText("", 12.5, muted: true));
        card = TtsCard();
        card.Child = _readWorkers = new StackPanel();
        p.Children.Add(card);
    }

    // Items {id, name} into a picker (Tag = id), the one with value selected.
    private void TtsFill(ComboBox box, JsonElement items, string value)
    {
        var was = _ttsRendering;
        _ttsRendering = true;
        box.Items.Clear();
        foreach (var item in items.EnumerateArray())
            box.Items.Add(new ComboBoxItem { Content = S(item, "name"), Tag = S(item, "id") });
        box.SelectedValuePath = "Tag";
        box.SelectedValue = value;
        _ttsRendering = was;
    }

    private async Task TtsLoadReading()
    {
        if (await TtsTry("reading.get", null, _readErr) is { } s)
            RenderReading(s, push: false);
    }

    // One setting through reading.set; a refusal shows in err and the controls go back to the saved values.
    private async Task ReadingSet(string field, object value, TextBlock? err = null)
    {
        err ??= _readErr;
        if (await TtsTry("reading.set", new { field, value }, err) is { } s)
            RenderReading(s, push: false);
        else
            RenderReading(_readingState, push: false);
        if (err == _readMaxErr || field == "maxChars")
        {
            if (_readMaxErr.Text.Length > 0)
                _readMaxBox.SetResourceReference(Border.BorderBrushProperty, "TtsDanger");
            else
                _readMaxBox.SetResourceReference(Border.BorderBrushProperty, "Border");
        }
    }

    // A push (push: true) never resets a control in use; the user's own change is answered in full.
    private void RenderReading(JsonElement s, bool push)
    {
        if (s.ValueKind != JsonValueKind.Object)
            return;
        _readingState = s;
        _ttsRendering = true;
        try
        {
            bool Idle(FrameworkElement e) => !push || !TtsInUse(e);
            var hints = s.GetProperty("hints");
            _readEngineHint.Text = S(hints, "engine");
            var enabled = s.GetProperty("enabled").GetBoolean();
            _readHint.Text = S(hints, "disabled");
            _readHint.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            _readAutoHint.Text = S(hints, "autoRead");
            _readBargeHint.Text = S(hints, "callBargeIn");
            _readWorkersHint.Text = S(hints, "workers");
            foreach (ToggleButton b in _readSeg.Children)
                b.IsChecked = (string)b.Tag == S(s, "engine");
            if (Idle(_readVoice))
                TtsFill(_readVoice, s.GetProperty("voices"), S(s, "voice"));
            if (Idle(_readDevice))
                TtsFill(_readDevice, s.GetProperty("speakers"), S(s, "device"));
            foreach (var (field, (slider, value, format)) in _readSliders)
            {
                var range = s.GetProperty("ranges").GetProperty(field);
                (slider.Minimum, slider.Maximum, slider.TickFrequency) = (range.GetProperty("min").GetDouble(), range.GetProperty("max").GetDouble(), range.GetProperty("step").GetDouble());
                if (Idle(slider))
                    slider.Value = s.GetProperty(field).GetDouble();
                value.Text = format(slider.Value);
            }
            foreach (var (field, toggle) in _readToggles)
                if (Idle(toggle))
                    toggle.IsChecked = s.GetProperty(field).GetBoolean();
            if (!push || !_readMax.IsKeyboardFocusWithin)
                _readMax.Text = s.GetProperty("maxChars").GetInt32().ToString();
            if (!push || !TtsInUse(_readWorkers))
            {
                _readWorkers.Children.Clear();
                foreach (var w in s.GetProperty("workers").EnumerateArray())
                {
                    var role = S(w, "role");
                    var box = new ComboBox { Width = 240 };
                    AutomationProperties.SetName(box, "Voice for " + role);
                    TtsFill(box, s.GetProperty("workerChoices"), S(w, "voice"));
                    box.SelectionChanged += (_, _) => { if (!_ttsRendering && box.SelectedValue is string v) _ = ReadingSet("worker", new { role, voice = v }); };
                    _readWorkers.Children.Add(TtsRow(S(w, "label"), box));
                }
                if (_readWorkers.Children.Count == 0)
                    _readWorkers.Children.Add(TtsText("No workers to choose a voice for.", 11.5, muted: true));
                _readWorkers.IsEnabled = enabled;
            }
            _readBody.IsEnabled = enabled;
            _readMax.IsEnabled = enabled;
            foreach (var t in _readToggles.Values)
                t.IsEnabled = enabled;
            _readBody.Opacity = enabled ? 1 : 0.5;
        }
        finally { _ttsRendering = false; }
    }

    private void BuildTtsDictation(Panel p)
    {
        p.Children.Add(TtsHeading("Speech model"));
        p.Children.Add(TtsText("Dictation turns your speech into text on this PC's processor with Parakeet (English), so nothing you say leaves the PC. It downloads only when you press Download.", 12.5, muted: true));
        var card = TtsCard();
        var text = new StackPanel { Children = { TtsText("Parakeet (English)", 13.5), (_dictStatus = TtsText("", 12, muted: true)) } };
        _dictActs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_dictActs, Dock.Right);
        card.Child = new DockPanel { Children = { _dictActs, text } };
        p.Children.Add(card);
        p.Children.Add(_dictErr = TtsError());
        p.Children.Add(TtsHeading("Microphone"));
        p.Children.Add(TtsText("The microphone dictation listens to. Windows default follows the one chosen in Windows' sound settings.", 12.5, muted: true));
        _dictMic = new ComboBox { Width = 240 };
        AutomationProperties.SetName(_dictMic, "Microphone");
        _dictMic.DropDownOpened += async (_, _) =>
        {
            if (await TtsTry("dictation.get") is { } s)
                TtsFill(_dictMic, s.GetProperty("mics"), _dictMic.SelectedValue as string ?? "");
        };
        _dictMic.SelectionChanged += (_, _) => { if (!_ttsRendering && _dictMic.SelectedValue is string v) _ = Dictate("dictation.setMic", new { name = v }); };
        card = TtsCard();
        card.Child = TtsRow("Microphone", _dictMic);
        p.Children.Add(card);
    }

    private Task TtsLoadDictation() => Dictate("dictation.get");

    private async Task Dictate(string cmd, object? args = null)
    {
        if (await TtsTry(cmd, args, _dictErr) is { } s)
            RenderDictation(s, push: false);
        else
        {
            _dictActsKey = _dictMicKey = ""; // redrawn from the saved state (a refused microphone goes back, the combo focused or not)
            RenderDictation(_dictState, push: false);
        }
    }

    // The status always; the buttons and the microphone list only when what they show changes (a progress push per MB keeps them).
    private void RenderDictation(JsonElement s, bool push = true)
    {
        if (s.ValueKind != JsonValueKind.Object)
            return;
        _dictState = s;
        var model = s.GetProperty("model");
        _dictStatus.Text = S(model, "status");
        var downloading = model.GetProperty("downloading").GetBoolean();
        var ready = model.GetProperty("ready").GetBoolean();
        var actsKey = $"{downloading} {ready}";
        if (actsKey != _dictActsKey)
        {
            _dictActs.Children.Clear();
            Button Act(string label, Func<Task> run)
            {
                var b = TtsChip(label);
                b.Margin = new Thickness(8, 0, 0, 0);
                b.Click += (_, _) => _ = run();
                _dictActs.Children.Add(b);
                return b;
            }
            if (downloading)
                Act("Cancel", () => Dictate("dictation.cancel"));
            else if (!ready)
                Act("Download", () => Dictate("dictation.download"));
            else
                Act("Delete", DeleteSpeechModel);
            _dictActsKey = actsKey;
        }
        var micKey = s.GetProperty("mics").GetRawText() + S(s, "mic");
        if (micKey != _dictMicKey && (!push || !TtsInUse(_dictMic)))
        {
            TtsFill(_dictMic, s.GetProperty("mics"), S(s, "mic"));
            _dictMicKey = micKey;
        }
    }

    private Task DeleteSpeechModel() =>
        Choose("Delete speech model", "Delete the speech model?", ("Delete", "delete")) is not null
            ? Dictate("dictation.delete", new { confirmed = true })
            : Task.CompletedTask;
}
