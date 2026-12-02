using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shapes = System.Windows.Shapes;

namespace AgentOrchestrator;

// The Text to Speech tab's Voices panel, Chatterbox view: the install row (status, Install/Retry/Cancel, Uninstall after Choose) and
// the voices (play, inline Rename, Delete after Choose, Default built in), all through cb.* (MainWindow.TtsChatterboxBridge.cs).
// Add a voice: From a file…, Record/Stop (the level from cb.level, the 20 s stop from cb.recorded) and From this voice, each into the
// clip editor (waveform with a draggable selection, Start/Length, the settings, Preview, Save/Cancel); Edit on a row opens it too.
public partial class MainWindow
{
    private const string CbDefault = "af_heart"; // Tts.Default: the pickers' first choice
    private TextBlock _cStatus = null!, _cErr = null!, _cHint = null!, _cListErr = null!, _cNote = null!, _cAddErr = null!;
    private StackPanel _cActs = null!, _cSection = null!, _cList = null!, _cEditor = null!, _cLevelBox = null!;
    private JsonElement _cState, _cVoices;
    private string _cKey = "", _cRenaming = "";
    private bool _cBusy, _cSrcBusy, _cSaveBusy, _cRecording;
    private Button _cRec = null!;
    private ComboBox _cFrom = null!, _cFallback = null!;
    private ProgressBar _cLevel = null!;
    private Canvas _cWave = null!;
    private Shapes.Rectangle _cSel = null!;
    private Slider _cStart = null!, _cLen = null!, _cTemp = null!, _cEx = null!, _cCfg = null!;
    private TextBox _cName = null!, _cText = null!;
    private JsonElement? _cDraft;
    private string? _cEditing;
    private double? _cGrab;
    private int _cGen; // bumped by Cancel and the tab closing: a Stop answered after it is discarded

    private void BuildTtsChatterbox(Panel p)
    {
        p.Children.Add(TtsHeading("Chatterbox"));
        var card = TtsCard();
        var name = TtsText("Chatterbox Turbo (lively voices, GPU)", 13.5);
        name.FontWeight = FontWeights.SemiBold;
        _cStatus = TtsText("", 12, muted: true);
        _cActs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_cActs, Dock.Right);
        card.Child = new DockPanel { Children = { _cActs, new StackPanel { Children = { name, _cStatus } } } };
        p.Children.Add(card);
        p.Children.Add(_cErr = TtsError());
        p.Children.Add(TtsHeading("Chatterbox voices"));
        p.Children.Add(_cHint = TtsText("Install Chatterbox above to make lively voices from a short recording. Until then a Chatterbox voice reads with its Kokoro stand-in.", 12.5, muted: true));
        p.Children.Add(_cSection = new StackPanel { Visibility = Visibility.Collapsed });
        _cSection.Children.Add(TtsText("A voice from 5 to 20 seconds of someone speaking clearly. Chatterbox reads with it; its Kokoro stand-in reads when Chatterbox can't.", 12.5, muted: true));
        _cSection.Children.Add(TtsText("Use voices you have the right to copy (your own, with permission, public domain)", 12.5, muted: true));
        card = TtsCard();
        card.Child = _cList = new StackPanel();
        _cSection.Children.Add(card);
        _cSection.Children.Add(_cListErr = TtsError());

