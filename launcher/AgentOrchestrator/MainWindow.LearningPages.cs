using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;

namespace AgentOrchestrator;

// The Memory & Knowledge page (the sidebar's Memory & Knowledge, Memory on top): the self-learning stores in LauncherLogic.LearningFolder,
// read and changed through the engine's memory.py, knowledge.py and orchestrator.py --digest (one JSON line per run, off the
// UI thread). The pages share LearningView; each change re-reads or updates the store and draws its section again.
public partial class MainWindow
{
    private string? _learningPage; // "mk" (Memory & Knowledge) or "learning" while LearningView shows it
    private static readonly SolidColorBrush LearningRed = new(Color.FromRgb(0xFF, 0x66, 0x7A)); // the pages' error colour, as Remote API's
    // the Knowledge page, kept between visits
    private JsonElement? _feeds;
    private readonly List<JsonElement> _claims = [];
    private string _claimsQuery = "";
    private bool _claimsMore, _digestRunning;
    private string? _digestLine;
    private List<string> _digestErrors = [];

    // the Memory & Knowledge page: one ScrollViewer, two sections that each redraw on their own so the scroll position stays put
    private StackPanel? _memorySection, _knowledgeSection, _knowledgePart; // _knowledgePart: the Knowledge heading and its section, the jump link's target

    private bool MemoryKnowledgeDrawn => _memorySection?.Children.Count > 0 && _knowledgeSection?.Children.Count > 0;

