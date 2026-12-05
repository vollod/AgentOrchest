using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentOrchestrator;

// The Code composer's command permissions (left of Search): when the sandboxed run_command asks before it runs. Saved
// (AppSettings.CommandPermissions) and sent with every Code turn and project run as the request's "permissions".
public partial class MainWindow
{
    private static readonly (string Value, string LabelKey, string HelpKey)[] PermissionModes =
    {
        ("ask", "permissions.ask.label", "permissions.ask.help"),
        ("safe", "permissions.safe.label", "permissions.safe.help"),
        ("all", "permissions.all.label", "permissions.all.help"),
    };

    private static string PermissionsTip =>
        Loc.T("permissions.tip", string.Join("\n\n", PermissionModes.Select(m => $"{Loc.T(m.LabelKey)}: {Loc.T(m.HelpKey)}")));

    private void RefreshPermissions()
    {
        var mode = PermissionModes.FirstOrDefault(m => m.Value == _settings.CommandPermissions);
        if (mode.Value is null)
            mode = PermissionModes[1];
        CodePermissionsText.Text = Loc.T("permissions.button", Loc.T(mode.LabelKey));
        CodePermissionsButton.IsChecked = mode.Value != "safe"; // lit when it differs from the default
        CodePermissionsButton.ToolTip = PermissionsTip;
    }

    private void Permissions_Click(object sender, RoutedEventArgs e)
    {
        RefreshPermissions(); // a ToggleButton flips itself on click
        var menu = NewPresetMenu(CodePermissionsButton);
        menu.Placement = PlacementMode.Top; // a dropup: the composer sits at the window's bottom
        foreach (var (value, labelKey, helpKey) in PermissionModes)
        {
            var item = PresetItem(Loc.T(labelKey), () => SetPermissions(value));
            item.IsChecked = _settings.CommandPermissions == value;
            item.ToolTip = Loc.T(helpKey);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SetPermissions(string value)
    {
        _settings.CommandPermissions = value;
        _settings.Save();
        RefreshPermissions();
        // a running turn read its mode when it started: tell it the change
        ToTurn(CurrentAnyAsker, System.Text.Json.JsonSerializer.Serialize(new { permissions = value }));
    }
}
