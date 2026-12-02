using System.Windows;
using System.Windows.Media;

namespace AgentOrchestrator;

// The call's voice, drawn: a lit accent sphere through 64 radial points whose radii follow the 24 band energies (mirrored left and
// right, smoothed round the ring so it moves in curves, eased per frame), over a soft radial bloom. Quiet: it breathes and
// wobbles. Listening (the mic): a dimmer, smaller swing. Thinking: a bulge travels round it with a shimmer along its outline.
// Paused: grey and still. Animates through CompositionTarget.Rendering only while visible; the brushes follow the theme's
// Accent and Muted resources. Turn-taking cues only move it: it holds through a pause, nods when a phrase is sent, breathes in
// before speaking and settles after, ripples when a step of the work lands, and spins faster while the model writes.
internal sealed class CallVisualizer : FrameworkElement
{
    internal const int Points = 64;
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(CallVisualizer),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((CallVisualizer)d)._brushes = null));
    public static readonly DependencyProperty GreyProperty = DependencyProperty.Register(nameof(Grey), typeof(Brush), typeof(CallVisualizer),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((CallVisualizer)d)._brushes = null));
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush Grey { get => (Brush)GetValue(GreyProperty); set => SetValue(GreyProperty, value); }

    private readonly double[] _radii = new double[Points], _aim = new double[Points], _scratch = new double[Points]; // eased swing per point, 0..1
    private readonly Point[] _pts = new Point[Points], _controls = new Point[Points * 3]; // reused every frame
    private float[] _bands = new float[24];
    private bool _speaking;
    private double _lastFeed = -1, _time, _lastFrame = -1, _glow, _paused, _voice;
    // the cues: _swell is the body's extra size (0.05 holding, 0.07 breathing in, a nod kicks it to 0.11)
    private bool _hold, _inhale;
    private double _holdAt, _swell, _exhaleUntil = -1, _spin, _spinRate = 1.4, _wroteAt = -1;
    private readonly List<Wave> _waves = new(8);

    // A ripple's draw: its origin, size (a fraction of the orb's), speed (rad/s), wavenumber, width (rad), the far side's share, its side.
    internal readonly record struct Wave(double Start, double A0, double Amp, double Speed, double K, double W, double Bias, int Side);
    private Look? _brushes;
    private CallState _state = CallState.Listening;

    // Built once per accent, frozen; only the halo (its stops follow the body's edge) and the thinking shimmer (it turns) are per frame.
    private sealed record Look(Color Accent, Brush Fill, Brush Grey, Brush Shade, Brush Spec, Pen Rim);

    internal int RenderCount { get; private set; } // --ui-smoke: frames drawn
    internal int Holds { get; private set; }       // --ui-smoke: the cues given
    internal int Nods { get; private set; }
    internal int Inhales { get; private set; }
    internal bool Holding => _hold;
    internal bool Inhaling => _inhale;

    public CallVisualizer()
    {
        SetResourceReference(AccentProperty, "Accent");
        SetResourceReference(GreyProperty, "Muted");
        IsVisibleChanged += (_, _) =>
        {
            CompositionTarget.Rendering -= Frame;
            _lastFrame = -1;
            if (IsVisible)
                CompositionTarget.Rendering += Frame;
        };
    }

    internal CallState State
    {
        get => _state;
        set
        {
            if (value != _state)
            {
                if (_state == CallState.Speaking && value is CallState.Listening or CallState.Paused)
                    _exhaleUntil = _time + 1.4; // the voice settles out instead of snapping to idle
                _hold = _inhale = false; // a hold or a breath lasts only in the state it was cued in
                if (value == CallState.Idle)
                {
                    _swell = 0;
                    _exhaleUntil = _wroteAt = -1;
                    _spinRate = 1.4;
                    _waves.Clear();
                }
            }
            _state = value;
            InvalidateVisual();
        }
    }

    internal void Feed(float[] bands, bool speaking)
    {
        (_bands, _speaking, _lastFeed) = (bands, speaking, _time);
    }

    // A step of the work landed (a tool started or finished, a hand-off): a ripple from the top. 1 normal, ~0.7 a finished step, ~1.2 a hand-off.
    internal void Ripple(double strength = 1)
    {
        static double U(double lo, double hi) => lo + (hi - lo) * Random.Shared.NextDouble();
        _waves.Add(new(_time, -Math.PI / 2 + U(-0.5, 0.5), strength * U(0.022, 0.034), U(2.6, 3.8), U(5, 8), U(0.22, 0.34), U(0.55, 1), Random.Shared.Next(2) * 2 - 1));
    }

    // The model is writing (any delta): the thinking spin runs faster for a moment.
    internal void Writing() => _wroteAt = _time;

    // The mic went quiet (true) or heard a voice again (false): through a pause the voice's shape eases out slowly and the body
    // gathers, so a breath mid-sentence does not read as the end of the turn. It lets go by itself after 2.5 s.
    internal void Hold(bool on)
    {
        if (on && !_hold)
            Holds++;
        (_hold, _holdAt) = (on, _time);
    }

    // A phrase was sent: one quick swell, the "mm-hm", before thinking shows.
    internal void Nod()
    {
        Nods++;
        (_hold, _swell) = (false, 0.11);
    }

    // The reply's first sentence is with the voice: the body breathes in until it speaks.
    internal void Inhale()
    {
        Inhales++;
        _inhale = true;
    }

    // The swing each point aims for: point i and its mirror (63 - i) read the same band, low bands at the top; the bands are
    // interpolated between, the high ones lifted (a voice is mostly low), and the whole blob swells a little with the loudness.
    internal static double[] Targets(float[] bands, int points = Points) => Targets(bands, new double[points]);

    internal static double[] Targets(float[] bands, double[] targets)
    {
        Array.Clear(targets);
        if (bands.Length == 0)
            return targets;
        var mean = bands.Average();
        var points = targets.Length;
        var half = points / 2;
        for (var i = 0; i < points; i++)
        {
            var j = i < half ? i : points - 1 - i;
            var at = (double)j / (half - 1) * (bands.Length - 1);
            int lo = (int)Math.Floor(at), hi = Math.Min(lo + 1, bands.Length - 1);
            var level = bands[lo] + (bands[hi] - bands[lo]) * (at - lo);
            targets[i] = Math.Clamp(level * (1 + 0.6 * at / Math.Max(1, bands.Length - 1)) * 0.75 + mean * 0.35, 0, 1);
        }
        return targets;
    }

    // A gentle blur round the ring (two passes of [1,2,1]/4, wrapping), in place, so the voice moves in curves, not facets.
    internal static void Smooth(double[] a, double[] scratch)
    {
        var n = a.Length;
        for (var pass = 0; pass < 2; pass++)
        {
            Array.Copy(a, scratch, n);
            for (var i = 0; i < n; i++)
                a[i] = (scratch[(i - 1 + n) % n] + 2 * scratch[i] + scratch[(i + 1) % n]) / 4;
        }
    }

    // The bloom behind the body: wider than it, but never past the square's edge.
    internal static double HaloRadius(double mean, double size) => Math.Min(mean * 1.45, size * 0.47);

    // Toward the target, frame-rate independent: a quick rise (a syllable lands at once), a slower fall. Never overshoots.
    internal static double Ease(double current, double target, double dt, double fall = 7) => Toward(current, target, target > current ? 18 : fall, dt);

    internal static double Toward(double current, double target, double rate, double dt) => current + (target - current) * (1 - Math.Exp(-rate * Math.Max(0, dt)));

    // The body's swell: in at 5/s, back at 6/s.
    internal static double Swell(double current, double target, double dt) => Toward(current, target, target > current ? 5 : 6, dt);

    // The thinking bulge's turn, integrated so a change of speed never jumps it: 1.4 rad/s, eased toward 3.2 while the model writes.
    internal static (double Spin, double Rate) Turn(double spin, double rate, bool writing, double dt)
    {
        rate = Toward(rate, writing ? 3.2 : 1.4, 4, dt);
        return (spin + rate * Math.Max(0, dt), rate);
    }

    // A ripple's push at angle a, rt s after it started: a wave packet running round from its origin (one side stronger unless
    // bias is 1), widening and fading, over a quick bump at the origin itself. Gone after 1.8 s.
    internal static double RippleAt(in Wave w, double a, double rt, double size)
    {
        if (rt is < 0 or >= 1.8)
            return 0;
        var d = Math.IEEERemainder(a - w.A0, 2 * Math.PI);
        var dir = Math.Sign(d) == w.Side ? 1 : w.Bias;
        d = Math.Abs(d);
        double f = rt * w.Speed, width = w.W + rt * 0.45;
        var packet = Math.Exp(-(d - f) * (d - f) / (2 * width * width));
        var bump = Math.Exp(-d * d / (2 * 0.3 * 0.3)) * Math.Exp(-rt * 9);
        return size * w.Amp * Math.Exp(-rt * 2.1) * dir * (packet * Math.Cos(w.K * (d - f)) + bump * 1.4);
    }

    private void Frame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime.TotalSeconds : _time + 1 / 60.0;
        if (now == _lastFrame)
            return; // Rendering can fire twice for one frame
        var dt = _lastFrame < 0 ? 1 / 60.0 : Math.Min(0.1, now - _lastFrame);
        _lastFrame = now;
        _time += dt;
        var live = _state is CallState.Listening or CallState.Speaking && _time - _lastFeed < 0.25; // levels stop: settle to idle
        if (live)
            Smooth(Targets(_bands, _aim), _scratch);
        else
            Array.Clear(_aim);
        if (_hold && _time - _holdAt >= 2.5)
            _hold = false; // a noise, no phrase
        var settle = _time < _exhaleUntil ? 1.8 : 7; // after speaking: the voice eases out
        var fall = _hold ? 1.6 : settle;
        for (var i = 0; i < Points; i++)
            _radii[i] = Ease(_radii[i], _aim[i], dt, fall);
        _glow = Ease(_glow, live ? _bands.Average() : 0, dt, settle);
        // the voice's reach (a wider swing, brighter): eased, so it settles with the swing rather than stepping down to the mic's
        var listening = _state == CallState.Listening || _state == CallState.Speaking && !_speaking;
        _voice = Ease(_voice, listening ? 0 : 1, dt, settle);
        _paused = Ease(_paused, _state == CallState.Paused ? 1 : 0, dt * 0.4);
        _swell = Swell(_swell, _inhale ? 0.07 : _hold ? 0.05 : 0, dt);
        (_spin, _spinRate) = Turn(_spin, _spinRate, _state == CallState.Thinking && _time - _wroteAt < 0.4, dt);
        for (var i = _waves.Count - 1; i >= 0; i--)
            if (_time - _waves[i].Start >= 1.8)
                _waves.RemoveAt(i);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        RenderCount++;
        double w = ActualWidth, h = ActualHeight, size = Math.Min(w, h);
        if (size <= 0)
            return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // the whole square takes the click
        var b = _brushes ??= MakeBrushes();
        var center = new Point(w / 2, h / 2);
        var p = _paused;
        var swing = size * (0.07 + 0.05 * _voice);             // ~13 px on the mic, ~22 px for the voice at 185 px
        var baseR = size * 0.335 * (1 - 0.08 * p) * (1 + 0.025 * Math.Sin(_time * 2 * Math.PI / 3.6) * (1 - p)) * (1 + _swell);
        var thinking = _state == CallState.Thinking;
        var spin = _spin;
        double sum = 0;
        for (var i = 0; i < Points; i++)
        {
            var a = -Math.PI / 2 + 2 * Math.PI * (i + 0.5) / Points;
            var wobble = size * 0.008 * Math.Sin(3 * a + _time * 0.9) * Math.Sin(2 * a - _time * 0.6) * (1 - p); // alive, never a perfect circle
            var bulge = thinking ? size * 0.05 * Math.Pow(Math.Max(0, Math.Cos(a - spin)), 6) : 0;
            double ripple = 0;
            foreach (var wave in _waves)
                ripple += RippleAt(wave, a, _time - wave.Start, size);
            var radius = baseR + wobble + bulge + ripple * (1 - p) + _radii[i] * swing;
            sum += radius;
            _pts[i] = new Point(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
        }
        var mean = sum / Points;
        var shape = Blob(_pts, _controls);
        // the bloom: brightens with the voice and falls away smoothly from the body's edge, so no ring shows
        var halo = HaloRadius(mean, size);
        var edge = Math.Min(0.92, mean / halo);
        var haloFill = new RadialGradientBrush(new GradientStopCollection(4) { new(A(b.Accent, 0.40), 0), new(A(b.Accent, 0.30), edge * 0.96),
            new(A(b.Accent, 0.12), edge + (1 - edge) * 0.45), new(A(b.Accent, 0), 1) });
        haloFill.Freeze();
        dc.PushOpacity((0.45 + 0.55 * Math.Min(1, _glow * 1.6)) * (1 - 0.6 * p) * (0.75 + 0.25 * _voice));
        dc.DrawEllipse(haloFill, null, center, halo, halo);
        dc.Pop();
        // the body: lit from the top left; greyed as it pauses, the light and shade going on top so it keeps its form
        dc.PushOpacity(0.84 + 0.16 * _voice);
        dc.DrawGeometry(b.Fill, null, shape);
        if (p > 0.01)
        {
            dc.PushOpacity(p * 0.88);
            dc.DrawGeometry(b.Grey, null, shape);
            dc.Pop();
        }
        dc.DrawGeometry(b.Shade, null, shape); // filling the shape is the clip
        dc.PushOpacity(1 - 0.5 * p);
        dc.DrawGeometry(b.Spec, null, shape);
        dc.Pop();
        dc.DrawGeometry(null, b.Rim, shape);
        dc.Pop();
        // thinking: a highlight turning round the rim, struck on the blob's own outline: a soft halo, then the bright thread
        if (thinking)
        {
            double ax = Math.Cos(spin) * mean * 1.8, ay = Math.Sin(spin) * mean * 1.8;
            var shimmer = new LinearGradientBrush(new GradientStopCollection(3) { new(A(Colors.White, 0), 0.64), new(A(Colors.White, 0.9), 0.79), new(A(Colors.White, 0), 0.92) },
                new Point(center.X - ax, center.Y - ay), new Point(center.X + ax, center.Y + ay)) { MappingMode = BrushMappingMode.Absolute };
            shimmer.Freeze();
            var width = Math.Min(2.2, 0.012 * size);
            foreach (var (k, alpha) in Strokes)
            {
                dc.PushOpacity(alpha);
                dc.DrawGeometry(null, new Pen(shimmer, width * k), shape);
                dc.Pop();
            }
        }
    }

    private static readonly (double Width, double Alpha)[] Strokes = [(3, 0.16), (1.9, 0.30), (1, 0.85)];

    private static Color A(Color c, double a) => Color.FromArgb((byte)(a * 255), c.R, c.G, c.B);

    // A closed Catmull-Rom curve through the points, as Béziers (the control points go in the reused buffer).
    private static StreamGeometry Blob(Point[] p, Point[] controls)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(p[0], true, true);
            var n = p.Length;
            for (var i = 0; i < n; i++)
            {
                Point p0 = p[(i - 1 + n) % n], p1 = p[i], p2 = p[(i + 1) % n], p3 = p[(i + 2) % n];
                controls[i * 3] = new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6);
                controls[i * 3 + 1] = new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6);
                controls[i * 3 + 2] = p2;
            }
            c.PolyBezierTo(controls, true, true);
        }
        g.Freeze();
        return g;
    }

    // Relative to the blob's bounds, which sit on its mean circle: the body's light, the shade toward the bottom right, the
    // specular spot at the top left, the rim.
    private Look MakeBrushes()
    {
        var accent = (Accent as SolidColorBrush)?.Color ?? Colors.SteelBlue;
        var grey = (Grey as SolidColorBrush)?.Color ?? Colors.Gray;
        static Color Mix(Color c, Color d, double t) => Color.FromRgb((byte)(c.R + (d.R - c.R) * t), (byte)(c.G + (d.G - c.G) * t), (byte)(c.B + (d.B - c.B) * t));
        Color light = Mix(accent, Colors.White, 0.45), white = Colors.White;
        var fill = new RadialGradientBrush { GradientOrigin = new Point(0.38, 0.3), Center = new Point(0.45, 0.4), RadiusX = 0.7, RadiusY = 0.7,
            GradientStops = { new(A(light, 0.95), 0), new(A(accent, 0.9), 0.55), new(A(Mix(accent, Colors.Black, 0.25), 0.8), 1) } };
        var shade = new LinearGradientBrush(new GradientStopCollection { new(A(white, 0.14), 0), new(A(white, 0), 0.42), new(A(Colors.Black, 0.30), 1) },
            new Point(0, 0), new Point(0.925, 1.05));
        var spec = new RadialGradientBrush { GradientOrigin = new Point(0.33, 0.28), Center = new Point(0.33, 0.28), RadiusX = 0.39, RadiusY = 0.39,
            GradientStops = { new(A(white, 0.30), 0), new(A(white, 0.07), 0.4), new(A(white, 0), 1) } };
        var greyFill = new SolidColorBrush(grey);
        var rim = new Pen(new SolidColorBrush(A(light, 0.16)), 1.2);
        foreach (var f in new Freezable[] { fill, shade, spec, greyFill, rim })
            f.Freeze();
        return new(accent, fill, greyFill, shade, spec, rim);
    }

    // --self-test: the curve maths.
    internal static void SelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("Call visualizer self-test failed: " + what);
        }
        Check(Targets(new float[24]).All(t => t == 0) && Targets([]).Length == Points, "silence: no swing");
        Check(Targets(Enumerable.Repeat(1f, 24).ToArray()).All(t => t == 1), "full: full swing, clamped");
        var ramp = Targets(Enumerable.Range(0, 24).Select(i => i / 23f).ToArray());
        Check(Enumerable.Range(0, Points).All(i => ramp[i] == ramp[Points - 1 - i]), "mirrored left and right");
        Check(ramp[0] < ramp[Points / 2 - 1] && Enumerable.Range(1, Points / 2 - 1).All(i => ramp[i] >= ramp[i - 1]), "low bands at the top, rising smoothly to the high ones");
        var one = new float[24];
        one[0] = 1;
        var top = Targets(one);
        Check(top[0] > top[Points / 4] && top[Points / 4] == top[Points / 2 - 1], "a low band moves the top, the rest only with the loudness");
        var up = Ease(0, 1, 1 / 60.0);
        var down = 1 - Ease(1, 0, 1 / 60.0); // the distance fallen
        Check(up is > 0.2 and < 0.35 && down is > 0.05 and < 0.15, $"one frame: up {up:0.00}, down {down:0.00}");
        double x = 0;
        for (var i = 0; i < 60; i++)
            x = Ease(x, 1, 1 / 60.0);
        Check(x is > 0.99 and <= 1 && Ease(0.5, 0.5, 1) == 0.5 && Ease(0.2, 1, 0) == 0.2 && Ease(0, 1, 10) <= 1, $"converges without overshooting: {x:0.000}");
        Check(Math.Abs(Ease(0, 1, 1 / 30.0) - Ease(Ease(0, 1, 1 / 60.0), 1, 1 / 60.0)) < 1e-9, "frame-rate independent");
        var ring = Targets(one);
        var before = ring.Average();
        Smooth(ring, new double[Points]);
        Check(Math.Abs(ring.Average() - before) < 1e-12 && ring[0] < top[0] && Math.Abs(ring[Points / 2 - 1] - top[Points / 2 - 1]) < 1e-12, "smoothing rounds a peak off and keeps the ring's mean");
        Check(HaloRadius(50, 185) == 50 * 1.45 && HaloRadius(0.4 * 185, 185) == 0.47 * 185, "the halo is the body's 1.45 times, clamped to 0.47 of the size");

        // the cues
        var wave = new Wave(0, -Math.PI / 2, 0.03, 3, 6, 0.28, 1, 1);
        double At(int i, double rt) => RippleAt(wave, -Math.PI / 2 + 2 * Math.PI * (i + 0.5) / Points, rt, 100);
        var first = Enumerable.Range(0, Points).Select(i => Math.Abs(At(i, 0.01))).ToArray();
        var peak = Array.IndexOf(first, first.Max());
        Check(first.Max() > 100 * 0.03 && (peak <= 2 || peak >= Points - 3), $"a ripple starts largest at its origin: {first.Max():0.00} at point {peak}");
        Check(Enumerable.Range(0, Points).All(i => At(i, 1.8) == 0 && At(i, 2.5) == 0) && Enumerable.Range(0, Points).Any(i => At(i, 1.7) != 0), "a ripple is gone at 1.8 s");
        var tilted = wave with { A0 = -Math.PI / 2 + 0.3 };
        Check(new[] { 0.01, 0.3, 0.9, 1.5 }.All(rt => new[] { 0.1, 0.7, 1.9, 3 }.All(x => Math.Abs(RippleAt(tilted, tilted.A0 + x, rt, 100) - RippleAt(tilted, tilted.A0 - x, rt, 100)) < 1e-9)),
            "a ripple with bias 1 is symmetric about its origin");
        var leaning = wave with { Bias = 0.5 };
        Check(Math.Abs(RippleAt(leaning, -Math.PI / 2 - 0.2, 0.1, 100)) < Math.Abs(RippleAt(leaning, -Math.PI / 2 + 0.2, 0.1, 100)), "a ripple's far side is weaker by its bias");
        double nod = 0.11, breath = 0;
        for (var i = 0; i < 60; i++)
            (nod, breath) = (Swell(nod, 0, 1 / 60.0), Swell(breath, 0.07, 1 / 60.0));
        var held = breath;
        for (var i = 0; i < 60; i++)
            breath = Swell(breath, 0, 1 / 60.0);
        Check(nod is >= 0 and < 0.0011 && held > 0.069 && breath is >= 0 and < 0.0007, $"the swells return within a second: nod {nod:0.0000}, breath {held:0.000} then {breath:0.0000}");
        double spin = 0, rate = 1.4, step = 1.4 / 60, worst = 0, fastest = 0;
        for (var i = 0; i < 120; i++)
        {
            var (next, r) = Turn(spin, rate, i < 60, 1 / 60.0);
            worst = Math.Max(worst, Math.Abs(next - spin - step));
            (step, spin, rate, fastest) = (next - spin, next, r, Math.Max(fastest, r));
        }
        Check(worst < 0.003 && fastest > 3 && rate < 1.5, $"the spin speeds up and back without a jump: worst step change {worst:0.0000}, fastest {fastest:0.00}, after {rate:0.00}");
    }
}