    private void BuildMemoryKnowledgePage()
    {
        var page = LearningPage("Memory & Knowledge", "What local models know about you, and what your feeds said. Used in chat with models on this PC only, never sent to hosted models.");
        (_memorySection, _knowledgeSection) = (new StackPanel(), new StackPanel());
        StackPanel Part(string name, string intro, StackPanel section)
        {
            var head = new TextBlock { Text = name, FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 34, 0, 0) };
            var about = LearningText(intro);
            about.Margin = new Thickness(0, 4, 0, 0);
            return new StackPanel { Children = { head, about, section } };
        }
        var memory = Part("Memory", "Used in chat with models on this PC only. Never sent to hosted models.", _memorySection);
        var knowledge = Part("Knowledge", "What the feeds you follow said, fetched when the app starts, every 24 hours while it stays open, or when you press Fetch now. Local models can quote it in chat, with its source and date.", _knowledgeSection);
        _knowledgePart = knowledge;
        var jumps = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (name, target) in new[] { ("Memory", memory), ("Knowledge", knowledge) })
        {
            var link = new Hyperlink(new Run(name)) { Tag = "MkJump:" + name };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
            link.Click += (_, _) => target.BringIntoView();
            jumps.Children.Add(new TextBlock(link) { FontSize = 12, Margin = new Thickness(0, 0, 16, 0) });
        }
        page.Children.Add(jumps);
        page.Children.Add(memory);
        page.Children.Add(knowledge);
        LearningShow(page, "MemoryKnowledgePage");
    }

    private async void OpenLearning(string page)
    {
        CloseRemoteApi();
        CloseModelHub();
        CloseModelSettings();
        CloseSkills();
        CloseImages();
        CloseTts();
        CloseSystemMonitor();
        _learningPage = page;
        LearningView.Children.Clear();
        Reveal(CodeView, false);
        Reveal(ChatView, false);
        Reveal(LearningView, true);
        if (page == "mk")
        {
            BuildMemoryKnowledgePage();
            await Task.WhenAll(RefreshMemory(), RefreshKnowledge());
        }
        else
            await RefreshLearningPage(); // MainWindow.LearningPage.cs
    }

    private void CloseLearning()
    {
        _learningPage = null;
        Reveal(LearningView, false, released: () =>
        {
            LearningView.Children.Clear();
            (_memorySection, _knowledgeSection, _knowledgePart) = (null, null, null);
        });
    }

    // One learning script, run off the UI thread: its JSON result, or the error to show (its "ERROR: " line, else stderr's last line).
    private Task<(JsonElement? Result, string? Error)> RunLearningAsync(string script, params string[] args)
    {
        var root = _workflowRoot;
        return Task.Run<(JsonElement?, string?)>(() =>
        {
            if (root is null)
                return (null, "The engine folder is not set.");
            try
            {
                Directory.CreateDirectory(LauncherLogic.LearningFolder);
                using var process = Process.Start(LauncherLogic.BuildLearningCliStartInfo(LauncherLogic.FindPython(), root, script, args))!;
                process.StandardInput.Close();
                var stderr = process.StandardError.ReadToEndAsync();
                var (result, error) = LauncherLogic.ParseLearningOutput(process.StandardOutput.ReadToEnd());
                process.WaitForExit();
                if (error is null && result is not null && process.ExitCode == 0)
                    return (result, null);
                return (null, error ?? stderr.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
                    ?? $"{script} exited with code {process.ExitCode}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            { return (null, e.Message); }
        });
    }

    // ---- shared pieces, drawn as the Skills page draws its own

    private static TextBlock LearningText(string text, double size = 12, bool muted = true)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        if (muted)
            t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    private StackPanel LearningPage(string title, string intro)
    {
        var heading = new TextBlock { Text = title, FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 22, FontWeight = FontWeights.SemiBold };
        var about = LearningText(intro);
        about.Margin = new Thickness(0, 4, 0, 0);
        return new StackPanel { MaxWidth = 860, Margin = new Thickness(36, 28, 36, 36), Children = { heading, about } };
    }

    private void LearningShow(StackPanel page, string tag)
    {
        LearningView.Children.Clear();
        LearningView.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Tag = tag });
    }

    private static TextBlock LearningHeading(string text)
    {
        var head = LearningText(text, 11);
        head.FontWeight = FontWeights.SemiBold;
        head.Margin = new Thickness(0, 26, 0, 6);
        return head;
    }

    // error in red, else note muted; nothing when both are empty
    private static void LearningStatus(StackPanel page, string? error, string? note = null)
    {
        if ((error ?? note) is not { Length: > 0 } text)
            return;
        var line = LearningText(text, 12, error is null);
        if (error is not null)
            line.Foreground = LearningRed;
        line.Margin = new Thickness(0, 10, 0, 0);
        page.Children.Add(line);
    }

    private Button LearningButton(string content, string tag, Action click, Thickness? margin = null)
    {
        var button = new Button { Content = content, Tag = tag, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4),
            Margin = margin ?? new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => click();
        return button;
    }

    private static TextBox LearningBox(string tag, string tip, Action enter, string text = "")
    {
        var box = new TextBox { Text = text, Tag = tag, ToolTip = tip, Height = 30, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            enter();
        };
        return box;
    }

    // rows in a card, a rule between each
    private static Border LearningCard(IEnumerable<UIElement> rows)
    {
        var card = new StackPanel();
        foreach (var row in rows)
        {
            if (card.Children.Count > 0)
            {
                var rule = new Border { Height = 1, Opacity = 0.7 };
                rule.SetResourceReference(Border.BackgroundProperty, "Border");
                card.Children.Add(rule);
            }
            card.Children.Add(row);
        }
        var border = new Border { Child = card, BorderThickness = new Thickness(1), Margin = new Thickness(0, 4, 0, 0) };
        border.SetResourceReference(Border.BackgroundProperty, "Card");
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        border.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        return border;
    }

    // ---- Memory

    private async Task RefreshMemory(string? error = null, string? note = null)
    {
        var (list, listError) = await RunLearningAsync("memory.py", LauncherLogic.LearningFolder, "list");
        RenderMemoryPage(list, error ?? listError, note);
    }

    // add, edit or delete; then the list again, with the outcome
    private async Task ChangeMemory(params string[] args)
    {
        LearningView.IsEnabled = false;
        var (result, error) = await RunLearningAsync("memory.py", [LauncherLogic.LearningFolder, .. args]);
        var copy = result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Null;
        await RefreshMemory(error, copy ? "Already remembered." : null);
        LearningView.IsEnabled = true;
    }

    private void RenderMemoryPage(JsonElement? list, string? error, string? note)
    {
        if (_learningPage != "mk" || _memorySection is not { } page)
            return;
        page.Children.Clear();
        var kind = new ComboBox { Tag = "MemoryKind", Width = 130, ItemsSource = new[] { "fact", "preference", "decision", "wording" }, SelectedIndex = 0,
            Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        TextBox? text = null;
        void Add()
        {
            if (text!.Text.Trim() is { Length: > 0 } t)
                _ = ChangeMemory("add", (string)kind.SelectedItem, t);
        }
        text = LearningBox("MemoryText", "Something to remember", Add);
        var add = LearningButton("Add", "MemoryAdd", Add);
        DockPanel.SetDock(kind, Dock.Left);
        DockPanel.SetDock(add, Dock.Right);
        page.Children.Add(new DockPanel { Margin = new Thickness(0, 14, 0, 0), Children = { kind, add, text } });
        LearningStatus(page, error, note);

        var items = list is { ValueKind: JsonValueKind.Object } l && l.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array
            ? i.EnumerateArray().Reverse().ToList() : []; // newest first
        page.Children.Add(LearningHeading(items.Count == 1 ? "1 ITEM" : $"{items.Count} ITEMS"));
        if (items.Count == 0 && list is not null)
            page.Children.Add(LearningText("Nothing remembered yet. Add something above, or tell a local model about yourself in chat."));
        static string Day(JsonElement e, string name) => e.TryGetProperty(name, out var t) && t.TryGetDouble(out var s)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(s * 1000)).LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "";
        var rows = new List<UIElement>();
        foreach (var item in items)
        {
            var id = item.GetProperty("id").GetRawText();
            var (created, updated) = (Day(item, "created"), Day(item, "updated"));
            var head = LearningText(Str(item, "kind").ToUpperInvariant() + "   " + (updated == created ? $"Added {created}" : $"Added {created} · edited {updated}"), 10.5);
            var said = new TextBlock { Text = Str(item, "text"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            var body = new StackPanel { Children = { head, said } };
            if (Str(item, "reason") is { Length: > 0 } reason)
                body.Children.Add(LearningText("Reason: " + reason, 11.5));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            buttons.Children.Add(LearningButton("Edit", "MemoryEdit:" + id, () =>
            {
                if (body.Children.IndexOf(said) is not (var at and >= 0))
                    return; // already editing
                TextBox? box = null;
                void Save()
                {
                    if (box!.Text.Trim() is { Length: > 0 } t)
                        _ = ChangeMemory("edit", id, t);
                }
                box = LearningBox("MemoryEditText:" + id, "The item's text", Save, said.Text);
                var save = LearningButton("Save", "MemorySave:" + id, Save);
                DockPanel.SetDock(save, Dock.Right);
                body.Children.RemoveAt(at);
                body.Children.Insert(at, new DockPanel { Margin = new Thickness(0, 4, 0, 0), Children = { save, box } });
                box.Focus();
                box.SelectAll();
            }));
            buttons.Children.Add(LearningButton("Delete", "MemoryDelete:" + id, () => _ = ChangeMemory("delete", id)));
            DockPanel.SetDock(buttons, Dock.Right);
            rows.Add(new DockPanel { Margin = new Thickness(14, 10, 14, 10), Children = { buttons, body } });
        }
        if (rows.Count > 0)
            page.Children.Add(LearningCard(rows));
    }

    // ---- Knowledge

    private string[] ClaimWords() => _claimsQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // ponytail: More shows while the last page had claims, so the last click may find none; claims_page from the engine would end it exactly
    private void SetClaims(JsonElement page, bool append)
    {
        if (!append)
            _claims.Clear();
        _claims.AddRange(page.EnumerateArray());
        _claimsMore = _claimsQuery.Length == 0 && page.GetArrayLength() > 0; // a search is one page, best first
    }

    private async Task RefreshKnowledge(string? error = null)
    {
        var folder = LauncherLogic.LearningFolder;
        var feeds = RunLearningAsync("knowledge.py", folder, "feeds");
        var claims = RunLearningAsync("knowledge.py", [folder, "claims", "0", .. ClaimWords()]);
        var ((f, feedsError), (c, claimsError)) = (await feeds, await claims);
        if (f is { ValueKind: JsonValueKind.Array })
            _feeds = f;
        if (c is { ValueKind: JsonValueKind.Array } page)
            SetClaims(page, false);
        RenderKnowledgePage(error ?? feedsError ?? claimsError);
    }

    // one knowledge.py change; apply takes its result, then the page is drawn again
    private async Task ChangeKnowledge(Action<JsonElement> apply, params string[] args)
    {
        LearningView.IsEnabled = false;
        var (result, error) = await RunLearningAsync("knowledge.py", [LauncherLogic.LearningFolder, .. args]);
        if (result is { } r)
            apply(r);
        LearningView.IsEnabled = true;
        RenderKnowledgePage(error);
    }

    // The feeds fetch on their own: on every launch (30 s after start), unless the last fetch is under FeedLaunchFloor old (a
    // restart soon after another, as a publish does, does not ask the same feeds again), then while the app stays open every
    // 24 hours (checked hourly) after the last fetch, by Fetch now or by this. Fetching is plain HTTP (no model). Smokes never
    // fetch (App sets NoFeedSchedule).
    internal static bool NoFeedSchedule;
    internal static readonly TimeSpan FeedEvery = TimeSpan.FromHours(24), FeedLaunchFloor = TimeSpan.FromMinutes(30);
    private DispatcherTimer? _feedTimer;

    private void InitFeedSchedule()
    {
        if (NoFeedSchedule)
            return;
        var launch = true;
        _feedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _feedTimer.Tick += (_, _) =>
        {
            _feedTimer.Interval = TimeSpan.FromHours(1);
            if (FeedsDue(_settings.FeedsFetchedUtc, DateTime.UtcNow, launch) && !_digestRunning)
                _ = FetchFeeds();
            launch = false;
        };
        _feedTimer.Start();
    }

    // launch: the first look after start, due once the last fetch is FeedLaunchFloor old; later looks, once it is FeedEvery old.
    internal static bool FeedsDue(DateTime? last, DateTime now, bool launch = false) =>
        last is not { } at || now - at >= (launch ? FeedLaunchFloor : FeedEvery);

    internal static void FeedScheduleSelfTest()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        if (!FeedsDue(null, now) || FeedsDue(now.AddHours(-23), now) || !FeedsDue(now.AddHours(-24), now) || !FeedsDue(now.AddDays(-3), now))
            throw new InvalidOperationException("Knowledge feeds: not due once a day");
        if (!FeedsDue(null, now, true) || !FeedsDue(now.AddHours(-2), now, true) || FeedsDue(now.AddMinutes(-10), now, true))
            throw new InvalidOperationException("Knowledge feeds: not fetched on launch (or again right after a restart)");
    }

    private async Task FetchFeeds()
    {
        _digestRunning = true;
        RenderKnowledgePage(null);
        var (result, error) = await RunLearningAsync("orchestrator.py", "--digest", LauncherLogic.LearningFolder);
        _digestRunning = false;
        if (result is { ValueKind: JsonValueKind.Object } r)
        {
            _settings.FeedsFetchedUtc = DateTime.UtcNow;
            _settings.Save();
            int Count(string name) => r.TryGetProperty(name, out var n) && n.TryGetInt32(out var v) ? v : 0;
            _digestLine = $"Last fetch: {Count("new")} new, {Count("skipped")} skipped, from {Count("feeds")} feed{(Count("feeds") == 1 ? "" : "s")}.";
            _digestErrors = r.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                ? errors.EnumerateArray().Select(e => $"{Str(e, "url")}: {Str(e, "error")}").ToList() : [];
        }
        await RefreshKnowledge(error); // feed titles and the new claims
    }

    private void RenderKnowledgePage(string? error)
    {
        if (_learningPage != "mk" || _knowledgeSection is not { } page)
            return;
        page.Children.Clear();
        LearningStatus(page, error);

        page.Children.Add(LearningHeading("FEEDS"));
        var feeds = _feeds is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToList() : [];
        if (feeds.Count > 0)
            page.Children.Add(LearningCard(feeds.Select(feed =>
            {
                var url = Str(feed, "url");
                var remove = LearningButton("Remove", "FeedRemove:" + url, () => _ = ChangeKnowledge(r => _feeds = r, "remove-feed", url));
                DockPanel.SetDock(remove, Dock.Right);
                var name = Str(feed, "title") is { Length: > 0 } title
                    ? new StackPanel { Children = { new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap }, LearningText(url, 11) } }
                    : (UIElement)new TextBlock { Text = url, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                return (UIElement)new DockPanel { Margin = new Thickness(14, 8, 14, 8), Children = { remove, name } };
            })));
        else if (_feeds is not null)
            page.Children.Add(LearningText("Nothing followed yet. Add a feed or web page address below."));
        TextBox? feedBox = null;
        void AddFeed()
        {
            if (feedBox!.Text.Trim() is { Length: > 0 } url)
                _ = ChangeKnowledge(r => _feeds = r, "add-feed", url);
        }
        feedBox = LearningBox("FeedUrl", "A feed (RSS or Atom) or web page address (http or https)", AddFeed);
        var addFeed = LearningButton("Add URL", "FeedAdd", AddFeed);
        var fetch = LearningButton(_digestRunning ? "Fetching…" : "Fetch now", "FeedFetch", () => _ = FetchFeeds());
        fetch.IsEnabled = !_digestRunning && feeds.Count > 0;
        DockPanel.SetDock(fetch, Dock.Right);
        DockPanel.SetDock(addFeed, Dock.Right);
        page.Children.Add(new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { fetch, addFeed, feedBox } });
        if (_digestLine is not null)
        {
            var line = LearningText(_digestLine);
            line.Margin = new Thickness(0, 8, 0, 0);
            page.Children.Add(line);
        }
        foreach (var failed in _digestErrors)
            page.Children.Add(new TextBlock { Text = failed, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = LearningRed, Margin = new Thickness(0, 2, 0, 0) });

        page.Children.Add(LearningHeading(_claimsQuery.Length > 0 ? $"CLAIMS MATCHING \"{_claimsQuery.ToUpperInvariant()}\"" : "CLAIMS, NEWEST FIRST"));
        TextBox? searchBox = null;
        void Search()
        {
            _claimsQuery = searchBox!.Text.Trim();
            _ = ChangeKnowledge(r => SetClaims(r, false), ["claims", "0", .. ClaimWords()]);
        }
        searchBox = LearningBox("ClaimsSearch", "Words to look for; empty shows the newest", Search, _claimsQuery);
        var search = LearningButton("Search", "ClaimsSearchGo", Search);
        DockPanel.SetDock(search, Dock.Right);
        page.Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 6), Children = { search, searchBox } });
        if (_claims.Count > 0)
            page.Children.Add(LearningCard(_claims.Select(ClaimRow)));
        else
            page.Children.Add(LearningText(_claimsQuery.Length > 0 ? "No claims match." : "No claims yet. Follow a feed and press Fetch now."));
        if (_claimsMore)
            page.Children.Add(LearningButton("More", "ClaimsMore", () => _ = ChangeKnowledge(r => SetClaims(r, true), "claims", _claims.Count.ToString(CultureInfo.InvariantCulture)),
                new Thickness(0, 10, 0, 0)));
    }

    private UIElement ClaimRow(JsonElement claim)
    {
        var id = claim.GetProperty("id").GetRawText();
        var date = Str(claim, "published") is var p && p.Length > 10 ? p[..10] : p;
        var body = new StackPanel { Children = { LearningText($"{Str(claim, "source")} · {(Str(claim, "date_source") == "fetched" ? "seen " : "")}{date}", 10.5) } };
        var (title, text) = (Str(claim, "title"), Str(claim, "text"));
        if (title.Length > 0)
            body.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        var rest = title.Length > 0 && text.StartsWith(title + ": ", StringComparison.Ordinal) ? text[(title.Length + 2)..] : text == title ? "" : text; // the engine stores "title: summary"
        if (rest.Length > 0)
            body.Children.Add(LearningText(rest));
        // feed text is untrusted: only an http(s) link opens, in the default browser
        if (Uri.TryCreate(Str(claim, "link"), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var link = new Hyperlink(new Run(uri.AbsoluteUri)) { Tag = "ClaimLink:" + id, ToolTip = uri.AbsoluteUri };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
            link.Click += (_, _) => _openExternal(uri.AbsoluteUri);
            body.Children.Add(new TextBlock(link) { FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
        }
        var delete = LearningButton("Delete", "ClaimDelete:" + id, () => _ = ChangeKnowledge(r =>
        {
            if (r.TryGetProperty("deleted", out var gone) && gone.ValueKind == JsonValueKind.True)
                _claims.RemoveAll(c => c.GetProperty("id").GetRawText() == id);
        }, "delete-claim", id));
        delete.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(delete, Dock.Right);
        return new DockPanel { Margin = new Thickness(14, 10, 14, 10), Children = { delete, body } };
    }

    internal static void LearningPagesSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("Learning pages self-test failed: " + what);
        }
        var request = JsonNode.Parse(LauncherLogic.BuildChatRequest("implementer", [new("user", "hi")]))!.AsObject();
        Check((string?)request["learning"] == LauncherLogic.LearningFolder && LauncherLogic.LearningFolder.EndsWith(Path.DirectorySeparatorChar + "learning"),
            "the chat request names the learning folder");
        Check((string?)request["worker"] == "implementer" && request["messages"]!.AsArray().Count == 1, "the chat request keeps worker and messages");

        const string root = @"Y:\Engine", folder = @"Y:\Data\learning";
        string Args(string script, params string[] args) => string.Join("|", LauncherLogic.BuildLearningCliStartInfo(@"Y:\py\python.exe", root, script, args).ArgumentList);
        Check(Args("memory.py", folder, "list") == @"Y:\Engine\engine\memory.py|Y:\Data\learning|list", "memory list");
        Check(Args("memory.py", folder, "add", "preference", "short answers please") == @"Y:\Engine\engine\memory.py|Y:\Data\learning|add|preference|short answers please", "memory add");
        Check(Args("memory.py", folder, "edit", "3", "new text") == @"Y:\Engine\engine\memory.py|Y:\Data\learning|edit|3|new text", "memory edit");
        Check(Args("memory.py", folder, "delete", "3") == @"Y:\Engine\engine\memory.py|Y:\Data\learning|delete|3", "memory delete");
        Check(Args("knowledge.py", folder, "feeds") == @"Y:\Engine\engine\knowledge.py|Y:\Data\learning|feeds", "knowledge feeds");
        Check(Args("knowledge.py", folder, "add-feed", "https://example.com/rss") == @"Y:\Engine\engine\knowledge.py|Y:\Data\learning|add-feed|https://example.com/rss", "knowledge add-feed");
        Check(Args("knowledge.py", folder, "claims", "0", "llama", "cpp") == @"Y:\Engine\engine\knowledge.py|Y:\Data\learning|claims|0|llama|cpp", "knowledge claims search");
        Check(Args("knowledge.py", folder, "delete-claim", "7") == @"Y:\Engine\engine\knowledge.py|Y:\Data\learning|delete-claim|7", "knowledge delete-claim");
        Check(Args("orchestrator.py", "--digest", folder) == @"Y:\Engine\engine\orchestrator.py|--digest|Y:\Data\learning", "orchestrator --digest");
        var info = LauncherLogic.BuildLearningCliStartInfo(@"Y:\py\python.exe", root, "memory.py", folder, "list");
        Check(info.FileName == @"Y:\py\python.exe" && info.WorkingDirectory == root && info.RedirectStandardOutput && info.CreateNoWindow, "runs python in the engine folder, hidden");

        var (result, error) = LauncherLogic.ParseLearningOutput("loading\n{\"id\": 4}\n");
        Check(error is null && result?.GetProperty("id").GetInt32() == 4, "the last JSON line");
        (result, error) = LauncherLogic.ParseLearningOutput("{\"feeds\": 1}\r\n{\"feeds\": 2}");
        Check(error is null && result?.GetProperty("feeds").GetInt32() == 2, "the last of two JSON lines");
        (result, error) = LauncherLogic.ParseLearningOutput("ERROR: no memory item 9\n");
        Check(result is null && error == "no memory item 9", "an ERROR line is an error");
        (result, error) = LauncherLogic.ParseLearningOutput("[{\"url\": \"https://a\"}]");
        Check(error is null && result?.GetArrayLength() == 1, "a JSON list");
        (result, error) = LauncherLogic.ParseLearningOutput("");
        Check(result is null && error is null, "no output");
    }
}
