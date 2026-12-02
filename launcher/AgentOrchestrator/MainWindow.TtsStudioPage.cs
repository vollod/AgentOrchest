using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AgentOrchestrator;

// The Text to Speech tab's Studio panel: type, hear it in a voice (studio.speak plays the take as it is made), export it as an MP3.
// The take lives in C# (MainWindow.TtsStudio.cs); the panel shows its progress (studio.progress), its playing position and sentence
// (studio.playing) for the read-along, its waveform (studio.peaks) and Chatterbox's fallback (studio.note). Refusals show in the
// error colour: the status's error line, the name's, the export row's, the Voice card's note.
public partial class MainWindow
{
    private const int StBars = 90;
    private const string StPlayIcon = "M4 2.5v11l9-5.5z", StPauseIcon = "M4 2.5h3v11H4zM9 2.5h3v11H9z";
    private static readonly Dictionary<string, (string Key, string Label, double Min, double Max, string Unit)[]> StSliderSpecs = new()
    {
        ["kokoro"] = [("speed", "Speed", 0.5, 2, "×")],
        ["chatterbox"] = [("ex", "Exaggeration", 0.25, 2, ""), ("cfg", "CFG / pace", 0, 1, ""), ("temp", "Temperature", 0.05, 2, "")],
    };
    private string _stEngine = "kokoro", _stDefaultFolder = "", _stFolderShown = "";
    private List<JsonElement> _stVoices = [];
    private readonly Dictionary<string, double> _stCur = new();
    private readonly List<Slider> _stSliderCtls = new();
    private bool _stRunning, _stExporting, _stHasTake, _stPlaying, _stNameTouched, _stQuiet; // _stQuiet: the code sets a control, not the user
    private bool _stRefillPending; // a voice-list refresh waited for the open or focused voice picker
    private double _stDur;
    private int _stPlayI = -1, _stMade;
    private DispatcherTimer? _stNameTimer;
    private TextBox _stText = null!, _stName = null!, _stFolder = null!;
    private TextBlock _stReader = null!, _stCount = null!, _stEst = null!, _stSpeakLbl = null!, _stStatus = null!, _stErr = null!, _stTime = null!, _stNameErr = null!, _stWhere = null!, _stExpMsg = null!, _stVNote = null!;
    private Grid _stTextHost = null!;
    private Path _stPlayGlyph = null!;
    private Button _stSpeak = null!, _stPlay = null!, _stExport = null!, _stSaveV = null!;
    private Border _stNameBox = null!;
    private UniformGrid _stWave = null!;
    private ComboBox _stKbps = null!, _stAfter = null!, _stVoice = null!;
    private StackPanel _stEngineSeg = null!, _stSliders = null!, _stHist = null!;

