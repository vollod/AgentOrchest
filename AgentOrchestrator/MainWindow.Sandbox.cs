using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace AgentOrchestrator;

// The command sandbox (Sandbox.cs): every model command runs in a Windows AppContainer the engine sets up.
// The launcher answers approval requests, keeps the network setting, and runs the setup: hiding HKCU\Environment
// from containers (in-process as the user), then letting them list drive roots and read installed tools (elevated via --sandbox-setup).
public partial class MainWindow
{
    private readonly Dictionary<string, HashSet<(string Kind, string Key)>> _similarAllowed = new();

    private void AnswerApproval(JsonElement ev)
    {
        var (kind, detail, reason, key) = (Str(ev, "kind"), Str(ev, "detail"), Str(ev, "reason"), Str(ev, "key"));
        var conversation = RunningId ?? "";
        var similar = kind != "git" && key.Length > 0;
        bool allow;
        if (similar && _similarAllowed.TryGetValue(conversation, out var rules) && rules.Contains((kind, key)))
        {
            allow = true;
            Log($"Sandbox: allowed {kind} for {key} (similar allowed earlier in this chat): {detail.Split('\n').LastOrDefault()}");
        }
        else
        {
            var (title, what, yes, no) = kind switch
            {
                "command" => (Loc.T("sandbox.approval.command.title"), Loc.T("sandbox.approval.command.what"), Loc.T("sandbox.approval.allow_once"), Loc.T("sandbox.approval.deny")),
                "network" => (Loc.T("sandbox.approval.network.title"), Loc.T("sandbox.approval.network.what"), Loc.T("sandbox.approval.allow_once"), Loc.T("sandbox.approval.deny")),
                "unsandboxed" => (Loc.T("sandbox.approval.unsandboxed.title"), Loc.T("sandbox.approval.unsandboxed.what"), Loc.T("sandbox.approval.run_it"), Loc.T("sandbox.approval.deny")),
                "computer" => (Loc.T("sandbox.approval.computer.title"), Loc.T("sandbox.approval.computer.what"), Loc.T("sandbox.approval.allow_reply"), Loc.T("sandbox.approval.deny")),
                "git" => (Loc.T("sandbox.approval.git.title"), Loc.T("sandbox.approval.git.what"), Loc.T("sandbox.approval.keep_it"), Loc.T("sandbox.approval.quarantine_it")),
                _ => (Loc.T("sandbox.approval.write.title"), Loc.T("sandbox.approval.write.what"), Loc.T("sandbox.approval.allow_once"), Loc.T("sandbox.approval.deny")),
            };
            var after = kind == "computer" ? Loc.T("sandbox.approval.computer.after")
                : kind == "git" ? Loc.T("sandbox.approval.git.after")
                : kind == "unsandboxed" ? Loc.T("sandbox.approval.unsandboxed.after")
                : Loc.T("sandbox.approval.once.after");
            if (similar)
                after += "\n\n" + (kind == "write" ? Loc.T("sandbox.approval.similar_write")
                    : kind == "network" ? Loc.T("sandbox.approval.similar_network", key)
                    : Loc.T("sandbox.approval.similar_command", key));
            var message = $"{what}\n\n{detail}" + (reason.Length > 0 ? $"\n\n{Loc.T("sandbox.approval.reason", reason)}" : "") + $"\n\n{after}";
            _choiceBody = ApprovalCard(what, detail, reason, after);
            var answer = similar ? Choose(remote: RunningId, title, message, (yes, "allow"), (Loc.T("sandbox.approval.similar_button"), "similar"), (no, "deny"))
                : Choose(remote: RunningId, title, message, (yes, "allow"), (no, "deny"));
            if (answer == "similar")
            {
                if (!_similarAllowed.TryGetValue(conversation, out var set))
                    _similarAllowed[conversation] = set = new();
                set.Add((kind, key));
            }
            allow = answer is "allow" or "similar";
            Log($"Sandbox: {(allow ? "allowed" : "denied")} {kind}{(answer == "similar" ? $" (and similar: {key})" : "")} for: {detail.Split('\n').LastOrDefault()}");
        }
        ToTurn(CurrentAnyAsker, JsonSerializer.Serialize(new { id = Str(ev, "id"), allow }));
    }

