using System.Collections.Concurrent;
using System.Text.Json;

namespace AgentOrchestrator;

// The Text to Speech tab's Voices, Kokoro half: the kokoro.* (builds, library) and blend.* (custom voices) bridge commands, the
// same rules as the old Settings Voice page's Kokoro controls (MainWindow.Voice.cs, MainWindow.SpeakOut.cs). Deletes are confirmed in the
// page (confirmed:true), never with Choose. kokoro.changed and kokoro.progress carry the builds (KokoroBuilds) whenever they or a
// download change, whoever changed them; the voice lists follow through FillVoicePickers' reading.changed.
public partial class MainWindow
{
    private readonly Dictionary<TtsModel, (long Done, long Total)> _kokoroProgress = new(); // each build download's last progress
    private readonly ConcurrentDictionary<string, byte> _voicesPushQueued = new(); // the kokoro.* and cb.* events queued

    private void RegisterTtsVoices(TtsBridge bridge)
    {
        _readingBridge = bridge;
        void On(string cmd, Func<JsonElement, object?> run) => bridge.Register(cmd, a => Task.FromResult(run(a)));
        TtsModel Build(JsonElement a) => TtsModels.All.FirstOrDefault(m => m.Key == WebField(a, "id")) ?? throw new InvalidOperationException("No such build");
        string BuiltIn(JsonElement a) => WebField(a, "voice") is var v && Tts.Voices.Any(x => x.Name == v) ? v : throw new InvalidOperationException("No such voice: " + v);
        CustomVoice Saved(string name) => _settings.CustomVoices.FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException("No such custom voice: " + name);

        On("kokoro.builds", _ => KokoroBuilds());
        On("kokoro.download", a =>
        {
            var model = Build(a);
            if (!model.Ready && _ttsDownloads.GetValueOrDefault(model) is null)
                KokoroDownload(model);
            return KokoroBuilds();
        });
        On("kokoro.cancel", _ =>
        {
            foreach (var running in _ttsDownloads.Values)
                running?.Cancel();
            return KokoroBuilds();
        });
        On("kokoro.use", a => { ChooseTtsModel(Build(a)); return KokoroBuilds(); });
        On("kokoro.delete", a =>
        {
            var model = Build(a);
            if (StudioFlag(a, "confirmed") != true)
                throw new InvalidOperationException("Deleting a voice model needs confirmed:true");
            if (_ttsDownloads.GetValueOrDefault(model) is not null)
                throw new InvalidOperationException("Cancel the download first");
            if (!model.Ready || model == TtsModels.Find(_settings.Tts.Model)) // the old page offered Delete only then
                throw new InvalidOperationException("Only a downloaded build that is not chosen can be deleted");
            return DeleteTtsModelNow(model) is { } failed ? throw new InvalidOperationException(failed) : KokoroBuilds();
        });

        // The library, filtered and grouped as the old library did (an empty answer: the page says "No voice matches.").
        On("kokoro.library", a =>
        {
            var q = WebField(a, "q").Trim();
            return Tts.Voices.Where(v => q.Length == 0 || $"{v.Name} {v.Language} {v.Accent} {v.Gender}".Contains(q, StringComparison.OrdinalIgnoreCase))
                .GroupBy(v => v.Accent.Length > 0 ? $"{v.Language} · {v.Accent}" : v.Language)
                .SelectMany(g => g.Select(v => new { id = v.Name, label = VoiceLabel(v.Name), language = v.Language, accent = v.Accent, gender = v.Gender, group = g.Key }))
                .ToArray();
        });
        On("kokoro.play", a =>
        {
            var voice = BuiltIn(a);
            Read(null, $"Hello, I'm {VoiceLabel(voice)}. This is how I sound.", new VoiceChoice(voice));
            return null;
        });
        On("kokoro.useVoice", a => // the main voice only: the engine stays (as the old page's Use)
        {
            _settings.Tts.Voice = BuiltIn(a);
            _settings.Save();
            FillVoicePickers();
            return null;
        });

        // {parts: [{voice, weight}]}: two to four built-ins (the old editor's rows), weights snapped to the slider's 0.05 steps,
        // a voice listed twice summed (as the old editor).
        Dictionary<string, double> Mix(JsonElement a)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("parts is a list of {voice, weight}");
            if (parts.GetArrayLength() is < 2 or > 4)
                throw new InvalidOperationException("Blend two to four voices, each with some weight");
            var mix = new Dictionary<string, double>();
            foreach (var part in parts.EnumerateArray())
            {
                var voice = BuiltIn(part);
                var weight = StudioNum(part, "weight") ?? throw new InvalidOperationException("A weight is a number from 0 to 1");
                mix[voice] = mix.GetValueOrDefault(voice) + Math.Round(Math.Round(Math.Clamp(weight, 0, 1) / 0.05) * 0.05, 2);
            }
            return mix;
        }
        On("blend.list", _ => Blends());
        On("blend.play", a =>
        {
            Read(null, "This is how the blend sounds.", new VoiceChoice(WebField(a, "name") is { Length: > 0 } name ? name : "blend", Mix(a)));
            return null;
        });
        On("blend.playSaved", a =>
        {
            var custom = Saved(WebField(a, "name"));
            Read(null, $"Hello, I'm {custom.Name}.", new VoiceChoice(custom.Name, custom.Mix));
            return null;
        });
        On("blend.save", a => SaveBlend(WebField(a, "name").Trim(), Mix(a), WebField(a, "replacing") is { Length: > 0 } r ? r : null) is { } problem
            ? throw new InvalidOperationException(problem) : Blends());
        On("blend.rename", a =>
        {
            var from = Saved(WebField(a, "from")).Name;
            return RenameVoice(from, WebField(a, "to").Trim()) is { } problem ? throw new InvalidOperationException(problem) : Blends();
        });
        On("blend.delete", a =>
        {
            var name = Saved(WebField(a, "name")).Name;
            if (StudioFlag(a, "confirmed") != true)
                throw new InvalidOperationException("Deleting a custom voice needs confirmed:true");
            DeleteVoiceNow(name);
            return Blends();
        });
        RegisterTtsChatterbox(bridge);
    }

    // Download through ModelDownload (Cancel while running); each MB is pushed as kokoro.progress.
    private void KokoroDownload(TtsModel model)
    {
        if (_ttsDownloads.GetValueOrDefault(model) is null)
            _kokoroProgress.Remove(model);
        ModelDownload($"{model.Label.ToLowerInvariant()} voice model", ct => model.DownloadAsync(new Relay<(long done, long total)>(p =>
        {
            Dispatcher.InvokeAsync(() => // the downloader's thread: _kokoroProgress is the UI thread's
            {
                var shown = _kokoroProgress.TryGetValue(model, out var was) ? was : ((long, long)?)null;
                _kokoroProgress[model] = p;
                if (shown is null || shown.Value.Item1 >> 20 != p.done >> 20)
                    PushKokoro("kokoro.progress");
            });
        }), ct), model.Folder, () => _ttsDownloads.GetValueOrDefault(model), c => _ttsDownloads[model] = c);
        PushKokoro("kokoro.changed"); // started, or cancelled
    }

    private void PushKokoro(string evt) => PushVoices(evt, KokoroBuilds);

    // One push per burst, as PushReading, data read when it goes. From any thread.
    private void PushVoices(string evt, Func<object> data)
    {
        if (!_voicesPushQueued.TryAdd(evt, 0))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            _voicesPushQueued.TryRemove(evt, out _);
            _readingBridge?.Push(evt, data());
        });
    }

    // Each build: name (the old radio's label), size (bytes), downloaded, inUse (downloaded and reading now), chosen, status
    // (RefreshVoiceStatus's text, or the download's progress), canDelete, deleteNote (the confirm's tail, "" when nothing is lost),
    // downloading, progress {done, total} or null.
    private object[] KokoroBuilds()
    {
        var (active, chosen) = (TtsModels.Active, TtsModels.Find(_settings.Tts.Model));
        return TtsModels.All.Select(model =>
        {
            var ready = model.Ready;
            var downloading = _ttsDownloads.GetValueOrDefault(model) is not null;
            (long Done, long Total)? progress = downloading && _kokoroProgress.TryGetValue(model, out var p) ? p : null;
            var what = $"{model.Label.ToLowerInvariant()} voice model";
            return (object)new
            {
                id = model.Key, name = $"{model.Label} · {model.DownloadBytes >> 20} MB", label = model.Label, size = model.DownloadBytes,
                downloaded = ready, inUse = ready && model == active, chosen = model == chosen,
                status = progress is { } q ? $"Downloading the {what}: {q.Done >> 20} of {q.Total >> 20} MB ({q.Done * 100 / q.Total}%)"
                    : downloading ? $"Downloading the {what}…" : KokoroStatus(model, active, chosen),
                canDelete = ready && model != chosen, deleteNote = DeleteNote(model), downloading,
                progress = progress is { } r ? new { done = r.Done, total = r.Total } : null,
            };
        }).ToArray();
    }

    // The saved blends with their mix as the old list showed it, the editor's defaults (as the old ResetBlendEditor), its limits (2 to 4
    // rows, "Add a voice" adds Tts.Voices[0] at 0.5, weights 0-1 in 0.05 steps) and the voices a row can pick.
    private object Blends() => new
    {
        voices = _settings.CustomVoices.Select(c => new
        {
            name = c.Name, mix = c.Mix.Select(kv => new { voice = kv.Key, weight = kv.Value }).ToArray(),
            mixText = string.Join(" + ", Tts.Weights(new VoiceChoice(c.Name, c.Mix)).weights.Select(kv => $"{kv.Key} {kv.Value * 100:0}%")),
        }).ToArray(),
        defaults = new { name = "", parts = new[] { new { voice = "af_heart", weight = 0.5 }, new { voice = "bm_george", weight = 0.5 } } },
        limits = new { minVoices = 2, maxVoices = 4, weight = new { min = 0.0, max = 1.0, step = 0.05 }, add = new { voice = Tts.Voices[0].Name, weight = 0.5 } },
        choices = Tts.Voices.Select(v => new { id = v.Name, name = $"{VoiceLabel(v.Name)} · {v.Language}" }).ToArray(),
    };
}
