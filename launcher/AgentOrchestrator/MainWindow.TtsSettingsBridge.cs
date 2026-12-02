using System.IO;
using System.Text.Json;

namespace AgentOrchestrator;

// The Text to Speech tab's Reading & playback and Dictation: the reading.* and dictation.* bridge commands, the same settings
// and rules as the old Settings Voice page's controls (MainWindow.SpeakOut.cs, MainWindow.Voice.cs). reading.changed is pushed whenever
// something else changes them (PushReading); dictation.progress carries the dictation state while the model downloads.
public partial class MainWindow
{
    private TtsBridge? _readingBridge; // where reading.changed and dictation.progress go: the bridge last registered
    private (long Done, long Total)? _speechProgress; // the speech model download's last progress, while it runs

    private void RegisterTtsSettings(TtsBridge bridge)
    {
        _readingBridge = bridge;
        void On(string cmd, Func<JsonElement, object?> run) => bridge.Register(cmd, a => Task.FromResult(run(a)));
        On("reading.get", _ => ReadingState());
        On("reading.set", ReadingSet);
        On("reading.test", a =>
        {
            Read(null, WebField(a, "text") is { Length: > 0 } text ? text : "Type something to hear it.", VoiceChoice.Find(_settings.Tts.Voice, _settings.CustomVoices));
            return null;
        });
        On("dictation.get", _ => DictationState());
        On("dictation.download", _ =>
        {
            if (_speechDownload is null && !SpeechModels.Ready)
                ModelDownload("speech model", ct => SpeechModels.DownloadAsync(new Relay<(long done, long total)>(p =>
                {
                    Dispatcher.InvokeAsync(() => // the downloader's thread: _speechProgress is the UI thread's
                    {
                        var shown = _speechProgress;
                        _speechProgress = p;
                        if (shown is null || shown.Value.Done >> 20 != p.done >> 20)
                            PushDictation();
                    });
                }), ct), SpeechModels.Folder, () => _speechDownload, c => _speechDownload = c);
            return DictationState();
        });
        On("dictation.cancel", _ => { _speechDownload?.Cancel(); return DictationState(); });
        On("dictation.delete", a =>
        {
            if (StudioFlag(a, "confirmed") != true)
                throw new InvalidOperationException("Deleting the speech model needs confirmed:true");
            if (_speechDownload is not null)
                throw new InvalidOperationException("Cancel the download first");
            if (InCall || Dictating || _webDictating > 0)
                throw new InvalidOperationException("Stop the call or dictation first"); // Release would end the recognizer they are using
            Speech.Release();
            if (Speech.Loaded)
                throw new InvalidOperationException("Stop dictating first");
            // Only the files SpeechModels downloads (and their partial .incomplete): Kokoro's models share SpeechModels.Folder.
            foreach (var file in new[] { "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt" }.Select(SpeechModels.ModelFile).Append(SpeechModels.VadFile))
            {
                File.Delete(file);
                File.Delete(file + ".incomplete");
            }
            var dir = Path.GetDirectoryName(SpeechModels.ModelFile("tokens.txt"))!;
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
            Log("The speech model was deleted");
            RefreshVoiceStatus();
            return DictationState();
        });
        On("dictation.setMic", a =>
        {
            var name = WebField(a, "name") is "Windows default" ? "" : WebField(a, "name");
            if (name.Length > 0 && !Mics().Contains(name))
                throw new InvalidOperationException("No such microphone");
            _settings.Microphone = name;
            _settings.Save();
            return DictationState();
        });
    }

    // Pushes the reading settings to the page: called by every writer outside it (FillVoicePickers,
    // the phone's voice menu, the Studio's saved speed). From any thread.
    // One push per burst: a writer that changes several things (a voice change refills every picker) queues a single one.
    private int _readingPushQueued;
    private void PushReading()
    {
        if (Interlocked.Exchange(ref _readingPushQueued, 1) == 1)
            return;
        Dispatcher.InvokeAsync(() =>
        {
            Volatile.Write(ref _readingPushQueued, 0);
            _readingBridge?.Push("reading.changed", ReadingState());
        });
    }

    private void PushDictation() => Dispatcher.InvokeAsync(() => _readingBridge?.Push("dictation.progress", DictationState()));

    // Every Speech output field with the sliders' ranges, the pickers' choices (labelled as FillVoicePickers labels them), the
    // speakers, the worker rows, whether a voice model is there to read with (enabled) and the old page's hints.
    private object ReadingState()
    {
        var t = _settings.Tts;
        var speakers = SpeechPlayerSpeakers();
        if (t.Device.Length > 0 && !speakers.Contains(t.Device))
            speakers.Add(t.Device); // unplugged: kept so the choice is not lost
        return new
        {
            engine = t.Engine, voice = t.Voice, speed = t.Speed, volume = t.Volume, pauseMs = t.SentencePauseMs, device = t.Device,
            autoRead = t.AutoRead, callBargeIn = t.CallBargeIn, skipCode = t.SkipCode, readHeadings = t.ReadHeadings,
            tableSummary = t.TableSummary, readThinking = t.ReadThinking, maxChars = t.MaxChars, workerVoices = t.WorkerVoices,
            ranges = new
            {
                speed = new { min = 0.5, max = 2.0, step = 0.05 }, volume = new { min = 0.0, max = 1.0, step = 0.05 },
                pauseMs = new { min = 0, max = 1000, step = 50 }, maxChars = new { min = 100, max = 100_000 },
            },
            voices = VoiceItems(worker: false).Select(v => new { id = v.Id, name = v.Name }),
            workerChoices = VoiceItems(worker: true).Select(v => new { id = v.Id, name = v.Name }),
            speakers = speakers.Select(n => new { id = n, name = n }).Prepend(new { id = "", name = "Windows default" }),
            workers = _cards.Where(k => !k.Hidden).Select(k => new { role = k.Role, label = ChatName(k, k.Role), voice = t.WorkerVoices.GetValueOrDefault(k.Role, "") }),
            enabled = TtsModels.Ready || _speechTest,
            hints = new
            {
                engine = "Reads replies and calls. Kokoro is light and runs on the processor; Chatterbox sounds livelier but needs its install and a GPU, and each of its voices has a Kokoro stand-in that reads when it can't.",
                disabled = "Download a Kokoro voice model under Kokoro settings below to choose voices and hear replies read aloud.",
                autoRead = "Each finished reply is read with its worker's voice. A new reply, Stop, or switching conversation ends it.",
                callBargeIn = "In a call the microphone stays on while the reply is spoken, and your voice stops it. Off: Space, Esc or a click on the call's circle interrupts.",
                workers = "A worker can read with its own voice; the others use the voice above.",
            },
        };
    }

