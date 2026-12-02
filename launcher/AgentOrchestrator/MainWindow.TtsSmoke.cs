using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentOrchestrator;

// --tts-smoke: the Text to Speech tab's narrow checks, run in the off-screen window (App.xaml.cs). Later tasks add their checks here.
public partial class MainWindow
{
    internal async Task<bool> TtsSmoke()
    {
        await Task.Delay(300); // the window's first layout
        bool Fail(string why) { Console.Error.WriteLine("tts-smoke: " + why); return false; }

        // The sidebar: the three groups, in order, with the tags the smokes find rows by.
        const string expected = "+New,+Search,GROUP:MODEL CONTROL,+Model Hub,+Model Settings,+Remote API,GROUP:CREATOR SUITE,+Images,+Text to Speech,GROUP:INTELLIGENCE LAB,+Skills,+Learning,+Memory & Knowledge,+System Monitoring,SECTION:CHAT,?,SECTION:CODE";
        // a section header is a Grid whose first child carries the tag; a row with none (the empty chat line) is "?", as in --ui-smoke
        var tags = string.Join(",", SidebarList.Children.Cast<UIElement>().Select(r => (r is System.Windows.Controls.Grid { Children: [FrameworkElement first, ..] } ? first : (FrameworkElement)r).Tag as string ?? "?"));
        if (tags != expected && !tags.StartsWith(expected + ",")) // what follows SECTION:CODE (its lists) is not this check's
            return Fail($"sidebar tags [{tags}], expected [{expected}]");

        // Collapsing CREATOR SUITE hides its rows and is saved; a rebuild keeps it; expanding shows them again.
        Button Header(string tag) => SidebarList.Children.OfType<Button>().First(r => r.Tag as string == tag);
        bool Shown(string tag) => SidebarList.Children.OfType<FrameworkElement>().First(r => r.Tag as string == tag).Visibility == Visibility.Visible;
        _settings.SidebarSectionsCollapsed.Remove("CREATOR SUITE");
        RefreshSidebarList();
        SmokeClick(Header("GROUP:CREATOR SUITE"));
        if (Shown("+Images") || Shown("+Text to Speech") || !Shown("+Skills") || !_settings.SidebarSectionsCollapsed.Contains("CREATOR SUITE"))
            return Fail("sidebar: collapsing CREATOR SUITE hides its rows only and is saved");
        RefreshSidebarList();
        if (Shown("+Images") || !_settings.SidebarSectionsCollapsed.Contains("CREATOR SUITE"))
            return Fail("sidebar: a rebuild lost the collapsed CREATOR SUITE");
        SmokeClick(Header("GROUP:CREATOR SUITE"));
        if (!Shown("+Images") || _settings.SidebarSectionsCollapsed.Contains("CREATOR SUITE"))
            return Fail("sidebar: expanding CREATOR SUITE shows its rows again");

        // Memory & Knowledge: one page, Memory on top; a change redraws only its own section (same Knowledge row objects, same scroll offset).
        SmokeClick((Button)SidebarList.Children.OfType<FrameworkElement>().First(r => r.Tag as string == "+Memory & Knowledge"));
        bool Has(string s) => SmokeFind<TextBlock>(LearningView, t => t.Text.Contains(s)) is not null;
        ScrollViewer? Page() => SmokeFind<ScrollViewer>(LearningView, v => v.Tag as string == "MemoryKnowledgePage");
        T Control<T>(string tag) where T : FrameworkElement => SmokeFind<T>(LearningView, e => e.Tag as string == tag)!;
        for (var i = 0; i < 300 && !(Page() is not null && MemoryKnowledgeDrawn && (Has("BBC") || Has("feeds.bbci.co.uk"))); i++) // the CLIs run off the UI thread; both parts must be drawn
            await Task.Delay(200);
        if (Page() is not { } scroll || !MemoryKnowledgeDrawn || !Has("Never sent to hosted models") || !(Has("BBC") || Has("feeds.bbci.co.uk")))
            return Fail("Memory & Knowledge: one page with the Memory text and the BBC feed" + (Page() is null ? " (no page)" : $" memory text {Has("Never sent to hosted models")}; sections {_memorySection?.Children.Count}/{_knowledgeSection?.Children.Count}; texts: " + string.Join(" | ", SmokeVisuals(LearningView).OfType<TextBlock>().Select(t => t.Text).Take(30))));
        var memoryTop = SmokeFind<TextBlock>(LearningView, t => t.Text == "Memory" && t.FontSize == 20);
        var knowledgeTop = SmokeFind<TextBlock>(LearningView, t => t.Text == "Knowledge" && t.FontSize == 20);
        if (memoryTop is null || knowledgeTop is null || memoryTop.TranslatePoint(new Point(), scroll).Y >= knowledgeTop.TranslatePoint(new Point(), scroll).Y)
            return Fail("Memory & Knowledge: both sections, Memory first");
        async Task<bool> AddMemory(string text)
        {
            Control<TextBox>("MemoryText").Text = text;
            SmokeClick(Control<Button>("MemoryAdd"));
            for (var i = 0; i < 100 && !Has(text); i++)
                await Task.Delay(200);
            return Has(text);
        }
        for (var n = 1; n <= 8; n++) // enough rows that the page scrolls
            if (!await AddMemory("smoke memory " + n))
                return Fail("Memory & Knowledge: add memory " + n);
        await Task.Delay(300);
        LearningView.UpdateLayout();
        if (scroll.ScrollableHeight <= 0)
            return Fail("Memory & Knowledge: the page should scroll with 8 memories");
        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 2);
        LearningView.UpdateLayout();
        var offset = scroll.VerticalOffset;
        var feedRemove = SmokeFind<Button>(LearningView, b => (b.Tag as string)?.StartsWith("FeedRemove:") == true);
        if (offset <= 0 || feedRemove is null)
            return Fail("Memory & Knowledge: scrolled, with a feed row");
        if (!await AddMemory("smoke memory 9"))
            return Fail("Memory & Knowledge: add memory 9");
        LearningView.UpdateLayout();
        if (Page() != scroll || scroll.VerticalOffset != offset)
            return Fail($"Memory & Knowledge: a memory change moved the scroll ({offset} to {scroll.VerticalOffset})");
        if (!ReferenceEquals(SmokeFind<Button>(LearningView, b => b.Tag as string == feedRemove.Tag as string), feedRemove))
            return Fail("Memory & Knowledge: a memory change redrew the Knowledge feed rows");
        var sysmon = await SystemMonitorSmoke(Fail);
        var studio = await TtsStudioSmoke(Fail);
        var reading = await TtsSettingsSmoke(Fail);
        var voices = await TtsVoicesSmoke(Fail);
        var chatterbox = await TtsChatterboxSmoke(Fail);
        return await TtsPageSmoke(Fail) && sysmon && studio && reading && voices && chatterbox;
    }

    // System Monitoring on canned rounds (no network, no nvidia-smi): this PC with a GPU, a peer without one, an offline peer.
    // Each round's values differ, so an update in place shows.
    private static SystemMonitor FakeSystemMonitor()
    {
        var n = 0; // rounds: this PC is read first in each
        SystemStats.Snapshot Snap(string pc, bool gpu) => new(pc, 15 + n * 37 % 70, 12L << 30, 32L << 30, gpu ? 30 + n * 23 % 60 : null,
            gpu ? 6L << 30 : null, gpu ? 24L << 30 : null, gpu ? 61 : null, gpu ? "Qwen3-8B-Q4_K_M" : null, gpu, DateTime.UtcNow);
        IReadOnlyList<SystemStats.Peer> pcs = [new("DESKTOP", null, true), new("ATTIC", System.Net.IPAddress.Parse("100.64.0.2"), false),
            new("LAPTOP", System.Net.IPAddress.Parse("100.64.0.3"), false), new("RACK", System.Net.IPAddress.Parse("100.64.0.4"), false)];
        // RACK: a GPU whose VRAM total is read but not its used (nvidia-smi's [N/A]), so no VRAM row
        SystemStats.Snapshot Rack() => Snap("RACK", true) with { VramUsed = null };
        return new(() => pcs, () => { n++; return Task.FromResult(Snap("DESKTOP", true)); },
            (pc, _) => Task.FromResult(pc.Name switch
            {
                "ATTIC" => (SystemStats.PeerStatus.Ok, (SystemStats.Snapshot?)Snap("ATTIC", false)),
                "RACK" => (SystemStats.PeerStatus.Ok, Rack()),
                _ => (SystemStats.PeerStatus.Offline, null),
            }),
            () => true);
    }

    // The page from the sidebar on the fake feed: three cards, the no-GPU card without GPU rows, the offline pill, a second round
    // updating the same card objects with a sparkline drawn, and the monitor stopped once the page closes.
    private async Task<bool> SystemMonitorSmoke(Func<string, bool> Fail)
    {
        var monitor = _systemMonitor = FakeSystemMonitor();
        var rounds = 0;
        IReadOnlyList<SystemMonitor.PcStats>? last = null;
        void Count(IReadOnlyList<SystemMonitor.PcStats> round) => (rounds, last) = (rounds + 1, round);
        monitor.Updated += Count;
        try
        {
            async Task Rounds(int count)
            {
                for (var i = 0; i < 60 && rounds < count; i++) // SystemMonitor.Interval apart
                    await Task.Delay(100);
            }
            SmokeClick((Button)SidebarList.Children.OfType<FrameworkElement>().First(r => r.Tag as string == "+System Monitoring"));
            await Rounds(1);
            var cards = _pcGrid?.Children.Cast<UIElement>().ToList() ?? [];
            if (rounds < 1 || cards.Count != 4 || !_pcCards.TryGetValue("self", out var self) || !_pcCards.TryGetValue("100.64.0.2", out var attic) || !_pcCards.TryGetValue("100.64.0.3", out var laptop)
                || !_pcCards.TryGetValue("100.64.0.4", out var rack))
                return Fail($"System Monitoring: {cards.Count} cards after {rounds} rounds, expected 4 (DESKTOP as self, ATTIC, LAPTOP, RACK)");
            bool Shown(UIElement e) => e.Visibility == Visibility.Visible;
            if (Shown(attic.Gpu.Row) || Shown(attic.Vram.Row) || Shown(attic.Temp.Row) || !Shown(attic.NoGpu) || !Shown(self.Gpu.Row) || Shown(self.NoGpu))
                return Fail("System Monitoring: the GPU rows should show on this PC's card, and \"No NVIDIA GPU\" on ATTIC's");
            if (!Shown(rack.Gpu.Row) || Shown(rack.Vram.Row) || rack.Temp.Value.Text != "61 °C" || rack.Model.Text.Length == 0)
                return Fail($"System Monitoring: RACK (VRAM total without used): GPU row {Shown(rack.Gpu.Row)}, VRAM row {Shown(rack.Vram.Row)}, temp \"{rack.Temp.Value.Text}\", model \"{rack.Model.Text}\"; expected the card updated without a VRAM row");
            if (!Shown(laptop.PillBox) || laptop.Pill.Text != "offline or older version" || Shown(laptop.Body) || Shown(self.PillBox) || Shown(attic.PillBox))
                return Fail($"System Monitoring: LAPTOP's pill \"{laptop.Pill.Text}\" (shown {Shown(laptop.PillBox)}), expected \"offline or older version\" there and no pill on the others");
            var cpuWas = self.Cpu.Value.Text;
            await Rounds(2);
            if (rounds < 2 || !cards.SequenceEqual(_pcGrid!.Children.Cast<UIElement>()) || !ReferenceEquals(_pcCards["self"], self) || self.Cpu.Value.Text == cpuWas)
                return Fail($"System Monitoring: after round {rounds} CPU \"{cpuWas}\" -> \"{self.Cpu.Value.Text}\", same cards {cards.SequenceEqual(_pcGrid!.Children.Cast<UIElement>())}; expected the values updated in place");
            if (self.CpuLine.Points.Count < 2 || self.GpuLine.Points.Count < 2 || attic.CpuLine.Points.Count < 2 || attic.GpuLine.Points.Count != 0)
                return Fail($"System Monitoring: sparkline points CPU {self.CpuLine.Points.Count}, GPU {self.GpuLine.Points.Count}, ATTIC CPU {attic.CpuLine.Points.Count} GPU {attic.GpuLine.Points.Count}");
            CloseSystemMonitor();
            if (monitor.Running)
                return Fail("System Monitoring: the monitor still runs after the page closed");
            // AO_SYSMON_SHOT=<folder> (opt-in): the page at a 1440x900 window, in the default theme and on Parchment, the last round
            // shown with a full minute of history (canned waves) so the sparklines read
            if (Environment.GetEnvironmentVariable("AO_SYSMON_SHOT") is { Length: > 0 } shots && last is not null)
            {
                List<(double, double?)> Wave(bool gpu) => [.. Enumerable.Range(0, SystemMonitor.History)
                    .Select(i => (40 + 22 * Math.Sin(i / 3.0), gpu ? 55 + 25 * Math.Sin(i / 4.5 + 1) : (double?)null))];
                Reveal(SystemMonitorView, true);
                ShowPcStats([.. last.Select(s => s.Now is null ? s : s with { History = Wave(s.Now.GpuPct is not null) })]);
                await SystemMonitorShots(shots);
                Reveal(SystemMonitorView, false);
            }
            return true;
        }
        finally
        {
            monitor.Updated -= Count;
            CloseSystemMonitor();
            _systemMonitor = null; // the real one, made again on the next open
        }
    }

    private async Task SystemMonitorShots(string folder)
    {
        var (widthWas, heightWas, themeWas) = (Width, Height, _settings.Theme);
        (Width, Height) = (1440, 900);
        SystemMonitorView.SetResourceReference(Panel.BackgroundProperty, "AppBackground"); // the window's, which the page shows through in the app
        try
        {
            foreach (var suffix in new[] { "", "-parchment" })
            {
                if (suffix != "")
                {
                    _settings.Theme = "Parchment";
                    ApplyTheme();
                }
                await Task.Delay(700); // Reveal's fade and the layout at the new size
                UpdateLayout();
                SavePicture(SystemMonitorView, Path.Combine(folder, "sysmon" + suffix + ".png"));
            }
        }
        finally
        {
            _settings.Theme = themeWas;
            ApplyTheme();
            (Width, Height) = (widthWas, heightWas);
            SystemMonitorView.ClearValue(Panel.BackgroundProperty);
        }
    }

    // The Studio's studio.* commands (MainWindow.TtsStudio.cs), driven through a TtsBridge of its own (JSON in, the posted
    // JSON out), with a stand-in Kokoro (0.2 s of tone per sentence) and an output that is not an audio device.
    private async Task<bool> TtsStudioSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        var posted = new List<string>();
        var bridge = new TtsBridge(posted.Add);
        RegisterStudio(bridge);
        var calls = 0;
        var tone = Enumerable.Range(0, Tts.Rate / 5).Select(i => (float)(0.3 * Math.Sin(i * 2 * Math.PI * 440 / Tts.Rate))).ToArray();
        var lastVoice = "";
        Func<string, VoiceChoice, float, CancellationToken, float[]> toneKokoro = (_, v, _, _) => { lastVoice = v.Name; Interlocked.Increment(ref calls); return tone; };
        _studioKokoro = toneKokoro;
        _studioOutput = () => new Tts.FakeOutput();
        var id = 0;
        async Task<JsonElement> Cmd(string cmd, object? args = null)
        {
            var mine = ++id;
            await bridge.Receive(JsonSerializer.Serialize(new { id = mine, cmd, args }));
            return posted.Select(p => JsonDocument.Parse(p).RootElement)
                .LastOrDefault(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == mine);
        }
        IEnumerable<JsonElement> Events(string name) => posted.Select(p => JsonDocument.Parse(p).RootElement)
            .Where(r => r.TryGetProperty("event", out var e) && e.GetString() == name).Select(r => r.GetProperty("data"));
        static bool Ok(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        static string Error(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
        static double? Seconds(JsonElement r) => Ok(r) && r.GetProperty("result") is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : null;
        var pauses = 2 * _settings.Tts.SentencePauseMs / 1000.0;
        var output = Path.Combine(AppSettings.DataRoot, "TTS_Output");
        int Mp3s() => Directory.Exists(output) ? Directory.GetFiles(output, "*.mp3").Length : 0;
        try
        {
            // 3 sentences: 3 x 0.2 s and the 2 pauses between them; progress reaches 3 of 3
            const string text = "One. Two. Three.";
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background); // the pushes queued meanwhile
            var spoke = await Cmd("studio.speak", new { text, voice = Tts.Default, engine = "kokoro" });
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            if (Seconds(spoke) is not { } secs || Math.Abs(secs - (0.6 + pauses)) > 0.01 || !Events("studio.progress").Any(p => p.GetProperty("i").GetInt32() == 3 && p.GetProperty("n").GetInt32() == 3))
                ok &= Fail($"Studio: speak 3 sentences answered {spoke}, expected seconds {0.6 + pauses} and progress 3 of 3; events {string.Join(" | ", posted.Where(p => p.Contains("\"event\"")).Take(8))}");

            // export twice with the default name: the second is " (2).mp3", both in <data>\TTS_Output, and recent lists both
            var callsBefore = calls;
            var first = await Cmd("studio.export", new { text, name = "", folder = "", kbps = 128, openAfter = false });
            var firstPath = Ok(first) ? first.GetProperty("result").GetProperty("path").GetString()! : "";
            var second = Ok(first) ? await Cmd("studio.export", new { text, name = Path.GetFileNameWithoutExtension(firstPath), folder = "", kbps = 128, openAfter = false }) : default;
            var secondPath = Ok(second) ? second.GetProperty("result").GetProperty("path").GetString()! : "";
            if (!Ok(first) || !Path.GetFileName(firstPath).EndsWith("_One-Two-Three.mp3") || !secondPath.EndsWith(Path.GetFileNameWithoutExtension(firstPath) + " (2).mp3")
                || Path.GetDirectoryName(firstPath) != output || Path.GetDirectoryName(secondPath) != output || !File.Exists(firstPath) || !File.Exists(secondPath))
                ok &= Fail($"Studio: two exports with the default name answered {first} and {second}, expected <name>.mp3 and <name> (2).mp3 in {output}");
            if (calls != callsBefore)
                ok &= Fail($"Studio: exporting the spoken text made it again ({calls - callsBefore} sentences)");
            var recent = await Cmd("studio.recent");
            if (!Ok(recent) || recent.GetProperty("result") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() != 2)
                ok &= Fail("Studio: studio.recent after two exports answered " + recent);

            // two exports fired together (same take, same name): two different files, both valid MP3s
            var race = new[] { Cmd("studio.export", new { text, name = "race", folder = "", kbps = 128, openAfter = false }), Cmd("studio.export", new { text, name = "race", folder = "", kbps = 128, openAfter = false }) };
            var raced = await Task.WhenAll(race);
            var racePaths = raced.Select(r => Ok(r) ? r.GetProperty("result").GetProperty("path").GetString()! : "").ToArray();
            if (!raced.All(Ok) || racePaths[0] == racePaths[1] || racePaths.Any(q => { try { using var m = new NAudio.Wave.Mp3FileReader(q); return m.TotalTime.TotalSeconds < 0.5; } catch (Exception) { return true; } }))
                ok &= Fail($"Studio: two exports fired together answered {raced[0]} and {raced[1]}, expected two different valid MP3s");

            // a call in progress: speak and play are refused
            _callNow = CallState.Listening;
            try
            {
                foreach (var cmd in new[] { "studio.speak", "studio.play" })
                    if (await Cmd(cmd, new { text = "Nope.", voice = Tts.Default, engine = "kokoro" }) is var r && (Ok(r) || Error(r) != "End the call first"))
                        ok &= Fail($"Studio: {cmd} during a call answered {r}, expected ok:false \"End the call first\"");
            }
            finally { _callNow = CallState.Idle; }

            // a name with a slash: refused with NameError's text, and no file
            var files = Mp3s();
            var slashed = await Cmd("studio.export", new { text, name = "a/b", folder = "", kbps = 192, openAfter = false });
            if (Ok(slashed) || Error(slashed) != TtsStudio.NameError("a/b") || Mp3s() != files)
                ok &= Fail($"Studio: the name a/b answered {slashed}, expected ok:false with \"{TtsStudio.NameError("a/b")}\" and no file");

            // an edited text: export makes it again
            callsBefore = calls;
            var edited = await Cmd("studio.export", new { text = "One. Two. Four.", name = "edited", folder = "", kbps = 192, openAfter = false });
            if (!Ok(edited) || calls != callsBefore + 3)
                ok &= Fail($"Studio: exporting an edited text answered {edited} after {calls - callsBefore} sentences made, expected 3");

            // the same text exported with another voice: made again in that voice (an export never uses a stale voice)
            var other = Tts.Voices.First(v => v.Name != Tts.Default).Name;
            callsBefore = calls;
            var revoiced = await Cmd("studio.export", new { text = "One. Two. Four.", name = "revoiced", folder = "", kbps = 192, openAfter = false, voice = other, engine = "kokoro" });
            if (!Ok(revoiced) || calls != callsBefore + 3 || lastVoice != other)
                ok &= Fail($"Studio: exporting with the voice {other} answered {revoiced} after {calls - callsBefore} sentences made in {lastVoice}, expected 3 in {other}");

            // the same text and voice at another speed (Kokoro's slider): made again, never the take at the old speed
            var faster = _settings.Tts.Speed == 1.5 ? 1.25 : 1.5;
            callsBefore = calls;
            var resped = await Cmd("studio.export", new { text = "One. Two. Four.", name = "resped", folder = "", kbps = 192, openAfter = false, voice = other, engine = "kokoro", speed = faster });
            if (!Ok(resped) || calls != callsBefore + 3)
                ok &= Fail($"Studio: exporting at speed {faster} answered {resped} after {calls - callsBefore} sentences made, expected 3 (the speed is part of what a take was made from)");

            // a folder under a file: refused with ExportError's text
            var under = Path.Combine(firstPath, "sub");
            var refused = await Cmd("studio.export", new { text, name = "x", folder = under, kbps = 192, openAfter = false });
            if (Ok(refused) || Error(refused) != TtsStudio.ExportError(under))
                ok &= Fail($"Studio: a folder under a file answered {refused}, expected ok:false with \"{TtsStudio.ExportError(under)}\"");

            // studio.stop while a sentence is being made: the speak settles within 1 s, and the next speak works
            var entered = new ManualResetEventSlim();
            _studioKokoro = (_, _, _, ct) => { entered.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            var blocked = Cmd("studio.speak", new { text = "Blocked here. And here.", voice = Tts.Default, engine = "kokoro" });
            for (var i = 0; i < 50 && !entered.IsSet; i++)
                await Task.Delay(100);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var stopped = await Cmd("studio.stop");
            var settled = await Task.WhenAny(blocked, Task.Delay(1000)) == blocked;
            if (!entered.IsSet || !Ok(stopped) || !settled || clock.ElapsedMilliseconds > 1000)
                ok &= Fail($"Studio: stop mid-generation (stub entered {entered.IsSet}, stop {stopped}) did not settle the speak within 1 s ({clock.ElapsedMilliseconds} ms)");
            _studioKokoro = toneKokoro;
            if (Seconds(await Cmd("studio.speak", new { text = "After the stop.", voice = Tts.Default, engine = "kokoro" })) is not { } after || Math.Abs(after - 0.2) > 0.01)
                ok &= Fail("Studio: the speak after a stop did not make its take");

            // studio.settings tells a reopened page about the kept take
            var kept = await Cmd("studio.settings");
            if (!Ok(kept) || !kept.GetProperty("result").TryGetProperty("hasTake", out var hasTake) || !hasTake.GetBoolean()
                || !kept.GetProperty("result").TryGetProperty("takeSeconds", out var takeSeconds) || Math.Abs(takeSeconds.GetDouble() - 0.2) > 0.01)
                ok &= Fail("Studio: studio.settings after a speak answered " + kept + ", expected hasTake:true and takeSeconds 0.2");

            // more than 100,000 characters: speak and export are refused with the same text
            var tooLong = "Keep the text under 100,000 characters (about 2 hours of speech)";
            var longText = new string('a', 100_001);
            var longSpeak = await Cmd("studio.speak", new { text = longText, voice = Tts.Default, engine = "kokoro" });
            var longExport = await Cmd("studio.export", new { text = longText, name = "long", folder = "", kbps = 128, openAfter = false });
            if (Ok(longSpeak) || Error(longSpeak) != tooLong || Ok(longExport) || Error(longExport) != tooLong)
                ok &= Fail($"Studio: a 100,001-character text answered {longSpeak} and {longExport}, expected ok:false \"{tooLong}\"");

            // deleting a Kokoro build while the Studio is making: the speak resolves as stopped (DeleteTtsModelNow stops the Studio too)
            var wasReading = _readingBridge;
            RegisterTtsVoices(bridge);
            _readingBridge = wasReading;
            FakeTtsModel(TtsModels.Full);
            FakeTtsModel(TtsModels.Compact);
            entered.Reset();
            _studioKokoro = (_, _, _, ct) => { entered.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            var deleting = Cmd("studio.speak", new { text = "Deleted under it. And again.", voice = Tts.Default, engine = "kokoro" });
            for (var i = 0; i < 50 && !entered.IsSet; i++)
                await Task.Delay(100);
            var removed = await Cmd("kokoro.delete", new { id = "compact", confirmed = true });
            var resolved = await Task.WhenAny(deleting, Task.Delay(1000)) == deleting;
            if (!entered.IsSet || !Ok(removed) || !resolved || !(await deleting is { } speakResult && Ok(speakResult) && speakResult.GetProperty("result").TryGetProperty("stopped", out var wasStopped) && wasStopped.GetBoolean()))
                ok &= Fail($"Studio: deleting a Kokoro build mid-speak (entered {entered.IsSet}, delete {removed}, resolved {resolved}) did not settle the speak as stopped");
            foreach (var model in TtsModels.All)
                if (Directory.Exists(model.Folder))
                    Directory.Delete(model.Folder, recursive: true);
            _studioKokoro = toneKokoro;

            // A call or chat read-aloud (StudioHalt) mid-making: Play plays what exists to its end and stops; a second Play rewinds;
            // an export of that take (and a speak) makes it again, and a call refuses an export that would have to
            Tts.FakeOutput? lastOut = null;
            _studioOutput = () => lastOut = new Tts.FakeOutput();
            var half = new ManualResetEventSlim();
            var made = 0;
            _studioKokoro = (_, _, _, ct) => { if (Interlocked.Increment(ref made) == 1) return tone; half.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            var halfSpeak = Cmd("studio.speak", new { text = "Half. Never made.", voice = Tts.Default, engine = "kokoro" });
            for (var i = 0; i < 50 && !half.IsSet; i++)
                await Task.Delay(100);
            StudioHalt();
            await halfSpeak;
            int Stopped() => Events("studio.playing").Count(p => !p.GetProperty("playing").GetBoolean());
            for (var round = 1; round <= 2; round++)
            {
                var stoppedBefore = Stopped();
                await Cmd("studio.play");
                var playClock = System.Diagnostics.Stopwatch.StartNew();
                while (Stopped() == stoppedBefore && playClock.ElapsedMilliseconds < 2500)
                    await Task.Delay(50);
                if (Stopped() == stoppedBefore || lastOut is not { Loud: > 0 })
                    ok &= Fail($"Studio: play #{round} of a half-made take did not reach its end with sound within 2.5 s (stopped events {Stopped() - stoppedBefore}, loud {lastOut?.Loud})");
            }
            _callNow = CallState.Listening;
            try
            {
                var inCall = await Cmd("studio.export", new { text = "Half. Never made.", name = "incall", folder = "", kbps = 128, openAfter = false });
                if (Ok(inCall) || Error(inCall) != "End the call first")
                    ok &= Fail($"Studio: exporting an incomplete take during a call answered {inCall}, expected ok:false \"End the call first\"");
            }
            finally { _callNow = CallState.Idle; }
            _studioKokoro = toneKokoro;
            callsBefore = calls;
            var regen = await Cmd("studio.export", new { text = "Half. Never made.", name = "regen", folder = "", kbps = 128, openAfter = false });
            if (!Ok(regen) || calls != callsBefore + 2)
                ok &= Fail($"Studio: exporting a halted take answered {regen} after {calls - callsBefore} sentences made, expected it made again (2)");

            // the tab closing (CloseTts) mid-export: the export still finishes
            var inFlight = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            _studioKokoro = (_, _, _, _) => { inFlight.Set(); release.Wait(5000); return tone; };
            var disposing = Cmd("studio.export", new { text = "Disposed mid export.", name = "disposed", folder = "", kbps = 128, openAfter = false });
            for (var i = 0; i < 50 && !inFlight.IsSet; i++)
                await Task.Delay(100);
            CloseTts();
            release.Set();
            var disposed = await disposing;
            if (!Ok(disposed) || !File.Exists(disposed.GetProperty("result").GetProperty("path").GetString()))
                ok &= Fail($"Studio: an export in flight when the page was disposed answered {disposed}, expected its file");
            _studioKokoro = toneKokoro;
            _studioOutput = () => new Tts.FakeOutput();

            // Chatterbox failing: the stand-in reads it, and a studio.note says so
            _studioChatterbox = new(() => null, (_, _, _) => throw new InvalidOperationException("out of GPU memory"), () => { });
            callsBefore = calls;
            var cb = await Cmd("studio.speak", new { text = "Hello there.", voice = VoiceChoice.ChatterboxDefault, engine = "chatterbox" });
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var note = VoiceReader.FallbackNote("out of GPU memory", Tts.Default);
            if (Seconds(cb) is null || calls != callsBefore + 1 || !Events("studio.note").Any(n => n.GetProperty("text").GetString() == note))
                ok &= Fail($"Studio: a failing Chatterbox answered {cb} with {calls - callsBefore} stand-in sentences, expected the stand-in and a studio.note \"{note}\"");
        }
        finally
        {
            await Cmd("studio.stop");
            _studioKokoro = null;
            _studioChatterbox = null;
            _studioOutput = null;
        }
        return ok;
    }

    // Reading & playback and Dictation (MainWindow.TtsSettingsBridge.cs): the reading.* and dictation.* commands through a
    // TtsBridge of their own, each change read back from the settings file.
    private async Task<bool> TtsSettingsSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        var posted = new List<string>();
        var bridge = new TtsBridge(posted.Add);
        var wasReading = _readingBridge; // the helper's bridge must not outlive it
        RegisterTtsSettings(bridge);
        var id = 0;
        async Task<JsonElement> Cmd(string cmd, object? args = null)
        {
            var mine = ++id;
            await bridge.Receive(JsonSerializer.Serialize(new { id = mine, cmd, args }));
            return posted.Select(p => JsonDocument.Parse(p).RootElement)
                .LastOrDefault(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == mine);
        }
        static bool Ok(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        var t = _settings.Tts;
        var before = JsonSerializer.Serialize(t);
        try
        {
            // every field: set through the bridge, read back from the settings file (sliders rounded to their step, MaxChars clamped)
            t.Device = "Gone speaker"; // saved but unplugged: still listed, so the choice is not lost
            _settings.Save();
            var got = await Cmd("reading.get");
            if (!Ok(got) || !got.GetProperty("result").GetProperty("speakers").EnumerateArray().Any(s => s.GetProperty("id").GetString() == "Gone speaker"))
                ok &= Fail("Reading: reading.get should list the saved, unplugged speaker: " + got);
            var role = _cards.FirstOrDefault(c => !c.Hidden)?.Role;
            var other = Tts.Voices.First(v => v.Name != Tts.Default).Name;
            var cases = new (string Field, object Value, Func<TtsSettings, object> Read, object Expect)[]
            {
                ("engine", "chatterbox", s => s.Engine, "chatterbox"),
                ("engine", "kokoro", s => s.Engine, "kokoro"),
                ("voice", other, s => s.Voice, other),
                ("speed", 1.37, s => s.Speed, 1.35),
                ("volume", 0.42, s => s.Volume, 0.4),
                ("pauseMs", 330, s => s.SentencePauseMs, 350),
                ("device", "", s => s.Device, ""),
                ("autoRead", !t.AutoRead, s => s.AutoRead, !t.AutoRead),
                ("callBargeIn", !t.CallBargeIn, s => s.CallBargeIn, !t.CallBargeIn),
                ("skipCode", !t.SkipCode, s => s.SkipCode, !t.SkipCode),
                ("readHeadings", !t.ReadHeadings, s => s.ReadHeadings, !t.ReadHeadings),
                ("tableSummary", !t.TableSummary, s => s.TableSummary, !t.TableSummary),
                ("readThinking", !t.ReadThinking, s => s.ReadThinking, !t.ReadThinking),
                ("maxChars", "5,000", s => s.MaxChars, 5000),
                ("maxChars", 250000, s => s.MaxChars, 100000),
                ("worker", new { role, voice = "cb:Default" }, s => s.WorkerVoices.GetValueOrDefault(role ?? "", ""), "cb:Default"),
                ("worker", new { role, voice = "" }, s => s.WorkerVoices.GetValueOrDefault(role ?? "", "?"), "?"),
            };
            if (role is null)
                ok &= Fail("Reading: no worker card to give a voice");
            foreach (var (field, value, read, expect) in cases)
            {
                var r = await Cmd("reading.set", new { field, value });
                var saved = read(AppSettings.Load().Tts);
                if (!Ok(r) || JsonSerializer.Serialize(saved) != JsonSerializer.Serialize(expect))
                    ok &= Fail($"Reading: reading.set {field} = {JsonSerializer.Serialize(value)} answered {r}; the file has {JsonSerializer.Serialize(saved)}, expected {JsonSerializer.Serialize(expect)}");
            }

            // MaxChars that is not a number, or below 100: refused, the saved value kept
            foreach (var bad in new[] { "abc", "50" })
                if (await Cmd("reading.set", new { field = "maxChars", value = bad }) is var r && (Ok(r) || AppSettings.Load().Tts.MaxChars != 100000))
                    ok &= Fail($"Reading: maxChars \"{bad}\" answered {r}, expected ok:false and 100000 kept");

            // the other writers (the phone's voice menu, the Studio's saved speed) push reading.changed too
            async Task<bool> Pushes(Func<Task> change)
            {
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var before = posted.Count(p => p.Contains("\"reading.changed\""));
                await change();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                return posted.Count(p => p.Contains("\"reading.changed\"")) > before;
            }
            if (!await Pushes(() => { WebVoiceSet(JsonDocument.Parse("{\"speed\":1.1}").RootElement); return Task.CompletedTask; }))
                ok &= Fail("Reading: the phone's voice menu (WebVoiceSet) changed the speed without a reading.changed push");
            if (!await Pushes(() => { StudioSaveVoice(JsonDocument.Parse($"{{\"voice\":\"{Tts.Default}\",\"speed\":1.2}}").RootElement); return Task.CompletedTask; }))
                ok &= Fail("Reading: studio.saveVoice changed the speed without a reading.changed push");

            // a change made elsewhere (the engine switched outside the page) is pushed as reading.changed
            var pushes = posted.Count(p => p.Contains("\"reading.changed\""));
            SetEngine("chatterbox");
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var pushed = posted.Where(p => p.Contains("\"reading.changed\"")).Skip(pushes).Select(p => JsonDocument.Parse(p).RootElement.GetProperty("data")).ToList();
            if (!pushed.Any(d => d.GetProperty("engine").GetString() == "chatterbox"))
                ok &= Fail($"Reading: SetEngine(\"chatterbox\") pushed {pushed.Count} reading.changed, expected one with engine chatterbox");

            // saving and deleting a blend refills the voice lists, and the page is pushed them (SaveBlend/DeleteVoiceNow's FillVoicePickers)
            async Task<bool> Listed(string name)
            {
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var last = posted.Where(p => p.Contains("\"reading.changed\"")).Select(p => JsonDocument.Parse(p).RootElement.GetProperty("data")).LastOrDefault();
                return last.ValueKind == JsonValueKind.Object && last.GetProperty("voices").EnumerateArray().Any(v => v.GetProperty("id").GetString() == name);
            }
            SetEngine("kokoro"); // the voices pushed are the engine's
            var blend = new Dictionary<string, double> { ["af_bella"] = 0.5, ["af_sky"] = 0.5 };
            await Listed(""); // the push SetEngine queued goes out now, not after the save (it would carry the blend itself)
            var saveProblem = SaveBlend("Smoke pushed", blend, null);
            if (saveProblem is not null || !await Listed("Smoke pushed"))
                ok &= Fail($"Reading: a saved blend (refused: {saveProblem ?? "no"}) was not in the voices pushed to the page ({posted.Count(p => p.Contains("\"reading.changed\""))} pushes)");
            DeleteVoiceNow("Smoke pushed");
            if (await Listed("Smoke pushed"))
                ok &= Fail("Reading: a deleted blend was still in the voices pushed to the page");

            // Dictation: no model in the smoke's data folder; the microphone choice persists
            var dict = await Cmd("dictation.get");
            if (!Ok(dict) || dict.GetProperty("result").GetProperty("model") is var m && (m.GetProperty("ready").GetBoolean()
                || m.GetProperty("status").GetString() != $"Speech model not downloaded · {SpeechModels.DownloadBytes >> 20} MB"))
                ok &= Fail("Dictation: dictation.get in a fresh data folder answered " + dict + ", expected ready:false and the not-downloaded status");
            _settings.Microphone = "Gone mic";
            _settings.Save();
            var mic = await Cmd("dictation.setMic", new { name = "Windows default" });
            if (!Ok(mic) || AppSettings.Load().Microphone != "")
                ok &= Fail($"Dictation: setMic Windows default answered {mic}; the file has \"{AppSettings.Load().Microphone}\", expected \"\"");

            // delete: refused unless confirmed; confirmed, it removes the Parakeet files only (Kokoro shares the folder)
            var parakeet = SpeechModels.ModelFile("tokens.txt");
            var kokoro = Path.Combine(SpeechModels.Folder, "kokoro-smoke", "keep.bin");
            foreach (var f in new[] { parakeet, kokoro })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllText(f, "x");
            }
            File.WriteAllText(SpeechModels.VadFile, "x");
            // a call or a dictation in progress would lose its recognizer: refused, the files kept
            foreach (var busy in new[] { "a call", "a phone dictation" })
            {
                if (busy == "a call") _callNow = CallState.Listening; else _webDictating = 1;
                try
                {
                    if (await Cmd("dictation.delete", new { confirmed = true }) is var r && (Ok(r) || (r.TryGetProperty("error", out var why) ? why.GetString() : "") != "Stop the call or dictation first" || !File.Exists(parakeet) || !File.Exists(SpeechModels.VadFile)))
                        ok &= Fail($"Dictation: delete during {busy} answered {r}, expected ok:false \"Stop the call or dictation first\" and the files kept");
                }
                finally { _callNow = CallState.Idle; _webDictating = 0; }
            }
            var unconfirmed = await Cmd("dictation.delete");
            if (Ok(unconfirmed) || !File.Exists(parakeet))
                ok &= Fail("Dictation: delete without confirmed answered " + unconfirmed + ", expected ok:false and the files kept");
            var deleted = await Cmd("dictation.delete", new { confirmed = true });
            if (!Ok(deleted) || File.Exists(parakeet) || !File.Exists(kokoro))
                ok &= Fail($"Dictation: delete confirmed answered {deleted}; Parakeet's file {(File.Exists(parakeet) ? "kept" : "gone")}, Kokoro's {(File.Exists(kokoro) ? "kept" : "gone")}, expected gone and kept");
            if (File.Exists(SpeechModels.VadFile))
                ok &= Fail("Dictation: delete confirmed left silero_vad.onnx");
        }
        finally
        {
            _readingBridge = wasReading;
            _settings.Tts = JsonSerializer.Deserialize<TtsSettings>(before)!;
            _settings.Microphone = "";
            _settings.Save();
        }
        return ok;
    }

    // The Voices sub-tab's Kokoro half (MainWindow.TtsVoicesBridge.cs): the kokoro.* and blend.* commands through a TtsBridge of
    // their own, with stub model files of the exact sizes in the smoke's data folder, each change read back from the settings file.
    private async Task<bool> TtsVoicesSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        var posted = new List<string>();
        var bridge = new TtsBridge(posted.Add);
        var wasReading = _readingBridge;
        RegisterTtsVoices(bridge);
        var id = 0;
        async Task<JsonElement> Cmd(string cmd, object? args = null)
        {
            var mine = ++id;
            await bridge.Receive(JsonSerializer.Serialize(new { id = mine, cmd, args }));
            return posted.Select(p => JsonDocument.Parse(p).RootElement)
                .LastOrDefault(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == mine);
        }
        static bool Ok(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        static string Error(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
        async Task<Dictionary<string, JsonElement>> Builds()
        {
            var r = await Cmd("kokoro.builds");
            return Ok(r) ? r.GetProperty("result").EnumerateArray().ToDictionary(b => b.GetProperty("id").GetString()!) : [];
        }
        static string Row(Dictionary<string, JsonElement> builds, string id) => builds.TryGetValue(id, out var b)
            ? $"{b.GetProperty("status").GetString()} downloaded:{b.GetProperty("downloaded").GetBoolean()} canDelete:{b.GetProperty("canDelete").GetBoolean()}" : "missing";
        static void Fake(TtsModel m) => FakeTtsModel(m);
        var before = JsonSerializer.Serialize(_settings.Tts);
        var voicesBefore = JsonSerializer.Serialize(_settings.CustomVoices);
        try
        {
            // the builds: none downloaded in the smoke's data folder, Full chosen
            var b = await Builds();
            if (b.Count != 2 || Row(b, "full") != "Not downloaded downloaded:False canDelete:False" || Row(b, "compact") != "Not downloaded downloaded:False canDelete:False"
                || b["full"].GetProperty("name").GetString() != "Full quality · 345 MB" || b["compact"].GetProperty("name").GetString() != "Compact · 143 MB"
                || !b["full"].GetProperty("chosen").GetBoolean() || b["full"].GetProperty("downloading").GetBoolean())
                ok &= Fail($"Voices: kokoro.builds in a fresh data folder: Full [{Row(b, "full")}], Compact [{Row(b, "compact")}]");

            // an int8-only install reads on Compact: Full says so; Compact is deletable, and its confirm warns nothing reads after
            Fake(TtsModels.Compact);
            b = await Builds();
            if (Row(b, "compact") != "Ready · reading downloaded:True canDelete:True" || !b["compact"].GetProperty("inUse").GetBoolean()
                || b["full"].GetProperty("status").GetString() != "Full quality not downloaded — Download for clearer voices"
                || b["compact"].GetProperty("deleteNote").GetString() != " Nothing reads aloud until Full quality is downloaded.")
                ok &= Fail($"Voices: an int8-only install: Full [{Row(b, "full")}], Compact [{Row(b, "compact")}] {(b.TryGetValue("compact", out var c0) ? c0.ToString() : "")}");

            // both downloaded: Full reads and cannot be deleted while chosen; Compact can, only once confirmed, and is gone after
            Fake(TtsModels.Full);
            b = await Builds();
            if (Row(b, "full") != "Ready · reading downloaded:True canDelete:False" || Row(b, "compact") != "Downloaded downloaded:True canDelete:True"
                || b["compact"].GetProperty("deleteNote").GetString() != "")
                ok &= Fail($"Voices: both downloaded: Full [{Row(b, "full")}], Compact [{Row(b, "compact")}]");
            if (await Cmd("kokoro.delete", new { id = "full", confirmed = true }) is var chosenDelete && (Ok(chosenDelete) || !TtsModels.Full.Ready))
                ok &= Fail("Voices: deleting the chosen build answered " + chosenDelete + ", expected ok:false and the files kept");
            if (await Cmd("kokoro.delete", new { id = "compact" }) is var unconfirmed && (Ok(unconfirmed) || !TtsModels.Compact.Ready))
                ok &= Fail("Voices: kokoro.delete without confirmed answered " + unconfirmed + ", expected ok:false and the files kept");
            var deleted = await Cmd("kokoro.delete", new { id = "compact", confirmed = true });
            b = await Builds();
            if (!Ok(deleted) || Directory.Exists(TtsModels.Compact.Folder) || Row(b, "compact") != "Not downloaded downloaded:False canDelete:False")
                ok &= Fail($"Voices: kokoro.delete confirmed answered {deleted}; folder {(Directory.Exists(TtsModels.Compact.Folder) ? "kept" : "gone")}, Compact [{Row(b, "compact")}]");

            // switching the build (both downloaded) mid-reading stops it and reads nothing on its own; Delete moves to the build
            // not chosen (the stub engine and output as the old --ui-smoke's reply button had)
            Fake(TtsModels.Compact);
            var spoken = 0;
            var (player, test) = (_speechPlayer, _speechTest);
            _speechPlayer = new SpeechPlayer((text, voice, speed, ct) => { Interlocked.Increment(ref spoken); return new float[Tts.Rate / 2]; }, () => new Tts.FakeOutput());
            _speechTest = true;
            try
            {
                var button = GlyphButton(SpeakGlyph, "Read aloud");
                _settings.Tts.MaxChars = 100_000;
                Read(button, string.Join(" ", Enumerable.Range(0, 300).Select(i => $"Sentence {i} here.")), VoiceChoice.Find(Tts.Default, _settings.CustomVoices));
                for (var i = 0; i < 50 && Volatile.Read(ref spoken) < 2; i++)
                    await Task.Delay(40);
                var switching = await Cmd("kokoro.use", new { id = "compact" });
                var switchedAt = Volatile.Read(ref spoken);
                await Task.Delay(300);
                b = await Builds();
                if (switchedAt < 2 || _speechPlayer.Speaking || (string)button.Tag != "speak" || Volatile.Read(ref spoken) > switchedAt + 1)
                    ok &= Fail($"Voices: kokoro.use mid-reading ({switchedAt} read before) answered {switching}; still speaking {_speechPlayer.Speaking}, button {button.Tag}, {Volatile.Read(ref spoken) - switchedAt} read after");
                if (TtsModels.Active != TtsModels.Compact || Row(b, "full") != "Downloaded downloaded:True canDelete:True" || Row(b, "compact") != "Ready · reading downloaded:True canDelete:False")
                    ok &= Fail($"Voices: after switching to Compact it reads with {TtsModels.Active.Key}; Full [{Row(b, "full")}], Compact [{Row(b, "compact")}]");
            }
            finally
            {
                StopSpeaking();
                _speechPlayer.Dispose();
                (_speechPlayer, _speechTest) = (player, test);
            }

            // kokoro.use chooses a build and saves it
            if (await Cmd("kokoro.use", new { id = "compact" }) is var use && (!Ok(use) || AppSettings.Load().Tts.Model != "compact" || TtsModels.Chosen != "compact"))
                ok &= Fail($"Voices: kokoro.use compact answered {use}; the file has {AppSettings.Load().Tts.Model}");

            // the library: "brit" finds only the British voices, all of them
            var lib = await Cmd("kokoro.library", new { q = "brit" });
            var found = Ok(lib) ? lib.GetProperty("result").EnumerateArray().ToList() : [];
            if (found.Count == 0 || found.Count != Tts.Voices.Count(v => v.Accent == "British")
                || found.Any(v => v.GetProperty("accent").GetString() != "British" || v.GetProperty("group").GetString() != "English · British")
                || found[0].GetProperty("label").GetString() != VoiceLabel(found[0].GetProperty("id").GetString()!))
                ok &= Fail("Voices: kokoro.library brit answered " + lib);

            // blends: save and list, the refusals, rename and delete (the main voice follows the rename and falls back on delete)
            object Parts(params string[] voices) => voices.Select(v => new { voice = v, weight = 0.5 }).ToArray();
            var saved = await Cmd("blend.save", new { name = "Smoke calm", parts = Parts("af_bella", "af_sky") });
            var list = await Cmd("blend.list");
            var calm = Ok(list) ? list.GetProperty("result").GetProperty("voices").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "Smoke calm") : default;
            if (!Ok(saved) || calm.ValueKind != JsonValueKind.Object || calm.GetProperty("mixText").GetString() != "af_bella 50% + af_sky 50%"
                || string.Join(",", calm.GetProperty("mix").EnumerateArray().Select(p => $"{p.GetProperty("voice").GetString()}={p.GetProperty("weight").GetDouble()}").Order()) != "af_bella=0.5,af_sky=0.5"
                || !AppSettings.Load().CustomVoices.Any(c => c.Name == "Smoke calm"))
                ok &= Fail($"Voices: blend.save answered {saved}; blend.list {list}");
            if (Ok(list) && list.GetProperty("result") is var lr && (lr.GetProperty("defaults").ToString() != """{"name":"","parts":[{"voice":"af_heart","weight":0.5},{"voice":"bm_george","weight":0.5}]}"""
                || lr.GetProperty("limits").GetProperty("minVoices").GetInt32() != 2 || lr.GetProperty("limits").GetProperty("maxVoices").GetInt32() != 4
                || lr.GetProperty("limits").GetProperty("weight").GetProperty("step").GetDouble() != 0.05))
                ok &= Fail("Voices: blend.list's editor defaults and limits: " + lr);
            foreach (var (name, parts, why) in new (string, object, string)[]
                     {
                         ("AF_Heart", Parts("af_bella", "af_sky"), "\"AF_Heart\" is a built-in voice's name: choose another"),
                         ("smoke CALM", Parts("af_bella", "af_sky"), "A custom voice is already called \"smoke CALM\""),
                         ("Smoke one", Parts("af_bella"), "Blend two to four voices, each with some weight"),
                         ("Smoke five", Parts("af_bella", "af_sky", "af_heart", "bm_george", "bm_lewis"), "Blend two to four voices, each with some weight"),
                     })
                if (await Cmd("blend.save", new { name, parts }) is var r && (Ok(r) || Error(r) != why || AppSettings.Load().CustomVoices.Any(c => c.Name == name)))
                    ok &= Fail($"Voices: blend.save \"{name}\" answered {r}, expected ok:false \"{why}\"");
            _settings.Tts.Engine = "kokoro";
            _settings.Tts.Voice = "Smoke calm";
            _settings.Save();
            var renamed = await Cmd("blend.rename", new { from = "Smoke calm", to = "Smoke soft" });
            var names = AppSettings.Load().CustomVoices.Select(c => c.Name).ToList();
            if (!Ok(renamed) || names.Contains("Smoke calm") || !names.Contains("Smoke soft") || AppSettings.Load().Tts.Voice != "Smoke soft")
                ok &= Fail($"Voices: blend.rename answered {renamed}; saved [{string.Join(", ", names)}], voice {AppSettings.Load().Tts.Voice}");
            if (await Cmd("blend.delete", new { name = "Smoke soft" }) is var keep && (Ok(keep) || !AppSettings.Load().CustomVoices.Any(c => c.Name == "Smoke soft")))
                ok &= Fail("Voices: blend.delete without confirmed answered " + keep + ", expected ok:false and the voice kept");
            var gone = await Cmd("blend.delete", new { name = "Smoke soft", confirmed = true });
            if (!Ok(gone) || AppSettings.Load().CustomVoices.Any(c => c.Name == "Smoke soft") || AppSettings.Load().Tts.Voice != Tts.Default)
                ok &= Fail($"Voices: blend.delete confirmed answered {gone}; the main voice is {AppSettings.Load().Tts.Voice}, expected {Tts.Default}");
        }
        finally
        {
            _readingBridge = wasReading;
            foreach (var model in TtsModels.All)
                if (Directory.Exists(model.Folder))
                    Directory.Delete(model.Folder, recursive: true);
            _settings.Tts = JsonSerializer.Deserialize<TtsSettings>(before)!;
            _settings.CustomVoices = JsonSerializer.Deserialize<List<CustomVoice>>(voicesBefore)!;
            _settings.Save();
            TtsModels.Chosen = _settings.Tts.Model;
            RefreshVoiceStatus();
            FillVoicePickers();
        }
        return ok;
    }

    // The Voices sub-tab's Chatterbox half (MainWindow.TtsChatterboxBridge.cs): the cb.* commands through a TtsBridge of their own,
    // with the _cb* stubs (no engine, microphone or speaker) and WAVs written to the smoke's data folder; Chatterbox not installed.
    private async Task<bool> TtsChatterboxSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        var posted = new List<string>();
        var bridge = new TtsBridge(posted.Add);
        var wasReading = _readingBridge;
        RegisterTtsSettings(bridge); // reading.set and the reading.changed lists
        RegisterTtsVoices(bridge);
        var id = 0;
        async Task<JsonElement> Cmd(string cmd, object? args = null)
        {
            var mine = ++id;
            await bridge.Receive(JsonSerializer.Serialize(new { id = mine, cmd, args }));
            return posted.Select(p => JsonDocument.Parse(p).RootElement)
                .LastOrDefault(r => r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == mine);
        }
        static bool Ok(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        static string Error(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
        static float[] Tone(double seconds, float amp, int rate) => Enumerable.Range(0, (int)(seconds * rate)).Select(i => amp * MathF.Sin(i * 0.07f)).ToArray();
        static void Wav(string path, double seconds, float amp = 0.3f)
        {
            var stereo = Tone(seconds, amp, 44100).SelectMany(x => new[] { x, x }).ToArray();
            using var writer = new NAudio.Wave.WaveFileWriter(path, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
            writer.WriteSamples(stereo, 0, stereo.Length);
        }
        async Task<JsonElement> FromFile(string path)
        {
            _cbPickFile = path;
            return await Cmd("cb.clipFromFile");
        }
        var (synth, kokoro, mic, output, test) = (_cbSynth, _cbKokoro, _cbMic, _cbOutput, _cbTest);
        var before = JsonSerializer.Serialize(_settings.Tts);
        var cbBefore = _settings.ChatterboxVoices.ToList();
        var dir = AppSettings.DataRoot;
        string good = Path.Combine(dir, "smoke-cb-voice.wav"), shortWav = Path.Combine(dir, "smoke-cb-short.wav"), fifteen = Path.Combine(dir, "smoke-cb-15.wav"), junk = Path.Combine(dir, "smoke-cb-junk.wav"),
            silent = Path.Combine(dir, "smoke-cb-silent.wav");
        var said = new List<string>();
        _cbSynth = (text, voice, ct) => { lock (said) said.Add($"{voice.Name}|{text}"); return new float[Chatterbox.Rate / 2]; };
        // the last reading.changed pushed (pushes queued so far go out first): its main-voice list and the workers' list
        async Task<(List<JsonElement> Voices, List<JsonElement> Workers)> Lists()
        {
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var last = posted.Where(p => p.Contains("\"reading.changed\"")).Select(p => JsonDocument.Parse(p).RootElement.GetProperty("data")).LastOrDefault();
            return last.ValueKind != JsonValueKind.Object ? ([], [])
                : (last.GetProperty("voices").EnumerateArray().ToList(), last.GetProperty("workerChoices").EnumerateArray().ToList());
        }
        // in both lists, as "<name> (Chatterbox)"
        async Task<bool> Listed(string voiceId)
        {
            var (main, workers) = await Lists();
            return new[] { main, workers }.All(l => l.Any(v => v.GetProperty("id").GetString() == voiceId && v.GetProperty("name").GetString()!.EndsWith("(Chatterbox)")));
        }
        _cbKokoro = (text, voice, speed, ct) => Tone(text.Length * 0.07, 0.3f, Tts.Rate);
        _cbMic = feed => { feed(Tone(6, 0.3f, Speech.Rate)); return new CancellationTokenSource(); };
        _cbOutput = () => new Tts.FakeOutput();
        try
        {
            // not installed: the old row's exact status; uninstall needs confirming; ▶ says why it can't play
            var state = await Cmd("cb.state");
            var notInstalled = $"Not installed · {ChatterboxRuntime.DownloadBytes / (double)(1L << 30):0.0} GB download";
            if (!Ok(state) || state.GetProperty("result") is var s && (s.GetProperty("installed").GetBoolean() || s.GetProperty("installing").GetBoolean()
                || s.GetProperty("status").GetString() != notInstalled || s.GetProperty("size").GetInt64() != ChatterboxRuntime.InstallBytes))
                ok &= Fail($"Chatterbox: cb.state answered {state}, expected not installed, \"{notInstalled}\"");
            if (await Cmd("cb.uninstall") is var unconfirmed && (Ok(unconfirmed) || !Error(unconfirmed).Contains("confirmed")))
                ok &= Fail("Chatterbox: cb.uninstall without confirmed answered " + unconfirmed);
            _callNow = CallState.Listening; // Ruling 12: no previews or recording over a call
            try
            {
                foreach (var (cmd, args) in new (string, object)[] { ("cb.play", new { name = "Default" }), ("cb.previewDraft", new { clipId = "x" }), ("cb.playSelection", new { clipId = "x" }), ("cb.recordStart", new { }) })
                    if (await Cmd(cmd, args) is var inCall && (Ok(inCall) || Error(inCall) != "End the call first"))
                        ok &= Fail($"Chatterbox: {cmd} during a call answered {inCall}, expected ok:false \"End the call first\"");
            }
            finally { _callNow = CallState.Idle; }
            if (await Cmd("cb.play", new { name = "Default" }) is var play && (Ok(play) || Error(play) != "Chatterbox is not installed"))
                ok &= Fail("Chatterbox: cb.play while not installed answered " + play);

            // the clips: under 5 s and unreadable refused with the old texts; 8 s gives its waveform, status and limits
            Directory.CreateDirectory(dir);
            Wav(good, 8);
            Wav(shortWav, 3);
            File.WriteAllText(junk, "not audio");
            if (await FromFile(shortWav) is var tooShort && (Ok(tooShort) || Error(tooShort) != "The recording is 3.0 s: a voice needs at least 5 s"))
                ok &= Fail("Chatterbox: a 3 s file answered " + tooShort);
            if (await FromFile(junk) is var unreadable && (Ok(unreadable) || !Error(unreadable).StartsWith("Couldn't read smoke-cb-junk.wav: ")))
                ok &= Fail("Chatterbox: an unreadable file answered " + unreadable);
            // a near-silent selection opens but is refused on save, nothing saved
            Wav(silent, 8, 0.0005f);
            var quietClip = await FromFile(silent);
            var cbCount = _settings.ChatterboxVoices.Count;
            var quiet = Ok(quietClip) ? await Cmd("cb.save", new { clipId = quietClip.GetProperty("result").GetProperty("clipId").GetString(), start = 0, length = 8, name = "Smoke quiet" }) : default;
            if (!Ok(quietClip) || Ok(quiet) || !Error(quiet).Contains("silent") || _settings.ChatterboxVoices.Count != cbCount)
                ok &= Fail($"Chatterbox: a near-silent file answered {quietClip}, then its save {quiet}; expected the save refused as silent");
            var clip = await FromFile(good);
            var c = Ok(clip) ? clip.GetProperty("result") : default;
            if (!Ok(clip) || c.GetProperty("peaks").GetArrayLength() != 200 || c.GetProperty("status").GetString() != "8.0 s of audio: choose up to 20 s where only this voice speaks"
                || c.GetProperty("suggestedName").GetString() != "smoke-cb-voice" || Math.Abs(c.GetProperty("seconds").GetDouble() - 8) > 0.01
                || Math.Abs(c.GetProperty("startMax").GetDouble() - 3) > 0.01 || Math.Abs(c.GetProperty("lengthMax").GetDouble() - 8) > 0.01 || Math.Abs(c.GetProperty("lengthDefault").GetDouble() - 8) > 0.01)
                ok &= Fail("Chatterbox: an 8 s file answered " + clip);
            var clipId = Ok(clip) ? c.GetProperty("clipId").GetString() : "none";

            // save: a built-in's name, then a 3 s selection, are refused; a good one is listed and its clip is a 24 kHz mono WAV
            if (await Cmd("cb.save", new { clipId, start = 0, length = 8, name = "AF_Heart" }) is var builtIn && (Ok(builtIn) || Error(builtIn) != "A voice is already called \"AF_Heart\""))
                ok &= Fail("Chatterbox: cb.save as AF_Heart answered " + builtIn);
            if (await Cmd("cb.save", new { clipId, start = 0, length = 3, name = "Smoke voice" }) is var shortSel && (Ok(shortSel) || Error(shortSel) != "The selection is 3.0 s: a voice needs at least 5 s"))
                ok &= Fail("Chatterbox: a 3 s selection answered " + shortSel);
            var saved = await Cmd("cb.save", new { clipId, start = 0, length = 8, name = "Smoke voice", temp = 0.6, fallback = "bm_george" });
            var voice = _settings.ChatterboxVoices.FirstOrDefault(v => v.Name == "Smoke voice");
            var listed = Ok(await Cmd("cb.voices") is var vs ? vs : default) ? vs.GetProperty("result").EnumerateArray().ToList() : [];
            if (!Ok(saved) || voice is null || listed.Count < 2 || listed[0].GetProperty("name").GetString() != "Default" || !listed[0].GetProperty("builtIn").GetBoolean()
                || !listed.Any(v => v.GetProperty("name").GetString() == "Smoke voice" && Math.Abs(v.GetProperty("temp").GetDouble() - 0.6) < 1e-6 && v.GetProperty("fallback").GetString() == "bm_george"
                    && v.GetProperty("detail").GetString() == $"temperature 0.60 · stand-in {VoiceLabel("bm_george")}")
                || AppSettings.Load().ChatterboxVoices.All(v => v.Name != "Smoke voice"))
                ok &= Fail($"Chatterbox: cb.save answered {saved}; cb.voices {vs}");
            else
                using (var reader = new NAudio.Wave.WaveFileReader(ChatterboxRuntime.ClipPath(voice)))
                    if (reader.WaveFormat.SampleRate != 24000 || reader.WaveFormat.Channels != 1 || reader.TotalTime.TotalSeconds is < 5 or > 20
                        || !Path.GetDirectoryName(ChatterboxRuntime.ClipPath(voice))!.Equals(ChatterboxRuntime.VoicesFolder, StringComparison.OrdinalIgnoreCase))
                        ok &= Fail($"Chatterbox: the clip is {reader.WaveFormat} for {reader.TotalTime.TotalSeconds:0.0} s");
            if (await Cmd("cb.save", new { clipId, start = 0, length = 8, name = "Smoke again" }) is var dropped && (Ok(dropped) || Error(dropped) != "Choose a recording first"))
                ok &= Fail("Chatterbox: saving dropped the draft, yet a second save answered " + dropped);

            // the reading.changed lists: Chatterbox lists only cb: voices as the main voice, Kokoro none; both list the voices
            // marked (Chatterbox) for the workers
            static bool OnlyCb(List<JsonElement> main, bool cb) => main.Count > 0 && main.All(v => v.GetProperty("id").GetString()!.StartsWith("cb:") == cb);
            var toCb = await Cmd("reading.set", new { field = "engine", value = "chatterbox" });
            if (!Ok(toCb) || !OnlyCb((await Lists()).Voices, true) || !_settings.Tts.Voice.StartsWith("cb:") || AppSettings.Load().Tts.Engine != "chatterbox")
                ok &= Fail($"Chatterbox: reading.set engine chatterbox answered {toCb}; voice {_settings.Tts.Voice}, the main list only cb: {OnlyCb((await Lists()).Voices, true)}");
            if (!await Listed("cb:Smoke voice") || !await Listed("cb:Default"))
                ok &= Fail("Chatterbox: the voices pushed in reading.changed do not list cb:Smoke voice and cb:Default as \"(Chatterbox)\" in both lists");
            var toKokoro = await Cmd("reading.set", new { field = "engine", value = "kokoro" });
            if (!Ok(toKokoro) || !OnlyCb((await Lists()).Voices, false) || _settings.Tts.Engine != "kokoro")
                ok &= Fail($"Chatterbox: reading.set engine kokoro answered {toKokoro}; the main list still has Chatterbox voices");
            if (JsonSerializer.Deserialize<TtsSettings>("{\"Voice\":\"cb:Narrator\"}")!.Engine != "chatterbox" || JsonSerializer.Deserialize<TtsSettings>("{\"Voice\":\"bm_george\"}")!.Engine != "kokoro")
                ok &= Fail("Chatterbox: a saved voice without Engine does not give its engine");

            // a blend may not take a Chatterbox voice's name; play (as if installed) reads with the voice
            if (await Cmd("blend.save", new { name = "smoke VOICE", parts = new[] { new { voice = "af_bella", weight = 0.5 }, new { voice = "af_sky", weight = 0.5 } } }) is var taken
                && (Ok(taken) || Error(taken) != "A Chatterbox voice is already called \"smoke VOICE\"" || _settings.CustomVoices.Any(v => v.Name == "smoke VOICE")))
                ok &= Fail("Chatterbox: a blend named after a Chatterbox voice answered " + taken);
            _cbTest = true;
            var played = await Cmd("cb.play", new { name = "Smoke voice" });
            const string hello = "Smoke voice|Hello, I'm Smoke voice."; // read a sentence at a time
            bool Said() { lock (said) return said.Contains(hello); }
            for (var i = 0; i < 50 && !Said(); i++)
                await Task.Delay(40);
            _cbTest = false;
            if (!Ok(played) || !Said())
                ok &= Fail($"Chatterbox: cb.play answered {played}; read [{string.Join(" / ", said)}], expected \"{hello}\"");

            // the other sources: editing a saved voice's clip, a Kokoro voice, the microphone (cb.level while recording)
            if (await Cmd("cb.clipFromEdit", new { name = "Smoke voice" }) is var edit && (!Ok(edit) || edit.GetProperty("result").GetProperty("suggestedName").GetString() != "Smoke voice"))
                ok &= Fail("Chatterbox: cb.clipFromEdit answered " + edit);
            if (await Cmd("cb.clipFromVoice", new { kokoroVoice = "bm_george" }) is var copy && (!Ok(copy) || copy.GetProperty("result").GetProperty("suggestedName").GetString() != "George copy"))
                ok &= Fail("Chatterbox: cb.clipFromVoice answered " + copy);
            var start = await Cmd("cb.recordStart");
            await Task.Delay(100);
            var recorded = await Cmd("cb.recordStop");
            if (!Ok(start) || !Ok(recorded) || recorded.GetProperty("result") is var rc && (rc.GetProperty("suggestedName").GetString() != "My voice" || Math.Abs(rc.GetProperty("seconds").GetDouble() - 6) > 0.05)
                || !posted.Any(p => p.Contains("\"event\":\"cb.level\"")))
                ok &= Fail($"Chatterbox: recording answered {start} then {recorded}");
            _cbTest = true; // ▶ Preview as if installed: it writes voices\preview.wav
            if (Ok(recorded) && await Cmd("cb.previewDraft", new { clipId = recorded.GetProperty("result").GetProperty("clipId").GetString(), start = 0, length = 6 }) is var preview
                && (!Ok(preview) || !File.Exists(Path.Combine(ChatterboxRuntime.VoicesFolder, "preview.wav"))))
                ok &= Fail("Chatterbox: cb.previewDraft answered " + preview);
            _cbTest = false;

            // rename (the main voice follows), delete (confirmed only; the clip goes and the main voice falls back)
            var role = _cards.FirstOrDefault(k => !k.Hidden)?.Role ?? "planner";
            _settings.Tts.Engine = "chatterbox";
            _settings.Tts.Voice = "cb:Smoke voice";
            _settings.Tts.WorkerVoices[role] = "cb:Smoke voice";
            _settings.Save();
            if (await Cmd("cb.rename", new { from = "Smoke voice", to = "default" }) is var ontoDefault && Ok(ontoDefault))
                ok &= Fail("Chatterbox: cb.rename onto Default answered " + ontoDefault);
            var renamed = await Cmd("cb.rename", new { from = "Smoke voice", to = "Smoke renamed" });
            if (!Ok(renamed) || AppSettings.Load().Tts.Voice != "cb:Smoke renamed" || AppSettings.Load().ChatterboxVoices.All(v => v.Name != "Smoke renamed"))
                ok &= Fail($"Chatterbox: cb.rename answered {renamed}; the main voice is {AppSettings.Load().Tts.Voice}");
            if (AppSettings.Load().Tts.WorkerVoices.GetValueOrDefault(role) != "cb:Smoke renamed" || await Listed("cb:Smoke voice") || !await Listed("cb:Smoke renamed"))
                ok &= Fail($"Chatterbox: after cb.rename the worker's voice is {AppSettings.Load().Tts.WorkerVoices.GetValueOrDefault(role)}, or the lists pushed did not follow");
            if (await Cmd("cb.delete", new { name = "Smoke renamed" }) is var keep && (Ok(keep) || AppSettings.Load().ChatterboxVoices.All(v => v.Name != "Smoke renamed")))
                ok &= Fail("Chatterbox: cb.delete without confirmed answered " + keep);
            var clipFile = voice is null ? "" : ChatterboxRuntime.ClipPath(voice);
            var gone = await Cmd("cb.delete", new { name = "Smoke renamed", confirmed = true });
            if (!Ok(gone) || File.Exists(clipFile) || AppSettings.Load().ChatterboxVoices.Any(v => v.Name == "Smoke renamed") || AppSettings.Load().Tts.Voice != VoiceChoice.ChatterboxDefault)
                ok &= Fail($"Chatterbox: cb.delete confirmed answered {gone}; clip {(File.Exists(clipFile) ? "kept" : "gone")}, the main voice is {AppSettings.Load().Tts.Voice}");
            if (AppSettings.Load().Tts.WorkerVoices.ContainsKey(role) || await Listed("cb:Smoke renamed"))
                ok &= Fail($"Chatterbox: after cb.delete the worker still reads with {AppSettings.Load().Tts.WorkerVoices.GetValueOrDefault(role)}, or the lists pushed still have it");

            // a ~15 s file: the editor's default length (10) and its largest (15) differ; a second clip replaces the first (one draft)
            Wav(fifteen, 15);
            var first = await FromFile(fifteen);
            var f15 = Ok(first) ? first.GetProperty("result") : default;
            if (!Ok(first) || Math.Abs(f15.GetProperty("lengthMax").GetDouble() - 15) > 0.01 || Math.Abs(f15.GetProperty("lengthDefault").GetDouble() - 10) > 0.01)
                ok &= Fail("Chatterbox: a 15 s file answered " + first);
            var firstId = Ok(first) ? f15.GetProperty("clipId").GetString() : "none";
            var second = await FromFile(good);
            if (!Ok(second) || await Cmd("cb.save", new { clipId = firstId, start = 0, length = 8, name = "Smoke stale" }) is var stale && (Ok(stale) || Error(stale) != "Choose a recording first"))
                ok &= Fail("Chatterbox: a second clipFromFile left the first draft usable");

            // one file picker at a time: with one open (the flag), a second request is refused instead of opening another
            _cbPicking = true;
            if (await FromFile(good) is var picking && (Ok(picking) || Error(picking) != "A file picker is already open"))
                ok &= Fail("Chatterbox: clipFromFile with a picker open answered " + picking);
            _cbPicking = false;

            // saving over an edited voice: the old clip file goes and the main voice follows the new name
            var origin = await FromFile(good);
            await Cmd("cb.save", new { clipId = Ok(origin) ? origin.GetProperty("result").GetProperty("clipId").GetString() : "none", start = 0, length = 8, name = "Edit A" });
            var editA = _settings.ChatterboxVoices.FirstOrDefault(v => v.Name == "Edit A");
            var oldClip = editA is null ? "" : ChatterboxRuntime.ClipPath(editA);
            _settings.Tts.Engine = "chatterbox";
            _settings.Tts.Voice = "cb:Edit A";
            _settings.Save();
            var editClip = await Cmd("cb.clipFromEdit", new { name = "Edit A" });
            var editSaved = Ok(editClip) ? await Cmd("cb.save", new { clipId = editClip.GetProperty("result").GetProperty("clipId").GetString(), start = 0, length = 8, name = "Edit B", editing = "Edit A" }) : default;
            if (editA is null || !Ok(editSaved) || File.Exists(oldClip) || AppSettings.Load().ChatterboxVoices.Any(v => v.Name == "Edit A")
                || AppSettings.Load().ChatterboxVoices.All(v => v.Name != "Edit B") || AppSettings.Load().Tts.Voice != "cb:Edit B")
                ok &= Fail($"Chatterbox: saving an edit answered {editSaved}; the old clip {(File.Exists(oldClip) ? "is still there" : "is gone")}, the main voice is {AppSettings.Load().Tts.Voice}");

            // the 20 s auto-stop: a microphone that feeds 21 s stops itself and pushes the clip; Stop then has nothing to stop
            _cbMic = feed => { feed(Tone(21, 0.3f, Speech.Rate)); return new CancellationTokenSource(); };
            posted.Clear();
            var auto = await Cmd("cb.recordStart");
            await Task.Delay(300);
            var late = await Cmd("cb.recordStop");
            if (!Ok(auto) || !posted.Any(p => p.Contains("\"event\":\"cb.recorded\"")) || Ok(late) || Error(late) != "Not recording")
                ok &= Fail($"Chatterbox: a 21 s recording answered {auto}, then Stop {late}; cb.recorded pushed: {posted.Any(p => p.Contains("\"event\":\"cb.recorded\""))}");

            // an uninstall in progress (blocked stub): a second uninstall and an install are refused, cb.state says removing
            using var release = new ManualResetEventSlim();
            _cbUninstall = () => release.Wait(10000);
            var removal = Cmd("cb.uninstall", new { confirmed = true });
            var again = await Cmd("cb.uninstall", new { confirmed = true });
            var install = await Cmd("cb.install");
            await Cmd("cb.cancel"); // (were the install not refused, it must not download for real)
            var during = await Cmd("cb.state");
            var removing = Ok(during) && during.GetProperty("result").GetProperty("removing").GetBoolean();
            release.Set();
            var removed = await removal;
            var after = await Cmd("cb.state");
            if (Ok(again) || Error(again) != "Chatterbox is being removed" || Ok(install) || Error(install) != "Chatterbox is being removed" || !removing
                || !Ok(removed) || !Ok(after) || after.GetProperty("result").GetProperty("removing").GetBoolean())
                ok &= Fail($"Chatterbox: during an uninstall, uninstall answered {again}, install {install}, removing {removing}; after: {removed}, {after}");

            // the tab closing frees the drafts
            var draft = await FromFile(good);
            var draftId = Ok(draft) ? draft.GetProperty("result").GetProperty("clipId").GetString() : "none";
            CloseTts();
            if (await Cmd("cb.save", new { clipId = draftId, start = 0, length = 8, name = "Smoke closed" }) is var closed && (Ok(closed) || Error(closed) != "Choose a recording first"))
                ok &= Fail("Chatterbox: after the tab closed, a draft was still there: " + closed);
        }
        finally
        {
            _readingBridge = wasReading;
            DropChatterboxDrafts();
            StopSpeaking();
            (_cbSynth, _cbKokoro, _cbMic, _cbOutput, _cbTest, _cbPickFile, _cbUninstall, _cbPicking) = (synth, kokoro, mic, output, test, null, null, false);
            _settings.Tts = JsonSerializer.Deserialize<TtsSettings>(before)!;
            _settings.ChatterboxVoices = cbBefore;
            _settings.Save();
            foreach (var f in new[] { good, shortWav, fifteen, junk, silent })
                File.Delete(f);
            if (Directory.Exists(ChatterboxRuntime.Folder))
                Directory.Delete(ChatterboxRuntime.Folder, recursive: true);
            FillVoicePickers();
        }
        return ok;
    }

    // The Text to Speech tab (MainWindow.TtsPage.cs): a WPF page in TtsView with no WebView2, one page however often it opens,
    // closed by +Images, and it takes over the old Settings Voice page (dictation's mic opens it on its Dictation sub-tab).
    private async Task<bool> TtsPageSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        Button Row(string tag) => (Button)SidebarList.Children.OfType<FrameworkElement>().First(r => r.Tag as string == tag);
        SmokeClick(Row("+Text to Speech"));
        if (TtsView.Visibility != Visibility.Visible)
            return Fail("Text to Speech: TtsView is not shown");
        if (SmokeFind<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>(TtsView, _ => true) is not null)
            return Fail("Text to Speech: no WebView2CompositionControl under TtsView after OpenTts");
        if (_ttsTab != "studio" || _ttsPanels["studio"].Visibility != Visibility.Visible)
            return Fail($"Text to Speech: opened on {_ttsTab}, expected the Studio sub-tab shown");
        if (SettingsTabs.Children.OfType<RadioButton>().Any(b => b.Tag as string == "Voice"))
            return Fail("the Settings window still has a Voice tab");
        var page = TtsView.Children.Count == 1 ? TtsView.Children[0] : null;
        ShowView(chat: true);
        if (!SpeechModels.Ready) // the smoke's own data folder: nothing downloaded
        {
            Mic_Click(ChatMic, new RoutedEventArgs());
            if (Dictating || ToastsOf("Download the speech model in Text to Speech").Count == 0 || TtsView.Visibility != Visibility.Visible)
                return Fail("dictation without the model: no toast, or Text to Speech not shown");
            if (_ttsTab != "dictation" || _ttsPanels["dictation"].Visibility != Visibility.Visible || _ttsPanels["studio"].Visibility == Visibility.Visible)
                return Fail("Text to Speech: the mic opened " + _ttsTab + ", not the Dictation sub-tab");
        }
        SmokeClick(Row("+Images"));
        await Task.Delay(300); // Reveal's fade
        if (TtsView.Visibility != Visibility.Collapsed)
            ok &= Fail($"Text to Speech: +Images should close the tab (TtsView {TtsView.Visibility})");
        for (var i = 0; i < 20; i++) // sidebar, then Images, then back: still the one page
        {
            SmokeClick(Row("+Text to Speech"));
            SmokeClick(Row("+Images"));
        }
        OpenTts();
        if (TtsView.Children.Count != 1 || !ReferenceEquals(TtsView.Children[0], page) || SmokeFind<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>(TtsView, _ => true) is not null)
            ok &= Fail($"Text to Speech: 20 opens left {TtsView.Children.Count} children (the first page kept: {TtsView.Children.Count == 1 && ReferenceEquals(TtsView.Children[0], page)})");
        ok &= await TtsReadingPageSmoke(Fail);
        ok &= await TtsVoicesPageSmoke(Fail);
        ok &= await TtsChatterboxPageSmoke(Fail);
        ok &= await TtsStudioPageSmoke(Fail);

        // every sub-tab visited: still no WebView2 of either kind under TtsView. (The app keeps no hook on CoreWebView2Environment
        // creation, so that the tab made no environment is not checked beyond this.)
        OpenTts();
        foreach (var tab in new[] { "studio", "voices", "reading", "dictation" })
        {
            ShowTtsTab(tab);
            TtsView.UpdateLayout();
        }
        if (SmokeFind<FrameworkElement>(TtsView, e => e is Microsoft.Web.WebView2.Wpf.WebView2 or Microsoft.Web.WebView2.Wpf.WebView2CompositionControl) is { } web)
            ok &= Fail($"Text to Speech: a {web.GetType().Name} under TtsView after visiting every sub-tab");

        // the Studio is one column under 1100 wide (the Voice card and Recent below), two above
        ShowTtsTab("studio");
        var aside = SmokeFind<StackPanel>(_ttsPanels["studio"], s => s.Tag as string == "StAside")!;
        var widthWas = Width;
        var layouts = new List<string>();
        foreach (var w in new[] { 1000.0, 1700.0 })
        {
            Width = w;
            UpdateLayout();
            layouts.Add($"{((FrameworkElement)aside.Parent).ActualWidth:0}:{Grid.GetColumn(aside)}/{Grid.GetRow(aside)}");
        }
        Width = widthWas;
        UpdateLayout();
        if (layouts is not [var narrow, var wide] || !narrow.EndsWith(":0/1") || !wide.EndsWith(":1/0") || double.Parse(narrow.Split(':')[0]) >= 1100 || double.Parse(wide.Split(':')[0]) < 1100)
            ok &= Fail($"Studio page: the aside at widths:column/row [{string.Join(", ", layouts)}], expected one column (0/1) under 1100 and two (1/0) above");

        // AO_TTS_SHOTS=<folder> (opt-in): each sub-tab's picture at a 1440x900 window, in the default theme and on Parchment
        if (Environment.GetEnvironmentVariable("AO_TTS_SHOTS") is { Length: > 0 } shots)
            await TtsShots(shots);
        return ok;
    }

    private async Task TtsShots(string folder)
    {
        var (widthWas, heightWas, themeWas) = (Width, Height, _settings.Theme);
        (Width, Height) = (1440, 900);
        var cbView = SmokeFind<ToggleButton>(_ttsPanels["voices"], b => AutomationProperties.GetName(b) == "Chatterbox settings")!;
        var kView = SmokeFind<ToggleButton>(_ttsPanels["voices"], b => AutomationProperties.GetName(b) == "Kokoro settings")!;
        try
        {
            _stText.Text = "The quick brown fox jumps over the lazy dog. It lands softly and trots away.";
            _studioKokoro = (_, _, _, _) => Enumerable.Range(0, Tts.Rate / 5).Select(i => (float)(0.3 * Math.Sin(i * 0.06))).ToArray();
            _studioOutput = () => new Tts.FakeOutput();
            OpenTts("studio");
            await StInit(); // the saved (Kokoro) voice, as the Studio smoke left a Chatterbox one shown
            SmokeClick(_stSpeak); // content shown: the take's waveform and status
            for (var i = 0; i < 100 && (_stRunning || !_stHasTake); i++)
                await Task.Delay(100);
            foreach (var suffix in new[] { "", "-parchment" })
            {
                if (suffix != "")
                {
                    _settings.Theme = "Parchment";
                    ApplyTheme();
                }
                foreach (var (name, tab, cb) in new[] { ("studio", "studio", false), ("voices-kokoro", "voices", false), ("voices-chatterbox", "voices", true), ("reading", "reading", false), ("dictation", "dictation", false) })
                {
                    ShowTtsTab(tab);
                    SmokeClick(cb ? cbView : kView);
                    await Task.Delay(700); // the sub-tab's load and Reveal's fade
                    SmokeFind<ScrollViewer>(TtsView, s => s.Tag as string == "TtsPage")?.ScrollToTop();
                    UpdateLayout();
                    SavePicture(TtsView, Path.Combine(folder, name + suffix + ".png"));
                }
            }
        }
        finally
        {
            StudioStop();
            (_studioKokoro, _studioOutput) = (null, null);
            _settings.Theme = themeWas;
            ApplyTheme();
            (Width, Height) = (widthWas, heightWas);
            SmokeClick(kView);
        }
    }

    // The Studio panel on the WPF page, with the stand-in Kokoro and output: Speak reads along (the highlighted sentence moves) and
    // draws the take's waveform, Export (default name) writes a file that Recent exports lists, the name a/b shows NameError's text
    // in the error colour and writes nothing, Export is disabled while a speak runs, and Ctrl+Enter in the text speaks even with a
    // code project ready to start.
    private async Task<bool> TtsStudioPageSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 100 && !done(); i++)
                await Task.Delay(100);
            return done();
        }
        string[] Mp3s() => Directory.Exists(StudioFolder) ? Directory.GetFiles(StudioFolder, "*.mp3") : [];
        int Bars() => _stWave.Children.OfType<Border>().Count(b => b.Height > 42 * 0.2);
        // Ctrl+Enter in the text box, raised through the window's preview handler as the other smokes send keys. A raised KeyEventArgs
        // carries no modifiers, so Ctrl is held in this thread's key state (GetKeyState, which Keyboard.Modifiers reads) meanwhile.
        bool CtrlEnter()
        {
            var keys = new byte[256];
            GetKeyboardState(keys);
            var held = (byte[])keys.Clone();
            held[0x11] = held[0xA2] = 0x80; // VK_CONTROL, VK_LCONTROL
            SetKeyboardState(held);
            try
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
                    return false;
                _stText.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                return true;
            }
            finally { SetKeyboardState(keys); }
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] keys);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetKeyboardState(byte[] keys);
        var tone = Enumerable.Range(0, Tts.Rate / 5).Select(i => (float)(0.3 * Math.Sin(i * 2 * Math.PI * 440 / Tts.Rate))).ToArray();
        _studioKokoro = (_, _, _, _) => tone;
        _studioOutput = () => new Tts.FakeOutput();
        var codeStart = CodeStartButton.IsEnabled;
        try
        {
            OpenTts("studio"); // the Chatterbox page smoke closed the tab
            if (!await Until(() => _stVoice.Items.Count > 0))
                return Fail("Studio page: no voices listed in 10 s");

            // Speak 3 sentences: the status reaches "Ready:", the highlight moves over the sentences, and the waveform has bars.
            // FakeOutput plays about 20x real time, so the status and the sentences' marks are recorded as they change.
            var said = new List<string>();
            var nows = new HashSet<int>();
            var textProp = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
            var tagProp = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(FrameworkContentElement.TagProperty, typeof(System.Windows.Documents.Run));
            EventHandler onStatus = (_, _) => said.Add(_stStatus.Text);
            textProp.AddValueChanged(_stStatus, onStatus);
            _stText.Text = "One fish swims. Two birds fly. Three cats nap.";
            SmokeClick(_stSpeak);
            var runs = _stReader.Inlines.OfType<System.Windows.Documents.Run>().ToList(); // made by the click, before the take is
            EventHandler onTag = (s, _) => { if (s is System.Windows.Documents.Run { Tag: "now" } r) nows.Add(runs.IndexOf(r)); };
            foreach (var r in runs)
                tagProp.AddValueChanged(r, onTag);
            try
            {
                if (!await Until(() => said.Any(s => s.StartsWith("Ready:")) && nows.Count >= 2 && Bars() >= 10))
                    ok &= Fail($"Studio page: Speak said [{string.Join(" | ", said)}], highlighted sentences [{string.Join(",", nows)}] of {runs.Count}, drew {Bars()} bars; expected a Ready: status, the highlight on 2 or more sentences and at least 10 waveform bars");
            }
            finally
            {
                textProp.RemoveValueChanged(_stStatus, onStatus);
                foreach (var r in runs)
                    tagProp.RemoveValueChanged(r, onTag);
            }
            await Until(() => !_stRunning);

            // Export with the default name: a new file, listed under Recent exports
            var before = Mp3s();
            string? made = null;
            string Recent() => string.Join(", ", _stHist.Children.OfType<Border>().Select(b => SmokeFind<TextBlock>(b, t => t.Text.EndsWith(".mp3"))?.Text));
            SmokeClick(_stExport);
            if (!await Until(() => (made = Mp3s().Except(before).FirstOrDefault()) is not null && Recent().Contains(Path.GetFileName(made))))
                ok &= Fail($"Studio page: Export made {made ?? "no file"}; Recent exports shows [{Recent()}]");
            await Until(() => !_stExporting);

            // The name a/b: the error line shows NameError's text in the error colour, and Export writes nothing
            var nameError = TtsStudio.NameError("a/b")!;
            _stName.Text = "a/b";
            if (!await Until(() => _stNameErr.Text == nameError) || _stNameErr.Visibility != Visibility.Visible || _stNameErr.Foreground is not SolidColorBrush red || red.Color != ((SolidColorBrush)TtsRed).Color)
                ok &= Fail($"Studio page: the name a/b shows \"{_stNameErr.Text}\" ({_stNameErr.Visibility}, {_stNameErr.Foreground}), expected \"{nameError}\" in the error colour");
            var files = Mp3s().Length;
            SmokeClick(_stExport);
            if (!await Until(() => _stExpMsg.Text == nameError) || Mp3s().Length != files)
                ok &= Fail($"Studio page: Export with the name a/b showed \"{_stExpMsg.Text}\" and left {Mp3s().Length - files} new files, expected \"{nameError}\" and none");
            await Until(() => !_stExporting);
            _stName.Text = "";
            if (!await Until(() => _stName.Text is not ("" or "a/b")))
                ok &= Fail($"Studio page: clearing the name left \"{_stName.Text}\", expected the default name back");

            // While a speak runs (a Kokoro that waits until stopped), Export is disabled and Speak shows Stop; Stop ends it
            var entered = new ManualResetEventSlim();
            _studioKokoro = (_, _, _, ct) => { entered.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            _stText.Text = "Wait for it.";
            SmokeClick(_stSpeak);
            if (!await Until(() => entered.IsSet && _stSpeakLbl.Text == "Stop") || _stExport.IsEnabled || AutomationProperties.GetName(_stSpeak) != "Stop")
                ok &= Fail($"Studio page: while speaking the panel showed \"{_stSpeakLbl.Text}\" (named \"{AutomationProperties.GetName(_stSpeak)}\") with Export enabled {_stExport.IsEnabled} (engine entered {entered.IsSet}), expected Stop and Export disabled");
            SmokeClick(_stSpeak);
            if (!await Until(() => _stSpeakLbl.Text != "Stop") || !_stExport.IsEnabled)
                ok &= Fail($"Studio page: after Stop the panel showed \"{_stSpeakLbl.Text}\" with Export enabled {_stExport.IsEnabled}, expected Speak and Export enabled");
            _studioKokoro = (_, _, _, _) => tone;

            // Ctrl+Enter in the text speaks, even with a code project ready to start (the window's own Ctrl+Enter starts it)
            _stText.Text = "Ctrl and Enter.";
            CodeStartButton.IsEnabled = true;
            if (!CtrlEnter())
                ok &= Fail("Studio page: Ctrl could not be held for Ctrl+Enter");
            else if (!await Until(() => !_stRunning && _stStatus.Text.StartsWith("Ready:")) || _process is not null || TtsView.Visibility != Visibility.Visible)
                ok &= Fail($"Studio page: Ctrl+Enter with a code project ready left the status \"{_stStatus.Text}\" (a code run {_process is not null}, TtsView {TtsView.Visibility}), expected the Studio to speak");
            CodeStartButton.IsEnabled = codeStart;
            await Until(() => !_stRunning);

            // A voice saved under Voices (a reading.changed push) joins the Studio's list; the four links are buttons that take focus
            try { await TtsCall("blend.save", new { name = "Smoke stale", parts = new[] { new { voice = "af_bella", weight = 0.5 }, new { voice = "af_sky", weight = 0.5 } } }); }
            catch (TtsCommandException e) { ok &= Fail("Studio page: blend.save refused: " + e.Message); }
            if (!await Until(() => _stVoice.Items.OfType<ComboBoxItem>().Any(i => i.Tag as string == "Smoke stale")))
                ok &= Fail("Studio page: a blend saved under Voices is not in the Studio's voice list after 10 s");
            string Focused(string label)
            {
                if (SmokeFind<Button>(_ttsPanels["studio"], b => b.Content as string == label) is not { } link)
                    return "missing";
                link.Focus();
                return link.IsFocused ? "focus" : "nofocus";
            }
            if (string.Join(",", new[] { "Use the default folder", "Reset to the voice's settings", (string)_stSaveV.Content, "Open the export folder" }.Select(Focused)) is var links && links != "focus,focus,focus,focus")
                ok &= Fail("Studio page: the Studio's links answered " + links + ", expected four focusable buttons");

            // Leaving the Studio while the first sentence is still being made pauses the playing
            Tts.FakeOutput? fake = null;
            _studioOutput = () => fake = new Tts.FakeOutput();
            var first = new ManualResetEventSlim();
            _studioKokoro = (_, _, _, ct) => { first.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            _stText.Text = "Leave before the first.";
            SmokeClick(_stSpeak);
            await Until(() => first.IsSet && _stSpeakLbl.Text == "Stop");
            var wasPlaying = fake?.PlaybackState;
            ShowTtsTab("voices");
            await Until(() => fake?.PlaybackState == NAudio.Wave.PlaybackState.Stopped);
            if (wasPlaying != NAudio.Wave.PlaybackState.Playing || fake?.PlaybackState != NAudio.Wave.PlaybackState.Stopped)
                ok &= Fail($"Studio page: leaving the Studio while the first sentence was made left the output {fake?.PlaybackState} (it was {wasPlaying}), expected paused");
            ShowTtsTab("studio");
            SmokeClick(_stSpeak); // Stop
            await Until(() => !_stRunning);
            _studioOutput = () => new Tts.FakeOutput();

            // A halt mid-making (a call, chat read-aloud) keeps the part made: Play stays enabled
            var second = new ManualResetEventSlim();
            var calls = 0;
            _studioKokoro = (_, _, _, ct) => { if (Interlocked.Increment(ref calls) == 1) return tone; second.Set(); ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); return tone; };
            _stText.Text = "Half made. Never finished.";
            SmokeClick(_stSpeak);
            await Until(() => second.IsSet && _stSpeakLbl.Text == "Stop");
            StudioHalt();
            if (!await Until(() => !_stRunning) || !_stPlay.IsEnabled)
                ok &= Fail($"Studio page: after a halt mid-making the panel showed \"{_stSpeakLbl.Text}\" with Play enabled {_stPlay.IsEnabled}, expected Play enabled (the part made is kept)");

            // Ctrl+Enter during an export that has to make its take again must not cancel it
            var making = new ManualResetEventSlim();
            var go = new ManualResetEventSlim();
            _studioKokoro = (_, _, _, ct) => { making.Set(); WaitHandle.WaitAny([go.WaitHandle, ct.WaitHandle]); ct.ThrowIfCancellationRequested(); return tone; };
            _stText.Text = "Export makes this.";
            SmokeClick(_stExport);
            await Until(() => making.IsSet && _stExport.Content as string == "Exporting…");
            if (!CtrlEnter())
                ok &= Fail("Studio page: Ctrl could not be held for Ctrl+Enter during an export");
            await Task.Delay(300);
            go.Set();
            if (!await Until(() => !_stExporting) || !_stExpMsg.Text.StartsWith("Saved "))
                ok &= Fail($"Studio page: Ctrl+Enter during an export left the export saying \"{_stExpMsg.Text}\", expected Saved");
            _studioKokoro = (_, _, _, _) => tone;

            // The tab closed and reopened: the kept take can still be played (Play enabled, its waveform drawn)
            _stText.Text = "Keep this take.";
            SmokeClick(_stSpeak);
            await Until(() => _stHasTake && !_stRunning && Bars() >= 10);
            CloseTts();
            OpenTts();
            if (!await Until(() => _stPlay.IsEnabled && Bars() >= 10) || TtsView.Visibility != Visibility.Visible)
                ok &= Fail($"Studio page: after the tab closed and reopened Play enabled {_stPlay.IsEnabled} with {Bars()} bars drawn, expected Play enabled and the waveform drawn");

            // The panel opens on the saved voice's engine and voice (the main voice a Chatterbox one)
            var mainVoice = _settings.Tts.Voice;
            _settings.ChatterboxVoices.Add(new ChatterboxVoice { Name = "Page narrator" });
            _settings.Tts.Voice = VoiceChoice.ChatterboxPrefix + "Page narrator";
            try
            {
                await StInit();
                var engine = _stEngineSeg.Children.OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true)?.Tag as string;
                if (_stEngine != "chatterbox" || engine != "chatterbox" || _stVoice.SelectedValue as string != VoiceChoice.ChatterboxPrefix + "Page narrator")
                    ok &= Fail($"Studio page: with a Chatterbox main voice the panel opened on {_stEngine} (segment {engine}) and {_stVoice.SelectedValue}, expected chatterbox and cb:Page narrator");
            }
            finally
            {
                _settings.Tts.Voice = mainVoice;
                _settings.ChatterboxVoices.RemoveAll(v => v.Name == "Page narrator");
            }
        }
        finally
        {
            CodeStartButton.IsEnabled = codeStart;
            _settings.CustomVoices.RemoveAll(c => c.Name == "Smoke stale");
            _settings.Save();
            StudioStop();
            _studioKokoro = null;
            _studioOutput = null;
        }
        return ok;
    }

    // Reading & playback and Dictation on the WPF page: disabled without a voice model, the Speed slider saves its snapped value
    // and shows it, "abc" as the characters shows an error in the error colour and saves nothing, a C# engine change re-renders the
    // switch without a reading.set echo, the dictation status and microphones, and a Delete refused during a call shows the refusal.
    private async Task<bool> TtsReadingPageSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 50 && !done(); i++)
                await Task.Delay(100);
            return done();
        }
        T Named<T>(string name) where T : FrameworkElement => SmokeFind<T>(_ttsPanels["reading"], e => AutomationProperties.GetName(e) == name)!;
        var before = JsonSerializer.Serialize(_settings.Tts);
        var bridge = _ttsBridge!;
        var sets = 0;
        bridge.Register("reading.set", a => { sets++; return Task.FromResult(ReadingSet(a)); }); // counts what the page sends
        try
        {
            ShowTtsTab("reading");
            var speed = Named<Slider>("Speed");
            if (!await Until(() => speed.Maximum == 2 && speed.Minimum == 0.5))
                return Fail("Reading page: no Speed slider from 0.5 to 2");

            // no Kokoro model in the smoke's data folder: every control disabled (not the engine switch), the hint shown
            var engines = _readSeg.Children.OfType<ToggleButton>().ToList();
            if (!TtsModels.Ready && (!await Until(() => !speed.IsEnabled) || Named<ToggleButton>("Read replies aloud").IsEnabled || Named<TextBox>("Ask before reading more than").IsEnabled
                    || !engines.All(e => e.IsEnabled) || _readHint.Visibility != Visibility.Visible || !_readHint.Text.StartsWith("Download a Kokoro voice model")))
                ok &= Fail($"Reading page: without a voice model the controls (not the engine switch) should be disabled with the hint (speed enabled {speed.IsEnabled}, hint \"{_readHint.Text}\")");

            _speechTest = true; // as with a model: enabled
            _settings.Tts.Speed = 1.0;
            _settings.Save();
            PushReading();
            if (!await Until(() => speed.IsEnabled))
                return Fail("Reading page: enabled, the Speed slider stayed disabled");

            // Speed through the page: saved snapped to its step, and the label shows it
            speed.Value = 1.37;
            var label = _readSliders["speed"].Value;
            if (!await Until(() => AppSettings.Load().Tts.Speed == 1.35) || label.Text != "1.35×")
                ok &= Fail($"Reading page: Speed moved to 1.37 saved {AppSettings.Load().Tts.Speed} and shows {label.Text}, expected 1.35 and \"1.35×\"");

            // "abc" as the characters: an error in the error colour, the setting unchanged
            var max = _settings.Tts.MaxChars;
            var box = Named<TextBox>("Ask before reading more than");
            async Task TypeMax(string v)
            {
                box.Focus(); // a refused or clamped value is put right while the box has focus
                box.Text = v;
                box.RaiseEvent(new RoutedEventArgs(LostFocusEvent));
                await Task.Delay(200);
            }
            await TypeMax("abc");
            if (!await Until(() => _readMaxErr.Text != "") || _readMaxErr.Foreground is not SolidColorBrush red || red.Color != ((SolidColorBrush)TtsRed).Color || AppSettings.Load().Tts.MaxChars != max)
                ok &= Fail($"Reading page: \"abc\" as the characters showed \"{_readMaxErr.Text}\"; the file has {AppSettings.Load().Tts.MaxChars}, expected an error in the error colour and {max}");
            // the error already shown follows a theme switch (darker red on Parchment), then back
            var themeWas = _settings.Theme;
            _settings.Theme = "Parchment";
            ApplyTheme();
            if (_readMaxErr.Foreground is not SolidColorBrush pr || pr.Color != Color.FromRgb(0xC4, 0x2B, 0x3C) || _readMaxBox.BorderBrush is not SolidColorBrush pb || pb.Color != pr.Color)
                ok &= Fail("Reading page: on Parchment the shown error and its box border didn't take the darker red");
            _settings.Theme = themeWas;
            ApplyTheme();
            // a refused or clamped value is put right in the box (the user's own change is answered, not pushed)
            await TypeMax("50");
            if (!await Until(() => box.Text == max.ToString()))
                ok &= Fail($"Reading page: 50 refused left the characters box showing {box.Text}, expected the saved {max}");
            await TypeMax("200000");
            if (!await Until(() => box.Text == "100000"))
                ok &= Fail($"Reading page: 200000 left the characters box showing {box.Text}, expected 100000");
            // ...but a push never moves the slider in use
            speed.Focus();
            _settings.Tts.Speed = 1.8;
            PushReading();
            await Task.Delay(500);
            if (Math.Abs(speed.Value - 1.35) > 0.001)
                ok &= Fail($"Reading page: a reading.changed moved the focused Speed slider to {speed.Value}, expected it kept at 1.35 (in use {TtsInUse(speed)})");
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(speed), null);
            _settings.Tts.Speed = 1.35;

            // the engine switched in C#: the page's switch follows, and no reading.set comes back
            var other = _settings.Tts.Engine == "kokoro" ? "chatterbox" : "kokoro";
            sets = 0;
            SetEngine(other);
            var followed = await Until(() => engines.SingleOrDefault(e => e.IsChecked == true)?.Tag as string == other);
            await Task.Delay(500);
            if (!followed || sets != 0)
                ok &= Fail($"Reading page: SetEngine(\"{other}\") left the switch on {engines.FirstOrDefault(e => e.IsChecked == true)?.Tag} with {sets} reading.set echoed, expected {other} and none");

            // Dictation: the status and the microphones
            ShowTtsTab("dictation");
            var status = $"Speech model not downloaded · {SpeechModels.DownloadBytes >> 20} MB";
            if (!await Until(() => _dictStatus.Text == status && _dictMic.Items.Count > 0) || _dictMic.Items[0] is not ComboBoxItem { Content: "Windows default", Tag: "" })
                ok &= Fail($"Dictation page: showed \"{_dictStatus.Text}\" and {_dictMic.Items.Count} microphones, expected \"{status}\" and the microphones starting with Windows default (\"\")");

            // a download's progress (once per MB) updates the status and nothing else: the Cancel button and the microphone list keep
            // their controls, so a click never lands on one just removed
            void Progress(int mb) => bridge.Push("dictation.progress", new
            {
                model = new { ready = false, size = 1L, status = $"Downloading the speech model: {mb} of 600 MB", downloading = true },
                mics = new[] { new { id = "", name = "Windows default" } }, mic = "",
            });
            Progress(1);
            var cancel = _dictActs.Children.OfType<Button>().SingleOrDefault(b => b.Content as string == "Cancel");
            var mic = _dictMic.Items.Count > 0 ? _dictMic.Items[0] : null;
            for (var mb = 2; mb <= 6; mb++)
                Progress(mb);
            if (!_dictStatus.Text.Contains("6 of 600") || cancel is null || !ReferenceEquals(_dictActs.Children.OfType<Button>().SingleOrDefault(), cancel) || mic is null || !ReferenceEquals(_dictMic.Items[0], mic))
                ok &= Fail($"Dictation page: five progress pushes left \"{_dictStatus.Text}\", expected the last status and the same Cancel button and microphone item");
            await TtsLoadDictation();
            if (_dictActs.Children.OfType<Button>().SingleOrDefault()?.Content as string != "Download")
                ok &= Fail("Dictation page: reloaded without a model, expected a Download button");

            // Delete during a call (the page drawn as if the model were there): confirmed, refused, and the refusal shown
            _callNow = CallState.Listening;
            var (choiceWas, asked) = (_codeChoice, new List<string>());
            _codeChoice = title => { asked.Add(title); return "delete"; }; // answers the real Choose
            try
            {
                var state = JsonNode.Parse(_dictState.GetRawText())!;
                state["model"]!["ready"] = true;
                RenderDictation(JsonSerializer.SerializeToElement(state));
                SmokeClick(_dictActs.Children.OfType<Button>().Single(b => b.Content as string == "Delete"));
                if (!await Until(() => _dictErr.Text == "Stop the call or dictation first"))
                    ok &= Fail($"Dictation page: Delete during a call showed \"{_dictErr.Text}\", expected \"Stop the call or dictation first\"");
                if (asked.Count != 1 || asked[0] != "Delete speech model")
                    ok &= Fail($"Dictation page: Delete asked [{string.Join(", ", asked)}], expected one \"Delete speech model\" confirm");
            }
            finally { _callNow = CallState.Idle; _codeChoice = choiceWas; }
            try
            {
                await TtsCall("no.such");
                ok &= Fail("TtsCall of an unknown command did not throw");
            }
            catch (TtsCommandException e) when (e.Message != "unknown command no.such")
            {
                ok &= Fail($"TtsCall of an unknown command threw \"{e.Message}\", expected \"unknown command no.such\"");
            }
            catch (TtsCommandException) { }
        }
        finally
        {
            bridge.Register("reading.set", a => Task.FromResult(ReadingSet(a)));
            _speechTest = false;
            _settings.Tts = JsonSerializer.Deserialize<TtsSettings>(before)!;
            _settings.Save();
            PushReading();
        }
        return ok;
    }

    // Stub model files of the exact sizes in the smoke's data folder: the build reads as downloaded.
    private static void FakeTtsModel(TtsModel m)
    {
        Directory.CreateDirectory(m.Folder);
        foreach (var f in m.Files)
            using (var file = File.Create(m.File(f.Name)))
                file.SetLength(f.Size);
    }

    // The Voices panel's Kokoro view on the WPF page: the build rows' status and Delete (with stub model files; Delete asks with
    // Choose and deletes nothing when cancelled), the library's Use disabled without a model, a blend made and saved through the
    // editor, the editor's limits, a saved voice's Delete asking first, the empty name's refusal in the error colour, and "brit".
    private async Task<bool> TtsVoicesPageSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 50 && !done(); i++)
                await Task.Delay(100);
            return done();
        }
        var panel = _ttsPanels["voices"];
        static IEnumerable<T> All<T>(DependencyObject d) where T : DependencyObject =>
            (d is T t ? new[] { t } : Enumerable.Empty<T>()).Concat(LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>().SelectMany(All<T>));
        T? Named<T>(string name) where T : FrameworkElement => All<T>(panel).FirstOrDefault(e => AutomationProperties.GetName(e) == name);
        IEnumerable<FrameworkElement> Tagged(string prefix) => All<FrameworkElement>(panel).Where(e => e.Tag is string s && s.StartsWith(prefix));
        // each build row as "id|status|delete if offered|chosen if its radio is checked"
        string Rows() => string.Join(";", Tagged("TtsBuild:").Select(r => string.Join("|", ((string)r.Tag)[9..],
            All<RadioButton>(r).FirstOrDefault() is { } radio ? ((TextBlock)((StackPanel)radio.Content).Children[1]).Text : "",
            All<Button>(r).Any(b => b.Content as string == "Delete") ? "delete" : "", All<RadioButton>(r).FirstOrDefault()?.IsChecked == true ? "chosen" : "")));
        string Uses() => Tagged("TtsLib:").SelectMany(All<Button>).Where(b => b.Content as string == "Use").ToList() is { Count: > 0 } u
            ? u.All(b => !b.IsEnabled) ? "disabled" : u.All(b => b.IsEnabled) ? "enabled" : "mixed" : "none";
        var before = JsonSerializer.Serialize(_settings.Tts);
        var voicesBefore = JsonSerializer.Serialize(_settings.CustomVoices);
        var choiceWas = _codeChoice;
        var asked = new List<string>();
        string? answer = null;
        _codeChoice = title => { asked.Add(title); return answer; }; // answers the real Choose
        try
        {
            ShowTtsTab("voices");
            const string fresh = "full|Not downloaded||chosen;compact|Not downloaded||";
            // the smoke's own data folder never holds a model, so these run unconditionally
            if (TtsModels.Ready)
                ok &= Fail("Voices page: a voice model is present in the smoke's data folder, so the no-model checks cannot mean anything");
            if (!await Until(() => Rows() == fresh))
                ok &= Fail($"Voices page: with no build downloaded the rows read {Rows()}, expected {fresh}");
            if (!await Until(() => Uses() == "disabled"))
                ok &= Fail($"Voices page: without a voice model the library's Use buttons are {Uses()}, expected disabled");
            if (Tagged("TtsBuild:").SelectMany(All<RadioButton>).Any(r => !r.IsEnabled))
                ok &= Fail("Voices page: with the gate on a build radio is disabled, expected both enabled (a download starts there)");

            foreach (var m in TtsModels.All)
                FakeTtsModel(m);
            RefreshVoiceStatus();
            PushReading();
            const string both = "full|Ready · reading||chosen;compact|Downloaded|delete|";
            if (!await Until(() => Rows() == both))
                ok &= Fail($"Voices page: with both builds downloaded the rows read {Rows()}, expected {both}");
            if (!await Until(() => Uses() == "enabled"))
                ok &= Fail($"Voices page: with a voice model the library's Use buttons are {Uses()}, expected enabled");

            // a build's Delete asks first: cancelled, the build stays; confirmed, it goes
            if (Named<Button>("Delete Compact") is { } del)
                SmokeClick(del);
            await Task.Delay(300);
            if (asked.SingleOrDefault() != "Delete voice model" || !TtsModels.Compact.Ready)
                ok &= Fail($"Voices page: Delete Compact cancelled asked [{string.Join(", ", asked)}] and left it {(TtsModels.Compact.Ready ? "downloaded" : "deleted")}, expected one \"Delete voice model\" and kept");
            asked.Clear();
            answer = "delete";
            if (Named<Button>("Delete Compact") is { } del2)
                SmokeClick(del2);
            const string deleted = "full|Ready · reading||chosen;compact|Not downloaded||";
            if (!await Until(() => Rows() == deleted) || TtsModels.Compact.Ready || asked.Count != 1)
                ok &= Fail($"Voices page: Delete Compact confirmed left the rows {Rows()} (asked {asked.Count}), expected {deleted}");
            answer = null;

            // a blend made in the editor (a name and two voices) and saved: the saved list shows it
            var name = Named<TextBox>("Custom voice name");
            var boxes = All<ComboBox>(panel).Where(b => AutomationProperties.GetName(b) == "Blend voice").ToList();
            if (name is null || boxes.Count != 2 || Named<Button>("Save") is not { } save || Named<Button>("Add a voice") is not { } add || Named<TextBox>("Search voices") is not { } search)
                return Fail($"Voices page: no editor (name box {name is not null}, {boxes.Count} blend voices) or no Save, Add a voice or search");
            name.Text = "Smoke page";
            boxes[0].SelectedValue = "af_bella";
            boxes[1].SelectedValue = "af_sky";
            SmokeClick(save);
            string Saved() => string.Join(";", Tagged("TtsSaved:").Select(r => ((string)r.Tag)[9..] + " = " + string.Join(" ", All<TextBlock>(r).Select(t => t.Text))));
            if (!await Until(() => Saved().Contains("Smoke page = Smoke page af_bella 50% + af_sky 50%")) || !AppSettings.Load().CustomVoices.Any(c => c.Name == "Smoke page"))
                ok &= Fail($"Voices page: Save with \"Smoke page\", af_bella and af_sky left the saved list {Saved()}");

            // the editor's limits: Add a voice hides at 4 rows, the remove buttons hide at 2
            List<Button> Removes() => All<Button>(panel).Where(b => AutomationProperties.GetName(b) == "Remove from the blend").ToList();
            (int, bool, bool) Editor() => (Removes().Count, add.Visibility == Visibility.Visible, Removes().Any(x => x.Visibility == Visibility.Visible));
            var two = Editor();
            SmokeClick(add);
            SmokeClick(add);
            var four = Editor();
            SmokeClick(Removes()[0]);
            SmokeClick(Removes()[0]);
            var back = Editor();
            if (two != (2, true, false) || four != (4, false, true) || back != (2, true, false))
                ok &= Fail($"Voices page: editor limits read {two} / {four} / {back}, expected Add visible and remove hidden at 2 rows, Add hidden and remove shown at 4");

            // Delete on a saved voice asks first: cancelled, the voice stays
            asked.Clear();
            if (Named<Button>("Delete Smoke page") is { } delSaved)
                SmokeClick(delSaved);
            await Task.Delay(300);
            if (asked.SingleOrDefault() != "Delete custom voice" || !AppSettings.Load().CustomVoices.Any(c => c.Name == "Smoke page"))
                ok &= Fail($"Voices page: Delete \"Smoke page\" cancelled asked [{string.Join(", ", asked)}], expected one \"Delete custom voice\" and the voice kept");

            // Edit on a stale row (the voice deleted elsewhere, the list not redrawn) refuses rather than bringing it back on Save
            var gone = _settings.CustomVoices.Where(c => c.Name == "Smoke page").ToList();
            _settings.CustomVoices.RemoveAll(c => c.Name == "Smoke page");
            _blends = await TtsCall("blend.list");
            if (Named<Button>("Edit Smoke page") is { } editStale)
                SmokeClick(editStale);
            if (_kSavedErr.Text != "No such custom voice" || _blendEditing == "Smoke page")
                ok &= Fail($"Voices page: Edit on a deleted voice's stale row showed \"{_kSavedErr.Text}\", editing \"{_blendEditing}\"; expected \"No such custom voice\" and no edit");
            _settings.CustomVoices.AddRange(gone);
            RenderBlends(await TtsCall("blend.list"), push: false);
            _kSavedErr.Text = "";

            // Save with no name: SaveBlend's text in the error colour, nothing saved
            var count = AppSettings.Load().CustomVoices.Count;
            name.Text = "";
            SmokeClick(save);
            if (!await Until(() => _kBlendMsg.Text == "Name the custom voice") || _kBlendMsg.Foreground is not SolidColorBrush red || red.Color != ((SolidColorBrush)TtsRed).Color
                    || AppSettings.Load().CustomVoices.Count != count)
                ok &= Fail($"Voices page: Save with no name showed \"{_kBlendMsg.Text}\", expected \"Name the custom voice\" in the error colour and nothing saved");

            // "brit" in the library search: only the British voices, all of them, under British headers
            var british = string.Join(",", Tts.Voices.Where(v => v.Accent == "British").Select(v => v.Name).Order());
            search.Text = "brit";
            string Lib() => string.Join(",", Tagged("TtsLib:").Select(r => ((string)r.Tag)[7..]).Order());
            List<TextBlock> Headers() => All<TextBlock>(panel).Where(t => t.Tag as string == "TtsLibGroup").ToList();
            if (!await Until(() => Lib() == british) || Headers().Count == 0 || !Headers().All(h => h.Text.Contains("British")))
                ok &= Fail($"Voices page: \"brit\" listed {Lib()} (headers {string.Join(", ", Headers().Select(h => h.Text))}), expected {british}");
        }
        finally
        {
            _codeChoice = choiceWas;
            foreach (var model in TtsModels.All)
                if (Directory.Exists(model.Folder))
                    Directory.Delete(model.Folder, recursive: true);
            _settings.Tts = JsonSerializer.Deserialize<TtsSettings>(before)!;
            _settings.CustomVoices = JsonSerializer.Deserialize<List<CustomVoice>>(voicesBefore)!;
            _settings.Save();
            TtsModels.Chosen = _settings.Tts.Model;
            RefreshVoiceStatus();
            FillVoicePickers();
            PushReading();
        }
        return ok;
    }

    // The Voices panel's Chatterbox view on the WPF page, with the _cb* stubs: the not-installed status and hint (no voices section),
    // then with _cbTest the section; a saved voice listed with its detail; its Delete asks with Choose (cancelled keeps it, confirmed
    // deletes it); a stale row refuses; and Uninstall on a pushed installed state asks "Remove Chatterbox" before it runs.
    private async Task<bool> TtsChatterboxPageSmoke(Func<string, bool> Fail)
    {
        var ok = true;
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 50 && !done(); i++)
                await Task.Delay(100);
            return done();
        }
        static float[] Tone(double seconds, float amp, int rate) => Enumerable.Range(0, (int)(seconds * rate)).Select(i => amp * MathF.Sin(i * 0.07f)).ToArray();
        var panel = _ttsPanels["voices"];
        static IEnumerable<T> All<T>(DependencyObject d) where T : DependencyObject =>
            (d is T t ? new[] { t } : Enumerable.Empty<T>()).Concat(LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>().SelectMany(All<T>));
        T? Named<T>(string name) where T : FrameworkElement => All<T>(panel).FirstOrDefault(e => AutomationProperties.GetName(e) == name);
        string Listed() => string.Join(";", All<FrameworkElement>(_cList).Where(e => e.Tag is string s && s.StartsWith("TtsCbVoice:")).Select(r => string.Join(" ", All<TextBlock>(r).Select(t => t.Text))));
        var (test, choiceWas, cbBefore, mic) = (_cbTest, _codeChoice, _settings.ChatterboxVoices.ToList(), _cbMic);
        var asked = new List<string>();
        string? answer = null;
        _codeChoice = title => { asked.Add(title); return answer; };
        var wav = Path.Combine(AppSettings.DataRoot, "smoke-cb-page.wav");
        try
        {
            ShowTtsTab("voices");
            if (Named<ToggleButton>("Chatterbox settings") is { } view)
                SmokeClick(view);
            var notInstalled = $"Not installed · {ChatterboxRuntime.DownloadBytes / (double)(1L << 30):0.0} GB download";
            const string hint = "Install Chatterbox above to make lively voices from a short recording. Until then a Chatterbox voice reads with its Kokoro stand-in.";
            if (!await Until(() => _cStatus.Text == notInstalled) || _cHint.Text != hint || _cHint.Visibility != Visibility.Visible || _cSection.Visibility == Visibility.Visible
                    || Named<Button>("Install Chatterbox") is null)
                return Fail($"Chatterbox page: not installed showed \"{_cStatus.Text}\", hint {_cHint.Visibility}, section {_cSection.Visibility}; expected \"{notInstalled}\", Install, the hint and no voices section");

            _cbTest = true; // shown as if installed, as the old section
            PushChatterbox("cb.changed");
            if (!await Until(() => _cSection.Visibility == Visibility.Visible && _cHint.Visibility == Visibility.Collapsed))
                return Fail("Chatterbox page: with _cbTest the voices section was not shown");

            // a voice saved (an 8 s file through the commands): listed with its detail line
            var stereo = Tone(8, 0.3f, 44100).SelectMany(x => new[] { x, x }).ToArray();
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
                writer.WriteSamples(stereo, 0, stereo.Length);
            _cbPickFile = wav;
            T In<T>(string name) where T : FrameworkElement => All<T>(_cEditor).First(e => AutomationProperties.GetName(e) == name);
            bool Drawn() => _cWave.Children.OfType<System.Windows.Shapes.Path>().Any(p => p.Data is System.Windows.Media.StreamGeometry g && !g.IsEmpty());
            async Task SaveAs(string name)
            {
                _cName.Text = name;
                SmokeClick(In<Button>("Save"));
                await Until(() => _cEditor.Visibility != Visibility.Visible || _cAddErr.Text != "");
            }
            // an 8 s file through From a file…: the editor, its waveform drawn and SetDraft's status
            SmokeClick(Named<Button>("From a file…")!);
            const string eight = "8.0 s of audio: choose up to 20 s where only this voice speaks";
            if (!await Until(() => _cNote.Text == eight) || _cEditor.Visibility != Visibility.Visible || !Drawn() || _cSel.Width <= 0)
                ok &= Fail($"Chatterbox page: an 8 s file showed \"{_cNote.Text}\", editor {_cEditor.Visibility}, drawn {Drawn()}; expected \"{eight}\" with the editor, a waveform and a selection");
            // "AF_Heart" (a Kokoro voice's name): NameProblem's text in TtsDanger, nothing saved
            const string taken = "A voice is already called \"AF_Heart\"";
            await SaveAs("AF_Heart");
            if (_cAddErr.Text != taken || _cAddErr.Foreground != TtsRed || AppSettings.Load().ChatterboxVoices.Count != cbBefore.Count || _cEditor.Visibility != Visibility.Visible)
                ok &= Fail($"Chatterbox page: Save as AF_Heart showed \"{_cAddErr.Text}\" (TtsDanger {_cAddErr.Foreground == TtsRed}); expected \"{taken}\" in TtsDanger, nothing saved, the editor open");
            // a valid name: saved, listed with its detail line, the editor closed
            await SaveAs("Smoke cb page");
            const string detail = "temperature 0.80 · stand-in ";
            if (!Listed().Contains("Smoke cb page " + detail) || !Listed().StartsWith("Default built in") || Named<Button>("Delete Default") is not null || Named<Button>("Edit Default") is not null
                    || _cEditor.Visibility == Visibility.Visible || _cNote.Text != "Voice \"Smoke cb page\" saved" || !AppSettings.Load().ChatterboxVoices.Any(v => v.Name == "Smoke cb page"))
                ok &= Fail($"Chatterbox page: Save as \"Smoke cb page\" listed {Listed()}, note \"{_cNote.Text}\", editor {_cEditor.Visibility}; expected Default (built in, no Edit or Delete), \"Smoke cb page {detail}…\" saved and the editor closed");

            // Delete asks first: cancelled, the voice stays; confirmed, it goes from the list and the settings
            if (Named<Button>("Delete Smoke cb page") is { } del)
                SmokeClick(del);
            await Task.Delay(300);
            if (_codeChoiceSeen != ("Delete \"Smoke cb page\" and its clip?", "Delete"))
                ok &= Fail($"Chatterbox page: Delete asked \"{_codeChoiceSeen.Message}\" with [{_codeChoiceSeen.Labels}]; expected `Delete \"Smoke cb page\" and its clip?` with [Delete]");
            if (asked.SingleOrDefault() != "Delete Chatterbox voice" || !AppSettings.Load().ChatterboxVoices.Any(v => v.Name == "Smoke cb page"))
                ok &= Fail($"Chatterbox page: Delete cancelled asked [{string.Join(", ", asked)}], expected one \"Delete Chatterbox voice\" and the voice kept");
            asked.Clear();
            answer = "delete";
            if (Named<Button>("Delete Smoke cb page") is { } del2)
                SmokeClick(del2);
            if (!await Until(() => !Listed().Contains("Smoke cb page")) || AppSettings.Load().ChatterboxVoices.Any(v => v.Name == "Smoke cb page") || asked.Count != 1)
                ok &= Fail($"Chatterbox page: Delete confirmed left the list {Listed()} (asked {asked.Count}); expected the voice gone");

            // a stale row (the voice deleted elsewhere, the list not redrawn) refuses Rename rather than acting on it
            var staleClip = await TtsCall("cb.clipFromFile");
            RenderCbVoices(await TtsCall("cb.save", new { clipId = staleClip.GetProperty("clipId").GetString(), start = 0, length = 8, name = "Smoke cb stale" }), push: false);
            DeleteChatterboxVoiceNow("Smoke cb stale");
            _cVoices = await TtsCall("cb.voices");
            if (Named<Button>("Rename Smoke cb stale") is { } stale)
                SmokeClick(stale);
            if (_cListErr.Text != "No such Chatterbox voice: Smoke cb stale" || _cRenaming == "Smoke cb stale")
                ok &= Fail($"Chatterbox page: Rename on a deleted voice's stale row showed \"{_cListErr.Text}\"; expected \"No such Chatterbox voice: Smoke cb stale\" and no rename box");
            RenderCbVoices(_cVoices, push: false);

            // Record (the _cbMic stub, 6 s): Stop with the level bar and status; Stop leaves a "My voice" draft
            _cbMic = feed => { feed(Tone(6, 0.3f, Speech.Rate)); return new CancellationTokenSource(); };
            SmokeClick(Named<Button>("Record from the microphone")!);
            const string recording = "Recording: speak for 5 to 20 seconds, then Stop";
            if (!await Until(() => _cRec.Content as string == "Stop" && _cLevel.Value > 0) || AutomationProperties.GetName(_cRec) != "Stop recording" || _cNote.Text != recording || _cLevelBox.Visibility != Visibility.Visible)
                ok &= Fail($"Chatterbox page: while recording the button read {_cRec.Content}, status \"{_cNote.Text}\", level {_cLevelBox.Visibility} {_cLevel.Value}; expected Stop, \"{recording}\" and the Microphone level bar moving");
            SmokeClick(Named<Button>("Stop recording")!);
            const string six = "6.0 s of audio: choose up to 20 s where only this voice speaks";
            if (!await Until(() => _cNote.Text == six) || _cName.Text != "My voice" || _cRec.Content as string != "Record" || _cLevelBox.Visibility == Visibility.Visible || _cEditor.Visibility != Visibility.Visible)
                ok &= Fail($"Chatterbox page: Stop showed \"{_cNote.Text}\", name \"{_cName.Text}\", button {_cRec.Content}; expected \"{six}\", \"My voice\", Record and the editor");
            // Cancel sends cb.discard: a Save with the cancelled draft's clipId is refused
            async Task<string> SaveStale(string clipId)
            {
                await Task.Delay(100);
                try { await TtsCall("cb.save", new { clipId, start = 0, length = 5, name = "Stale" }); return "saved"; }
                catch (TtsCommandException x) { return x.Message; }
            }
            var mine = _cDraft is { } d ? S(d, "clipId") : "";
            SmokeClick(In<Button>("Cancel"));
            if (await SaveStale(mine) is var stale1 && stale1 != "Choose a recording first" || _cEditor.Visibility == Visibility.Visible || _cNote.Text != "")
                ok &= Fail($"Chatterbox page: Cancel left the editor {_cEditor.Visibility}, and a Save with its clip answered \"{stale1}\"; expected it closed and \"Choose a recording first\"");
            // the 20 s stop (cb.recorded) while recording opens the editor; one arriving after Cancel is discarded
            SmokeClick(Named<Button>("Record from the microphone")!);
            await Until(() => _cRecording);
            TtsOnEvent("cb.recorded", await TtsCall("cb.recordStop"));
            if (_cRec.Content as string != "Record" || _cEditor.Visibility != Visibility.Visible || _cNote.Text != six)
                ok &= Fail($"Chatterbox page: cb.recorded while recording left the button {_cRec.Content}, editor {_cEditor.Visibility}, \"{_cNote.Text}\"; expected Record and the 6 s draft");
            SmokeClick(In<Button>("Cancel"));
            var late = await TtsCall("cb.clipFromFile");
            TtsOnEvent("cb.recorded", late);
            if (await SaveStale(S(late, "clipId")) is var stale2 && stale2 != "Choose a recording first" || _cEditor.Visibility == Visibility.Visible)
                ok &= Fail($"Chatterbox page: cb.recorded after Cancel opened the editor {_cEditor.Visibility} and its clip saved \"{stale2}\"; expected it discarded");

            // an edit keeps going when a new source arrives: Edit "Edit me", pick another file, Save -> one voice, the same name, a new clip
            SmokeClick(Named<Button>("From a file…")!);
            await Until(() => _cEditor.Visibility == Visibility.Visible);
            await SaveAs("Edit me");
            var clipBefore = File.ReadAllBytes(ChatterboxRuntime.ClipPath(_settings.ChatterboxVoices.First(v => v.Name == "Edit me")));
            SmokeClick(Named<Button>("Edit Edit me")!);
            await Until(() => _cName.Text == "Edit me" && _cEditor.Visibility == Visibility.Visible);
            var other = Tone(7, 0.6f, 44100).SelectMany(x => new[] { x, x }).ToArray();
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
                writer.WriteSamples(other, 0, other.Length);
            SmokeClick(Named<Button>("From a file…")!);
            await Until(() => _cNote.Text.StartsWith("7.0 s of audio"));
            var keptName = _cName.Text;
            await SaveAs(keptName);
            var edited = AppSettings.Load().ChatterboxVoices.Where(v => v.Name is "Edit me" or "My voice" or "smoke-cb-page").ToList();
            var newClip = edited.Count == 1 ? ChatterboxRuntime.ClipPath(edited[0]) : "";
            var clipAfter = File.Exists(newClip) ? File.ReadAllBytes(newClip) : [];
            if (keptName != "Edit me" || AppSettings.Load().ChatterboxVoices.Count != cbBefore.Count + 1 || edited.Count != 1 || clipAfter.Length == 0 || clipAfter.AsSpan().SequenceEqual(clipBefore) || _cEditor.Visibility == Visibility.Visible)
                ok &= Fail($"Chatterbox page: a new file during an edit kept the name \"{keptName}\", {AppSettings.Load().ChatterboxVoices.Count - cbBefore.Count} voices added, clip changed {!clipAfter.AsSpan().SequenceEqual(clipBefore)}, error \"{_cAddErr.Text}\"; expected \"Edit me\", one voice and a new clip");

            // renaming the voice being edited: Edit X, Rename X -> Y, Save -> exactly one voice Y with the new clip, no X
            SmokeClick(Named<Button>("Edit Edit me")!);
            await Until(() => _cName.Text == "Edit me" && _cEditor.Visibility == Visibility.Visible);
            var renameClip = File.ReadAllBytes(ChatterboxRuntime.ClipPath(_settings.ChatterboxVoices.First(v => v.Name == "Edit me")));
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
                writer.WriteSamples(stereo, 0, stereo.Length);
            SmokeClick(Named<Button>("From a file…")!);
            await Until(() => _cNote.Text == eight);
            SmokeClick(Named<Button>("Rename Edit me")!);
            if (All<TextBox>(_cList).FirstOrDefault(b => AutomationProperties.GetName(b) == "Rename Edit me") is { } rbox)
            {
                rbox.Text = "Edit renamed";
                rbox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)); // Commit runs on losing focus
            }
            await Until(() => Listed().Contains("Edit renamed"));
            await SaveAs("Edit renamed"); // the name box still reads the old name: the user types the new one
            var afterRename = AppSettings.Load().ChatterboxVoices.Where(v => v.Name is "Edit me" or "Edit renamed").ToList();
            if (afterRename.Count != 1 || afterRename[0].Name != "Edit renamed" || !File.Exists(ChatterboxRuntime.ClipPath(afterRename[0])) || File.ReadAllBytes(ChatterboxRuntime.ClipPath(afterRename[0])).AsSpan().SequenceEqual(renameClip) || _cEditor.Visibility == Visibility.Visible)
                ok &= Fail($"Chatterbox page: Edit, Rename, Save left [{string.Join(", ", afterRename.Select(v => v.Name))}], error \"{_cAddErr.Text}\" list error \"{_cListErr.Text}\" list {Listed()} renaming \"{_cRenaming}\"; expected exactly one voice \"Edit renamed\" with the new clip");

            // the tab closing mid-recording: Record back, the editor closed
            SmokeClick(Named<Button>("From a file…")!);
            await Until(() => _cEditor.Visibility == Visibility.Visible);
            SmokeClick(Named<Button>("Record from the microphone")!);
            await Until(() => _cRecording);
            CloseTts();
            if (_cRecording || _cbWebRecording is not null || _cRec.Content as string != "Record" || _cLevelBox.Visibility == Visibility.Visible || _cEditor.Visibility == Visibility.Visible || _cDraft is not null)
                ok &= Fail($"Chatterbox page: closing the tab mid-recording left the button {_cRec.Content}, editor {_cEditor.Visibility}; expected Record and the editor closed");

            // Uninstall on an installed state (pushed): asks "Remove Chatterbox" (removeText); cancelled nothing runs, Remove runs it
            var ran = false;
            _cbUninstall = () => ran = true;
            var installed = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(CbState()))!;
            installed["installed"] = true;
            installed["status"] = "Installed · loads when a voice reads";
            _readingBridge?.Push("cb.changed", installed);
            var removeText = $"Remove Chatterbox ({ChatterboxRuntime.InstallBytes / (double)(1L << 30):0.0} GB)?";
            (asked, answer) = (new List<string>(), null);
            if (!await Until(() => Named<Button>("Uninstall Chatterbox") is not null) || S(_cState, "removeText") != removeText)
                ok &= Fail($"Chatterbox page: an installed state offered no Uninstall (removeText \"{S(_cState, "removeText")}\", expected \"{removeText}\")");
            if (Named<Button>("Uninstall Chatterbox") is { } un)
                SmokeClick(un);
            await Task.Delay(300);
            if (_codeChoiceSeen != (removeText, "Remove"))
                ok &= Fail($"Chatterbox page: Uninstall asked \"{_codeChoiceSeen.Message}\" with [{_codeChoiceSeen.Labels}]; expected \"{removeText}\" with [Remove]");
            if (asked.SingleOrDefault() != "Remove Chatterbox" || ran)
                ok &= Fail($"Chatterbox page: Uninstall cancelled asked [{string.Join(", ", asked)}] and ran {ran}; expected one \"Remove Chatterbox\" and nothing run");
            answer = "remove";
            if (Named<Button>("Uninstall Chatterbox") is { } un2)
                SmokeClick(un2);
            if (!await Until(() => ran && _cStatus.Text == notInstalled))
                ok &= Fail($"Chatterbox page: Remove ran the uninstall {ran} and showed \"{_cStatus.Text}\"; expected it to run and \"{notInstalled}\"");
        }
        finally
        {
            (_cbTest, _cbPickFile, _cbUninstall, _codeChoice, _cbMic) = (test, null, null, choiceWas, mic);
            DropChatterboxDrafts();
            CbReset();
            foreach (var v in _settings.ChatterboxVoices.Except(cbBefore).ToList())
                DeleteChatterboxVoiceNow(v.Name);
            File.Delete(wav);
            PushChatterbox("cb.changed");
        }
        return ok;
    }
}
