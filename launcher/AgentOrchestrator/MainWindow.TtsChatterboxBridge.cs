using System.IO;
using System.Text.Json;

namespace AgentOrchestrator;

// The Text to Speech tab's Voices, Chatterbox half: the cb.* bridge commands, the same rules as the old Settings Voice page's Chatterbox row
// (MainWindow.Voice.cs) and Chatterbox voices (MainWindow.ChatterboxVoices.cs). Uninstall and delete are confirmed in the page
// (confirmed:true), never with Choose. A draft's audio stays here under a clipId until it is saved, discarded or the tab closes.
// cb.changed and cb.progress carry cb.state, whoever changed it; voice changes reach the page through FillVoicePickers' reading.changed.
public partial class MainWindow
{
    internal string? _cbPickFile;                                  // --tts-smoke: the file "chosen" instead of the dialog
    private readonly Dictionary<string, float[]> _cbClips = new(); // the drafts (24 kHz) by clipId
    private (long done, long total)? _cbProgress;                  // the install's last progress
    private IDisposable? _cbWebRecording;
    private List<float>? _cbWebRecorded;                           // 16 kHz
    private float _cbLevelNow;
    private bool _cbPicking;                                       // the file dialog is open

    private void RegisterTtsChatterbox(TtsBridge bridge)
    {
        void On(string cmd, Func<JsonElement, object?> run) => bridge.Register(cmd, a => Task.FromResult(run(a)));
        static InvalidOperationException No(string why) => new(why);
        ChatterboxVoice Saved(string name) => _settings.ChatterboxVoices.FirstOrDefault(c => c.Name == name) ?? throw No("No such Chatterbox voice: " + name);
        float[] Clip(JsonElement a) => _cbClips.GetValueOrDefault(WebField(a, "clipId")) ?? throw No("Choose a recording first");
        string Kokoro(string name) => Tts.Voices.Any(v => v.Name == name) || _settings.CustomVoices.Any(c => c.Name == name) ? name : throw No("No such Kokoro voice: " + name);
        // the editor's sliders (clamped to their ranges) and stand-in, their defaults when absent
        ChatterboxVoice Settings(JsonElement a) => new()
        {
            Temperature = Math.Clamp(StudioNum(a, "temp") ?? 0.8, 0.1, 1.5),
            Exaggeration = Math.Clamp(StudioNum(a, "ex") ?? 0.5, 0.25, 2),
            Cfg = Math.Clamp(StudioNum(a, "cfg") ?? 0.5, 0, 1),
            Fallback = WebField(a, "fallback") is { Length: > 0 } f ? Kokoro(f) : Tts.Default,
        };
        void NotInCall() { if (InCall) throw No("End the call first"); }
        (double start, double length) Selection(JsonElement a) => (StudioNum(a, "start") ?? 0, StudioNum(a, "length") ?? 10);

        // the runtime
        On("cb.state", _ => CbState());
        On("cb.install", _ => // installed with a load error: Retry, as the old button
        {
            if (_cbUninstalling)
                throw No("Chatterbox is being removed");
            if (ChatterboxRuntime.Ready)
            {
                if (Chatterbox.Failure is not null)
                {
                    Chatterbox.Retry();
                    RefreshVoiceStatus();
                }
            }
            else if (_chatterboxInstall is null)
                ChatterboxInstall();
            return CbState();
        });
        On("cb.cancel", _ => { _chatterboxInstall?.Cancel(); return CbState(); });
        bridge.Register("cb.uninstall", async a =>
        {
            if (_cbUninstalling)
                throw No("Chatterbox is being removed");
            if (StudioFlag(a, "confirmed") != true)
                throw No("Removing Chatterbox needs confirmed:true");
            if (_chatterboxInstall is not null)
                throw No("Cancel the install first");
            if (!ChatterboxRuntime.Ready && _cbUninstall is null)
                throw No("Chatterbox is not installed");
            await UninstallChatterboxNow();
            return CbState();
        });

        // the voices
        On("cb.voices", _ => CbVoices());
        On("cb.play", a =>
        {
            NotInCall();
            var name = WebField(a, "name");
            var voice = name == "Default" ? ChatterboxVoice.Default : Saved(name);
            if (CbNotReady() is { } reason)
                throw No(reason);
            _ = PlayChatterboxVoice(voice, $"Hello, I'm {name}. This is how I sound.");
            return null;
        });
        On("cb.rename", a => RenameChatterboxVoice(Saved(WebField(a, "from")).Name, WebField(a, "to").Trim()) is { } problem ? throw No(problem) : CbVoices());
        On("cb.delete", a =>
        {
            var name = Saved(WebField(a, "name")).Name;
            if (StudioFlag(a, "confirmed") != true)
                throw No("Deleting a Chatterbox voice needs confirmed:true");
            DeleteChatterboxVoiceNow(name);
            return CbVoices();
        });

        // the drafts: each source answers CbClip, or why not
        bridge.Register("cb.clipFromFile", async _ =>
        {
            if (_cbPicking)
                throw No("A file picker is already open");
            var path = _cbPickFile;
            if (path is null)
            {
                _cbPicking = true;
                try
                {
                    await System.Windows.Threading.Dispatcher.Yield(); // out of the click that asked before a modal dialog
                    var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose a recording of the voice",
                        Filter = "Audio (*.wav;*.mp3;*.m4a;*.flac)|*.wav;*.mp3;*.m4a;*.flac|All files (*.*)|*.*" };
                    if (dialog.ShowDialog(this) != true)
                        return null; // cancelled
                    path = dialog.FileName;
                }
                finally { _cbPicking = false; }
            }
            var (audio, why) = await ReadChatterboxFile(path);
            return why is not null ? throw No(why) : CbClip(audio!, Path.GetFileNameWithoutExtension(path));
        });
        On("cb.recordStart", _ =>
        {
            NotInCall();
            if (Dictating)
                throw No("Finish dictating first");
            if (_cbWebRecording is null)
            {
                var recorded = _cbWebRecorded = new List<float>();
                try
                {
                    _cbWebRecording = OpenChatterboxMic(recorded, (level, full) =>
                    {
                        if (_cbWebRecorded != recorded)
                            return;
                        _cbLevelNow = level;
                        PushVoices("cb.level", () => new { level = _cbLevelNow });
                        if (full) // 20 s: stopped here, the clip pushed
                            _readingBridge?.Push("cb.recorded", CbStopRecording());
                    });
                }
                catch (NAudio.MmException e)
                {
                    _cbWebRecorded = null;
                    throw No("The microphone didn't open: " + e.Message);
                }
            }
            return new { status = "Recording: speak for 5 to 20 seconds, then Stop" };
        });
        On("cb.recordStop", _ => CbStopRecording());
        bridge.Register("cb.clipFromVoice", async a =>
        {
            var name = Kokoro(WebField(a, "kokoroVoice"));
            float[] samples;
            try { samples = await KokoroReference(name); }
            catch (Exception e) { throw No("Couldn't make the clip: " + e.Message); } // the Kokoro engine's errors
            return CbClip(samples, VoiceLabel(name).Split(' ')[0] + " copy");
        });
        On("cb.clipFromEdit", a =>
        {
            var voice = Saved(WebField(a, "name"));
            float[] clip;
            try { clip = Chatterbox.LoadClip(ChatterboxRuntime.ClipPath(voice)); }
            catch (Exception e) when (e is not OutOfMemoryException) { throw No($"Couldn't read {voice.Name}'s clip: {e.Message}"); }
            return CbClip(clip, voice.Name);
        });
        On("cb.discard", a => { _cbClips.Remove(WebField(a, "clipId")); return null; });
        On("cb.playSelection", a =>
        {
            NotInCall();
            var audio = Clip(a);
            var (start, length) = Selection(a);
            var from = Math.Clamp((int)(start * ClipTools.Rate), 0, audio.Length);
            var part = audio[from..Math.Min(audio.Length, from + (int)(Math.Max(0, length) * ClipTools.Rate))];
            _ = PlayChatterbox((_, _) => part, ["the selection"]);
            return null;
        });
        On("cb.previewDraft", a =>
        {
            NotInCall();
            var (start, length) = Selection(a);
            var (clip, problem) = ClipTools.Prepare(Clip(a), start, length);
            if (problem is not null)
                throw No(problem);
            var voice = Settings(a);
            Directory.CreateDirectory(ChatterboxRuntime.VoicesFolder);
            Chatterbox.WriteWav(Path.Combine(ChatterboxRuntime.VoicesFolder, "preview.wav"), clip); // overwritten by the next preview
            (voice.Name, voice.Clip) = (WebField(a, "name").Trim(), "preview.wav");
            if (CbNotReady() is { } reason)
                throw No(reason);
            _ = PlayChatterboxVoice(voice, WebField(a, "text") is { Length: > 0 } text ? text : "Hello! This is how the new voice sounds.");
            return null;
        });
        On("cb.save", a =>
        {
            var editing = WebField(a, "editing") is { Length: > 0 } e ? Saved(e).Name : null;
            var clipId = WebField(a, "clipId");
            var (start, length) = Selection(a);
            if (SaveChatterboxVoiceNow(_cbClips.GetValueOrDefault(clipId), start, length, WebField(a, "name").Trim(), editing, Settings(a)) is { } problem)
                throw No(problem);
            _cbClips.Remove(clipId);
            return CbVoices();
        });
    }

    // The reason ▶ can't play now (Chatterbox.CanRunNow), or null.
    private string? CbNotReady() => !_cbTest && !Chatterbox.CanRunNow(out var reason) ? reason : null;

    // A draft kept under a new clipId: its waveform (200 bars), DraftStatus and the editor's Start/Length limits; one under
    // 5 s is refused with ClipTools.TooShort's text.
    private object CbClip(float[] audio, string suggested)
    {
        if (ClipTools.TooShort(audio.Length, "The recording") is { } why)
            throw new InvalidOperationException(why);
        var id = Guid.NewGuid().ToString("N");
        _cbClips.Clear(); // one draft at a time, as the old editor: a page that forgets cb.discard can't pile up clips
        _cbClips[id] = audio;
        var seconds = audio.Length / (double)ClipTools.Rate;
        var lengthMax = Math.Min(ClipTools.MaxSeconds, seconds);
        return new { clipId = id, seconds, peaks = ClipTools.Peaks(audio, 200), status = DraftStatus(seconds), suggestedName = suggested,
            startMax = Math.Max(0.1, seconds - ClipTools.MinSeconds), lengthMax, lengthDefault = Math.Min(10, lengthMax) };
    }

    private object CbStopRecording()
    {
        if (_cbWebRecording is not { } recording)
            throw new InvalidOperationException("Not recording");
        var samples = RecordedClip(_cbWebRecorded!);
        (_cbWebRecording, _cbWebRecorded) = (null, null);
        recording.Dispose();
        return CbClip(samples, "My voice");
    }

    // The tab closed: the drafts and any recording go.
    private void DropChatterboxDrafts()
    {
        _cbClips.Clear();
        if (_cbWebRecording is { } recording)
        {
            (_cbWebRecording, _cbWebRecorded) = (null, null);
            recording.Dispose();
        }
    }

    // Install through ModelDownload (Cancel while running); each MB is pushed as cb.progress.
    private void ChatterboxInstall()
    {
        if (_chatterboxInstall is null)
            _cbProgress = null;
        ModelDownload("Chatterbox voice engine", ct => ChatterboxRuntime.InstallAsync(new Relay<(long done, long total)>(p =>
        {
            Dispatcher.InvokeAsync(() => // the installer's thread: _cbProgress is the UI thread's
            {
                var shown = _cbProgress;
                _cbProgress = p;
                if (shown is null || shown.Value.done >> 20 != p.done >> 20)
                    PushChatterbox("cb.progress");
            });
        }), ct), ChatterboxRuntime.Folder, () => _chatterboxInstall, c => _chatterboxInstall = c);
        PushChatterbox("cb.changed"); // started, or cancelled
    }

    private void PushChatterbox(string evt) => PushVoices(evt, CbState);

    // installed, voicesReady (the voices section shown: installed, or _cbTest), size (on disk), removing (an uninstall is running), downloadSize, device (Provider, null until loaded), loaded, error (Failure), canRetry, installing,
    // progress {done, total} or null, status (ChatterboxStatus(), or the install's progress), removeText (the uninstall confirm).
    private object CbState()
    {
        const string what = "Chatterbox voice engine";
        var (ready, installing) = (ChatterboxRuntime.Ready, _chatterboxInstall is not null);
        var failure = ready ? Chatterbox.Failure : null;
        var progress = installing ? _cbProgress : null;
        return new
        {
            installed = ready, size = ChatterboxRuntime.InstallBytes, downloadSize = ChatterboxRuntime.DownloadBytes, device = Chatterbox.Provider,
            loaded = Chatterbox.Loaded, error = failure, canRetry = ready && failure is not null, installing, removing = _cbUninstalling,
            voicesReady = ready || _cbTest, // the Chatterbox voices section is shown (RefreshChatterboxVoices)
            progress = progress is { } q ? new { q.done, q.total } : null,
            status = progress is { } p ? $"Downloading the {what}: {p.done >> 20} of {p.total >> 20} MB ({p.done * 100 / Math.Max(1, p.total)}%)"
                : installing ? $"Downloading the {what}…" : ChatterboxStatus(),
            removeText = $"Remove Chatterbox ({ChatterboxRuntime.InstallBytes / (double)(1L << 30):0.0} GB)?",
        };
    }

    // Default (built in) first, then the saved voices as the old list showed them.
    private object[] CbVoices() => _settings.ChatterboxVoices.Prepend<ChatterboxVoice?>(null).Select(voice =>
    {
        var v = voice ?? ChatterboxVoice.Default;
        return (object)new
        {
            name = voice?.Name ?? "Default", builtIn = voice is null, temp = v.Temperature, ex = v.Exaggeration, cfg = v.Cfg, fallback = v.Fallback,
            fallbackLabel = VoiceLabel(v.Fallback), detail = voice is null ? "built in" : $"temperature {v.Temperature:0.00} · stand-in {VoiceLabel(v.Fallback)}",
        };
    }).ToArray();
}
