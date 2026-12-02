using System.IO;
using System.Text.RegularExpressions;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace AgentOrchestrator;

// The Text to Speech tab's Studio logic: file names, MP3 export, waveform peaks, recent files.
internal static class TtsStudio
{
    internal static string DefaultFolder => Path.Combine(AppSettings.DataRoot, "TTS_Output");

    // <yyyy-MM-dd_HH-mm>_<first four words, A-Za-z0-9_- only, joined by "-", cut to 32>; "speech" when no word is left.
    internal static string DefaultName(string text, DateTime now)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => Regex.Replace(w, "[^A-Za-z0-9_-]", ""))
            .Where(w => w.Length > 0).Take(4);
        var slug = string.Join("-", words);
        if (slug.Length > 32) slug = slug[..32];
        if (slug.Length == 0) slug = "speech";
        return $"{now:yyyy-MM-dd_HH-mm}_{slug}";
    }

    internal static string? NameError(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null; // empty = the default name
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "A file name can't contain \\ / : * ? \" < > |";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "A file name can't end with a dot or a space.";
        var stem = name.Split('.')[0].TrimEnd();
        if (Regex.IsMatch(stem, "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase))
            return $"\"{stem}\" is a reserved name in Windows.";
        return null;
    }

    internal static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name + ".mp3");
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{name} ({n}).mp3");
        return path;
    }

    // UniquePath, with the file made empty at once so a second export started meanwhile picks the next name (the encoder overwrites it).
    internal static string ReservePath(string folder, string name)
    {
        while (true)
        {
            var path = UniquePath(folder, name);
            try { new FileStream(path, FileMode.CreateNew).Dispose(); return path; }
            catch (IOException) when (File.Exists(path)) { } // taken since UniquePath looked: pick again
        }
    }

    internal static string? ExportError(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception e) { return $"Can't save in that folder: {e.Message}"; }
    }

    private static bool _mfStarted;

    internal static void EncodeMp3(float[] samples, int rate, int kbps, string path, CancellationToken cancel = default)
    {
        if (!_mfStarted) { MediaFoundationApi.Startup(); _mfStarted = true; }
        // At 24 kHz Media Foundation only offers MPEG-2 Layer III (160 kbps at most) and silently picks a lower rate:
        // resample to 48 kHz so the asked bitrate is honoured.
        if (rate is not (44100 or 48000))
        {
            var wdl = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(new RawFloats(samples, rate), 48000);
            var outBuf = new List<float>(samples.Length * 2 + 16);
            var chunk = new float[4096];
            int n;
            while ((n = wdl.Read(chunk, 0, chunk.Length)) > 0) outBuf.AddRange(chunk.AsSpan(0, n).ToArray());
            samples = outBuf.ToArray();
            rate = 48000;
        }
        // Mono and stereo at the same bitrate: Media Foundation's mono MP3 types stop at 128 kbps, so write the one channel twice.
        var pcm = new byte[samples.Length * 4];
        for (var i = 0; i < samples.Length; i++)
        {
            var s = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), s);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2), s);
        }
        using var reader = new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(rate, 16, 2));
        MediaFoundationEncoder.EncodeToMp3(new Cancellable(reader, cancel), path, kbps * 1000); // the app closing mid-export throws out of a Read
    }

    private sealed class Cancellable(IWaveProvider inner, CancellationToken cancel) : IWaveProvider
    {
        public WaveFormat WaveFormat => inner.WaveFormat;
        public int Read(byte[] buffer, int offset, int count) { cancel.ThrowIfCancellationRequested(); return inner.Read(buffer, offset, count); }
    }

    private sealed class RawFloats(float[] data, int rate) : NAudio.Wave.ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
    }

    internal static float[] Peaks(float[] samples, int bars)
    {
        var peaks = new float[bars];
        for (var b = 0; b < bars; b++)
        {
            int from = (int)((long)samples.Length * b / bars), to = (int)((long)samples.Length * (b + 1) / bars);
            for (var i = from; i < to; i++) peaks[b] = Math.Max(peaks[b], Math.Abs(samples[i]));
            peaks[b] = Math.Min(peaks[b], 1f);
        }
        return peaks;
    }

    internal static IReadOnlyList<string> Recent(string folder, int count) =>
        !Directory.Exists(folder) ? [] :
        Directory.EnumerateFiles(folder, "*.mp3").OrderByDescending(File.GetLastWriteTimeUtc).Take(count).ToList();

    internal static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception($"TtsStudio self-test failed: {what}"); }
        var dir = Path.Combine(Path.GetTempPath(), "ao-ttsstudio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var now = new DateTime(2026, 11, 29, 9, 5, 0);
            Check(DefaultName("The storm rolled in just after midnight.", now) == "2026-11-29_09-05_The-storm-rolled-in", "default name");
            Check(DefaultName("  ", now) == "2026-11-29_09-05_speech" && DefaultName("¿¡ — …", now) == "2026-11-29_09-05_speech", "no usable words");
            Check(DefaultName(new string('x', 80), now).Length == "2026-11-29_09-05_".Length + 32, "slug cut to 32");
            Check(NameError("") is null && NameError("my take 2") is null, "fine names");
            foreach (var bad in new[] { "a/b", "a:b", "what?", "CON", "nul", "trailing.", "trailing ", "a\"b" })
                Check(NameError(bad) is not null, $"bad name {bad}");
            File.WriteAllBytes(Path.Combine(dir, "take.mp3"), []);
            File.WriteAllBytes(Path.Combine(dir, "take (2).mp3"), []);
            Check(UniquePath(dir, "take") == Path.Combine(dir, "take (3).mp3") && UniquePath(dir, "new") == Path.Combine(dir, "new.mp3"), "unique path");
            Check(ExportError(dir) is null && ExportError(Path.Combine(dir, "made", "deeper")) is null, "creatable folder");
            Check(ExportError(Path.Combine(dir, "take.mp3", "sub")) is not null, "folder under a file");
            var tone = Enumerable.Range(0, 24000 * 2).Select(i => (float)(0.5 * Math.Sin(i * 2 * Math.PI * 440 / 24000))).ToArray();
            var mp3 = Path.Combine(dir, "tone.mp3");
            EncodeMp3(tone, 24000, 192, mp3);
            using (var r = new Mp3FileReader(mp3)) Check(Math.Abs(r.TotalTime.TotalSeconds - 2) < 0.15, "mp3 length");
            foreach (var kbps in new[] { 192, 320 })
            {
                var rated = Path.Combine(dir, "made", $"rate{kbps}.mp3"); // out of dir itself: the recent check below wants tone.mp3 newest there
                EncodeMp3(tone, 24000, kbps, rated);
                using var rr = new Mp3FileReader(rated);
                var got = rr.Mp3WaveFormat.AverageBytesPerSecond * 8;
                Check(Math.Abs(got - kbps * 1000) <= 1000, $"bitrate {kbps} kbps, got {got}");
            }
            var p = Peaks(tone, 90);
            Check(p.Length == 90 && p.All(v => v is > 0.4f and <= 0.51f) && Peaks([], 10).All(v => v == 0), "peaks");
            Check(Recent(dir, 2).Count == 2 && Path.GetFileName(Recent(dir, 2)[0]) == "tone.mp3" && Recent(Path.Combine(dir, "missing"), 5).Count == 0, "recent");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
