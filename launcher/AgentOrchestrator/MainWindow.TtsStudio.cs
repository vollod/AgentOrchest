using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using NAudio.Wave;

namespace AgentOrchestrator;

// The Text to Speech tab's Studio: the studio.* bridge commands and its one take. A take is made sentence by sentence on a
// background task (VoiceReader: Kokoro, or Chatterbox with its stand-in) and plays through one output on the saved speaker as it
// grows, with SentencePauseMs between sentences and Volume applied as it plays. Stop cancels the making and the playing and drops a
// half-made take; chat read-aloud or a call (StudioHalt) cancel and stop too but keep the take, so Play resumes it. The page going
// away only stops the playing: the making (an export in flight) carries on.
public partial class MainWindow
{
    // --tts-smoke's stand-ins (null: the real engines and a WaveOutEvent).
    internal Func<string, VoiceChoice, float, CancellationToken, float[]>? _studioKokoro;
    internal ChatterboxSeam? _studioChatterbox;
    internal Func<IWavePlayer>? _studioOutput;

    private TtsBridge? _studioBridge; // where the Studio's events go: the bridge last registered
    private StudioTake? _take;
    private CancellationTokenSource? _studioCancel;
    private JsonElement _studioVoice; // the last speak's voice arguments, which an export without its own uses
    private CancellationTokenSource? _exportCancel; // the MP3 encoding in flight: closing the app cancels it, and it deletes its partial file
    private Task? _exportTask;
    private IWavePlayer? _studioOut;
    private DispatcherTimer? _studioTimer;

    private string StudioFolder => _settings.TtsStudio.Folder is { Length: > 0 } f ? f : TtsStudio.DefaultFolder;