    private void BuildTtsStudio(Panel p)
    {
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = new GridLength(300) } }, RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto } } };
        var main = new StackPanel { Margin = new Thickness(0, 0, 24, 0) };
        var aside = new StackPanel { Tag = "StAside" };
        Grid.SetColumn(aside, 1);
        grid.Children.Add(main);
        grid.Children.Add(aside);
        grid.SizeChanged += (_, _) => // under 1100 wide (the old page's @media max-width:1100px): one column, the Voice card and Recent below
        {
            var narrow = grid.ActualWidth < 1100;
            grid.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 300);
            Grid.SetColumn(aside, narrow ? 0 : 1);
            Grid.SetRow(aside, narrow ? 1 : 0);
            main.Margin = new Thickness(0, 0, narrow ? 0 : 24, 0);
        };
        p.Children.Add(grid);

        // the composer: the text (or the read-along while a take is made and played), counts, estimate, Open, Clear, Speak
        _stText = new TextBox { AcceptsReturn = true, AcceptsTab = false, TextWrapping = TextWrapping.Wrap, FontSize = 15, MinHeight = 230, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0) };
        _stText.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetName(_stText, "Text to speak");
        var placeholder = TtsText("Type or paste what you want spoken…", 15, muted: true);
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(3, 1, 0, 0);
        _stText.TextChanged += (_, _) => { placeholder.Visibility = _stText.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; StEdited(); };
        _stText.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                StCtrlEnter();
            }
        };
        _stTextHost = new Grid { Children = { _stText, placeholder } };
        _stReader = TtsText("", 15);
        _stReader.LineHeight = 24;
        _stReader.MinHeight = 230;
        _stReader.Cursor = Cursors.Hand;
        _stReader.ToolTip = "Click to edit the text";
        _stReader.Background = Brushes.Transparent; // clickable between the words
        _stReader.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_stReader, "Read-along");
        _stReader.MouseLeftButtonUp += (_, _) => StReaderClick();
        _stCount = TtsText("0 words · 0 characters", 12, muted: true);
        _stEst = TtsText("≈ 0:00", 12, muted: true);
        _stEst.Margin = new Thickness(12, 0, 0, 0);
        var openTxt = TtsChip("Open text file");
        openTxt.ToolTip = "Load a .txt or .md file";
        openTxt.Click += async (_, _) =>
        {
            try
            {
                if (await TtsCall("studio.openText") is { ValueKind: JsonValueKind.String } t)
                {
                    _stText.Text = t.GetString();
                    StShowReader(false);
                }
            }
            catch (TtsCommandException e) { StErr(e.Message); }
        };
        var clear = TtsChip("Clear");
        clear.Margin = new Thickness(6, 0, 0, 0);
        clear.Click += (_, _) => { _stText.Text = ""; StShowReader(false); StEdited(); };
        _stSpeakLbl = new TextBlock { Text = "Speak" };
        var kbd = new TextBlock { Text = "Ctrl+Enter", FontSize = 11, Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        kbd.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        _stSpeak = StAccentButton(new StackPanel { Orientation = Orientation.Horizontal, Children = { _stSpeakLbl, kbd } }, "Speak");
        _stSpeak.Margin = new Thickness(6, 0, 0, 0);
        _stSpeak.Click += (_, _) => { if (_stRunning) _ = StCall("studio.stop"); else _ = StSpeak(); };
        var meta = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        foreach (var right in new FrameworkElement[] { _stSpeak, clear, openTxt })
        {
            DockPanel.SetDock(right, Dock.Right);
            meta.Children.Add(right);
        }
        _stCount.VerticalAlignment = _stEst.VerticalAlignment = VerticalAlignment.Center;
        meta.Children.Add(_stCount);
        meta.Children.Add(_stEst);
        var composer = TtsCard();
        composer.Margin = new Thickness(0);
        composer.Padding = new Thickness(20, 18, 20, 8);
        composer.Child = new StackPanel { Children = { new Grid { Children = { _stTextHost, _stReader } }, meta } };
        main.Children.Add(composer);
        _stStatus = TtsText("", 12, muted: true);
        _stStatus.MinHeight = 18;
        _stStatus.Margin = new Thickness(2, 8, 0, 0);
        main.Children.Add(_stStatus);
        main.Children.Add(_stErr = TtsError());
        _stErr.Visibility = Visibility.Collapsed;

        // the player: play/pause, the waveform (click to seek), the time
        _stPlayGlyph = new Path { Data = Geometry.Parse(StPlayIcon), Width = 14, Height = 14, Stretch = Stretch.Uniform };
        _stPlayGlyph.SetResourceReference(Shape.FillProperty, "AppBackground");
        _stPlay = StCircle(_stPlayGlyph, 38, "Play / pause");
        _stPlay.Click += (_, _) => _ = StCall(_stPlaying ? "studio.pause" : "studio.play");
        _stWave = new UniformGrid { Rows = 1, Columns = StBars, Height = 42, Background = Brushes.Transparent, Margin = new Thickness(14, 0, 14, 0), Cursor = Cursors.Hand };
        AutomationProperties.SetName(_stWave, "Waveform");
        for (var k = 0; k < StBars; k++)
            _stWave.Children.Add(new Border { CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0.75, 0, 0.75, 0), VerticalAlignment = VerticalAlignment.Center, Height = 42 * 0.08 });
        _stWave.MouseLeftButtonUp += async (_, e) =>
        {
            if (!_stHasTake || _stWave.ActualWidth <= 0)
                return;
            var pos = _stDur * Math.Clamp(e.GetPosition(_stWave).X / _stWave.ActualWidth, 0, 1);
            try { await TtsCall("studio.seek", new { pos }); StDrawPos(pos); }
            catch (TtsCommandException x) { StErr(x.Message); }
        };
        _stTime = TtsText("0:00 / 0:00", 12, muted: true);
        _stTime.MinWidth = 88;
        _stTime.TextAlignment = TextAlignment.Right;
        _stTime.VerticalAlignment = VerticalAlignment.Center;
        _stTime.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        DockPanel.SetDock(_stPlay, Dock.Left);
        DockPanel.SetDock(_stTime, Dock.Right);
        var player = TtsCard();
        player.Margin = new Thickness(0, 16, 0, 0);
        player.Padding = new Thickness(18, 14, 18, 14);
        player.Child = new DockPanel { Children = { _stPlay, _stTime, _stWave } };
        main.Children.Add(player);
        StDrawWave([]);
        StDrawPos(0);

        // the export card: name | folder, quality | after saving, the where line and Export, the message
        _stName = new TextBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_stName, "File name");
        _stName.TextChanged += (_, _) =>
        {
            if (_stQuiet)
                return;
            _stNameTouched = _stName.Text.Trim() != "";
            _ = _stNameTouched ? StCheckName() : StDefaultName();
        };
        _stNameBox = TtsField(_stName);
        var suffix = TtsText(".mp3", 13, muted: true);
        suffix.VerticalAlignment = VerticalAlignment.Center;
        suffix.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(suffix, Dock.Right);
        _stNameBox.Child = null;
        _stNameBox.Child = new DockPanel { Children = { suffix, _stName } };
        _stNameErr = TtsError();
        _stNameErr.Visibility = Visibility.Collapsed;
        _stFolder = new TextBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_stFolder, "Folder");
        _stFolder.TextChanged += (_, _) => { if (!_stQuiet) _ = StCheckName(); };
        void SaveFolder()
        {
            var f = _stFolder.Text.Trim();
            if (f != _stFolderShown) // as the former web page's change event
                _ = StSettings(new { folder = f == _stDefaultFolder ? "" : f });
        }
        _stFolder.LostFocus += (_, _) => SaveFolder();
        _stFolder.KeyDown += (_, e) => { if (e.Key == Key.Enter) SaveFolder(); };
        var browse = TtsChip("Browse…");
        browse.Margin = new Thickness(6, 0, 0, 0);
        browse.Click += async (_, _) =>
        {
            try
            {
                if ((await TtsCall("studio.browse")).ValueKind == JsonValueKind.String)
                    StSetFolder(await TtsCall("studio.settings"));
            }
            catch (TtsCommandException x) { StExpMsg(x.Message, true); }
        };
        DockPanel.SetDock(browse, Dock.Right);
        var resetFolder = StLink("Use the default folder");
        resetFolder.Click += (_, _) => _ = StSettings(new { folder = "" });
        _stKbps = new ComboBox { SelectedValuePath = "Tag" };
        foreach (var k in new[] { 128, 192, 320 })
            _stKbps.Items.Add(new ComboBoxItem { Content = $"{k} kbps", Tag = k });
        _stKbps.SelectedValue = 192;
        AutomationProperties.SetName(_stKbps, "Quality");
        _stKbps.SelectionChanged += (_, _) => { if (!_stQuiet && _stKbps.SelectedValue is int k) _ = StSettings(new { kbps = k }); };
        _stAfter = new ComboBox { SelectedValuePath = "Tag", Items = { new ComboBoxItem { Content = "Stay here", Tag = false }, new ComboBoxItem { Content = "Open the folder", Tag = true } }, SelectedIndex = 0 };
        AutomationProperties.SetName(_stAfter, "After saving");
        _stAfter.SelectionChanged += (_, _) => { if (!_stQuiet) _ = StSettings(new { openAfter = _stAfter.SelectedIndex == 1 }); };
        _stWhere = TtsText("", 12, muted: true);
        _stWhere.TextWrapping = TextWrapping.NoWrap;
        _stWhere.TextTrimming = TextTrimming.CharacterEllipsis;
        _stWhere.VerticalAlignment = VerticalAlignment.Center;
        _stWhere.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        _stExport = StAccentButton("Export MP3", "Export MP3");
        _stExport.Margin = new Thickness(12, 0, 0, 0);
        _stExport.Click += (_, _) => _ = StExport();
        _stExpMsg = TtsText("", 12, muted: true);
        _stExpMsg.Visibility = Visibility.Collapsed;
        var form = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };
        void Cell(int row, int col, FrameworkElement e, int span = 1)
        {
            while (form.RowDefinitions.Count <= row)
                form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(e, row);
            Grid.SetColumn(e, col);
            Grid.SetColumnSpan(e, span);
            e.Margin = new Thickness(col == 0 && span == 1 ? 0 : col == 1 ? 8 : 0, 12, col == 0 && span == 1 ? 8 : 0, 0);
            form.Children.Add(e);
        }
        StackPanel Labelled(string label, params UIElement[] below)
        {
            var s = new StackPanel { Children = { TtsText(label, 12.5, muted: true) } };
            ((FrameworkElement)s.Children[0]).Margin = new Thickness(0, 0, 0, 5);
            foreach (var b in below)
                s.Children.Add(b);
            return s;
        }
        Cell(0, 0, Labelled("File name", _stNameBox, _stNameErr));
        Cell(0, 1, Labelled("Folder", new DockPanel { Children = { browse, TtsField(_stFolder) } }, resetFolder));
        Cell(1, 0, Labelled("Quality", _stKbps));
        Cell(1, 1, Labelled("After saving", _stAfter));
        DockPanel.SetDock(_stExport, Dock.Right);
        Cell(2, 0, new DockPanel { Children = { _stExport, _stWhere } }, 2);
        Cell(3, 0, _stExpMsg, 2);
        var export = TtsCard();
        export.Margin = new Thickness(0, 16, 0, 0);
        export.Padding = new Thickness(18, 16, 18, 16);
        export.Child = new StackPanel { Children = { TtsCaption("Export MP3"), form } };
        main.Children.Add(export);

        // the Voice card: engine, voice, sliders, the note, reset and save, the hint
        _stEngineSeg = TtsSeg(("kokoro", "Kokoro"), ("chatterbox", "Chatterbox"));
        _stEngineSeg.Margin = new Thickness(0, 12, 0, 0);
        foreach (ToggleButton b in _stEngineSeg.Children)
            b.Click += (_, _) =>
            {
                b.IsChecked = true;
                if ((string)b.Tag == _stEngine)
                    return;
                _stEngine = (string)b.Tag;
                StShowEngine();
                _ = StLoadVoices();
            };
        _stVoice = new ComboBox { SelectedValuePath = "Tag" };
        AutomationProperties.SetName(_stVoice, "Studio voice");
        _stVoice.SelectionChanged += (_, _) => { if (!_stQuiet) StLoadVoice(); };
        void Refill()
        {
            if (_stRefillPending)
                _ = StRefreshVoices(pickerDone: true);
        }
        _stVoice.DropDownClosed += (_, _) => Refill();
        _stVoice.LostKeyboardFocus += (_, _) => Refill();
        _stSliders = new StackPanel();
        _stVNote = TtsText("", 11.5, muted: true);
        _stVNote.Margin = new Thickness(0, 10, 0, 0);
        var resetV = StLink("Reset to the voice's settings");
        resetV.Click += (_, _) => StLoadVoice();
        _stSaveV = StLink("Save to this voice");
        _stSaveV.Click += (_, _) => _ = StSaveVoice();
        _stSaveV.Margin = new Thickness(12, 0, 0, 0);
        var hint = TtsText("Make a new Chatterbox voice, blend Kokoro voices or download builds under ", 11.5, muted: true);
        var toVoices = new Hyperlink(new Run("Voices"));
        toVoices.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
        toVoices.Click += (_, _) => ShowTtsTab("voices");
        hint.Inlines.Add(toVoices);
        hint.Inlines.Add(".");
        hint.Margin = new Thickness(0, 10, 0, 0);
        var voiceCard = TtsCard();
        voiceCard.Margin = new Thickness(0);
        voiceCard.Child = new StackPanel { Children = { TtsCaption("Voice"), _stEngineSeg, Labelled("Voice", _stVoice), _stSliders, _stVNote, new WrapPanel { Margin = new Thickness(0, 8, 0, 0), Children = { resetV, _stSaveV } }, hint } };
        ((FrameworkElement)((StackPanel)voiceCard.Child).Children[2]).Margin = new Thickness(0, 14, 0, 0);
        aside.Children.Add(voiceCard);

        // Recent exports
        _stHist = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
        var openFolder = StLink("Open the export folder");
        openFolder.Click += (_, _) => _ = StCall("studio.openFolder");
        var recent = TtsCard();
        recent.Margin = new Thickness(0, 16, 0, 0);
        recent.Child = new StackPanel { Children = { TtsCaption("Recent exports"), _stHist, openFolder } };
        aside.Children.Add(recent);

        StSync();
        _ = StInit();
    }

    // What the panel loads when built (and the smoke again, as the former web page did on a reload): settings, voices, status, name, Recent.
    private async Task StInit()
    {
        try
        {
            var s = await TtsCall("studio.settings");
            _stQuiet = true;
            _stKbps.SelectedValue = s.GetProperty("kbps").GetInt32();
            _stAfter.SelectedIndex = s.GetProperty("openAfter").GetBoolean() ? 1 : 0;
            _stQuiet = false;
            _stEngine = S(s, "engine") is "chatterbox" ? "chatterbox" : "kokoro";
            StShowEngine();
            StSetFolder(s);
            if (s.GetProperty("hasTake").GetBoolean()) // a take kept from before: Play plays it
            {
                _stHasTake = true;
                _stDur = s.GetProperty("takeSeconds").GetDouble();
                StDrawPos(0);
                try { StDrawWave(await StPeaks()); }
                catch (TtsCommandException) { } // the take stays playable if the waveform fails
            }
        }
        catch (TtsCommandException e) { _stQuiet = false; StErr(e.Message); }
        await StLoadVoices();
        StSay($"Ready. {(_stEngine == "kokoro" ? "Kokoro" : "Chatterbox")} · {(_stVoice.SelectedItem as ComboBoxItem)?.Content ?? "no voice"}.");
        StStats();
        _ = StDefaultName();
        _ = StDrawRecent();
    }

    // ---- helpers

    private static string StFmt(double s) => $"{(int)Math.Floor(s / 60)}:{(int)Math.Floor(s % 60):00}";
    private static double? StNum(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    private void StSay(string t) => _stStatus.Text = t;
    private void StErr(string? t)
    {
        _stErr.Text = t ?? "";
        _stErr.Visibility = string.IsNullOrEmpty(t) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StExpMsg(string t, bool bad)
    {
        _stExpMsg.Text = t;
        _stExpMsg.SetResourceReference(TextBlock.ForegroundProperty, bad ? "TtsDanger" : "Muted");
        _stExpMsg.Visibility = t == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StVNote(string t, bool bad)
    {
        _stVNote.Text = t;
        _stVNote.SetResourceReference(TextBlock.ForegroundProperty, bad ? "TtsDanger" : "Muted");
    }

    // A command whose refusal goes to the error line.
    private async Task StCall(string cmd, object? args = null)
    {
        try { await TtsCall(cmd, args); }
        catch (TtsCommandException e) { StErr(e.Message); }
    }

    private async Task<double[]> StPeaks() => (await TtsCall("studio.peaks", new { bars = StBars })).EnumerateArray().Select(x => x.GetDouble()).ToArray();

    // The accent button (Speak, Export): half opacity when disabled.
    private static Button StAccentButton(object content, string name)
    {
        var b = new Button { Content = content, Padding = new Thickness(16, 7, 16, 7), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(b, name);
        b.IsEnabledChanged += (_, _) => b.Opacity = b.IsEnabled ? 1 : 0.5;
        return b;
    }

    private static Button StCircle(UIElement glyph, double size, string name)
    {
        var b = new Button { Content = glyph, Width = size, Height = size, ToolTip = name, VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(StyleProperty, "SendCircle");
        AutomationProperties.SetName(b, name);
        b.IsEnabledChanged += (_, _) => b.Opacity = b.IsEnabled ? 1 : 0.5;
        return b;
    }

    private static Button StLink(string text)
    {
        var link = TtsChip(text);
        link.Padding = new Thickness(0, 3, 0, 3);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        link.SetResourceReference(Control.ForegroundProperty, "AccentLight");
        return link;
    }

    private void StSync()
    {
        var text = _stText.Text.Trim();
        _stSpeakLbl.Text = _stRunning ? "Stop" : _stHasTake ? "Speak again" : "Speak";
        AutomationProperties.SetName(_stSpeak, _stSpeakLbl.Text);
        _stSpeak.IsEnabled = _stRunning || (text.Length > 0 && !_stExporting);
        _stExport.IsEnabled = !_stRunning && !_stExporting && text.Length > 0;
        _stExport.Content = _stExporting ? "Exporting…" : "Export MP3";
        _stPlay.IsEnabled = _stHasTake || _stRunning;
        _stPlayGlyph.Data = Geometry.Parse(_stPlaying ? StPauseIcon : StPlayIcon);
    }

    // ---- the Voice card

    private Dictionary<string, object> StVoiceArgs()
    {
        var a = new Dictionary<string, object> { ["voice"] = _stVoice.SelectedValue as string ?? "", ["engine"] = _stEngine };
        foreach (var s in StSliderSpecs[_stEngine])
            if (_stCur.TryGetValue(s.Key, out var v))
                a[s.Key] = v;
        return a;
    }

    private void StShowEngine()
    {
        foreach (ToggleButton b in _stEngineSeg.Children)
            b.IsChecked = (string)b.Tag == _stEngine;
    }

    private JsonElement? StVoiceOf(string? id) => _stVoices.Where(v => S(v, "id") == id).Select(v => (JsonElement?)v).FirstOrDefault();

    private void StFillVoices(string? select)
    {
        _stQuiet = true;
        _stVoice.Items.Clear();
        foreach (var v in _stVoices)
            _stVoice.Items.Add(new ComboBoxItem { Content = S(v, "name"), Tag = S(v, "id") });
        if (select is not null)
            _stVoice.SelectedValue = select;
        if (_stVoice.SelectedIndex < 0 && _stVoice.Items.Count > 0)
            _stVoice.SelectedIndex = 0;
        _stQuiet = false;
    }

    private async Task StLoadVoices()
    {
        var failed = false;
        try { _stVoices = (await TtsCall("studio.voices", new { engine = _stEngine })).EnumerateArray().ToList(); }
        catch (TtsCommandException e) { _stVoices = []; failed = true; StVNote(e.Message, true); }
        StFillVoices(null);
        StLoadVoice(failed);
    }

    // A voice made, renamed or deleted under Voices, or the Speed changed under Reading & playback: the list and the Kokoro speed
    // are fetched again (not while a speak or an export runs). The selection stays when it still exists; the sliders reset only when
    // it changed, or when the voice's saved values changed and the sliders weren't edited (and none is being dragged).
    private async Task StRefreshVoices(bool pickerDone = false)
    {
        if (_stRunning || _stExporting || _stVoice is null)
            return;
        var eng = _stEngine;
        var was = _stVoice.SelectedValue as string;
        var old = StVoiceOf(was);
        List<JsonElement> fresh;
        try { fresh = (await TtsCall("studio.voices", new { engine = eng })).EnumerateArray().ToList(); }
        catch (TtsCommandException) { return; }
        if (_stRunning || _stExporting || eng != _stEngine)
            return;
        // the picker open or focused: refilling it would close it or move the choice under the user; done on DropDownClosed
        // (or when it loses focus) instead
        if (_stRefillPending = _stVoice.IsDropDownOpen || !pickerDone && TtsInUse(_stVoice))
            return;
        _stVoices = fresh;
        StFillVoices(was);
        if (StVoiceOf(was) is not { } now)
        {
            StLoadVoice();
            return;
        }
        var keys = StSliderSpecs[_stEngine].Select(s => s.Key).ToList();
        if (old is { } o && !_stSliderCtls.Any(TtsInUse) && !keys.Any(k => (_stCur.TryGetValue(k, out var c) ? c : (double?)null) != StNum(o, k)) && keys.Any(k => StNum(now, k) != StNum(o, k)))
            StLoadVoice();
    }

    private void StLoadVoice(bool keepNote = false)
    {
        _stCur.Clear();
        var voice = StVoiceOf(_stVoice.SelectedValue as string);
        _stSliders.Children.Clear();
        _stSliderCtls.Clear();
        foreach (var (key, label, min, max, unit) in StSliderSpecs[_stEngine])
        {
            Func<double, string> format = v => $"{v:0.00}{unit}";
            var (box, slider, value) = TtsSlider(label, min, max, 0.05, format);
            slider.Width = double.NaN;
            slider.Value = voice is { } v && StNum(v, key) is { } saved ? saved : 1;
            value.Text = format(slider.Value);
            _stCur[key] = slider.Value;
            slider.ValueChanged += (_, e) => { _stCur[key] = Math.Round(e.NewValue, 2); StStats(); }; // nothing is sent: the next speak uses it
            _stSliderCtls.Add(slider);
            var row = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Children = { TtsText(label, 12.5, muted: true), box } };
            _stSliders.Children.Add(row);
        }
        StStats();
        if (!keepNote)
            StVNote(_stEngine == "kokoro" ? "Kokoro is quick: fine for long text." : "Chatterbox speaks in your cloned voice. Slower; long text is read sentence by sentence.", false);
        _stSaveV.Content = _stEngine == "kokoro" ? "Save as the reading speed" : "Save to this voice";
        AutomationProperties.SetName(_stSaveV, (string)_stSaveV.Content);
    }

    private async Task StSaveVoice()
    {
        try
        {
            await TtsCall("studio.saveVoice", StVoiceArgs());
            _stVoices = (await TtsCall("studio.voices", new { engine = _stEngine })).EnumerateArray().ToList(); // the saved values, which a refresh compares with
            StVNote(_stEngine == "kokoro" ? "Saved as the reading speed. Replies and calls read at it too." : "Saved to this voice. Replies and calls will use these settings too.", false);
        }
        catch (TtsCommandException e) { StVNote(e.Message, true); }
    }

    // ---- the composer: counts and the estimate (2.6 words a second at speed 1); the default name follows the text

    private void StStats()
    {
        var t = _stText.Text.Trim();
        var n = t.Length == 0 ? 0 : Regex.Split(t, @"\s+").Length;
        _stCount.Text = $"{n} word{(n == 1 ? "" : "s")} · {t.Length} character{(t.Length == 1 ? "" : "s")}";
        var speed = _stEngine == "kokoro" && _stCur.TryGetValue("speed", out var s) && s > 0 ? s : 1;
        _stEst.Text = "≈ " + StFmt(Math.Round(n / 2.6 / speed, MidpointRounding.AwayFromZero));
        StSync();
    }

    private void StEdited()
    {
        StStats();
        _stNameTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Normal, (_, _) => { _stNameTimer!.Stop(); _ = StDefaultName(); }, Dispatcher);
        _stNameTimer.Stop();
        _stNameTimer.Start();
    }

    // Ctrl+Enter in the text box: Speak, when it isn't making and Speak is enabled.
    private void StCtrlEnter()
    {
        if (!_stRunning && _stSpeak.IsEnabled)
            _ = StSpeak();
    }

    // ---- the read-along: the sentences as runs; "now" the one playing (before any plays, the one being made)

    private void StShowReader(bool on)
    {
        _stReader.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _stTextHost.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StMark(int now, int upTo)
    {
        var k = 0;
        foreach (var run in _stReader.Inlines.OfType<Run>())
        {
            var cls = k == now ? "now" : k < now ? "done" : k >= upTo ? "todo" : "";
            run.Tag = cls;
            if (cls == "now")
                run.SetResourceReference(TextElement.BackgroundProperty, "Hover");
            else
                run.ClearValue(TextElement.BackgroundProperty);
            run.SetResourceReference(TextElement.ForegroundProperty, cls is "done" or "todo" ? "Muted" : "TextPrimary");
            k++;
        }
    }

    private void StReaderClick()
    {
        if (_stRunning)
            return;
        if (_stPlaying)
            _ = StCall("studio.pause");
        StShowReader(false);
        StSay("Editing. Speak again to make it again.");
        _stText.Focus();
    }

    private async Task StSpeak()
    {
        var text = _stText.Text.Trim();
        if (text == "")
            return;
        (_stRunning, _stHasTake, _stPlaying, _stPlayI, _stMade, _stDur) = (true, false, false, -1, 0, 0);
        StErr("");
        var sentences = SpeechText.Sentences(text); // the take's own split, so the highlight matches it
        _stReader.Inlines.Clear();
        foreach (var s in sentences)
        {
            var run = new Run(s + " ");
            run.SetResourceReference(TextElement.ForegroundProperty, "TextPrimary");
            _stReader.Inlines.Add(run);
        }
        StShowReader(true);
        StDrawWave([]);
        StDrawPos(0);
        StSay($"Generating sentence 1 of {sentences.Count} with {(_stVoice.SelectedItem as ComboBoxItem)?.Content ?? "the main voice"}…");
        StSync();
        try
        {
            var args = StVoiceArgs();
            args["text"] = text;
            var r = await TtsCall("studio.speak", args);
            if (r.TryGetProperty("stopped", out _)) // a halt (a call, a chat read-aloud) can leave the part made, which Play plays
            {
                var kept = r.TryGetProperty("kept", out var k) && k.ValueKind == JsonValueKind.True;
                _stHasTake = kept;
                StSay(kept ? "Stopped. The part made so far can be played." : "Stopped.");
                StShowReader(false);
                if (kept)
                    try { StDrawWave(await StPeaks()); }
                    catch (TtsCommandException) { } // the take stays playable if the waveform fails
            }
            else
            {
                _stHasTake = true;
                _stDur = r.GetProperty("seconds").GetDouble();
                StSay($"Ready: {StFmt(_stDur)} of speech.{(_stPlaying ? " Playing…" : "")}");
                StDrawWave(await StPeaks());
            }
        }
        catch (TtsCommandException e) { StErr(e.Message); StSay(""); StShowReader(false); }
        finally
        {
            _stRunning = false;
            StSync();
        }
    }

    // studio.progress {i, n}: the making's progress (a speak's, or an export's that makes its take).
    private void StOnProgress(JsonElement d)
    {
        var (i, n) = (d.GetProperty("i").GetInt32(), d.GetProperty("n").GetInt32());
        if (_stRunning)
        {
            _stMade = i;
            if (i < n)
                StSay($"Generating sentence {i + 1} of {n}…");
            StMark(_stPlayI >= 0 ? _stPlayI : Math.Min(i, n - 1), i);
        }
        else if (_stExporting && i < n)
            StExpMsg($"Making sentence {i + 1} of {n} for the export…", false);
    }

    // studio.playing {pos, dur, i, playing}: the position, the read-along, and the end of the take.
    private void StOnPlaying(JsonElement d)
    {
        var (pos, dur, i) = (d.GetProperty("pos").GetDouble(), d.GetProperty("dur").GetDouble(), d.GetProperty("i").GetInt32());
        _stPlaying = d.GetProperty("playing").GetBoolean();
        _stDur = dur;
        StDrawPos(pos);
        if (_stPlaying)
        {
            _stPlayI = i;
            if (_stReader.Visibility == Visibility.Visible)
                StMark(i, _stRunning ? _stMade : int.MaxValue);
        }
        if (!_stPlaying && !_stRunning && _stHasTake && pos >= dur - 0.05) // the take played to its end
        {
            StSay("Finished. Export it, or edit the text and speak again.");
            StShowReader(false);
            StDrawPos(0);
        }
        StSync();
    }

    // ---- the player

    private void StDrawWave(double[] peaks)
    {
        var top = Math.Max(peaks.DefaultIfEmpty(0).Max(), 1e-6);
        for (var k = 0; k < StBars; k++)
            ((Border)_stWave.Children[k]).Height = 42 * (8 + 92 * (k < peaks.Length ? peaks[k] : 0) / top) / 100;
    }

    private void StDrawPos(double pos)
    {
        var f = _stDur > 0 ? pos / _stDur : 0;
        for (var k = 0; k < StBars; k++)
            ((Border)_stWave.Children[k]).SetResourceReference(Border.BackgroundProperty, (double)k / StBars < f ? "Accent" : "Border");
        _stTime.Text = $"{StFmt(pos)} / {StFmt(_stDur)}";
    }

    // ---- export: the name (the live default until edited; cleared, the default again), the folder, the quality, after saving

    private async Task StDefaultName()
    {
        if (_stNameTouched)
            return;
        try
        {
            var n = (await TtsCall("studio.defaultName", new { text = _stText.Text })).GetString() ?? "";
            if (_stNameTouched)
                return; // typed meanwhile
            _stQuiet = true;
            _stName.Text = n;
            _stQuiet = false;
        }
        catch (TtsCommandException e) { StErr(e.Message); }
        await StCheckName();
    }

    private async Task StCheckName()
    {
        var name = _stName.Text.Trim();
        string? bad;
        try { bad = await TtsCall("studio.nameError", new { name }) is { ValueKind: JsonValueKind.String } r ? r.GetString() : null; }
        catch (TtsCommandException e) { bad = e.Message; }
        if (_stName.Text.Trim() != name)
            return; // typed on meanwhile
        _stNameErr.Text = bad ?? "";
        _stNameErr.Visibility = bad is null ? Visibility.Collapsed : Visibility.Visible;
        _stNameBox.SetResourceReference(Border.BorderBrushProperty, bad is null ? "Border" : "TtsDanger");
        _stWhere.Text = $"{(_stFolder.Text.Trim() is { Length: > 0 } f ? f : _stDefaultFolder)}\\{name}.mp3";
    }

    private void StSetFolder(JsonElement s)
    {
        _stDefaultFolder = S(s, "defaultFolder");
        _stQuiet = true;
        _stFolder.Text = _stFolderShown = S(s, "folder") is { Length: > 0 } f ? f : _stDefaultFolder;
        _stQuiet = false;
        _ = StCheckName();
    }

    private async Task StSettings(object a)
    {
        try { StSetFolder(await TtsCall("studio.setSettings", a)); }
        catch (TtsCommandException e) { StExpMsg(e.Message, true); }
    }

    private async Task StExport()
    {
        StExpMsg("", false);
        _stExporting = true;
        StSync();
        try
        {
            var kbps = _stKbps.SelectedValue as int? ?? 192;
            var args = StVoiceArgs();
            args["text"] = _stText.Text.Trim();
            args["name"] = _stNameTouched ? _stName.Text.Trim() : "";
            args["folder"] = _stFolder.Text.Trim();
            args["kbps"] = kbps;
            args["openAfter"] = _stAfter.SelectedIndex == 1;
            var r = await TtsCall("studio.export", args);
            StExpMsg($"Saved {System.IO.Path.GetFileName(S(r, "path"))} · {kbps} kbps", false);
            _stNameTouched = false;
            _ = StDefaultName();
            _ = StDrawRecent();
            _stHasTake = true; // the export made the take (or reused it), which Play plays
            _stDur = r.GetProperty("seconds").GetDouble();
            try { StDrawWave(await StPeaks()); StDrawPos(0); }
            catch (TtsCommandException e) { StErr(e.Message); } // the file is saved: not the export's failure
        }
        catch (TtsCommandException e) { StExpMsg(e.Message, true); }
        finally
        {
            _stExporting = false;
            StSync();
        }
    }

    // ---- Recent exports

    private async Task StDrawRecent()
    {
        var list = new List<JsonElement>();
        try { list = (await TtsCall("studio.recent")).EnumerateArray().ToList(); }
        catch (TtsCommandException e) { StErr(e.Message); }
        _stHist.Children.Clear();
        foreach (var h in list)
        {
            var file = S(h, "name") + ".mp3";
            var glyph = new Path { Data = Geometry.Parse(StPlayIcon), Width = 10, Height = 10, Stretch = Stretch.Uniform };
            glyph.SetResourceReference(Shape.FillProperty, "AppBackground");
            var play = StCircle(glyph, 26, "Play " + file);
            var path = S(h, "path");
            play.Click += async (_, _) =>
            {
                try { await TtsCall("studio.playFile", new { path }); }
                catch (TtsCommandException e) { StErr(e.Message); _ = StDrawRecent(); }
            };
            var name = TtsText(file, 11.5);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.ToolTip = file;
            name.Margin = new Thickness(10, 0, 8, 0);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            var seconds = TtsText(StFmt(StNum(h, "seconds") ?? 0), 12, muted: true);
            seconds.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(play, Dock.Left);
            DockPanel.SetDock(seconds, Dock.Right);
            var row = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(4, 8, 4, 8), Child = new DockPanel { Children = { play, seconds, name } } };
            row.SetResourceReference(Border.BorderBrushProperty, "Border");
            _stHist.Children.Add(row);
        }
        if (list.Count == 0)
            _stHist.Children.Add(TtsText("Nothing exported yet.", 11.5, muted: true));
    }
}
