using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace AgentOrchestrator;

// The model's to-do list over each view's message box, as Claude shows it: the shown conversation's last `todo` call
// (its saved Todo, the phone's TODO card too). Rebuilt when a todo arrives (KeepWebTodo) and when the shown chat or the running
// reply changes (RefreshSidebarList); collapsed while the conversation has none. While its reply runs and the model marked no
// item '[-]', the first open one spins. The grab bar on top folds both cards (AppSettings.TodoCollapsed) to the current item
// alone, in the message box's rounder shape, sliding between the two heights.
public partial class MainWindow
{
    private void TodoHandle_Click(object sender, RoutedEventArgs e)
    {
        _settings.TodoCollapsed = !_settings.TodoCollapsed;
        _settings.Save();
        RefreshTodoCards(slide: true);
    }

    private void RefreshTodoCards(bool slide = false)
    {
        var folded = _settings.TodoCollapsed;
        foreach (var (card, handle, scroll, list, conv) in new[] { (ChatTodo, ChatTodoHandle, ChatTodoScroll, ChatTodoList, _chatConv), (CodeTodo, CodeTodoHandle, CodeTodoScroll, CodeTodoList, _codeConv) })
        {
            var from = scroll.ActualHeight;
            list.Children.Clear();
            var items = conv is null ? null : _store.Get(conv.Id)?.Todo;
            card.Visibility = items is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            if (folded)
                card.ClearValue(Border.CornerRadiusProperty); // the ChatBox style's radius
            else
                card.CornerRadius = new CornerRadius(10);
            AutomationProperties.SetName(handle, folded ? "Expand to-do list" : "Collapse to-do list");
            handle.ToolTip = folded ? "Show the whole to-do list" : "Show only the current item";
            if (items is not { Count: > 0 })
                continue;
            var spin = conv!.Id == RunningId && !items.Any(t => t.State == "doing") ? items.FindIndex(t => t.State != "done") : -1;
            var states = items.Select((t, n) => n == spin ? "doing" : t.State).ToList();
            var now = states.IndexOf("doing");
            if (now < 0)
                now = states.FindIndex(s => s != "done");
            if (!folded)
                for (var n = 0; n < items.Count; n++)
                    list.Children.Add(TodoRow(items[n].Text, states[n]));
            else if (now >= 0)
                list.Children.Add(TodoRow(items[now].Text, states[now], $"{now + 1} of {items.Count}"));
            else
                list.Children.Add(TodoRow($"All done ({items.Count})", "done"));
            if (slide && SystemParameters.ClientAreaAnimation && card.IsVisible && WindowState != WindowState.Minimized)
                SlideTodo(scroll, from);
        }
    }

    // ~200 ms, decelerating, from the old height to the new one; the scroll bar hides while the height is in between.
    private static void SlideTodo(ScrollViewer scroll, double from)
    {
        scroll.BeginAnimation(HeightProperty, null);
        scroll.UpdateLayout();
        var slide = new DoubleAnimation(from, scroll.ActualHeight, TimeSpan.FromMilliseconds(200)) { EasingFunction = Decelerate };
        slide.Completed += (_, _) =>
        {
            scroll.BeginAnimation(HeightProperty, null);
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        };
        scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        scroll.BeginAnimation(HeightProperty, slide);
    }

    // One item: a filled check (done), a spinning arc (doing) or a dashed ring (pending), then its text and, folded, its place
    // in the list. Tag is the state.
    private static FrameworkElement TodoRow(string text, string state, string? place = null)
    {
        var icon = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        Shape Add(Shape s, string brushKey, DependencyProperty property)
        {
            s.SetResourceReference(property, brushKey);
            icon.Children.Add(s);
            return s;
        }
        if (state == "done")
        {
            Add(new Ellipse(), "Muted", Shape.FillProperty);
            Add(new Path { Data = Geometry.Parse("M4.6,8.3 L7,10.6 L11.4,5.7"), StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round }, "Panel", Shape.StrokeProperty);
        }
        else if (state == "doing")
        {
            Add(new Ellipse { StrokeThickness = 2, Margin = new Thickness(1), Opacity = 0.3 }, "Muted", Shape.StrokeProperty);
            var spin = new RotateTransform();
            var arc = Add(new Ellipse { StrokeThickness = 2, Margin = new Thickness(1), StrokeDashArray = [4.5, 100], StrokeDashCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = spin }, "TextPrimary", Shape.StrokeProperty);
            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever });
            arc.Unloaded += (_, _) => spin.BeginAnimation(RotateTransform.AngleProperty, null); // the row rebuilt: its clock stops with it
        }
        else
            Add(new Ellipse { StrokeThickness = 1.4, Margin = new Thickness(1), StrokeDashArray = [2, 2] }, "Muted", Shape.StrokeProperty);
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, state == "doing" ? "TextPrimary" : "Muted");
        DockPanel.SetDock(icon, Dock.Left);
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 10), Tag = state, Children = { icon } };
        if (place is not null)
        {
            var count = new TextBlock { Text = place, FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
        }
        row.Children.Add(label);
        AutomationProperties.SetName(row, text);
        return row;
    }
}