    private UIElement ApprovalCard(string what, string detail, string reason, string after)
    {
        TextBlock Text(string text, double size, bool muted)
        {
            var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
            block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Muted" : "TextPrimary");
            return block;
        }
        var chipText = Text(detail, 12.5, false);
        chipText.FontFamily = AppFonts.Mono;
        var chip = new Border { Child = chipText, Padding = new Thickness(12, 9, 12, 9), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 10, 0, 0) };
        chip.SetResourceReference(Border.BackgroundProperty, "Hover");
        chip.SetResourceReference(Border.BorderBrushProperty, "Border");
        var card = new StackPanel { MaxWidth = 460 };
        card.Children.Add(Text(what, 13, false));
        card.Children.Add(chip);
        if (reason.Length > 0)
        {
            var why = Text(Loc.T("sandbox.approval.reason", reason), 12, true);
            why.Margin = new Thickness(2, 10, 0, 0);
            card.Children.Add(why);
        }
        var note = Text(after, 12, true);
        note.Margin = new Thickness(2, 10, 0, 0);
        card.Children.Add(note);
        return card;
    }

    private string _sandboxStatusKey = "sandbox.setup.hint";

    private void InitSandbox()
    {
        SandboxNetworkToggle.IsChecked = _settings.SandboxNetwork;
        FullAccessToggle.IsChecked = _settings.FullAccess;
        _sandboxStatusKey = "sandbox.setup.hint";
        RefreshSandboxStatus();
    }

    private void RefreshSandboxStatus()
    {
        SandboxSetupStatus.Text = Loc.T(_sandboxStatusKey);
    }

    private void FullAccess_Click(object sender, RoutedEventArgs e)
    {
        _settings.FullAccess = FullAccessToggle.IsChecked == true;
        _settings.Save();
    }

    private void SandboxNetwork_Click(object sender, RoutedEventArgs e)
    {
        _settings.SandboxNetwork = SandboxNetworkToggle.IsChecked == true;
        _settings.Save();
    }

    // Step 1 runs in-process as the current user (protecting HKCU\Environment); Step 2 launches this executable elevated with --sandbox-setup --setup.
    private async void SandboxSetup_Click(object sender, RoutedEventArgs e)
    {
        SandboxSetupButton.IsEnabled = false;
        try
        {
            _sandboxStatusKey = "sandbox.setup.hiding_env";
            RefreshSandboxStatus();
            var envReport = await Task.Run(() => Sandbox.ProtectEnvironmentKey(undo: false, LauncherLogic.SandboxHome));
            var envCode = envReport.StartsWith("FAILED", StringComparison.Ordinal) ? 1 : 0;
            Log($"Sandbox setup, environment variables (exit {envCode}):\n{envReport}");
            if (envCode != 0)
            {
                _sandboxStatusKey = "sandbox.setup.failed";
                RefreshSandboxStatus();
                return;
            }
            _sandboxStatusKey = "sandbox.setup.waiting_admin";
            RefreshSandboxStatus();
            var (code, report) = await RunSandboxSetupAsync(elevated: true, "--setup");
            Log($"Sandbox setup, drive roots and tools (exit {code}):\n{report}");
            _sandboxStatusKey = code == 0 ? "sandbox.setup.done" : "sandbox.setup.admin_failed";
            RefreshSandboxStatus();
        }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or IOException)
        {
            _sandboxStatusKey = "sandbox.setup.admin_cancelled";
            RefreshSandboxStatus();
            Log($"Sandbox setup not finished: {x.Message}");
        }
        finally
        {
            SandboxSetupButton.IsEnabled = true;
        }
    }

    private static async Task<(int Code, string Report)> RunSandboxSetupAsync(bool elevated, string action)
    {
        var log = Path.Combine(Path.GetTempPath(), $"AgentOrchestrator-sandbox-setup-{Guid.NewGuid():N}.txt");
        var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName
            ?? throw new InvalidOperationException("Cannot locate Agent Orchestrator executable.");
        var info = new ProcessStartInfo(exe) { UseShellExecute = elevated, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        if (elevated)
            info.Verb = "runas";
        foreach (var arg in new[] { "--sandbox-setup", action, "--log", log, "--state", LauncherLogic.SandboxHome })
            info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info)!;
            await process.WaitForExitAsync();
            return (process.ExitCode, File.Exists(log) ? File.ReadAllText(log).Trim() : "");
        }
        finally
        {
            try { File.Delete(log); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }
}
