using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace AgentOrchestrator;

// JSON-dictionary UI localization (Locales/en.json, Locales/ru.json, optional override in <DataRoot>/locales/<lang>.json).
// XAML elements bind via `{local:Tr some.key}` so changing language updates all live controls immediately without restart.
internal sealed class Loc : INotifyPropertyChanged
{
    public static readonly (string Code, string NativeName)[] Languages =
    [
        ("en", "English"),
        ("ru", "Русский"),
    ];

    public static readonly Loc Shared = new();

    private static readonly object Gate = new();
    private static Dictionary<string, string>? _en;
    private static readonly Dictionary<string, Dictionary<string, string>> Cache = new(StringComparer.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;
    public static event Action? LanguageChanged;

    public string Current { get; private set; } = "en";

    public string this[string key] => T(key);

    public static string NormalizeLanguage(string? code) =>
        string.Equals(code?.Trim(), "ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";

    public static void SetLanguage(string? code)
    {
        var normalized = NormalizeLanguage(code);
        var changed = false;
        lock (Gate)
        {
            EnsureLoaded("en");
            EnsureLoaded(normalized);
            if (!string.Equals(Shared.Current, normalized, StringComparison.Ordinal))
            {
                Shared.Current = normalized;
                changed = true;
            }
        }
        if (changed)
            NotifyChanged();
    }

    private static void NotifyChanged()
    {
        void Raise()
        {
            Shared.PropertyChanged?.Invoke(Shared, new PropertyChangedEventArgs("Item[]"));
            Shared.PropertyChanged?.Invoke(Shared, new PropertyChangedEventArgs(nameof(Current)));
            LanguageChanged?.Invoke();
        }
        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
            d.BeginInvoke(Raise);
        else
            Raise();
    }

    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key))
            return "";
        lock (Gate)
        {
            var lang = Shared.Current;
            var current = EnsureLoaded(lang);
            if (current.TryGetValue(key, out var value) && value.Length > 0)
                return value;
            var fallback = EnsureLoaded("en");
            if (fallback.TryGetValue(key, out var enValue))
                return enValue;
            return key;
        }
    }

    public static string T(string key, params object?[] args)
    {
        var template = T(key);
        if (args.Length == 0)
            return template;
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public static IReadOnlyDictionary<string, string> DictionaryFor(string? code)
    {
        var lang = NormalizeLanguage(code);
        lock (Gate)
        {
            var merged = new Dictionary<string, string>(EnsureLoaded("en"), StringComparer.Ordinal);
            if (lang != "en")
                foreach (var (k, v) in EnsureLoaded(lang))
                    if (v.Length > 0)
                        merged[k] = v;
            return merged;
        }
    }

    private static Dictionary<string, string> EnsureLoaded(string code)
    {
        if (code == "en" && _en is not null)
            return _en;
        if (Cache.TryGetValue(code, out var existing))
            return existing;
        var dict = LoadEmbedded(code);
        var overridePath = Path.Combine(AppSettings.DataRoot, "locales", $"{code}.json");
        if (File.Exists(overridePath))
        {
            try
            {
                var custom = ParseJson(File.ReadAllText(overridePath));
                foreach (var (k, v) in custom)
                    dict[k] = v;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        if (code == "en")
            _en = dict;
        Cache[code] = dict;
        return dict;
    }

    private static Dictionary<string, string> LoadEmbedded(string code)
    {
        var resource = $"Locales/{code}.json";
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream(resource);
        if (stream is null)
            return new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StreamReader(stream);
        return ParseJson(reader.ReadToEnd());
    }

    private static Dictionary<string, string> ParseJson(string json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        return raw is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(raw, StringComparer.Ordinal);
    }

    internal static void ClearCacheForTest()
    {
        lock (Gate)
        {
            _en = null;
            Cache.Clear();
        }
    }

    // --self-test: verifies embedded en.json and ru.json are valid JSON, share identical keys and placeholders,
    // have no empty entries, and update live via Loc.SetLanguage and TrExtension.
    internal static void SelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException($"Localization self-test: {what}");
        }
        var en = LoadEmbedded("en");
        var ru = LoadEmbedded("ru");
        Check(en.Count > 0, "en.json must exist as an embedded resource and contain keys");
        Check(ru.Count > 0, "ru.json must exist as an embedded resource and contain keys");

        var missingInRu = en.Keys.Where(k => !ru.ContainsKey(k)).ToList();
        var extraInRu = ru.Keys.Where(k => !en.ContainsKey(k)).ToList();
        Check(missingInRu.Count == 0, $"ru.json is missing {missingInRu.Count} keys (first: {missingInRu.FirstOrDefault()})");
        Check(extraInRu.Count == 0, $"ru.json has {extraInRu.Count} extra keys (first: {extraInRu.FirstOrDefault()})");

        var emptyEn = en.Where(p => string.IsNullOrWhiteSpace(p.Value)).Select(p => p.Key).ToList();
        var emptyRu = ru.Where(p => string.IsNullOrWhiteSpace(p.Value)).Select(p => p.Key).ToList();
        Check(emptyEn.Count == 0, $"en.json has empty values (first: {emptyEn.FirstOrDefault()})");
        Check(emptyRu.Count == 0, $"ru.json has empty values (first: {emptyRu.FirstOrDefault()})");

        static string Placeholders(string text) => string.Join(",",
            Regex.Matches(text, @"\{(\d+)(?:,[^}]+)?(?::[^}]+)?\}").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x, StringComparer.Ordinal));
        foreach (var (key, enVal) in en)
        {
            var ruVal = ru[key];
            Check(Placeholders(enVal) == Placeholders(ruVal), $"placeholder mismatch on '{key}': en=[{Placeholders(enVal)}] vs ru=[{Placeholders(ruVal)}]");
        }

        var prev = Shared.Current;
        var notified = 0;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == "Item[]")
                notified++;
        };
        Shared.PropertyChanged += handler;
        try
        {
            SetLanguage("ru");
            Check(Shared.Current == "ru" && notified >= 1, "switching to ru did not notify bindings");
            Check(T("settings.tab.general") == ru["settings.tab.general"] && T("settings.tab.general") != en["settings.tab.general"],
                "ru translation must differ from en");
            var target = new System.Windows.Controls.TextBlock();
            BindingOperations.SetBinding(target, System.Windows.Controls.TextBlock.TextProperty, new Binding("[settings.tab.general]") { Source = Shared, Mode = BindingMode.OneWay });
            Check(target.Text == ru["settings.tab.general"], "WPF binding did not resolve ru text");
            SetLanguage("en");
            Check(Shared.Current == "en" && target.Text == en["settings.tab.general"], "switching back to en did not restore WPF binding text");
            Check(NormalizeLanguage("RU") == "ru" && NormalizeLanguage("invalid") == "en" && NormalizeLanguage(null) == "en", "language normalization");
        }
        finally
        {
            Shared.PropertyChanged -= handler;
            SetLanguage(prev);
        }
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]") { Source = Loc.Shared, Mode = BindingMode.OneWay };
        if (serviceProvider.GetService(typeof(IProvideValueTarget)) is IProvideValueTarget target && target.TargetObject is Setter)
            return binding;
        return binding.ProvideValue(serviceProvider);
    }
}
