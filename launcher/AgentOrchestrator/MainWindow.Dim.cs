using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace AgentOrchestrator;

// While a popup window (DialogShell: Settings, confirms, prompts) is open over this window, its content is blurred and
// dimmed, fading over 150 ms (none when Windows' animations are off). Counted, so nested popups keep it until the last
// closes; then the blur is removed (Effect = null), so it costs nothing normally. Menus, tooltips and Popups are not windows
// and never dim. The in-app browser and terminal are native windows, so they stay sharp over the blur.
public partial class MainWindow
{
    private int _dimCount;
    private Border? _dimOverlay;

    internal void DimBehind(bool on)
    {
        var was = _dimCount > 0;
        _dimCount = Math.Max(0, _dimCount + (on ? 1 : -1));
        var dim = _dimCount > 0;
        if (dim == was || Content is not Grid root)
            return;
        if (_dimOverlay is null)
        {
            // Black at 30%: dims every theme alike (the window's own shade would wash a light theme out instead of dimming it).
            _dimOverlay = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            Grid.SetRowSpan(_dimOverlay, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(_dimOverlay, Math.Max(1, root.ColumnDefinitions.Count));
            Panel.SetZIndex(_dimOverlay, int.MaxValue);
            root.Children.Add(_dimOverlay);
        }
        var overlay = _dimOverlay;
        if (dim)
        {
            root.Effect ??= new BlurEffect { Radius = 0 };
            overlay.Visibility = Visibility.Visible;
        }
        var blur = (BlurEffect)root.Effect!;
        double opacity = dim ? 0.3 : 0, radius = dim ? 5 : 0;
        void Clear()
        {
            if (_dimCount > 0) // a popup opened while this one faded out
                return;
            root.Effect = null;
            overlay.Visibility = Visibility.Collapsed;
        }
        if (!SystemParameters.ClientAreaAnimation)
        {
            overlay.BeginAnimation(OpacityProperty, null);
            blur.BeginAnimation(BlurEffect.RadiusProperty, null);
            (overlay.Opacity, blur.Radius) = (opacity, radius);
            if (!dim)
                Clear();
            return;
        }
        var time = TimeSpan.FromMilliseconds(150);
        var fade = new DoubleAnimation(opacity, time);
        if (!dim)
            fade.Completed += (_, _) => Clear();
        overlay.BeginAnimation(OpacityProperty, fade);
        blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(radius, time));
    }

    // --run-smoke (App.xaml.cs): two nested popups dim the window until the last closes; then no effect is left.
    internal async Task<bool> DimSmoke()
    {
        bool Fail(string why) { Console.Error.WriteLine("dim-smoke: " + why); return false; }
        static Task Settle() => Task.Delay(400); // past the 150 ms fade
        var root = (UIElement)Content;
        bool Dimmed() => root.Effect is BlurEffect { Radius: > 0 } && _dimOverlay is { Visibility: Visibility.Visible, Opacity: > 0 };
        await Settle();
        if (root.Effect is not null)
            return Fail($"dimmed before any popup ({_dimCount})");
        var (outer, inner) = (BuildAskDialog("Save preset", "Name it.", "Save", "").Dialog, BuildAskDialog("Rename", "Name it.", "OK", "").Dialog);
        outer.ShowActivated = inner.ShowActivated = false; // never ShowDialog: it would block the run
        outer.Show();
        inner.Show();
        await Settle();
        if (!Dimmed())
            return Fail("not blurred and dimmed behind two popups");
        inner.Close();
        await Settle();
        if (!Dimmed())
            return Fail("the inner popup's close lifted the dim while the outer is open");
        outer.Close();
        await Settle();
        return root.Effect is null && _dimOverlay?.Visibility == Visibility.Collapsed || Fail("the blur or dim is left after the last popup closed");
    }
}
