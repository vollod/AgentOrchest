using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentOrchestrator.Engine.Mcp;

namespace AgentOrchestrator;

// LM Studio-style MCP Integrations panel in the right column + live composer chips.
public partial class MainWindow
{
    private bool _mcpRefreshQueued;

    private void InitMcp()
    {
        McpManager.Shared.StateChanged += () =>
        {
            if (_mcpRefreshQueued)
                return;
            _mcpRefreshQueued = true;
            _ = Dispatcher.BeginInvoke(() =>
            {
                _mcpRefreshQueued = false;
                RefreshMcpUi();
            });
        };
        McpManager.Shared.LogMessage += msg => _ = Dispatcher.BeginInvoke(() => Log(msg));
        IntegrationsPanel.IsVisibleChanged += (_, _) => SyncIntegrationsToggleState();
        RefreshMcpUi();
        _ = Task.Run(() => McpManager.Shared.InitializeAsync());
    }

    private void StopMcp() => McpManager.Shared.DisconnectAll();

    private void SyncIntegrationsToggleState()
    {
        var open = IntegrationsPanel.IsVisible;
        IntegrationsButton.Tag = open ? "open" : null;
        if (ChatMcpToggle is not null)
            ChatMcpToggle.IsChecked = open;
        if (CodeMcpToggle is not null)
            CodeMcpToggle.IsChecked = open;
    }

    private void Integrations_Click(object sender, RoutedEventArgs e)
    {
        if (IntegrationsPanel.IsVisible)
            ShowWorkerRail();
        else
            ShowColumnPage(IntegrationsPanel);
        SyncIntegrationsToggleState();
    }

    private void IntegrationsClose_Click(object sender, RoutedEventArgs e)
    {
        ShowWorkerRail();
        SyncIntegrationsToggleState();
    }

    private void McpFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        McpFilterHint.Visibility = string.IsNullOrEmpty(McpFilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderMcpPanel();
    }

    private void McpAddEdit_Click(object sender, RoutedEventArgs e)
    {
        var raw = McpConfigStore.ReadRawJson();
        var box = new TextBox
        {
            Text = raw,
            AcceptsReturn = true,
            AcceptsTab = true,
            FontFamily = AppFonts.Mono,
            FontSize = 12,
            MinWidth = 600,
            Height = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 8, 10, 8),
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        var errLine = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0x7A)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        void ValidateLive()
        {
            if (McpConfigStore.TryParseJson(box.Text, out _, out var err))
            {
                errLine.Visibility = Visibility.Collapsed;
            }
            else
            {
                errLine.Text = err;
                errLine.Visibility = Visibility.Visible;
            }
        }
        box.TextChanged += (_, _) => ValidateLive();

        var pathNote = new TextBlock
        {
            Text = Loc.T("mcp.config_path_note", McpConfigStore.ConfigPath),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        pathNote.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        DialogShell? dialog = null;

        var formatBtn = new Button
        {
            Content = Loc.T("mcp.editor.format_btn"),
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(12, 6, 12, 6),
        };
        formatBtn.Click += (_, _) =>
        {
            if (McpConfigStore.TryParseJson(box.Text, out var parsed, out var err) && parsed is not null)
                box.Text = McpConfigStore.Format(parsed);
            else
            {
                errLine.Text = err;
                errLine.Visibility = Visibility.Visible;
            }
        };

        var cancelBtn = new Button
        {
            Content = Loc.T("common.cancel"),
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
        };
        cancelBtn.Click += (_, _) => dialog?.Close();

        var saveBtn = new Button
        {
            Content = Loc.T("mcp.editor.save_connect_btn"),
            Style = (Style)FindResource("PrimaryButton"),
            Padding = new Thickness(14, 6, 14, 6),
        };
        saveBtn.Click += (_, _) =>
        {
            if (!McpConfigStore.TryParseJson(box.Text, out _, out var err))
            {
                errLine.Text = err;
                errLine.Visibility = Visibility.Visible;
                return;
            }
            var text = box.Text;
            dialog?.Close();
            _ = SaveMcpJsonAsync(text);
        };

        var actions = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(formatBtn, Dock.Left);
        DockPanel.SetDock(saveBtn, Dock.Right);
        DockPanel.SetDock(cancelBtn, Dock.Right);
        actions.Children.Add(formatBtn);
        actions.Children.Add(saveBtn);
        actions.Children.Add(cancelBtn);

        var body = new StackPanel
        {
            Children = { pathNote, box, errLine, actions },
        };
        dialog = new DialogShell(this, Loc.T("mcp.editor.title"), body);
        dialog.ShowDialog();
    }