    // {field, value}: one setting, refused (ok:false) where the old control could not have set it; saved and live at once.
    private object ReadingSet(JsonElement a)
    {
        var t = _settings.Tts;
        var field = WebField(a, "field");
        var value = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("value", out var v) ? v : default;
        string Text() => value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidOperationException($"{field} is text");
        bool Flag() => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new InvalidOperationException($"{field} is true or false");
        double Slider(double min, double max, double step) => value.ValueKind == JsonValueKind.Number
            ? Math.Round(Math.Round(Math.Clamp(value.GetDouble(), min, max) / step) * step, 2) // as the slider snaps to its ticks
            : throw new InvalidOperationException($"{field} is a number");
        switch (field)
        {
            case "engine":
                SetEngine(Text() is "kokoro" or "chatterbox" ? value.GetString()! : throw new InvalidOperationException("The engine is kokoro or chatterbox"));
                break;
            case "voice":
                var voice = Text();
                if (VoiceItems(worker: false).All(x => x.Id != voice))
                    throw new InvalidOperationException("No such voice for this engine");
                t.Voice = voice;
                break;
            case "speed": t.Speed = Slider(0.5, 2.0, 0.05); break;
            case "volume": t.Volume = Slider(0, 1, 0.05); break;
            case "pauseMs": t.SentencePauseMs = (int)Slider(0, 1000, 50); break;
            case "device":
                var device = Text();
                if (device.Length > 0 && device != t.Device && !SpeechPlayerSpeakers().Contains(device))
                    throw new InvalidOperationException("No such speaker");
                t.Device = device;
                break;
            case "autoRead": t.AutoRead = Flag(); break;
            case "callBargeIn": t.CallBargeIn = Flag(); break;
            case "skipCode": t.SkipCode = Flag(); break;
            case "readHeadings": t.ReadHeadings = Flag(); break;
            case "tableSummary": t.TableSummary = Flag(); break;
            case "readThinking": t.ReadThinking = Flag(); break;
            case "maxChars":
                var max = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n
                    : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString()!.Replace(",", ""), out n) ? n
                    : throw new InvalidOperationException("Type a number of characters");
                t.MaxChars = max >= 100 ? max : throw new InvalidOperationException("At least 100 characters"); // the setter clamps to 100,000
                break;
            case "worker": // value {role, voice}; voice "" = the main voice
                var role = WebField(value, "role");
                var worker = WebField(value, "voice");
                if (!_cards.Any(k => !k.Hidden && k.Role == role))
                    throw new InvalidOperationException("No such worker");
                if (VoiceItems(worker: true).All(x => x.Id != worker))
                    throw new InvalidOperationException("No such voice");
                if (worker.Length == 0)
                    t.WorkerVoices.Remove(role);
                else
                    t.WorkerVoices[role] = worker;
                break;
            default:
                throw new InvalidOperationException("No such setting: " + field);
        }
        _settings.Save();
        if (field is "voice" or "worker")
            FillVoicePickers();
        return ReadingState();
    }

    private static List<string> SpeechPlayerSpeakers()
    {
        try { return SpeechPlayer.Speakers(); }
        catch (NAudio.MmException) { return []; }
    }

    // The microphones connected now, without "Windows default": a saved one that is unplugged stays.
    private List<string> Mics()
    {
        List<string> names;
        try { names = Speech.Microphones(); }
        catch (NAudio.MmException) { names = []; }
        if (_settings.Microphone.Length > 0 && !names.Contains(_settings.Microphone))
            names.Add(_settings.Microphone);
        return names;
    }

    // {model: {ready, size (bytes), status (RefreshVoiceStatus's text, or the download's progress), downloading, progress
    // {done, total} or null}, mics [{id, name}] ("" = Windows default first), mic (an id)}.
    private object DictationState()
    {
        var ready = SpeechModels.Ready;
        var progress = _speechDownload is null ? null : _speechProgress;
        _speechProgress = progress;
        return new
        {
            model = new
            {
                ready, size = SpeechModels.DownloadBytes,
                status = progress is { } p ? $"Downloading the speech model: {p.Done >> 20} of {p.Total >> 20} MB ({p.Done * 100 / p.Total}%)"
                    : _speechDownload is not null ? "Downloading the speech model…"
                    : ready ? "Parakeet TDT 0.6B ready" : $"Speech model not downloaded · {SpeechModels.DownloadBytes >> 20} MB",
                downloading = _speechDownload is not null,
                progress = progress is { } q ? new { done = q.Done, total = q.Total } : null,
            },
            mics = Mics().Select(n => new { id = n, name = n }).Prepend(new { id = "", name = "Windows default" }),
            mic = _settings.Microphone,
        };
    }
}
