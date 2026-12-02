using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AgentOrchestrator;

// The System Monitoring page (the sidebar's System Monitoring): a card per PC from SystemMonitor's rounds (SystemStats.cs). Each round
// updates the cards' values and sparklines in place; a card is added or removed only when the PC list changes. The monitor runs
// only while the page is open.
public partial class MainWindow
{
    private WrapPanel? _pcGrid;
    private readonly Dictionary<string, PcCard> _pcCards = [];

    private void OpenSystemMonitor()
    {
        CloseRemoteApi();
        CloseModelHub();
        CloseModelSettings();
        CloseSkills();
        CloseLearning();
        CloseImages();
        CloseTts();
        Reveal(CodeView, false);
        Reveal(ChatView, false);
        Reveal(SystemMonitorView, true);
        if (_pcGrid is null)
        {
            var page = LearningPage("System Monitoring", "Live load on this PC and your other PCs on Tailscale.");
            page.Children.Add(_pcGrid = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) });
            SystemMonitorView.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Tag = "SystemMonitorPage" });
        }
        SystemMonitor.Updated -= ShowPcStats; // opened again while open: one subscription
        SystemMonitor.Updated += ShowPcStats;
        SystemMonitor.Start();
        _systemMonitorOpen = true;
    }

    private void CloseSystemMonitor()
    {
        Reveal(SystemMonitorView, false);
        _systemMonitorOpen = false;
        if (_systemMonitor is null)
            return;
        _systemMonitor.Updated -= ShowPcStats;
        _systemMonitor.Stop();
    }

    // The page is open (polling unless the window is in the tray: HideToTray stops the monitor, ShowFromTray starts it again).
    private bool _systemMonitorOpen;
    private bool _pcCardFailed; // a card's update threw once: logged once, not every round

    private void ShowPcStats(IReadOnlyList<SystemMonitor.PcStats> round)
    {
        var keys = round.Select(s => s.Pc.Key).ToList();
        foreach (var gone in _pcCards.Keys.Except(keys).ToList())
            _pcCards.Remove(gone);
        foreach (var stats in round)
        {
            if (!_pcCards.TryGetValue(stats.Pc.Key, out var card))
                _pcCards[stats.Pc.Key] = card = new PcCard(stats.Pc);
            try { card.Show(stats); }
            catch (Exception x) when (!_pcCardFailed) // one bad snapshot: that card keeps its last values, the others still update
            {
                _pcCardFailed = true;
                Log($"System Monitoring: {stats.Pc.Name}'s card could not show a round: {x.Message}");
            }
            catch (Exception) { }
        }
        if (!_pcGrid!.Children.Cast<UIElement>().SequenceEqual(keys.Select(k => _pcCards[k].Root))) // the list changed: same card objects, new order
        {
            _pcGrid.Children.Clear();
            foreach (var key in keys)
                _pcGrid.Children.Add(_pcCards[key].Root);
        }
    }

    private static TextBlock MonoText(double size = 12)
    {
        var t = new TextBlock { FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        return t;
    }

    private static Border PcChip(TextBlock text, string border, string foreground)
    {
        text.FontSize = 10.5;
        text.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        var chip = new Border { Child = text, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 1), VerticalAlignment = VerticalAlignment.Center };
        chip.SetResourceReference(Border.BorderBrushProperty, border);
        return chip;
    }

    // A label, a bar (optional) and its value in MonoFont.
    private sealed class Meter
    {
        public readonly Grid Row = new() { Margin = new Thickness(0, 7, 0, 0) };
        public readonly TextBlock Value = MonoText();
        private readonly ColumnDefinition _used = new() { Width = new GridLength(0, GridUnitType.Star) }, _free = new();

        public Meter(string label, bool bar = true)
        {
            Row.ColumnDefinitions.Add(new() { Width = new GridLength(46) });
            Row.ColumnDefinitions.Add(new());
            Row.ColumnDefinitions.Add(new() { Width = new GridLength(110) }); // fixed, so the bars line up
            var name = LearningText(label, 11);
            name.VerticalAlignment = VerticalAlignment.Center;
            Row.Children.Add(name);
            if (bar)
            {
                var fill = new Border { CornerRadius = new CornerRadius(3) };
                fill.SetResourceReference(Border.BackgroundProperty, "Accent");
                var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
                    Child = new Grid { ColumnDefinitions = { _used, _free }, Children = { fill } } };
                track.SetResourceReference(Border.BackgroundProperty, "Border");
                Grid.SetColumn(track, 1);
                Row.Children.Add(track);
            }
            Value.Margin = new Thickness(10, 0, 0, 0);
            Value.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(Value, 2);
            Row.Children.Add(Value);
        }

        public void Set(double pct, string text)
        {
            pct = Math.Clamp(pct, 0, 100);
            _used.Width = new GridLength(pct, GridUnitType.Star);
            _free.Width = new GridLength(100 - pct, GridUnitType.Star);
            Value.Text = text;
        }
    }

    // One PC: its name and status pill, then CPU, RAM, the GPU rows (or "No NVIDIA GPU"), the model, Busy and the 60 s sparkline.
    private sealed class PcCard
    {
        private const double Gb = 1 << 30;
        public readonly Border Root;
        public readonly TextBlock Pill = new();
        public readonly Border PillBox, BusyChip;
        public readonly StackPanel Body = new(), GpuKey;
        public readonly Meter Cpu = new("CPU"), Ram = new("RAM"), Gpu = new("GPU"), Vram = new("VRAM"), Temp = new("Temp", bar: false);
        public readonly TextBlock NoGpu = LearningText("No NVIDIA GPU", 11), Model = LearningText("", 11.5, muted: false);
        public readonly Polyline CpuLine = new() { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round },
            GpuLine = new() { StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        private readonly Grid _strip = new() { Height = 44, ClipToBounds = true };
        private IReadOnlyList<(double Cpu, double? Gpu)> _history = [];

        public PcCard(SystemStats.Peer pc)
        {
            var name = new TextBlock { Text = pc.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var head = new DockPanel { LastChildFill = true };
            PillBox = PcChip(Pill, "Border", "Muted");
            PillBox.SetResourceReference(Border.BackgroundProperty, "Hover");
            DockPanel.SetDock(PillBox, Dock.Right);
            head.Children.Add(PillBox);
            if (pc.Self)
            {
                var self = LearningText("this PC", 11);
                self.Margin = new Thickness(8, 0, 0, 0);
                self.VerticalAlignment = VerticalAlignment.Center;
                head.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { name, self } });
            }
            else
                head.Children.Add(name);

            NoGpu.Margin = new Thickness(0, 7, 0, 0);
            BusyChip = PcChip(new TextBlock { Text = "Busy" }, "Accent", "Accent");
            BusyChip.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(BusyChip, Dock.Right);
            Model.TextTrimming = TextTrimming.CharacterEllipsis;
            Model.VerticalAlignment = VerticalAlignment.Center;
            var model = new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { BusyChip, Model } };

            CpuLine.SetResourceReference(Shape.StrokeProperty, "Accent");
            GpuLine.SetResourceReference(Shape.StrokeProperty, "AccentLight");
            GpuLine.StrokeDashArray = GpuDash(); // where Accent and AccentLight look alike (Graphite) the dash tells them apart
            _strip.Children.Add(CpuLine);
            _strip.Children.Add(GpuLine);
            _strip.SizeChanged += (_, _) => Draw();
            var strip = new Border { Child = _strip, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 4, 0, 0) };
            strip.SetResourceReference(Border.BackgroundProperty, "AppBackground");
            StackPanel Key(string label, string brush, DoubleCollection? dash = null)
            {
                var swatch = new Line { X2 = 12, StrokeThickness = 1.5, StrokeDashArray = dash, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                swatch.SetResourceReference(Shape.StrokeProperty, brush);
                return new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 0), Children = { swatch, LearningText(label, 10) } };
            }
            GpuKey = Key("GPU", "AccentLight", GpuDash());
            var span = LearningText("60 s", 10);
            DockPanel.SetDock(span, Dock.Right);
            var legend = new DockPanel { Margin = new Thickness(0, 12, 0, 0), Children = { span, new StackPanel { Orientation = Orientation.Horizontal, Children = { Key("CPU", "Accent"), GpuKey } } } };

            foreach (var row in new UIElement[] { Cpu.Row, Ram.Row, Gpu.Row, Vram.Row, Temp.Row, NoGpu, model, legend, strip })
                Body.Children.Add(row);
            Body.Margin = new Thickness(0, 6, 0, 0);
            Root = new Border { Width = 262, Margin = new Thickness(0, 0, 14, 14), Padding = new Thickness(16, 14, 16, 14), BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top, Child = new StackPanel { Children = { head, Body } }, Tag = "PcCard:" + pc.Key };
            Root.SetResourceReference(Border.BackgroundProperty, "Card");
            Root.SetResourceReference(Border.BorderBrushProperty, "Border");
            Root.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        }

        private static void Shown(UIElement e, bool show) => e.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        private static DoubleCollection GpuDash() => [3, 2];

        public void Show(SystemMonitor.PcStats stats)
        {
            Pill.Text = stats.Status switch
            {
                SystemStats.PeerStatus.Offline => "offline or older version", // an older app has no stats port; other ports are not probed
                SystemStats.PeerStatus.Outdated => "update to see stats",
                SystemStats.PeerStatus.Denied => "not your account",
                SystemStats.PeerStatus.Connecting => "connecting…",
                _ => "",
            };
            Shown(PillBox, Pill.Text.Length > 0);
            Shown(Body, stats.Now is not null);
            _history = stats.History;
            if (stats.Now is not { } s)
                return;
            Cpu.Set(s.CpuPct ?? 0, s.CpuPct is { } cpu ? $"{cpu:0}%" : "…"); // none after a gap (SystemStats.CpuGap): one round of "…"
            Ram.Set(s.RamTotal > 0 ? 100.0 * s.RamUsed / s.RamTotal : 0, $"{s.RamUsed / Gb:0.0} / {s.RamTotal / Gb:0.0} GB");
            Shown(Gpu.Row, s.GpuPct is not null);
            Gpu.Set(s.GpuPct ?? 0, $"{s.GpuPct:0}%");
            var vram = s is { VramUsed: { } used, VramTotal: { } total and > 0 } ? (Used: used, Total: total) : ((long Used, long Total)?)null;
            Shown(Vram.Row, vram is not null);
            if (vram is { } v)
                Vram.Set(100.0 * v.Used / v.Total, $"{v.Used / Gb:0.0} / {v.Total / Gb:0.0} GB");
            Shown(Temp.Row, s.GpuTempC is not null);
            Temp.Value.Text = $"{s.GpuTempC:0} °C";
            Shown(NoGpu, s is { GpuPct: null, VramUsed: null, VramTotal: null, GpuTempC: null });
            Model.Text = s.Model is { Length: > 0 } m ? "Model: " + m : "No model loaded";
            Shown(BusyChip, s.Busy);
            Shown(GpuKey, _history.Any(h => h.Gpu is not null));
            Draw();
        }

        // The ring's samples right-aligned over SystemMonitor.History slots, 0-100 % bottom to top (a nominal width before the first layout).
        private void Draw()
        {
            var (w, h) = (_strip.ActualWidth > 0 ? _strip.ActualWidth : 228, _strip.Height);
            var first = SystemMonitor.History - _history.Count;
            PointCollection Line(IEnumerable<(int I, double V)> samples) =>
                new(samples.Select(p => new Point(w * (first + p.I) / (SystemMonitor.History - 1), 3 + (h - 6) * (1 - Math.Clamp(p.V, 0, 100) / 100))));
            CpuLine.Points = Line(_history.Select((s, i) => (i, s.Cpu)));
            GpuLine.Points = Line(_history.Select((s, i) => (i, s.Gpu)).Where(p => p.Gpu is not null).Select(p => (p.i, p.Gpu!.Value)));
        }
    }
}