    private void RegisterStudio(TtsBridge bridge)
    {
        _studioBridge = bridge;
        void On(string cmd, Func<JsonElement, object?> run) => bridge.Register(cmd, a => Task.FromResult(run(a)));
        bridge.Register("studio.voices", a => Task.FromResult<object?>(StudioVoices(WebField(a, "engine"))));
        bridge.Register("studio.speak", async a =>
        {
            if (InCall)
                throw new InvalidOperationException("End the call first");
            _studioVoice = a;
            return await StudioMake(WebField(a, "text"), a, play: true) is { } take ? new { seconds = take.Seconds } : new { stopped = true, kept = _take is { Abandoned: true } half && half.Seconds > 0 }; // kept: a halt left the part made, which Play plays
        });
        On("studio.stop", _ => { StudioStop(); return null; });
        On("studio.play", _ =>
        {
            if (InCall)
                throw new InvalidOperationException("End the call first");
            StudioPlay();
            return null;
        });
        On("studio.pause", _ => { StudioPause(); return null; });
        On("studio.seek", a => { _take?.Seek(StudioNum(a, "pos") ?? 0); return null; });
        On("studio.peaks", a => TtsStudio.Peaks(_take?.Samples() ?? [], Math.Clamp((int)(StudioNum(a, "bars") ?? 90), 1, 2000)));
        bridge.Register("studio.export", StudioExport);
        On("studio.defaultName", a => TtsStudio.DefaultName(WebField(a, "text"), DateTime.Now));
        On("studio.nameError", a => TtsStudio.NameError(WebField(a, "name")));
        bridge.Register("studio.browse", async _ =>
        {
            await Dispatcher.Yield(); // let the click that asked finish before the modal dialog's nested message loop
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Save MP3s in", InitialDirectory = Directory.Exists(StudioFolder) ? StudioFolder : "" };
            if (dialog.ShowDialog(this) != true)
                return null;
            _settings.TtsStudio.Folder = dialog.FolderName;
            _settings.Save();
            return dialog.FolderName;
        });
        bridge.Register("studio.openText", async _ =>
        {
            await Dispatcher.Yield(); // as studio.browse: the click finishes before the dialog's nested loop
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Open a text file", Filter = "Text (*.txt, *.md)|*.txt;*.md" };
            return dialog.ShowDialog(this) == true ? await File.ReadAllTextAsync(dialog.FileName) : null;
        });
        bridge.Register("studio.recent", _ => Task.Run<object?>(StudioRecent));
        On("studio.playFile", a =>
        {
            var path = WebField(a, "path");
            if (!path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidOperationException("That file is gone");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); // ponytail: the default player; in the Studio's player if wanted
            return null;
        });
        On("studio.openFolder", _ =>
        {
            Directory.CreateDirectory(StudioFolder);
            Process.Start("explorer.exe", $"\"{StudioFolder}\"");
            return null;
        });
        On("studio.saveVoice", StudioSaveVoice);
        On("studio.settings", _ => StudioSettings());
        On("studio.setSettings", a =>
        {
            var s = _settings.TtsStudio;
            if (StudioNum(a, "kbps") is { } kbps && kbps is not (128 or 192 or 320))
                throw new InvalidOperationException("Quality is 128, 192 or 320 kbps");
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String)
                s.Folder = f.GetString()!;
            if (StudioNum(a, "kbps") is { } k) s.Kbps = (int)k;
            if (StudioFlag(a, "openAfter") is { } open) s.OpenAfter = open;
            _settings.Save();
            return StudioSettings();
        });
    }

    private object StudioSettings() => new { engine = TtsSettings.EngineOf(_settings.Tts.Voice), folder = _settings.TtsStudio.Folder, kbps = _settings.TtsStudio.Kbps, openAfter = _settings.TtsStudio.OpenAfter, defaultFolder = TtsStudio.DefaultFolder, hasTake = _take is { Seconds: > 0 }, takeSeconds = _take?.Seconds ?? 0 };

    private static double? StudioNum(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool? StudioFlag(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    // engine "kokoro": the built-in voices and the blends, with the reading speed; "chatterbox": the built-in voice and the
    // library, with their three values. The engine's current voice first (the main voice, or the other engine's saved one).
    private object StudioVoices(string engine)
    {
        var s = _settings.Tts;
        var current = TtsSettings.EngineOf(s.Voice) == engine ? s.Voice : s.OtherVoice;
        IEnumerable<(string Id, object Voice)> voices = engine == "chatterbox"
            ? _settings.ChatterboxVoices.Prepend(ChatterboxVoice.Default).Select((v, i) => i == 0 ? (VoiceChoice.ChatterboxDefault, "Default", v) : (VoiceChoice.ChatterboxPrefix + v.Name, v.Name, v))
                .Select(x => (x.Item1, (object)new { id = x.Item1, name = x.Item2, ex = x.Item3.Exaggeration, cfg = x.Item3.Cfg, temp = x.Item3.Temperature }))
            : Tts.Voices.Select(v => v.Name).Concat(_settings.CustomVoices.Select(c => c.Name))
                .Select(n => (n, (object)new { id = n, name = n, speed = s.Speed }));
        return voices.OrderBy(v => !v.Id.Equals(current, StringComparison.OrdinalIgnoreCase)).Select(v => v.Voice).ToList();
    }

    // The voice a speak asks for (voice, speed?, ex?, cfg?, temp?; none: the main voice at the reading speed).
    private (VoiceChoice, float) StudioChoice(JsonElement a)
    {
        var name = WebField(a, "voice") is { Length: > 0 } v ? v : _settings.Tts.Voice;
        if (!Tts.Voices.Any(x => x.Name == name) && !_settings.CustomVoices.Any(c => c.Name == name) && !ChatterboxChoices().Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("No such voice");
        var choice = VoiceChoice.Find(name, _settings.CustomVoices, _settings.ChatterboxVoices);
        if (choice.Chatterbox is { } cb) // the sliders, for this take only
            choice = choice with { Chatterbox = new ChatterboxVoice { Name = cb.Name, Clip = cb.Clip, Fallback = cb.Fallback,
                Exaggeration = StudioNum(a, "ex") ?? cb.Exaggeration, Cfg = StudioNum(a, "cfg") ?? cb.Cfg, Temperature = StudioNum(a, "temp") ?? cb.Temperature } };
        return (choice, (float)Math.Clamp(StudioNum(a, "speed") ?? _settings.Tts.Speed, 0.5, 2.0));
    }

    // Makes a new take of text (playing it as it grows when play), pushing studio.progress {i, n} after each sentence and
    // studio.note {text} when Chatterbox falls back. Null when Stop or a newer take ended it: that settles at once, whether or
    // not the engine has returned yet.
    private async Task<StudioTake?> StudioMake(string text, JsonElement voice, bool play)
    {
        StudioTextError(text);
        var sentences = SpeechText.Sentences(text);
        if (sentences.Count == 0)
            throw new InvalidOperationException("Nothing to read");
        var (choice, speed) = StudioChoice(voice);
        var kokoro = _studioKokoro ?? (TtsModels.Ready || choice.Chatterbox is not null ? Tts.Synthesize : throw new InvalidOperationException(WebSpeakNotReady));
        var chatterbox = _studioChatterbox ?? ChatterboxSeam.Real;
        if (choice.Chatterbox is not null)
            chatterbox.WarmUp();
        StudioStop();
        var cancel = _studioCancel = new CancellationTokenSource();
        var take = _take = new StudioTake(StudioKey(text, choice, speed), (float)_settings.Tts.Volume, Tts.Rate * _settings.Tts.SentencePauseMs / 1000);
        if (play)
            try { StudioPlay(); }
            catch (Exception) { _take = null; throw; } // the speaker is missing: say so, with no take left half made
        var reader = new VoiceReader(choice, kokoro, chatterbox);
        var n = sentences.Count;
        StudioPush("studio.progress", new { i = 0, n });
        var making = Task.Run(() =>
        {
            for (var i = 0; i < n; i++)
            {
                var noted = reader.Note;
                var samples = reader.Read(sentences[i], speed, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                take.Add(samples);
                if (noted is null && reader.Note is { } note)
                    StudioPush("studio.note", new { text = note });
                StudioPush("studio.progress", new { i = i + 1, n });
            }
            take.Complete = true;
        }, cancel.Token);
        making.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // observed here: Stop's cancellation must not reach crash.log
        try { await making.WaitAsync(cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return null; }
        catch (Exception)
        {
            if (_take == take)
            {
                StudioHalt();
                _take = null;
            }
            throw;
        }
        return take;
    }

    // An MP3 export holds about four copies of the samples, and a take past about 3 hours overflows its buffers.
    private static void StudioTextError(string text)
    {
        if (text.Length > 100_000)
            throw new InvalidOperationException("Keep the text under 100,000 characters (about 2 hours of speech)");
    }

    // What a take was made from: an export reuses the take only when its text, voice and sliders are the same.
    private static string StudioKey(string text, VoiceChoice c, float speed) =>
        $"{c.Name}|{speed}|{c.Chatterbox?.Exaggeration}|{c.Chatterbox?.Cfg}|{c.Chatterbox?.Temperature}\n{text}";

    private void StudioPush(string evt, object data) => Dispatcher.InvokeAsync(() => _studioBridge?.Push(evt, data));

    // Ends the making and the playing; a finished take stays (back at its start), a half-made one is dropped.
    private void StudioStop()
    {
        _studioCancel?.Cancel();
        StudioHalt();
        if (_take is { Complete: false })
            _take = null;
        else
            _take?.Seek(0);
    }

    // Stops the playing and lets the speaker go; the take and its position stay. cancelMaking (chat read-aloud, a call): the making
    // ends too and a half-made take is kept as it is, played to its end by Play, while Export or Speak make it again (it isn't
    // Complete). The page disposed only stops the playing: an export in flight finishes.
    private void StudioHalt(bool cancelMaking = true)
    {
        if (cancelMaking)
        {
            if (_take is { Complete: false } half)
                half.Abandoned = true; // before the cancel, so the making never sees a cancel on a take not yet abandoned
            _studioCancel?.Cancel();
        }
        _studioTimer?.Stop();
        if (_studioOut is not { } output)
            return;
        _studioOut = null;
        output.Dispose();
        StudioPushPlaying(false);
    }

    private void StudioPlay()
    {
        if (_take is not { } take)
            return;
        if (take.AtEnd)
            take.Seek(0);
        if (_studioOut is null)
        {
            var output = _studioOutput?.Invoke() ?? new WaveOutEvent { DeviceNumber = SpeechPlayer.OutputDevice(_settings.Tts), DesiredLatency = 200 };
            try { output.Init(take); }
            catch (Exception) { output.Dispose(); throw; }
            output.PlaybackStopped += (_, _) => Dispatcher.InvokeAsync(() => { if (_studioOut == output) StudioHalt(false); }); // the device went away
            _studioOut = output;
        }
        _studioOut.Play();
        _studioTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => StudioTick(), Dispatcher);
        _studioTimer.Start();
    }

    private void StudioPause()
    {
        _studioTimer?.Stop();
        _studioOut?.Pause();
        StudioPushPlaying(false);
    }

    // About 10 times a second while playing: studio.playing {pos, dur, i (the sentence at pos), playing}; at the take's end
    // (and a moment of silence, so the output's last buffer is heard) the speaker is let go.
    private void StudioTick()
    {
        if (_take is not { } take || _studioOut is null)
        {
            _studioTimer?.Stop();
            return;
        }
        if (take.Ended)
            StudioHalt(false); // a complete take: there is no making left to cancel (an export's may be running)
        else
            StudioPushPlaying(true);
    }

    private void StudioPushPlaying(bool playing)
    {
        if (_take is { } take)
        {
            var (pos, dur, i) = take.Where();
            _studioBridge?.Push("studio.playing", new { pos, dur, i, playing });
        }
    }

    // {text, name, folder, kbps, openAfter} → {path}: the take as an MP3 (made first when there is none, or it is of another text).
    private async Task<object?> StudioExport(JsonElement a)
    {
        var text = WebField(a, "text");
        StudioTextError(text);
        var name = WebField(a, "name");
        if (TtsStudio.NameError(name) is { } bad)
            throw new InvalidOperationException(bad);
        var kbps = (int)(StudioNum(a, "kbps") ?? _settings.TtsStudio.Kbps);
        if (kbps is not (128 or 192 or 320))
            throw new InvalidOperationException("Quality is 128, 192 or 320 kbps");
        var folder = WebField(a, "folder") is { Length: > 0 } f ? f : StudioFolder;
        if (await Task.Run(() => TtsStudio.ExportError(folder)) is { } cannot)
            throw new InvalidOperationException(cannot);
        var voice = WebField(a, "voice") is { Length: > 0 } ? a : _studioVoice; // the page's selected voice and sliders
        var (choice, speed) = StudioChoice(voice);
        if (_take is not { Complete: true } take || take.Key != StudioKey(text, choice, speed))
        {
            if (InCall)
                throw new InvalidOperationException("End the call first"); // making it would synthesise alongside the call's voice
            take = await StudioMake(text, voice, play: false) ?? throw new InvalidOperationException("Stopped before the take was made");
        }
        var stem = string.IsNullOrWhiteSpace(name) ? TtsStudio.DefaultName(text, DateTime.Now) : name;
        var samples = take.Samples();
        var cancel = _exportCancel = new CancellationTokenSource();
        var encoding = Task.Run(() =>
        {
            var path = TtsStudio.ReservePath(folder, stem);
            try { TtsStudio.EncodeMp3(samples, Tts.Rate, kbps, path, cancel.Token); }
            catch (Exception) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; } // the encoding's error (or the app closing), not the cleanup's
            return path;
        });
        _exportTask = encoding;
        var path = await encoding;
        if (StudioFlag(a, "openAfter") == true)
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        return new { path, seconds = take.Seconds };
    }

    // The newest exports in the folder: [{name (no .mp3), path, seconds}]; [] when the folder can't be read.
    private object? StudioRecent()
    {
        static double Seconds(string path)
        {
            try { using var r = new Mp3FileReader(path); return Math.Round(r.TotalTime.TotalSeconds, 1); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { return 0; } // being written, or not an MP3
        }
        try { return TtsStudio.Recent(StudioFolder, 5).Select(p => new { name = Path.GetFileNameWithoutExtension(p), path = p, seconds = Seconds(p) }).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<object>(); }
    }

    // {voice, speed?, ex?, cfg?, temp?}: a Kokoro voice saves the reading speed (TtsSettings.Speed); a Chatterbox voice its three values.
    private object? StudioSaveVoice(JsonElement a)
    {
        var name = WebField(a, "voice");
        if (TtsSettings.EngineOf(name) == "kokoro")
        {
            if (StudioNum(a, "speed") is not { } speed || speed is < 0.5 or > 2.0)
                throw new InvalidOperationException("Speed is 0.5 to 2");
            _settings.Tts.Speed = Math.Round(speed, 2);
        }
        else
        {
            if (name.Equals(VoiceChoice.ChatterboxDefault, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The built-in Chatterbox voice keeps its values: add your own voice under Voices to save some");
            var voice = _settings.ChatterboxVoices.FirstOrDefault(v => v.Name.Equals(name[VoiceChoice.ChatterboxPrefix.Length..], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("No such voice");
            voice.Exaggeration = StudioNum(a, "ex") ?? voice.Exaggeration;
            voice.Cfg = StudioNum(a, "cfg") ?? voice.Cfg;
            voice.Temperature = StudioNum(a, "temp") ?? voice.Temperature;
        }
        _settings.Save();
        PushReading(); // Reading & playback shows the speed
        return null;
    }

    // A take as it is made: its samples (the sentences, SentencePauseMs of silence between them) grow on the making thread while
    // the output reads them; it reads silence while waiting for the next sentence, and Volume is applied as it plays.
    private sealed class StudioTake(string key, float volume, int pause) : IWaveProvider
    {
        public readonly string Key = key; // StudioKey: the text and the voice it is made with
        public volatile bool Complete;
        public volatile bool Abandoned; // its making was cancelled: it will not grow, so playing it ends at its last sentence
        private bool Finished => Complete || Abandoned;
        private readonly List<float> _samples = new();
        private readonly List<int> _starts = new(); // where each sentence begins
        private int _pos, _tail; // the playing position; the silence read past the end of a complete take

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Tts.Rate, 1);
        public double Seconds { get { lock (_samples) return (double)_samples.Count / Tts.Rate; } }
        public bool AtEnd { get { lock (_samples) return Finished && _pos >= _samples.Count; } }
        public bool Ended { get { lock (_samples) return Finished && _pos >= _samples.Count && _tail >= Tts.Rate * 3 / 10; } }

        public void Add(float[] sentence)
        {
            lock (_samples)
            {
                if (_samples.Count > 0)
                    _samples.AddRange(new float[pause]);
                _starts.Add(_samples.Count);
                _samples.AddRange(sentence);
            }
        }

        public float[] Samples() { lock (_samples) return _samples.ToArray(); }

        public void Seek(double seconds) { lock (_samples) (_pos, _tail) = (Math.Clamp((int)(seconds * Tts.Rate), 0, _samples.Count), 0); }

        public (double Pos, double Dur, int Sentence) Where()
        {
            lock (_samples)
            {
                var at = _pos;
                return ((double)at / Tts.Rate, (double)_samples.Count / Tts.Rate, Math.Max(0, _starts.FindLastIndex(s => s <= at)));
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            var into = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count / 4 * 4));
            lock (_samples)
            {
                var n = Math.Clamp(_samples.Count - _pos, 0, into.Length);
                var from = CollectionsMarshal.AsSpan(_samples).Slice(_pos, n);
                for (var i = 0; i < n; i++)
                    into[i] = from[i] * volume;
                into[n..].Clear();
                _pos += n;
                if (Finished)
                    _tail += into.Length - n;
            }
            return into.Length * 4;
        }
    }
}
