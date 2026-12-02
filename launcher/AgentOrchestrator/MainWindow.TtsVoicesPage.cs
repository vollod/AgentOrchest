using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AgentOrchestrator;

// The Text to Speech tab's Voices panel: the Kokoro/Chatterbox view switch (view state only) and the Kokoro view, the build rows,
// the custom voice (blend) editor and saved list, and the library, all through kokoro.* and blend.* (MainWindow.TtsVoicesBridge.cs).
// While reading.get's enabled is false (no Kokoro model) Custom voices and the library are disabled under the hint; the build rows
// stay usable (that is where one downloads). Deletes ask with Choose first and only then send confirmed:true.
public partial class MainWindow
{
    private StackPanel _kBuilds = null!, _kCustom = null!, _kLibrary = null!, _kBlend = null!, _kSaved = null!, _kLib = null!;
    private TextBlock _kErr = null!, _kHint = null!, _kBlendMsg = null!, _kSavedErr = null!, _kLibErr = null!;
    private TextBox _kName = null!, _kQ = null!;
    private Button _kAdd = null!;
    private Border _kSavedCard = null!;
    private JsonElement _kBuildsState, _blends;
    private readonly Dictionary<string, (RadioButton Radio, TextBlock Name, TextBlock Status, StackPanel Acts)> _kRows = new();
    private readonly Dictionary<string, string> _kRowKeys = new(); // what each row's buttons offer: rebuilt only when it changes
    private readonly List<(string Voice, double Weight)> _blendParts = new();
    private string? _blendEditing; // the saved voice the editor was loaded from (Edit): Save replaces it
    private string _kRenaming = "";
    private TextBox? _kRenameBox; // the open rename box, focused when Rename draws it
    private int _libSeq;