    private async Task SaveMcpJsonAsync(string text)
    {
        var (ok, err) = await McpManager.Shared.SaveRawJsonAndReloadAsync(text);
        if (!ok)
            Toast(err ?? Loc.T("mcp.invalid_json"), "#FF667A");
        else
            Toast(Loc.T("mcp.saved_toast"));
    }

    private async void McpImportLmStudio_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (added, updated, skipped) = await McpManager.Shared.ImportFromLmStudioAndReloadAsync();
            Toast(Loc.T("mcp.imported_toast", added, updated));
            if (skipped > 0)
                Log($"[mcp] skipped {skipped} incomplete entries from LM Studio mcp.json");
        }
        catch (FileNotFoundException)
        {
            Toast(Loc.T("mcp.lms_not_found", McpConfigStore.LmStudioConfigPath), "#F7C873");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Toast(Loc.T("mcp.import_failed", ex.Message), "#FF667A");
        }
    }

    private void RefreshMcpUi()
    {
        if (McpServerList is null)
            return;
        RenderMcpPanel();
        SyncMcpComposerChips();
        SyncIntegrationsToggleState();
    }

    private void RenderMcpPanel()
    {
        McpServerList.Children.Clear();
        var snapshots = McpManager.Shared.GetSnapshots();
        var filter = (McpFilterBox?.Text ?? "").Trim();
        var shown = string.IsNullOrEmpty(filter)
            ? snapshots
            : snapshots.Where(s =>
                s.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                s.ServerTitle.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                s.Config.TransportLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        McpEmptyState.Visibility = snapshots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var srv in shown)
            McpServerList.Children.Add(BuildMcpServerRow(srv));
    }

    private Border BuildMcpServerRow(McpServerSnapshot srv)
    {
        var dotColor = srv.State switch
        {
            McpServerState.Connected => Color.FromRgb(0x3C, 0xBB, 0x72),
            McpServerState.Connecting => Color.FromRgb(0xF7, 0xC8, 0x73),
            McpServerState.Error => Color.FromRgb(0xFF, 0x66, 0x7A),
            _ => Color.FromRgb(0x66, 0x70, 0x85),
        };

        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = new SolidColorBrush(dotColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        var toggle = new ToggleButton
        {
            Style = (Style)FindResource("ToggleSwitch"),
            IsChecked = !srv.Config.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = srv.Config.Disabled ? Loc.T("mcp.enable_tip") : Loc.T("mcp.disable_tip"),
        };
        toggle.Click += (_, _) => _ = McpManager.Shared.SetDisabledAsync(srv.Id, toggle.IsChecked != true);

        var menuBtn = new Button
        {
            Content = "⋯",
            Style = (Style)FindResource("GhostButton"),
            FontSize = 13,
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = Loc.T("mcp.actions_tip"),
        };
        menuBtn.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = menuBtn, Placement = PlacementMode.Bottom };
            var refresh = new MenuItem { Header = Loc.T("mcp.menu.refresh_tools"), IsEnabled = !srv.Config.Disabled };
            refresh.Click += (_, _) => _ = McpManager.Shared.RefreshToolsAsync(srv.Id);
            var restart = new MenuItem { Header = Loc.T("mcp.menu.restart"), IsEnabled = !srv.Config.Disabled };
            restart.Click += (_, _) => _ = McpManager.Shared.RestartServerAsync(srv.Id);
            var edit = new MenuItem { Header = Loc.T("mcp.menu.edit_json") };
            edit.Click += (_, _) => McpAddEdit_Click(menuBtn, new RoutedEventArgs());
            var remove = new MenuItem { Header = Loc.T("mcp.menu.remove") };
            remove.Click += (_, _) => _ = McpManager.Shared.RemoveServerAsync(srv.Id);

            menu.Items.Add(refresh);
            menu.Items.Add(restart);
            menu.Items.Add(edit);
            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuSeparator") });
            menu.Items.Add(remove);
            menu.IsOpen = true;
        };

        var title = new TextBlock
        {
            Text = $"mcp/{srv.Id}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, srv.Config.Disabled ? "Muted" : "TextPrimary");

        var statusLabel = srv.State switch
        {
            McpServerState.Connected => Loc.T("mcp.status.connected_tools", srv.ToolCount, srv.Config.TransportLabel),
            McpServerState.Connecting => Loc.T("mcp.status.connecting", srv.Config.TransportLabel),
            McpServerState.Error => Loc.T("mcp.status.error", srv.Error ?? "connection error"),
            McpServerState.Disabled => Loc.T("mcp.status.disabled", srv.Config.TransportLabel),
            _ => srv.Config.TransportLabel,
        };

        var sub = new TextBlock
        {
            Text = statusLabel,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(15, 2, 0, 0),
        };
        if (srv.State == McpServerState.Error)
            sub.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0x7A));
        else
            sub.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var titleLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { dot, title },
        };

        var leftCol = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleLine, sub },
        };

        var row = new DockPanel();
        DockPanel.SetDock(toggle, Dock.Right);
        DockPanel.SetDock(menuBtn, Dock.Right);
        row.Children.Add(toggle);
        row.Children.Add(menuBtn);
        row.Children.Add(leftCol);

        var card = new Border
        {
            Margin = new Thickness(2, 0, 2, 6),
            Padding = new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1),
            Child = row,
            ToolTip = BuildServerTooltip(srv),
        };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        card.SetResourceReference(Border.CornerRadiusProperty, "ControlRadius");
        return card;
    }

    private static string BuildServerTooltip(McpServerSnapshot srv)
    {
        if (!string.IsNullOrEmpty(srv.Error))
            return $"mcp/{srv.Id} ({srv.Config.TransportLabel})\n{srv.Error}";
        if (srv.Tools.Count > 0)
        {
            var names = string.Join(", ", srv.Tools.Take(8).Select(t => t.OriginalName));
            var more = srv.Tools.Count > 8 ? $" (+{srv.Tools.Count - 8})" : "";
            return $"mcp/{srv.Id} ({srv.Config.TransportLabel})\n{srv.Tools.Count} tools: {names}{more}";
        }
        return srv.Config.IsHttp
            ? $"mcp/{srv.Id} -> {srv.Config.Url}"
            : $"mcp/{srv.Id} -> {srv.Config.Command} {string.Join(" ", srv.Config.Args ?? [])}";
    }

    private void SyncMcpComposerChips()
    {
        var active = McpManager.Shared.GetSnapshots().Where(s => !s.Config.Disabled).ToList();
        var activeCount = active.Count;
        var label = activeCount > 0 ? $"MCP ({activeCount})" : "MCP";
        if (ChatMcpBadge is not null)
            ChatMcpBadge.Text = label;
        if (CodeMcpBadge is not null)
            CodeMcpBadge.Text = label;

        foreach (var panel in new[] { ChatMcpChips, CodeMcpChips })
        {
            if (panel is null)
                continue;
            panel.Children.Clear();
            panel.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var srv in active)
                panel.Children.Add(BuildComposerMcpChip(srv));
        }
    }

    private Border BuildComposerMcpChip(McpServerSnapshot srv)
    {
        var isConnected = srv.State == McpServerState.Connected;
        var isError = srv.State == McpServerState.Error;
        var bg = isError
            ? Color.FromArgb(0x28, 0xFF, 0x66, 0x7A)
            : Color.FromArgb(0x30, 0x3B, 0x82, 0xF6);
        var border = isError
            ? Color.FromArgb(0x88, 0xFF, 0x66, 0x7A)
            : Color.FromArgb(0x66, 0x60, 0xA5, 0xFA);

        var nameText = new TextBlock
        {
            Text = srv.Id,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(isError ? Color.FromRgb(0xFF, 0x9E, 0xAA) : Color.FromRgb(0x93, 0xC5, 0xFD)),
        };

        var dismissBtn = new Button
        {
            Content = "×",
            Style = (Style)FindResource("BareButton"),
            FontSize = 12,
            Padding = new Thickness(5, 0, 2, 1),
            Margin = new Thickness(2, 0, 0, 0),
            Foreground = new SolidColorBrush(isError ? Color.FromRgb(0xFF, 0x9E, 0xAA) : Color.FromRgb(0x93, 0xC5, 0xFD)),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = Loc.T("mcp.disable_tip"),
        };
        dismissBtn.Click += (_, e) =>
        {
            e.Handled = true;
            _ = McpManager.Shared.SetDisabledAsync(srv.Id, true);
        };

        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { nameText, dismissBtn },
        };

        var chip = new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 4, 2),
            Margin = new Thickness(0, 0, 4, 2),
            Cursor = Cursors.Hand,
            Child = inner,
            ToolTip = isConnected
                ? Loc.T("mcp.chip_connected_tip", srv.Id, srv.ToolCount)
                : BuildServerTooltip(srv),
        };
        chip.MouseLeftButtonUp += (_, _) =>
        {
            if (!IntegrationsPanel.IsVisible)
            {
                ShowColumnPage(IntegrationsPanel);
                SyncIntegrationsToggleState();
            }
        };
        return chip;
    }
}
