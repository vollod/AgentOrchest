using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AgentOrchestrator;

// Settings > Voice: the speech and voice models' downloads (SpeechModels, TtsModels, only when Download is pressed) and the microphone dictation
// listens to (AppSettings.Microphone, a Windows device name; "" = the Windows default).
public partial class MainWindow
{
    private CancellationTokenSource? _speechDownload; // the downloads in progress; Cancel, or the app closing, stops them
    private readonly Dictionary<TtsModel, CancellationTokenSource?> _ttsDownloads = new();
    private readonly Dictionary<TtsModel, (RadioButton Pick, TextBlock Status, Button Download, Button Delete)> _ttsRows = new();

    private void InitVoice()
    {
        BuildTtsModels();
        BuildChatterbox();
        RefreshVoiceStatus();
        FillMicrophones();
        BuildSpeakOut();
    }

    private static string TtsModelLabel(TtsModel model) =>
        Loc.T(model.Key == "full" ? "voice.tts_model.full" : "voice.tts_model.compact");

    private void RefreshVoiceStatus()
    {
        var ready = SpeechModels.Ready;
        VoiceStatus.Text = ready ? Loc.T("voice.speech_ready") : Loc.T("voice.speech_not_downloaded", SpeechModels.DownloadBytes >> 20);
        if (_speechDownload is null)
            VoiceDownloadButton.Content = Loc.T("common.download");
        else
            VoiceDownloadButton.Content = Loc.T("common.cancel");
        VoiceDownloadButton.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        var (active, chosen) = (TtsModels.Active, TtsModels.Find(_settings.Tts.Model));
        foreach (var (model, row) in _ttsRows)
        {
            var modelLabel = TtsModelLabel(model);
            row.Pick.Content = Loc.T("voice.tts_pick", modelLabel, model.DownloadBytes >> 20);
            AutomationProperties.SetName(row.Pick, modelLabel);
            row.Delete.Content = Loc.T("common.delete");
            AutomationProperties.SetName(row.Delete, Loc.T("voice.tts_delete_a11y", modelLabel));
            if (_ttsDownloads.GetValueOrDefault(model) is not null)
            {
                row.Download.Content = Loc.T("common.cancel");
                continue; // downloading: its row shows the progress and Cancel
            }
            ready = model.Ready;
            row.Status.Text = ready ? (model == active ? Loc.T("voice.tts_ready_reading") : Loc.T("voice.tts_downloaded"))
                : model != chosen || !active.Ready ? Loc.T("voice.tts_not_downloaded")
                : model == TtsModels.Full ? Loc.T("voice.tts_full_not_downloaded")
                : Loc.T("voice.tts_other_not_downloaded", modelLabel, TtsModelLabel(active));
            row.Download.Content = Loc.T("common.download");
            AutomationProperties.SetName(row.Download, Loc.T("voice.tts_download_a11y", modelLabel));
            row.Download.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            row.Delete.Visibility = ready && model != chosen ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshChatterbox();
        RefreshSpeakOut();
    }

    private CancellationTokenSource? _chatterboxInstall;
    private TextBlock _chatterboxStatus = null!, _chatterboxLabel = null!;
    private Button _chatterboxInstallButton = null!, _chatterboxRemoveButton = null!;

    // The Chatterbox Turbo row at the top of Chatterbox settings: status, Install/Cancel (never on its own) and Uninstall.
    private void BuildChatterbox()
    {
        _chatterboxStatus = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0) };
        _chatterboxStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _chatterboxInstallButton = new Button { Content = Loc.T("voice.chatterbox.install"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(_chatterboxInstallButton, Loc.T("voice.chatterbox.install_a11y"));
        _chatterboxRemoveButton = new Button { Content = Loc.T("voice.chatterbox.uninstall"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(_chatterboxRemoveButton, Loc.T("voice.chatterbox.uninstall_a11y"));
        _chatterboxInstallButton.Click += (_, _) =>
        {
            if (ChatterboxRuntime.Ready) // installed: the button is Retry after a load error
            {
                Chatterbox.Retry();
                RefreshVoiceStatus();
                return;
            }
            ModelDownload("chatterbox", _chatterboxInstallButton, _chatterboxStatus, ChatterboxRuntime.InstallAsync,
                ChatterboxRuntime.Folder, () => _chatterboxInstall, c => _chatterboxInstall = c);
        };
        _chatterboxRemoveButton.Click += async (_, _) =>
        {
            if (Choose(Loc.T("voice.chatterbox.remove.title"),
                    Loc.T("voice.chatterbox.remove.message", $"{ChatterboxRuntime.InstallBytes / (double)(1L << 30):0.0}"),
                    (Loc.T("common.remove"), "remove")) is null)
                return;
            StopSpeaking();
            await Task.Run(ChatterboxRuntime.Uninstall); // unloads first; deleting gigabytes stays off the UI thread
            Log("Chatterbox removed");
            RefreshVoiceStatus();
        };
        _chatterboxLabel = new TextBlock { Text = Loc.T("voice.chatterbox.label"), MinWidth = 170, VerticalAlignment = VerticalAlignment.Center };
        ChatterboxRuntimePanel.Children.Add(new DockPanel { Margin = new Thickness(0, 10, 0, 0),
            Children = { Docked(_chatterboxRemoveButton, Dock.Right), Docked(_chatterboxInstallButton, Dock.Right), Docked(_chatterboxLabel, Dock.Left), _chatterboxStatus } });
    }

    private void RefreshChatterbox()
    {
        _chatterboxLabel.Text = Loc.T("voice.chatterbox.label");
        _chatterboxRemoveButton.Content = Loc.T("voice.chatterbox.uninstall");
        AutomationProperties.SetName(_chatterboxRemoveButton, Loc.T("voice.chatterbox.uninstall_a11y"));
        if (_chatterboxInstall is not null)
        {
            _chatterboxInstallButton.Content = Loc.T("common.cancel");
            return; // installing: the row shows the progress and Cancel
        }
        var ready = ChatterboxRuntime.Ready;
        var failure = ready ? Chatterbox.Failure : null; // expires on its own after a minute
        _chatterboxStatus.Text = failure is not null ? Loc.T("voice.chatterbox.failed", failure.TrimEnd('.'))
            : ready ? Loc.T("voice.chatterbox.installed", Chatterbox.Provider is { } where ? Loc.T("voice.chatterbox.runs_on", where) : Loc.T("voice.chatterbox.loads_on_use"))
            : Loc.T("voice.chatterbox.not_installed", $"{ChatterboxRuntime.DownloadBytes / (double)(1L << 30):0.0}");
        _chatterboxInstallButton.Content = Loc.T(failure is not null ? "voice.chatterbox.retry" : "voice.chatterbox.install");
        AutomationProperties.SetName(_chatterboxInstallButton, Loc.T(failure is not null ? "voice.chatterbox.retry_a11y" : "voice.chatterbox.install_a11y"));
        _chatterboxInstallButton.Visibility = ready && failure is null ? Visibility.Collapsed : Visibility.Visible;
        _chatterboxRemoveButton.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
    }

    // The Kokoro builds, each a row: the choice (TtsSettings.Model), its status, Download/Cancel, and Delete when downloaded and
    // not chosen. Built once: a running download keeps writing into its row's status.
    private void BuildTtsModels()
    {
        TtsModels.Chosen = _settings.Tts.Model;
        foreach (var model in TtsModels.All)
        {
            var modelLabel = TtsModelLabel(model);
            var pick = new RadioButton { Content = Loc.T("voice.tts_pick", modelLabel, model.DownloadBytes >> 20), GroupName = "TtsModel", MinWidth = 170,
                IsChecked = model == TtsModels.Find(_settings.Tts.Model), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(pick, modelLabel);
            var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 0, 0) };
            status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var download = new Button { Content = Loc.T("common.download"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetName(download, Loc.T("voice.tts_download_a11y", modelLabel));
            var delete = new Button { Content = Loc.T("common.delete"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetName(delete, Loc.T("voice.tts_delete_a11y", modelLabel));
            pick.Checked += (_, _) => ChooseTtsModel(model);
            var kind = model.Key == "full" ? "tts_full" : "tts_compact";
            download.Click += (_, _) => ModelDownload(kind, download, status, model.DownloadAsync, model.Folder,
                () => _ttsDownloads.GetValueOrDefault(model), c => _ttsDownloads[model] = c);
            delete.Click += (_, _) => DeleteTtsModel(model);
            TtsModelsPanel.Children.Add(new DockPanel { Margin = new Thickness(0, 10, 0, 0),
                Children = { Docked(delete, Dock.Right), Docked(download, Dock.Right), Docked(pick, Dock.Left), status } });
            _ttsRows[model] = (pick, status, download, delete);
        }
    }

    // Reading stops first; the engines reload for the new build on the next sentence (Tts.Synthesize). Nothing is read on its own.
    private void ChooseTtsModel(TtsModel model)
    {
        if (_settings.Tts.Model == model.Key)
            return;
        StopSpeaking();
        _settings.Tts.Model = TtsModels.Chosen = model.Key;
        _settings.Save();
        RefreshVoiceStatus();
    }

    // Frees the disk after asking; the build reading now (Compact, while Full is chosen but not downloaded) says nothing reads after.
    private void DeleteTtsModel(TtsModel model)
    {
        var modelLabel = TtsModelLabel(model);
        var after = model == TtsModels.Active ? Loc.T("voice.tts_delete.after", TtsModelLabel(TtsModels.Find(_settings.Tts.Model))) : "";
        if (Choose(Loc.T("voice.tts_delete.title"), Loc.T("voice.tts_delete.message", modelLabel, model.DownloadBytes >> 20, after), (Loc.T("common.delete"), "delete")) is null)
            return;
        StopSpeaking();
        Tts.Release();
        try
        {
            Directory.Delete(model.Folder, recursive: true);
            Log($"The {model.Label} voice model deleted from {model.Folder}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log($"Deleting the {model.Label} voice model failed: {exception.Message}");
            Toast(Loc.T("voice.tts_delete.failed", exception.Message), "#FF667A");
        }
        RefreshVoiceStatus();
    }

    private void VoiceDownload_Click(object sender, RoutedEventArgs e) =>
        ModelDownload("speech", VoiceDownloadButton, VoiceStatus, SpeechModels.DownloadAsync, SpeechModels.Folder,
            () => _speechDownload, c => _speechDownload = c);

    // Download, or Cancel while downloading. A failure is a log line and a toast; the files already fetched stay (the next
    // Download resumes), and a half-finished one never counts as ready.
    private async void ModelDownload(string kind, Button button, TextBlock status, Func<IProgress<(long done, long total)>, CancellationToken, Task> download,
        string folder, Func<CancellationTokenSource?> running, Action<CancellationTokenSource?> setRunning)
    {
        if (running() is { } current)
        {
            current.Cancel();
            return;
        }
        using var cancel = new CancellationTokenSource();
        setRunning(cancel);
        button.Content = Loc.T("common.cancel");
        var shownMb = -1L;
        var what = Loc.T($"voice.dl.{kind}.what");
        var progress = new Progress<(long done, long total)>(p =>
        {
            if (p.done >> 20 == shownMb || running() != cancel)
                return;
            shownMb = p.done >> 20;
            status.Text = Loc.T("voice.dl.progress", what, shownMb, p.total >> 20, p.done * 100 / p.total);
        });
        try
        {
            status.Text = Loc.T("voice.dl.starting", what);
            await download(progress, cancel.Token);
            Log($"The {kind} model downloaded into {folder}");
            Toast(Loc.T($"voice.dl.{kind}.ready"));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { } // Cancel, or the app is closing
        catch (Exception exception)
        {
            Log($"The {kind} model download failed: {exception.Message}");
            Toast(Loc.T($"voice.dl.{kind}.failed"), "#FF667A");
        }
        finally
        {
            setRunning(null);
            RefreshVoiceStatus();
        }
    }

    // "Windows default" first, then the microphones connected now; a saved one that is unplugged stays listed (and chosen) so
    // the choice is not lost, while dictation falls back to the default. Filled again each time the list opens.
    private void FillMicrophones()
    {
        List<string> names;
        try { names = Speech.Microphones(); }
        catch (NAudio.MmException) { names = []; } // no audio service
        if (_settings.Microphone.Length > 0 && !names.Contains(_settings.Microphone))
            names.Add(_settings.Microphone);
        MicrophoneBox.Items.Clear();
        MicrophoneBox.Items.Add(new ComboBoxItem { Content = Loc.T("voice.windows_default"), Tag = "" });
        foreach (var name in names)
            MicrophoneBox.Items.Add(new ComboBoxItem { Content = name, Tag = name });
        MicrophoneBox.SelectedItem = MicrophoneBox.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == _settings.Microphone);
    }

    private void Microphone_DropDownOpened(object sender, EventArgs e) => FillMicrophones();

    private void Microphone_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (MicrophoneBox.SelectedItem is not ComboBoxItem { Tag: string name } || name == _settings.Microphone)
            return;
        _settings.Microphone = name;
        _settings.Save();
    }
}