        // Add a voice: the sources, the level while recording, the note and the editor once a draft exists
        _cSection.Children.Add(TtsHeading("Add a voice"));
        var add = new StackPanel();
        card = TtsCard();
        card.Child = add;
        _cSection.Children.Add(card);
        var file = TtsChip("From a file…");
        file.Click += (_, _) => _ = CbSource("cb.clipFromFile", null, null);
        _cRec = TtsChip("Record");
        _cRec.Margin = new Thickness(8, 0, 8, 0);
        AutomationProperties.SetName(_cRec, "Record from the microphone");
        _cRec.Click += (_, _) => _ = CbRecord();
        _cFrom = new ComboBox();
        AutomationProperties.SetName(_cFrom, "Kokoro voice to copy");
        var fromVoice = TtsChip("From this voice");
        fromVoice.Margin = new Thickness(8, 0, 0, 0);
        fromVoice.Click += (_, _) => _ = CbSource("cb.clipFromVoice", new { kokoroVoice = _cFrom.SelectedValue as string ?? "" }, "Making the clip…");
        add.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { file, _cRec, TtsField(_cFrom, 240), fromVoice } });
        _cLevel = new ProgressBar { Maximum = 1, Height = 6, Margin = new Thickness(0, 4, 0, 0) };
        _cLevel.SetResourceReference(ForegroundProperty, "Accent");
        _cLevel.SetResourceReference(BackgroundProperty, "Border");
        AutomationProperties.SetName(_cLevel, "Microphone level");
        add.Children.Add(_cLevelBox = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed, Children = { TtsText("Microphone level", 12.5, muted: true), _cLevel } });
        add.Children.Add(_cNote = TtsText("", 12.5, muted: true));
        _cNote.Margin = new Thickness(0, 8, 0, 0);
        add.Children.Add(_cAddErr = TtsError());

        var e = _cEditor = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
        add.Children.Add(e);
        _cWave = new Canvas { Height = 56, ClipToBounds = true, Cursor = Cursors.SizeWE };
        _cWave.SizeChanged += (_, _) => { if (_cDraft is not null) { CbDraw(); CbShowSel(); } };
        AutomationProperties.SetName(_cWave, "The clip's waveform; drag to move the selection");
        _cSel = new Shapes.Rectangle { Height = 56, RadiusX = 6, RadiusY = 6, StrokeThickness = 1.5, IsHitTestVisible = false };
        _cSel.SetResourceReference(Shapes.Shape.StrokeProperty, "Accent");
        _cSel.SetResourceReference(Shapes.Shape.FillProperty, "Accent");
        // pressed inside the selection it moves with the pointer; outside it starts there (Start clamps to its range)
        double At(MouseEventArgs a) => a.GetPosition(_cWave).X / Math.Max(1, _cWave.ActualWidth) * _cDraft!.Value.GetProperty("seconds").GetDouble();
        void Move(double t) => _cStart.Value = Math.Round((t - _cGrab!.Value) * 10) / 10;
        _cWave.MouseLeftButtonDown += (_, a) =>
        {
            if (_cDraft is null)
                return;
            var (t, s, l) = (At(a), _cStart.Value, _cLen.Value);
            _cGrab = t >= s && t <= s + l ? t - s : 0;
            _cWave.CaptureMouse();
            Move(t);
        };
        _cWave.MouseMove += (_, a) => { if (_cGrab is not null && _cDraft is not null) Move(At(a)); };
        _cWave.MouseLeftButtonUp += (_, _) => { _cGrab = null; _cWave.ReleaseMouseCapture(); };
        _cWave.LostMouseCapture += (_, _) => _cGrab = null;
        var waveBox = new Border { Padding = new Thickness(4), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = _cWave };
        waveBox.SetResourceReference(Border.BorderBrushProperty, "Border");
        waveBox.SetResourceReference(Border.BackgroundProperty, "AppBackground");
        e.Children.Add(waveBox);
        // the sliders send nothing themselves (as the former web page): the selection follows them live, ▶, Preview and Save read them
        Slider Slide(string label, string name, double min, double max, double step, double value, Func<double, string> format)
        {
            var (box, slider, text) = TtsSlider(name, min, max, step, format);
            slider.Value = value;
            text.Text = format(slider.Value);
            slider.ValueChanged += (_, _) => CbShowSel();
            e.Children.Add(TtsRow(label, box));
            return slider;
        }
        _cStart = Slide("Start", "Start", 0, 1, 0.1, 0, v => $"{v:0.0} s");
        _cLen = Slide("Length", "Length", 5, 20, 0.5, 10, v => $"{v:0.0} s");
        var playSel = TtsChip("▶ The selection");
        playSel.HorizontalAlignment = HorizontalAlignment.Left;
        playSel.Click += (_, _) => { if (_cDraft is not null) _ = TtsTry("cb.playSelection", CbSel(), _cAddErr); };
        e.Children.Add(playSel);
        _cName = new TextBox { MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_cName, "Chatterbox voice name");
        e.Children.Add(TtsRow("Name", TtsField(_cName, 240)));
        _cFallback = new ComboBox();
        AutomationProperties.SetName(_cFallback, "Kokoro stand-in");
        e.Children.Add(TtsRow("Kokoro stand-in (reads when Chatterbox can't)", TtsField(_cFallback, 240)));
        _cTemp = Slide("Temperature", "Temperature", 0.1, 1.5, 0.05, 0.8, v => $"{v:0.00}");
        _cEx = Slide("Exaggeration (not used by Turbo yet)", "Exaggeration", 0.25, 2, 0.05, 0.5, v => $"{v:0.00}");
        _cCfg = Slide("Cfg / pace (not used by Turbo yet)", "Cfg / pace", 0, 1, 0.05, 0.5, v => $"{v:0.00}");
        _cText = new TextBox { Text = "Hello! This is how the new voice sounds.", MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_cText, "Test sentence");
        var preview = TtsChip("▶ Preview");
        preview.Margin = new Thickness(8, 0, 0, 0);
        preview.Click += (_, _) =>
        {
            if (_cDraft is null)
                return;
            var a = CbVoiceArgs();
            (a["text"], a["name"]) = (_cText.Text, _cName.Text.Trim());
            _ = TtsTry("cb.previewDraft", a, _cAddErr);
        };
        DockPanel.SetDock(preview, Dock.Right);
        e.Children.Add(new DockPanel { Margin = new Thickness(0, 8, 0, 0), Children = { preview, TtsField(_cText) } });
        var cancel = TtsChip("Cancel");
        cancel.Click += (_, _) => CbCancel();
        var save = new Button { Content = "Save", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(save, "Save");
        save.Click += (_, _) => _ = CbSave();
        e.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { cancel, save } });
    }

    // The two Kokoro pickers (From this voice, the stand-in) from blend.list: the custom voices then the built-in ones; one in use is
    // skipped, a value no longer listed falls back to af_heart.
    private void CbPickers(JsonElement b)
    {
        var items = JsonSerializer.SerializeToElement(b.GetProperty("voices").EnumerateArray().Select(v => new { id = S(v, "name"), name = S(v, "name") + " (custom)" })
            .Concat(b.GetProperty("choices").EnumerateArray().Select(c => new { id = S(c, "id"), name = S(c, "name") })));
        foreach (var box in new[] { _cFrom, _cFallback })
        {
            if (TtsInUse(box))
                continue;
            TtsFill(box, items, box.SelectedValue as string ?? CbDefault);
            box.SelectedValue ??= CbDefault;
        }
    }

    // ---- the draft: each source answers a clip {clipId, seconds, peaks, status, suggestedName, startMax, lengthMax, lengthDefault}

    private async Task CbSource(string cmd, object? args, string? making)
    {
        if (_cSrcBusy) // a double click
            return;
        _cSrcBusy = true;
        var before = _cNote.Text;
        if (making is not null)
            _cNote.Text = making;
        try
        {
            var gen = _cGen;
            var c = await TtsCall(cmd, args);
            if (c.ValueKind == JsonValueKind.Object && gen != _cGen) // the tab closed or Cancel came meanwhile
                _ = CbDiscard(S(c, "clipId"));
            else if (c.ValueKind == JsonValueKind.Object)
                CbShowDraft(c);
            else
                _cNote.Text = before; // the file dialog was cancelled
        }
        catch (TtsCommandException x) { (_cNote.Text, _cAddErr.Text) = (before, x.Message); }
        finally { _cSrcBusy = false; }
    }

    // Edit (the row has already refused a voice no longer listed): its clip, name and settings into the editor.
    private async Task CbEdit(string name)
    {
        var v = _cVoices.EnumerateArray().First(x => S(x, "name") == name);
        if (_cSrcBusy)
            return;
        _cSrcBusy = true;
        try { CbShowDraft(await TtsCall("cb.clipFromEdit", new { name }), v); }
        catch (TtsCommandException x) { _cAddErr.Text = x.Message; }
        finally { _cSrcBusy = false; }
    }

    // A new source during an edit swaps only the clip: the name, the settings and the voice being edited stay.
    private void CbShowDraft(JsonElement c, JsonElement? voice = null)
    {
        var keep = voice is null && _cEditing is not null;
        _cDraft = c;
        if (voice is { } edited)
            _cEditing = S(edited, "name");
        else if (!keep)
            _cEditing = null;
        (_cNote.Text, _cAddErr.Text) = (S(c, "status"), "");
        double N(JsonElement e, string k) => e.GetProperty(k).GetDouble();
        _cStart.Maximum = N(c, "startMax");
        _cStart.Value = 0;
        _cLen.Maximum = N(c, "lengthMax");
        _cLen.Value = N(c, "lengthDefault");
        if (!keep)
        {
            _cName.Text = S(c, "suggestedName");
            (_cTemp.Value, _cEx.Value, _cCfg.Value) = voice is { } v ? (N(v, "temp"), N(v, "ex"), N(v, "cfg")) : (0.8, 0.5, 0.5);
            _cFallback.SelectedValue = voice is { } f ? S(f, "fallback") : CbDefault;
            _cFallback.SelectedValue ??= CbDefault;
        }
        _cEditor.Visibility = Visibility.Visible;
        CbDraw();
        CbShowSel();
    }

    // The peaks as bars in the Border colour, the selection over them.
    private void CbDraw()
    {
        var peaks = _cDraft!.Value.GetProperty("peaks").EnumerateArray().Select(p => p.GetDouble()).ToArray();
        double height = _cWave.Height, w = _cWave.ActualWidth / Math.Max(1, peaks.Length);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
            for (var i = 0; i < peaks.Length; i++)
            {
                var h = Math.Max(1, Math.Min(1, peaks[i]) * height);
                var (x, y, bar) = (i * w, (height - h) / 2, Math.Max(1, w - 1));
                g.BeginFigure(new Point(x, y), true, true);
                g.PolyLineTo([new Point(x + bar, y), new Point(x + bar, y + h), new Point(x, y + h)], false, false);
            }
        geometry.Freeze();
        var wave = new Shapes.Path { Data = geometry };
        wave.SetResourceReference(Shapes.Shape.FillProperty, "Border");
        _cWave.Children.Clear();
        _cWave.Children.Add(wave);
        _cWave.Children.Add(_cSel);
    }

    private void CbShowSel()
    {
        if (_cDraft is not { } d)
            return;
        var seconds = d.GetProperty("seconds").GetDouble();
        var (s, l) = (_cStart.Value, Math.Max(0, Math.Min(_cLen.Value, seconds - _cStart.Value)));
        Canvas.SetLeft(_cSel, s / seconds * _cWave.ActualWidth);
        _cSel.Width = l / seconds * _cWave.ActualWidth;
    }

    private void CbClose()
    {
        (_cDraft, _cEditing) = (null, null);
        _cEditor.Visibility = Visibility.Collapsed;
    }

    private Dictionary<string, object> CbSel() => new() { ["clipId"] = S(_cDraft!.Value, "clipId"), ["start"] = _cStart.Value, ["length"] = _cLen.Value };

    private Dictionary<string, object> CbVoiceArgs()
    {
        var a = CbSel();
        (a["temp"], a["ex"], a["cfg"], a["fallback"]) = (_cTemp.Value, _cEx.Value, _cCfg.Value, _cFallback.SelectedValue as string ?? "");
        return a;
    }

    private async Task CbSave()
    {
        if (_cDraft is null || _cSaveBusy)
            return;
        _cSaveBusy = true;
        var name = _cName.Text.Trim();
        var a = CbVoiceArgs();
        a["name"] = name;
        if (_cEditing is not null)
            a["editing"] = _cEditing;
        try
        {
            RenderCbVoices(await TtsCall("cb.save", a), push: false);
            CbClose();
            (_cAddErr.Text, _cNote.Text) = ("", $"Voice \"{name}\" saved");
        }
        catch (TtsCommandException x) { _cAddErr.Text = x.Message; }
        finally { _cSaveBusy = false; }
    }

    // Cancel (as CloseChatterboxEditor): any recording stops and the draft goes; a Stop or recording in flight lands discarded.
    private void CbCancel()
    {
        _cGen++;
        if (_cRecording)
        {
            CbRecDone();
            _ = CbStopDiscard();
        }
        if (_cDraft is { } d)
            _ = CbDiscard(S(d, "clipId"));
        CbClose();
        (_cNote.Text, _cAddErr.Text) = ("", "");
    }

    private async Task CbDiscard(string clipId)
    {
        try { await TtsCall("cb.discard", new { clipId }); }
        catch (TtsCommandException) { }
    }

    private async Task CbStopDiscard()
    {
        try { await CbDiscard(S(await TtsCall("cb.recordStop"), "clipId")); }
        catch (TtsCommandException) { }
    }

    // ---- recording: Record turns into Stop with the level bar; Stop (or the 20 s cb.recorded push) leaves a draft

    private async Task CbRecord()
    {
        if (_cSrcBusy)
            return;
        _cSrcBusy = true;
        var was = _cRecording;
        try
        {
            if (!was)
            {
                var r = await TtsCall("cb.recordStart");
                _cRecording = true;
                _cRec.Content = "Stop";
                AutomationProperties.SetName(_cRec, "Stop recording");
                _cLevelBox.Visibility = Visibility.Visible;
                (_cNote.Text, _cAddErr.Text) = (S(r, "status"), "");
            }
            else
            {
                var gen = _cGen;
                var c = await TtsCall("cb.recordStop");
                CbRecDone();
                if (gen != _cGen) // Cancel came meanwhile: the editor stays closed
                    _ = CbDiscard(S(c, "clipId"));
                else
                    CbShowDraft(c);
            }
        }
        catch (TtsCommandException x)
        {
            var pushed = was && !_cRecording; // cb.recorded (20 s) ended it first: "Not recording" is no news
            if (_cRecording)
                CbRecDone();
            if (!pushed)
                _cAddErr.Text = x.Message;
        }
        finally { _cSrcBusy = false; }
    }

    private void CbRecDone()
    {
        _cRecording = false;
        _cRec.Content = "Record";
        AutomationProperties.SetName(_cRec, "Record from the microphone");
        _cLevelBox.Visibility = Visibility.Collapsed;
        _cLevel.Value = 0;
    }

    // cb.recorded: the 20 s stop while recording opens the editor; one arriving after Cancel is discarded.
    private void CbRecorded(JsonElement c)
    {
        if (_cRecording)
        {
            CbRecDone();
            CbShowDraft(c);
        }
        else if (_cDraft is null)
            _ = CbDiscard(S(c, "clipId"));
    }

    // The tab closed (its drafts and recording already dropped): Record back, the editor closed, a Stop in flight discarded.
    private void CbReset()
    {
        _cGen++;
        if (_cRecording)
            CbRecDone();
        CbClose();
        (_cNote.Text, _cAddErr.Text) = ("", "");
    }

    private async Task TtsLoadChatterbox()
    {
        if (await TtsTry("cb.state", null, _cErr) is { } s)
            RenderCb(s);
        if (await TtsTry("cb.voices", null, _cListErr) is { } l)
            RenderCbVoices(l, push: false);
    }

    // The install row: the status in place; the buttons rebuilt only when what they offer changes (a progress push keeps Cancel).
    private void RenderCb(JsonElement s)
    {
        _cState = s;
        bool F(string k) => s.GetProperty(k).GetBoolean();
        _cStatus.Text = S(s, "status");
        var ready = F("voicesReady");
        _cHint.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        _cSection.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        var (installing, installed, canRetry, removing) = (F("installing"), F("installed"), F("canRetry"), F("removing"));
        var key = $"{installing} {installed} {canRetry} {removing} {S(s, "removeText")}";
        if (key == _cKey)
            return;
        _cKey = key;
        _cActs.Children.Clear();
        void Act(string text, string automation, Func<Task> run)
        {
            var a = TtsChip(text);
            a.Margin = new Thickness(8, 0, 0, 0);
            a.IsEnabled = !removing;
            AutomationProperties.SetName(a, automation);
            a.Click += async (_, _) =>
            {
                if (_cBusy) // a second click while the last one is in flight
                    return;
                _cBusy = true;
                try { await run(); }
                finally { _cBusy = false; }
            };
            _cActs.Children.Add(a);
        }
        if (installing)
            Act("Cancel", "Cancel the Chatterbox install", () => CbRuntime("cb.cancel"));
        else
        {
            if (!installed || canRetry)
                Act(canRetry ? "Retry" : "Install", canRetry ? "Retry Chatterbox" : "Install Chatterbox", () => CbRuntime("cb.install"));
            if (installed)
                Act("Uninstall", "Uninstall Chatterbox", () =>
                    Choose("Remove Chatterbox", S(_cState, "removeText"), ("Remove", "remove")) is null ? Task.CompletedTask : CbRuntime("cb.uninstall", new { confirmed = true }));
        }
    }

    private async Task TtsRelistCb()
    {
        try { RenderCbVoices(await TtsCall("cb.voices"), push: true); }
        catch (TtsCommandException) { }
    }

    private async Task CbRuntime(string cmd, object? args = null)
    {
        if (await TtsTry(cmd, args, _cErr) is { } s)
            RenderCb(s);
    }

    // The voices: Default (built in) and the saved ones. A push skips a list in use; a row acts on the voice as it is now, or refuses.
    private void RenderCbVoices(JsonElement list, bool push)
    {
        _cVoices = list;
        if (push && TtsInUse(_cList))
            return;
        _cList.Children.Clear();
        TextBox? renameBox = null;
        foreach (var v in list.EnumerateArray())
        {
            var name = S(v, "name");
            var play = TtsChip("▶");
            AutomationProperties.SetName(play, "Play " + name);
            play.Click += async (_, _) => await TtsTry("cb.play", new { name }, _cListErr);
            var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            if (_cRenaming == name)
            {
                var box = renameBox = new TextBox { Text = name, MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(box, "Rename " + name);
                var busy = false;
                async Task Commit()
                {
                    var to = box.Text.Trim();
                    if (_cRenaming != name || busy)
                        return; // already committed or cancelled
                    if (to == name)
                    {
                        _cRenaming = "";
                        var field = (FrameworkElement)box.Parent;
                        if (field.Parent is Panel host)
                            host.Children[host.Children.IndexOf(field)] = TtsSavedName(name);
                        return;
                    }
                    busy = true;
                    try
                    {
                        var r = await TtsCall("cb.rename", new { from = name, to });
                        if (_cRenaming == name)
                            _cRenaming = "";
                        if (_cEditing == name)
                            _cEditing = to;
                        RenderCbVoices(r, push: false);
                        _cListErr.Text = "";
                    }
                    catch (TtsCommandException e) { _cListErr.Text = e.Message; } // the box stays open
                    busy = false;
                }
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                        _ = Commit();
                    else if (e.Key == Key.Escape)
                    {
                        _cRenaming = "";
                        RenderCbVoices(_cVoices, push: false);
                        _cListErr.Text = "";
                    }
                };
                box.LostFocus += (_, _) => _ = Commit();
                body.Children.Add(TtsField(box, 220));
            }
            else
                body.Children.Add(TtsSavedName(name));
            body.Children.Add(TtsText(S(v, "detail"), 12, muted: true));
            var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            void Act(string text, Action run)
            {
                var a = TtsChip(text);
                a.Margin = new Thickness(6, 0, 0, 0);
                AutomationProperties.SetName(a, $"{text} {name}");
                a.Click += (_, _) =>
                {
                    if (!_cVoices.EnumerateArray().Any(x => S(x, "name") == name)) // a stale row: the voice went elsewhere
                        _cListErr.Text = "No such Chatterbox voice: " + name;
                    else
                        run();
                };
                acts.Children.Add(a);
            }
            if (!v.GetProperty("builtIn").GetBoolean())
            {
                Act("Rename", () =>
                {
                    _cRenaming = name;
                    RenderCbVoices(_cVoices, push: false);
                });
                Act("Edit", () => _ = CbEdit(name));
                Act("Delete", () =>
                {
                    if (Choose("Delete Chatterbox voice", $"Delete \"{name}\" and its clip?", ("Delete", "delete")) is not null)
                        _ = CbVoicesCall("cb.delete", new { name, confirmed = true });
                });
            }
            DockPanel.SetDock(play, Dock.Left);
            DockPanel.SetDock(acts, Dock.Right);
            _cList.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 0, 4), Tag = "TtsCbVoice:" + name, Children = { play, acts, body } });
        }
        if (renameBox is not null)
        {
            renameBox.Focus();
            renameBox.SelectAll();
        }
    }

    private async Task CbVoicesCall(string cmd, object args)
    {
        if (await TtsTry(cmd, args, _cListErr) is { } l)
            RenderCbVoices(l, push: false);
    }
}