    private void BuildTtsVoices(Panel p)
    {
        var view = TtsSeg(("kokoro", "Kokoro"), ("chatterbox", "Chatterbox"));
        view.Margin = new Thickness(0, 6, 0, 0);
        view.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName((ToggleButton)view.Children[0], "Kokoro settings");
        AutomationProperties.SetName((ToggleButton)view.Children[1], "Chatterbox settings");
        var kokoro = new StackPanel();
        var chatterbox = new StackPanel { Visibility = Visibility.Collapsed, Tag = "TtsVoices:chatterbox" };
        BuildTtsChatterbox(chatterbox);
        void Show(string v)
        {
            foreach (ToggleButton b in view.Children)
                b.IsChecked = (string)b.Tag == v;
            kokoro.Visibility = v == "kokoro" ? Visibility.Visible : Visibility.Collapsed;
            chatterbox.Visibility = v == "chatterbox" ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (ToggleButton b in view.Children)
            b.Click += (_, _) => Show((string)b.Tag);
        Show("kokoro");
        p.Children.Add(view);
        p.Children.Add(kokoro);
        p.Children.Add(chatterbox);

        kokoro.Children.Add(TtsHeading("Kokoro voice model"));
        kokoro.Children.Add(TtsText("Kokoro reads on this PC's processor, so nothing leaves the PC. Full quality sounds clearer; Compact is a third of the size. Each downloads only when you press Download.", 12.5, muted: true));
        var card = TtsCard();
        card.Child = _kBuilds = new StackPanel();
        kokoro.Children.Add(card);
        kokoro.Children.Add(_kErr = TtsError());
        kokoro.Children.Add(_kHint = TtsText("", 11.5, muted: true));
        _kHint.Margin = new Thickness(0, 6, 0, 0);
        _kHint.Visibility = Visibility.Collapsed;

        kokoro.Children.Add(_kCustom = new StackPanel());
        _kCustom.Children.Add(TtsHeading("Custom voices"));
        _kCustom.Children.Add(TtsText("Blend two to four voices: each slider sets how much of that voice is in the mix. Hear it, name it and save it.", 12.5, muted: true));
        card = TtsCard();
        var editor = new StackPanel();
        card.Child = editor;
        _kCustom.Children.Add(card);
        editor.Children.Add(_kBlend = new StackPanel());
        _kName = new TextBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_kName, "Custom voice name");
        var play = TtsChip("▶ Play");
        play.Margin = new Thickness(8, 0, 0, 0);
        play.Click += async (_, _) =>
        {
            var name = _kName.Text.Trim();
            var parts = BlendArgs();
            try { await TtsCall("blend.play", name.Length > 0 ? new { parts, name } : new { parts }); BlendMsg(""); }
            catch (TtsCommandException e) { BlendMsg(e.Message, bad: true); }
        };
        _kAdd = TtsChip("Add a voice");
        _kAdd.Margin = new Thickness(8, 0, 0, 0);
        _kAdd.Click += (_, _) =>
        {
            var limits = _blends.GetProperty("limits");
            if (_blendParts.Count < limits.GetProperty("maxVoices").GetInt32())
            {
                var add = limits.GetProperty("add");
                _blendParts.Add((S(add, "voice"), add.GetProperty("weight").GetDouble()));
                RenderEditor();
            }
        };
        var save = new Button { Content = "Save", Padding = new Thickness(14, 5, 14, 5), VerticalAlignment = VerticalAlignment.Center };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(save, "Save");
        save.Click += async (_, _) =>
        {
            try
            {
                RenderBlends(await TtsCall("blend.save", new { name = _kName.Text.Trim(), parts = BlendArgs(), replacing = _blendEditing ?? "" }), push: false);
                ResetEditor();
                BlendMsg("Custom voice saved");
            }
            catch (TtsCommandException e) { BlendMsg(e.Message, bad: true); }
        };
        DockPanel.SetDock(save, Dock.Right);
        editor.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            Children = { save, new StackPanel { Orientation = Orientation.Horizontal, Children = { TtsPlaceheld(_kName, "Custom voice name", 200), play, _kAdd } } },
        });
        editor.Children.Add(_kBlendMsg = TtsText("", 12, muted: true));
        _kBlendMsg.Margin = new Thickness(0, 6, 0, 0);
        _kSavedCard = TtsCard();
        _kSavedCard.Child = _kSaved = new StackPanel();
        _kSavedCard.Visibility = Visibility.Collapsed;
        _kCustom.Children.Add(_kSavedCard);
        _kCustom.Children.Add(_kSavedErr = TtsError());

        kokoro.Children.Add(_kLibrary = new StackPanel());
        _kLibrary.Children.Add(TtsHeading("Voice library"));
        _kQ = new TextBox { MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_kQ, "Search voices");
        _kQ.TextChanged += (_, _) => _ = LoadLib();
        var q = TtsPlaceheld(_kQ, "Search voices (name, accent, gender)…");
        q.Margin = new Thickness(0, 8, 0, 0);
        _kLibrary.Children.Add(q);
        card = TtsCard();
        card.Child = _kLib = new StackPanel();
        _kLibrary.Children.Add(card);
        _kLibrary.Children.Add(_kLibErr = TtsError());
    }

    // A text box in the field look with its placeholder shown while it is empty.
    private static FrameworkElement TtsPlaceheld(TextBox box, string placeholder, double width = double.NaN)
    {
        var hint = new TextBlock { Text = placeholder, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        return new Grid { Width = width, Children = { TtsField(box), hint } };
    }

    // Loaded each time the sub-tab opens (the former web page's loadKokoro): the gate, the builds, the saved blends (the editor reset the
    // first time) and the library.
    private async Task TtsLoadVoices()
    {
        try { RenderVoicesGate(await TtsCall("reading.get")); }
        catch (TtsCommandException) { } // as the former web page: the gate keeps its last state
        await Kokoro("kokoro.builds");
        try
        {
            var first = _blends.ValueKind != JsonValueKind.Object;
            RenderBlends(await TtsCall("blend.list"), push: false);
            if (first)
                ResetEditor();
        }
        catch (TtsCommandException e) { BlendMsg(e.Message, bad: true); }
        await LoadLib();
        await TtsLoadChatterbox();
    }

    private void RenderVoicesGate(JsonElement s)
    {
        var enabled = s.GetProperty("enabled").GetBoolean();
        _kHint.Text = S(s.GetProperty("hints"), "disabled");
        _kHint.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        _kCustom.IsEnabled = _kLibrary.IsEnabled = enabled;
    }

    // ---- the build rows: the status updates in place; the buttons are rebuilt only when what they offer changes, so a progress push
    // never replaces Cancel under the pointer. A push leaves a focused radio alone; a reply to the user's own change does not.

    private async Task Kokoro(string cmd, object? args = null)
    {
        if (await TtsTry(cmd, args, _kErr) is { } list)
            RenderBuilds(list, push: false);
        else
        {
            _kRowKeys.Clear();
            RenderBuilds(_kBuildsState, push: false); // the radio back on the chosen build
        }
    }

    private void RenderBuilds(JsonElement list, bool push)
    {
        if (list.ValueKind != JsonValueKind.Array)
            return;
        _kBuildsState = list;
        foreach (var b in list.EnumerateArray())
        {
            var id = S(b, "id");
            if (!_kRows.TryGetValue(id, out var row))
            {
                var name = TtsText("", 13.5);
                var status = TtsText("", 12, muted: true);
                var radio = new RadioButton { GroupName = "TtsKokoroBuild", VerticalAlignment = VerticalAlignment.Center, Content = new StackPanel { Margin = new Thickness(4, 0, 0, 0), Children = { name, status } } };
                radio.Click += (_, _) => _ = Kokoro("kokoro.use", new { id });
                var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(acts, Dock.Right);
                _kBuilds.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 0, 4), Tag = "TtsBuild:" + id, Children = { acts, radio } });
                _kRows[id] = row = (radio, name, status, acts);
            }
            var label = S(b, "label");
            AutomationProperties.SetName(row.Radio, label);
            row.Name.Text = S(b, "name");
            row.Status.Text = S(b, "status");
            if (!push || !TtsInUse(row.Radio))
                row.Radio.IsChecked = b.GetProperty("chosen").GetBoolean();
            var (downloading, downloaded, canDelete) = (b.GetProperty("downloading").GetBoolean(), b.GetProperty("downloaded").GetBoolean(), b.GetProperty("canDelete").GetBoolean());
            var key = $"{downloading} {downloaded} {canDelete} {label} {S(b, "deleteNote")}";
            if (_kRowKeys.GetValueOrDefault(id) == key)
                continue;
            _kRowKeys[id] = key;
            row.Acts.Children.Clear();
            Button Act(string text, string automation, Action run)
            {
                var a = TtsChip(text);
                a.Margin = new Thickness(8, 0, 0, 0);
                AutomationProperties.SetName(a, automation);
                a.Click += (_, _) => run();
                row.Acts.Children.Add(a);
                return a;
            }
            if (downloading)
                Act("Cancel", "Cancel " + label, () => _ = Kokoro("kokoro.cancel"));
            else if (!downloaded)
                Act("Download", "Download " + label, () => _ = Kokoro("kokoro.download", new { id }));
            else if (canDelete)
            {
                var text = $"Delete the {label} voice model ({b.GetProperty("size").GetInt64() >> 20} MB)?{S(b, "deleteNote")}";
                Act("Delete", "Delete " + label, () =>
                {
                    if (Choose("Delete voice model", text, ("Delete", "delete")) is not null)
                        _ = Kokoro("kokoro.delete", new { id, confirmed = true });
                });
            }
        }
    }

    // ---- the blend editor: 2 to 4 rows of voice and share (0-1 in 0.05 steps, shown as whole %), drawn only on the user's own changes

    private object[] BlendArgs() => _blendParts.Select(p => (object)new { voice = p.Voice, weight = p.Weight }).ToArray();

    private void ResetEditor()
    {
        var defaults = _blends.GetProperty("defaults");
        _blendEditing = null;
        _kName.Text = S(defaults, "name");
        _blendParts.Clear();
        _blendParts.AddRange(defaults.GetProperty("parts").EnumerateArray().Select(p => (S(p, "voice"), p.GetProperty("weight").GetDouble())));
        RenderEditor();
    }

    private void RenderEditor()
    {
        var limits = _blends.GetProperty("limits");
        var w = limits.GetProperty("weight");
        _kBlend.Children.Clear();
        for (var i = 0; i < _blendParts.Count; i++)
        {
            var at = i;
            var box = new ComboBox { Width = 240 };
            AutomationProperties.SetName(box, "Blend voice");
            TtsFill(box, _blends.GetProperty("choices"), _blendParts[i].Voice);
            box.SelectionChanged += (_, _) => { if (!_ttsRendering && box.SelectedValue is string v) _blendParts[at] = (v, _blendParts[at].Weight); };
            var (slider, value) = (new Slider { Minimum = w.GetProperty("min").GetDouble(), Maximum = w.GetProperty("max").GetDouble(), TickFrequency = w.GetProperty("step").GetDouble(), IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }, TtsText("", 12, muted: true));
            AutomationProperties.SetName(slider, "Weight");
            slider.Value = _blendParts[i].Weight;
            value.Text = $"{slider.Value * 100:0}%";
            value.Width = 44;
            value.TextAlignment = TextAlignment.Right;
            value.VerticalAlignment = VerticalAlignment.Center;
            value.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            slider.ValueChanged += (_, e) => { _blendParts[at] = (_blendParts[at].Voice, Math.Round(e.NewValue, 2)); value.Text = $"{e.NewValue * 100:0}%"; };
            var remove = TtsChip("×");
            AutomationProperties.SetName(remove, "Remove from the blend");
            remove.ToolTip = "Remove from the blend";
            remove.Margin = new Thickness(8, 0, 0, 0);
            remove.Visibility = _blendParts.Count > limits.GetProperty("minVoices").GetInt32() ? Visibility.Visible : Visibility.Hidden;
            remove.Click += (_, _) =>
            {
                if (_blendParts.Count > limits.GetProperty("minVoices").GetInt32())
                {
                    _blendParts.RemoveAt(at);
                    RenderEditor();
                }
            };
            DockPanel.SetDock(box, Dock.Left);
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(value, Dock.Right);
            _kBlend.Children.Add(new DockPanel { Margin = new Thickness(0, 3, 0, 3), Children = { box, remove, value, slider } });
        }
        _kAdd.Visibility = _blendParts.Count >= limits.GetProperty("maxVoices").GetInt32() ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BlendMsg(string text, bool bad = false)
    {
        _kBlendMsg.Text = text;
        _kBlendMsg.SetResourceReference(TextBlock.ForegroundProperty, bad ? "TtsDanger" : "Muted");
    }

    // ---- the saved custom voices: play, name, mix, Rename (inline: Enter or leaving the box commits, Esc cancels; a refused name keeps
    // the box open), Edit (into the editor; Save then replaces it) and Delete after Choose. A push skips a list in use.

    private void RenderBlends(JsonElement b, bool push)
    {
        _blends = b;
        CbPickers(b); // the Chatterbox view's Kokoro pickers list the same voices
        if (push && TtsInUse(_kSaved))
            return;
        _kSaved.Children.Clear();
        foreach (var v in b.GetProperty("voices").EnumerateArray())
        {
            var name = S(v, "name");
            var play = TtsChip("▶");
            AutomationProperties.SetName(play, "Play " + name);
            play.Click += (_, _) => _ = BlendCall("blend.playSaved", new { name }, render: false);
            var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            if (_kRenaming == name)
            {
                var box = _kRenameBox = new TextBox { Text = name, MinHeight = 28, VerticalContentAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(box, "Rename " + name);
                var busy = false;
                async Task Commit()
                {
                    var to = box.Text.Trim();
                    if (_kRenaming != name || busy)
                        return; // already committed or cancelled
                    if (to == name) // unchanged: the box becomes the name in place, so a button being clicked is not replaced under it
                    {
                        _kRenaming = "";
                        var field = (FrameworkElement)box.Parent;
                        if (field.Parent is Panel host)
                            host.Children[host.Children.IndexOf(field)] = TtsSavedName(name);
                        return;
                    }
                    busy = true;
                    try
                    {
                        var r = await TtsCall("blend.rename", new { from = name, to });
                        if (_kRenaming == name)
                            _kRenaming = "";
                        RenderBlends(r, push: false);
                        _kSavedErr.Text = "";
                    }
                    catch (TtsCommandException e) { _kSavedErr.Text = e.Message; } // the box stays open, as the old one did
                    busy = false;
                }
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                        _ = Commit();
                    else if (e.Key == Key.Escape)
                    {
                        _kRenaming = "";
                        RenderBlends(_blends, push: false);
                        _kSavedErr.Text = "";
                    }
                };
                box.LostFocus += (_, _) => _ = Commit();
                body.Children.Add(TtsField(box, 220));
            }
            else
                body.Children.Add(TtsSavedName(name));
            body.Children.Add(TtsText(S(v, "mixText"), 12, muted: true));
            var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button Act(string text, Action run)
            {
                var a = TtsChip(text);
                a.Margin = new Thickness(6, 0, 0, 0);
                AutomationProperties.SetName(a, $"{text} {name}");
                a.Click += (_, _) => run();
                acts.Children.Add(a);
                return a;
            }
            Act("Rename", () =>
            {
                _kRenaming = name;
                RenderBlends(_blends, push: false);
                if (_kRenaming == name && _kRenameBox is { } box)
                {
                    box.Focus();
                    box.SelectAll();
                }
            });
            Act("Edit", () =>
            {
                // the list may be stale (a push skips it while it has focus): edit the voice as it is now, or refuse
                var now = _blends.GetProperty("voices").EnumerateArray().FirstOrDefault(x => S(x, "name") == name);
                if (now.ValueKind != JsonValueKind.Object)
                {
                    _kSavedErr.Text = "No such custom voice";
                    return;
                }
                _blendEditing = name;
                _kName.Text = name;
                _blendParts.Clear();
                _blendParts.AddRange(now.GetProperty("mix").EnumerateArray().Select(p => (S(p, "voice"), p.GetProperty("weight").GetDouble())));
                RenderEditor();
                BlendMsg("");
            });
            Act("Delete", () =>
            {
                if (Choose("Delete custom voice", $"Delete \"{name}\"?", ("Delete", "delete")) is not null)
                    _ = BlendCall("blend.delete", new { name, confirmed = true });
            });
            DockPanel.SetDock(play, Dock.Left);
            DockPanel.SetDock(acts, Dock.Right);
            _kSaved.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 0, 4), Tag = "TtsSaved:" + name, Children = { play, acts, body } });
        }
        _kSavedCard.Visibility = _kSaved.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock TtsSavedName(string name)
    {
        var t = TtsText(name, 13.5);
        t.FontWeight = FontWeights.SemiBold;
        return t;
    }

    private async Task BlendCall(string cmd, object args, bool render = true)
    {
        if (await TtsTry(cmd, args, _kSavedErr) is { } b && render)
            RenderBlends(b, push: false);
    }

    // ---- the library: the search filters as you type (a later reply wins), grouped by language and accent

    private async Task LoadLib()
    {
        var seq = ++_libSeq;
        if (await TtsTry("kokoro.library", new { q = _kQ.Text }, _kLibErr) is not { } list || seq != _libSeq)
            return;
        _kLib.Children.Clear();
        string? group = null;
        foreach (var v in list.EnumerateArray())
        {
            if (S(v, "group") != group)
            {
                var header = TtsText(group = S(v, "group"), 12, muted: true);
                header.FontWeight = FontWeights.SemiBold;
                header.Tag = "TtsLibGroup";
                header.Margin = new Thickness(0, _kLib.Children.Count == 0 ? 0 : 10, 0, 2);
                _kLib.Children.Add(header);
            }
            var (id, label) = (S(v, "id"), S(v, "label"));
            var preview = TtsChip("▶");
            AutomationProperties.SetName(preview, "Preview " + id);
            preview.Click += async (_, _) => await TtsTry("kokoro.play", new { voice = id }, _kLibErr);
            var use = TtsChip("Use");
            use.Margin = new Thickness(6, 0, 0, 0);
            AutomationProperties.SetName(use, "Use " + label);
            use.Click += async (_, _) => await TtsTry("kokoro.useVoice", new { voice = id }, _kLibErr);
            var gender = TtsText(S(v, "gender"), 12, muted: true);
            gender.Width = 70;
            gender.VerticalAlignment = VerticalAlignment.Center;
            var acts = new StackPanel { Orientation = Orientation.Horizontal, Children = { preview, use } };
            DockPanel.SetDock(acts, Dock.Right);
            DockPanel.SetDock(gender, Dock.Right);
            var text = TtsText(label);
            text.VerticalAlignment = VerticalAlignment.Center;
            _kLib.Children.Add(new DockPanel { Margin = new Thickness(0, 2, 0, 2), Tag = "TtsLib:" + id, Children = { acts, gender, text } });
        }
        if (_kLib.Children.Count == 0)
            _kLib.Children.Add(TtsText("No voice matches.", 12.5, muted: true));
    }
}
