using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Fit = AgentOrchestrator.HubLogic.Fit;
using HubKind = AgentOrchestrator.HubLogic.HubKind;
using HubModel = AgentOrchestrator.HubLogic.HubModel;
using HubVariant = AgentOrchestrator.HubLogic.HubVariant;

namespace AgentOrchestrator;

// The Models Hub page (the sidebar's Models Hub, under Remote API), in the centre column in place of Code and Chat: search
// Hugging Face's GGUF models (HubLogic: URLs, paging, fuzzy filter, ranking), sort them, and see one in the detail pane.
// docs/model-hub-findings.md has the facts and the plan.
public partial class MainWindow
{
    // --ui-smoke and --screenshots put a fake handler here (no live network in any test); null: the real one.
    internal static Func<HttpMessageHandler>? HubHttpHandlerFactory;
    internal static double? HubVramGiBOverride, HubRamGiBOverride; // --ui-smoke: the GPU memory and RAM the fit checks assume

    // OnDisk: the repos with a GGUF in the hub cache ("org/name"), the Models folder or the download folder ("name"): the
    // rows' green dot. Plus the downloads finished since.
    private sealed record HubMachine(double? VramGiB, double RamGiB, HashSet<string> OnDisk);

    // The page's one download: its repo and weights, the last progress, and how it ended. Cancelled: back to null.
    private enum HubDlState { Running, Failed, Done }
    private sealed record HubDl(string Repo, string Label, HubProgress? Progress, HubDlState State, string Error = "");
    private HubDl? _hubDl;
    private CancellationTokenSource? _hubDlCts; // OnClosing cancels it; leaving the page or switching rows does not
    private Task _hubDlTask = Task.CompletedTask; // smokes await it
    // Downloads must not follow redirects themselves (HubDownloader reads the hub's redirect) and may take hours.
    private static HttpClient? _hubDlHttp;
    private static HttpClient HubDlHttp => _hubDlHttp ??= NewHubDlHttp();
    private Border _hubStrip = new(), _hubDlSlot = new(), _hubDlNotice = new();
    private TextBlock _hubStripText = new(), _hubDlText = new();
    private Border _hubDlFill = new();
    // Bumped when the GGUFs on disk change (a download finished, the models folder changed): the model pickers rescan.
    internal int _localModelsVersion;

    private const double HubGiB = 1024.0 * 1024 * 1024;
    private const int HubMaxPages = 4, HubEnoughRows = 8; // at most 4 pages (400 repos) in the list: rows are rebuilt on each refill
    private static readonly TimeSpan HubCacheFor = TimeSpan.FromMinutes(5);

    private HttpClient? _hubHttp;
    private HttpClient HubHttp => _hubHttp ??= NewHubHttp();
    private readonly Dictionary<(string Query, string Sort, HubKind Kinds, string Brands), (DateTime At, List<HubModel> Rows, Uri? Next)> _hubPageCache = new();
    private Task<HubMachine> _hubMachine = Task.FromResult(new HubMachine(null, 0, []));
    private CancellationTokenSource? _hubCts;
    private Task _hubTask = Task.CompletedTask; // smokes await it
    private DispatcherTimer? _hubDebounce;
    private (string Query, string Sort, HubKind Kinds, string Brands) _hubKey = ("", "trending", HubKind.Text, "");
    private List<HubModel> _hubAll = [], _hubShown = [];
    private Uri? _hubNext;
    private int _hubPages;
    private bool _hubLoadingMore;
    private HubModel? _hubSelected;
    // Repo id -> its smallest weights (HubLogic.SmallestWeights; null: no GGUF), from the detail and, while Fits my GPU is on,
    // the background fetch (_hubSizeTask, smokes await it); _hubSizeTried: failed fetches, not asked again until reopened.
    private readonly Dictionary<string, long?> _hubSmallest = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hubSizeTried = new(StringComparer.OrdinalIgnoreCase);
    private Task _hubSizeTask = Task.CompletedTask;
    private CancellationTokenSource? _hubSizeFor;
    private TextBox _hubSearch = new();
    private StackPanel _hubList = new(), _hubStatus = new();
    private TextBlock _hubFooter = new(), _hubSortLabel = new(), _hubKindsLabel = new();
    private System.Windows.Shapes.Ellipse _hubBrandDot = new();
    private Border _hubDetail = new();
    private ScrollViewer _hubDetailScroll = new();
    // The selected model's detail: its loads (cancelled when another row is selected), their replies cached by address
    // (null: 404), the weights picked for Download and the variants in fit order.
    private CancellationTokenSource? _hubDetailCts;
    private Task _hubDetailTask = Task.CompletedTask; // smokes await it
    private readonly Dictionary<string, (DateTime At, string? Text)> _hubTextCache = new();
    private HubVariant? _hubVariant;
    private List<HubVariant> _hubVariantList = [];
    private string _hubSha = "";
    private (double? Vram, double? Ram) _hubFitFor;
    private WrapPanel _hubChips = new();
    private Border _hubWeights = new(), _hubReadme = new(), _hubSaveTo = new(), _hubFolderChip = new() { Tag = new TextBlock() };
    private TextBlock _hubFacts = new();
    private Button _hubDownloadButton = new();

    private static HttpClient NewHubHttp()
    {
        var http = new HttpClient(HubHttpHandlerFactory?.Invoke() ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AgentOrchestrator");
        return http;
    }

    private static HttpClient NewHubDlHttp()
    {
        var http = new HttpClient(HubHttpHandlerFactory?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AgentOrchestrator");
        return http;
    }

    // Where downloads go: the chosen folder (flat: folder\<repo name>\<file>) when it exists or can be created, else the cache.
    private (string Root, HubLayout Layout) HubTarget()
    {
        if (_settings.HubDownloadFolder is { Length: > 0 } folder)
            try
            {
                Directory.CreateDirectory(folder);
                return (folder, HubLayout.Flat);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return (LauncherLogic.HubCache(), HubLayout.HfCache);
    }

    // Where an image model and its parts download (ImageGen.HubPlan's root): a flat Save to, else the image models folder.
    private string ImageHubRoot() => HubTarget() is (var root, HubLayout.Flat) ? root : ImageGen.ModelsRoot;

    // The Downloaded set's key for a repo: its id in the cache, its folder name (the part after the slash) in a flat folder.
    private static string HubDownloadedKey(string repo, HubLayout layout) => layout == HubLayout.Flat ? repo.Split('/')[^1] : repo;

    private bool HubRowOnDisk(string repo) =>
        _hubMachine.IsCompletedSuccessfully && _hubMachine.Result.OnDisk is var on && (on.Contains(repo) || on.Contains(repo.Split('/')[^1]));

    private HashSet<string> HubOnDisk()
    {
        var on = HubDownloadedAt(LauncherLogic.HubCache(), HubLayout.HfCache);
        foreach (var folder in new[] { _settings.ModelsFolder, _settings.HubDownloadFolder })
            if (folder.Length > 0)
                on.UnionWith(HubDownloadedAt(folder, HubLayout.Flat));
        return on;
    }

    // The rows' green dots from OnDisk.
    private void HubShowOnDisk()
    {
        foreach (var row in HubRows())
            if (SmokeFind<System.Windows.Shapes.Ellipse>(row, e => e.Tag as string == "HubRowOnDisk") is { } dot)
                dot.Visibility = HubRowOnDisk(((HubModel)row.DataContext).Id) ? Visibility.Visible : Visibility.Collapsed;
    }

    // The repos holding a GGUF at the target (as HubDownloadedKey names them).
    private static HashSet<string> HubDownloadedAt(string root, HubLayout layout)
    {
        static bool HasGguf(string dir) => Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.gguf", SearchOption.AllDirectories).Any();
        try
        {
            return layout == HubLayout.Flat
                ? Directory.EnumerateDirectories(root).Where(HasGguf).Select(d => Path.GetFileName(d)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : Directory.EnumerateDirectories(root, "models--*").Where(d => HasGguf(Path.Combine(d, "snapshots"))).Select(HubCacheRepo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private static string HubCacheRepo(string dir) => Path.GetFileName(dir)["models--".Length..].Replace("--", "/");

    // Save to: the folder chosen ("" or the cache itself: the cache), then everything that depends on it.
    private void HubSetFolder(string folder)
    {
        if (folder.Length > 0 && string.Equals(Path.GetFullPath(folder).TrimEnd('\\'), Path.GetFullPath(LauncherLogic.HubCache()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            folder = "";
        _settings.HubDownloadFolder = folder;
        _settings.Save();
        var root = HubTarget().Root;
        _hubMachine = _hubMachine.IsCompletedSuccessfully
            ? Task.FromResult(_hubMachine.Result with { OnDisk = HubOnDisk() })
            : HubReadMachineAsync(); // still reading the machine: read it again for this folder
        ((TextBlock)_hubFolderChip.Tag).Text = HubShortPath(root);
        _hubFolderChip.ToolTip = Loc.T("hub.downloads_go_to", root);
        HubShowOnDisk();
        HubShowSaveTo();
        UpdateHubDownloadButton();
    }

    // "Save to <folder>  Change…  Reset" over the download card; under it, when the model picker would not see the chosen
    // folder, the offer to make it the Models folder. Disabled while a download runs (it keeps the folder it started with).
    private void HubShowSaveTo()
    {
        var root = HubTarget().Root;
        var label = RemoteMuted(Loc.T("hub.save_to"));
        label.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(label, Dock.Left);
        var path = new TextBlock { Text = HubShortPath(root), Tag = "HubSaveToPath", ToolTip = root, FontSize = 12.5, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        path.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var change = new Button { Content = Loc.T("hub.change"), Tag = "HubSaveToChange", ToolTip = Loc.T("hub.choose_save_folder"), Style = (Style)FindResource("GhostButton"), FontSize = 11.5, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(10, 0, 0, 0) };
        change.Click += (_, _) =>
        {
            if (PickFolder(Loc.T("hub.choose_save_folder"), root) is { } picked)
                HubSetFolder(picked);
        };
        DockPanel.SetDock(change, Dock.Right);
        var line = new DockPanel();
        var custom = _settings.HubDownloadFolder;
        if (custom.Length > 0)
        {
            var reset = new Hyperlink(new Run(Loc.T("hub.reset"))) { Tag = "HubSaveToReset", ToolTip = Loc.T("hub.save_to_hf_cache") };
            reset.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
            reset.Click += (_, _) => HubSetFolder("");
            var resetText = new TextBlock { Margin = new Thickness(10, 0, 4, 0), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Inlines = { reset } };
            DockPanel.SetDock(resetText, Dock.Right);
            line.Children.Add(resetText);
        }
        foreach (var e in new UIElement[] { change, label, path })
            line.Children.Add(e);
        var panel = new StackPanel { Children = { line } };
        if (custom.Length > 0 && !HubInside(root, _settings.ModelsFolder))
        {
            var where = RemoteMuted(Loc.T("hub.picker_looks_in", _settings.ModelsFolder.Length > 0 ? string.Join(", ", LauncherLogic.ModelFolders(_settings.ModelsFolder)) : Loc.T("hub.hf_cache_name")));
            (where.VerticalAlignment, where.TextWrapping) = (VerticalAlignment.Center, TextWrapping.Wrap);
            var use = new Button { Content = Loc.T("hub.add_to_models_folders"), Tag = "HubUseAsModels", Style = (Style)FindResource("GhostButton"), FontSize = 11.5, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            use.SetResourceReference(BackgroundProperty, "Panel");
            use.Click += (_, _) => HubUseAsModelsFolder(root);
            DockPanel.SetDock(use, Dock.Right);
            panel.Children.Add(new DockPanel { Tag = "HubModelsNotice", Margin = new Thickness(0, 6, 0, 0), Children = { use, where } });
        }
        _hubSaveTo.Child = panel;
        _hubSaveTo.IsEnabled = _hubDl is not { State: HubDlState.Running };
    }

    // folder is one of the Models folders or inside one (full paths, any case)
    private static bool HubInside(string folder, string models)
    {
        static string Full(string p) => Path.GetFullPath(p).TrimEnd('\\') + "\\";
        return LauncherLogic.ModelFolders(models).Any(m => Full(folder).StartsWith(Full(m), StringComparison.OrdinalIgnoreCase));
    }

    // The model picker scans the Models folders: add this one to them.
    private void HubUseAsModelsFolder(string folder)
    {
        _settings.ModelsFolder = LauncherLogic.JoinModelFolders([.. LauncherLogic.ModelFolders(_settings.ModelsFolder), folder]);
        _settings.Save();
        _localModelsVersion++;
        ShowModelsFolder();
        HubShowSaveTo();
    }

    private void OpenModelHub()
    {
        CloseRemoteApi();
        CloseModelHub();
        CloseModelSettings();
        CloseSkills();
        CloseImages();
        if (!HubLogic.Sorts.Any(s => s.Id == _settings.HubSort))
            _settings.HubSort = "trending";
        _hubMachine = HubReadMachineAsync();
        _hubSelected = null;
        _hubSizeTried.Clear();

        // ---- header: title, subtitle, this machine
        var title = new TextBlock { Text = Loc.T("hub.title"), FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 22, FontWeight = FontWeights.SemiBold };
        var intro = RemoteMuted(Loc.T("hub.subtitle"));
        intro.Margin = new Thickness(0, 4, 0, 0);
        var vram = HubChip(Loc.T("hub.chip.vram"), "…", Loc.T("hub.gpu_memory"), "VRAM");
        var ram = HubChip(Loc.T("hub.chip.ram"), "…", Loc.T("hub.system_memory"), "RAM");
        var cpu = HubChip(Loc.T("hub.chip.cpu"), Loc.T("hub.cpu_threads", Environment.ProcessorCount), Loc.T("hub.logical_processors"), "CPU");
        var folder = HubTarget().Root;
        _hubFolderChip = HubChip(Loc.T("hub.chip.folder"), HubShortPath(folder), Loc.T("hub.downloads_go_to", folder), "Folder");
        var chips = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 2, 0, 0) };
        foreach (var chip in new[] { vram, ram, cpu, _hubFolderChip })
            chips.Children.Add(chip);
        DockPanel.SetDock(chips, Dock.Right);
        // Fits my GPU: hides the rows whose smallest weights (fetched in the background while on) are larger than the GPU
        var fits = new Button { Tag = "HubFitsGpu", Style = (Style)FindResource("GhostButton"), Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(10, 0, 0, 0),
            ToolTip = Loc.T("hub.fits_gpu.tip") };
        fits.SetResourceReference(BackgroundProperty, "Card");
        fits.SetResourceReference(ForegroundProperty, "TextPrimary");
        ToolTipService.SetShowOnDisabled(fits, true);
        void FitsLabel() => fits.Content = _settings.HubFitsGpu ? Loc.T("hub.fits_gpu.on") : Loc.T("hub.fits_gpu");
        FitsLabel();
        fits.Click += (_, _) =>
        {
            _settings.HubFitsGpu = !_settings.HubFitsGpu;
            _settings.Save();
            FitsLabel();
            HubFillRows();
            HubFetchSizes();
        };
        DockPanel.SetDock(fits, Dock.Right);
        _hubMachine.ContinueWith(t =>
        {
            ((TextBlock)vram.Tag).Text = t.Result.VramGiB is { } v ? Loc.T("hub.gb", $"{v:0}") : Loc.T("hub.na");
            ((TextBlock)ram.Tag).Text = Loc.T("hub.gb", $"{t.Result.RamGiB:0}");
            if (t.Result.VramGiB is not > 0)
                (fits.IsEnabled, fits.ToolTip) = (false, Loc.T("hub.fits_gpu.unknown"));
        }, TaskScheduler.FromCurrentSynchronizationContext());

        // ---- search box (with a clear button) and the sort pill
        _hubSearch = new TextBox { Tag = "HubSearch", Height = 34, Padding = new Thickness(16, 0, 16, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var glass = new TextBlock { Text = "\uE721", FontSize = 12, Margin = new Thickness(13, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
        glass.SetResourceReference(StyleProperty, "RailGlyph");
        glass.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var hint = RemoteMuted(Loc.T("hub.search_hint"));
        hint.Tag = "HubSearchHint";
        // at the TextBox's text origin, so the caret sits before the "S": its border, its padding twice (the template's Border and
        // the text view both apply it: 16 here puts the text 35 px in, clear of the glass) and the 2 px the text view keeps
        (hint.IsHitTestVisible, hint.VerticalAlignment, hint.TextWrapping, hint.Margin) = (false, VerticalAlignment.Center, TextWrapping.NoWrap, new Thickness(35, 0, 0, 0));
        var clear = new Button
        {
            Content = "✕", Tag = "HubClear", Style = (Style)FindResource("GhostButton"), Width = 26, Height = 26, Padding = new Thickness(0), FontSize = 11,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 4, 0), Visibility = Visibility.Collapsed, ToolTip = Loc.T("hub.clear_search"),
        };
        clear.Click += (_, _) =>
        {
            _hubSearch.Text = "";
            _hubSearch.Focus();
        };
        _hubDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _hubDebounce.Tick += (_, _) => HubSearch();
        _hubSearch.TextChanged += (_, _) =>
        {
            var empty = _hubSearch.Text.Length == 0;
            hint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            _hubDebounce.Stop();
            _hubDebounce.Start();
        };
        Button Pill(string tag, object content, Func<UIElement, ContextMenu> menu)
        {
            var b = new Button { Tag = tag, Style = (Style)FindResource("GhostButton"), Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(10, 0, 0, 0), Content = content };
            b.SetResourceReference(BackgroundProperty, "Card");
            b.SetResourceReference(ForegroundProperty, "TextPrimary");
            b.Click += (_, _) => menu(b).IsOpen = true;
            DockPanel.SetDock(b, Dock.Right);
            return b;
        }
        _hubSortLabel = new TextBlock { Tag = "HubSortLabel", VerticalAlignment = VerticalAlignment.Center };
        var sortButton = Pill("HubSort", _hubSortLabel, BuildHubSortMenu);
        HubSortLabel();
        _hubKindsLabel = new TextBlock { Tag = "HubKindsLabel", VerticalAlignment = VerticalAlignment.Center };
        var kindsButton = Pill("HubKinds", _hubKindsLabel, BuildHubKindsMenu);
        var funnel = new TextBlock { Text = "", FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        funnel.SetResourceReference(StyleProperty, "RailGlyph");
        _hubBrandDot = new System.Windows.Shapes.Ellipse { Tag = "HubBrandDot", Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -3, -6, 0) };
        _hubBrandDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Accent");
        var brandButton = Pill("HubBrands", new Grid { Children = { funnel, _hubBrandDot } }, BuildHubBrandMenu);
        (brandButton.Width, brandButton.Padding, brandButton.ToolTip) = (34, new Thickness(0), Loc.T("hub.filter_maker"));
        HubFilterLabels();
        var searchRow = new DockPanel { Margin = new Thickness(0, 20, 0, 0), Children = { sortButton, kindsButton, brandButton, fits, new Grid { Children = { _hubSearch, glass, hint, clear } } } };

        // ---- the running download, whichever row is shown
        _hubStripText = new TextBlock { Tag = "HubStripText", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _hubStripText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var stripCancel = new Button { Content = Loc.T("common.cancel"), Tag = "HubStripCancel", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 2, 12, 2), FontSize = 11.5 };
        stripCancel.Click += (_, _) => _hubDlCts?.Cancel();
        DockPanel.SetDock(stripCancel, Dock.Right);
        _hubStrip = new Border
        {
            Tag = "HubStrip", Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(14, 3, 4, 3), CornerRadius = new CornerRadius(10), Visibility = Visibility.Collapsed,
            Child = new DockPanel { Children = { stripCancel, _hubStripText } },
        };
        _hubStrip.SetResourceReference(Border.BackgroundProperty, "Card");
        var top = new StackPanel { Children = { _hubStrip, HubModeSwitch(), searchRow } };

        // ---- results (left) and detail (right)
        _hubStatus = new StackPanel { Tag = "HubStatus", Margin = new Thickness(10, 8, 10, 8), Visibility = Visibility.Collapsed };
        _hubList = new StackPanel { Tag = "HubRows" };
        _hubFooter = RemoteMuted(Loc.T("hub.loading_more"));
        (_hubFooter.Margin, _hubFooter.Visibility) = (new Thickness(12, 6, 12, 8), Visibility.Collapsed);
        var scroll = new ScrollViewer
        {
            Tag = "HubScroll", Content = new StackPanel { Children = { _hubStatus, _hubList, _hubFooter } },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        _hubScroll = scroll;
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange > 0 && HubNearEnd()) // the user scrolled down to the end: the next page
                HubLoadMore();
        };
        var results = HubCard(scroll, new Thickness(4));
        _hubDetail = HubCard(HubEmptyDetail(), new Thickness(22, 20, 22, 22));
        _hubDetail.Tag = "HubDetailHost";
        _hubDetail.VerticalAlignment = VerticalAlignment.Top;
        _hubDetailScroll = new ScrollViewer { Content = _hubDetail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var body = new Grid
        {
            Margin = new Thickness(0, 16, 0, 0),
            ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star), MinWidth = 300 }, new ColumnDefinition { Width = new GridLength(16) }, new ColumnDefinition { Width = new GridLength(6, GridUnitType.Star) } },
        };
        Grid.SetColumn(_hubDetailScroll, 2);
        body.Children.Add(results);
        body.Children.Add(_hubDetailScroll);

        var page = new Grid
        {
            Tag = "ModelHubPage", MaxWidth = 1400, Margin = new Thickness(36, 28, 36, 28),
            RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition() },
        };
        var header = new DockPanel { Children = { chips, new StackPanel { Children = { title, intro } } } };
        Grid.SetRow(top, 1);
        Grid.SetRow(body, 2);
        _hubInstalledHost = BuildHubInstalled();
        Grid.SetRow(_hubInstalledHost, 2);
        page.Children.Add(header);
        page.Children.Add(top);
        page.Children.Add(body);
        page.Children.Add(_hubInstalledHost);
        _hubBrowseOnly = [searchRow, body];
        HubMode(false);
        HubRescanInstalled(); // the switch's count
        page.PreviewKeyDown += (_, e) =>
        {
            if (!_hubShowInstalled && e.Key is Key.Up or Key.Down or Key.Enter && HubKey(e.Key, e.OriginalSource == _hubSearch))
                e.Handled = true;
        };
        ModelHubView.Children.Clear();
        ModelHubView.Children.Add(page);
        Reveal(CodeView, false);
        Reveal(ChatView, false);
        Reveal(ModelHubView, true);
        HubDlShowProgress();
        HubSearch();
    }

    private void CloseModelHub()
    {
        _hubCts?.Cancel();
        _hubDetailCts?.Cancel();
        _hubDebounce?.Stop();
        Reveal(ModelHubView, false);
    }

    // VRAM (the override, else the first GPU's, read once per run off the UI thread), RAM, the repos on disk.
    private async Task<HubMachine> HubReadMachineAsync()
    {
        double? vram = HubVramGiBOverride;
        if (vram is null && await (_gpuMemory ??= Task.Run(LauncherLogic.GpuMemoryBytes)) is { } bytes and > 0)
            vram = bytes / HubGiB;
        var ram = HubRamGiBOverride ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / HubGiB;
        return new HubMachine(vram, ram, await Task.Run(HubOnDisk));
    }

    // "C:\Users\me\.cache\huggingface\hub" -> "…\huggingface\hub"
    private static string HubShortPath(string path)
    {
        var parts = path.TrimEnd('\\', '/').Split('\\', '/');
        return parts.Length <= 3 ? path : "…\\" + string.Join("\\", parts[^2..]);
    }

    // A header chip: muted label, the value (its Tag, for updating), a tooltip.
    private static Border HubChip(string label, string value, string tip, string? key = null)
    {
        var text = new TextBlock { Text = value, Tag = "HubChip:" + (key ?? label), FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var name = new TextBlock { Text = label + "  ", FontSize = 11.5 };
        name.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var chip = new Border
        {
            Tag = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 6), CornerRadius = new CornerRadius(12), ToolTip = tip,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { name, text } },
        };
        chip.SetResourceReference(Border.BackgroundProperty, "Card");
        return chip;
    }

    private static Border HubCard(UIElement child, Thickness padding)
    {
        var card = new Border { Padding = padding, BorderThickness = new Thickness(1), Child = child };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlBorder");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        return card;
    }

    // ---- sort menu

    private static string HubSortName(string id, string fallback) =>
        Loc.T("hub.sort." + id) is var t && t != "hub.sort." + id ? t : fallback;

    private void HubSortLabel()
    {
        var sort = HubLogic.Sorts.First(s => s.Id == _settings.HubSort);
        _hubSortLabel.Text = $"↑↓  {HubSortName(sort.Id, sort.Label)}  ▾";
    }

    // The sorts (the current one checked). --ui-smoke clicks its items without opening it.
    private ContextMenu BuildHubSortMenu(UIElement anchor)
    {
        var menu = NewPresetMenu(anchor);
        foreach (var sort in HubLogic.Sorts)
        {
            var item = PresetItem(HubSortName(sort.Id, sort.Label), () =>
            {
                _settings.HubSort = sort.Id;
                _settings.Save();
                HubSortLabel();
                HubSearch();
            });
            (item.IsChecked, item.Tag) = (sort.Id == _settings.HubSort, "hubsort:" + sort.Id);
            menu.Items.Add(item);
        }
        return menu;
    }

    // ---- model type and model maker filters

    private const HubKind HubAllKinds = HubKind.Text | HubKind.Audio | HubKind.Image | HubKind.Video;
    private static readonly (HubKind Kind, string Key)[] HubKindDefs =
        [(HubKind.Text, "text"), (HubKind.Audio, "audio"), (HubKind.Image, "image"), (HubKind.Video, "video")];
    private static string HubKindLabel(string key) => Loc.T("hub.kind." + key);
    private static string HubKindShort(string key) => Loc.T("hub.kind." + key + "_short");
    private const double HubMenuRow = 32; // a filter menu's row; PinnedHeaderMenu's list shows 9 (MaxHeight 288)

    private HubKind HubKinds => (HubKind)_settings.HubKinds & HubAllKinds;

    // The brand filter's keys for these types: their brands, then "other".
    private static List<string> HubBrandKeys(HubKind kinds) => [.. HubLogic.BrandsFor(kinds).Select(b => b.Key), "other"];

    private void HubFilterLabels()
    {
        var on = HubKindDefs.Where(k => HubKinds.HasFlag(k.Kind)).ToList();
        _hubKindsLabel.Text = (on.Count switch
        {
            0 => Loc.T("hub.kinds.none"),
            1 => HubKindLabel(on[0].Key),
            2 => HubKindShort(on[0].Key) + ", " + HubKindShort(on[1].Key),
            4 => Loc.T("hub.kinds.all"),
            _ => Loc.T("hub.kinds.count", on.Count),
        }) + "  ▾";
        _hubBrandDot.Visibility = _settings.HubBrands.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Brands the types no longer list are dropped (kept while no type is picked); saved, relabelled, searched again.
    private void HubFiltersChanged()
    {
        if (HubKinds != 0)
            _settings.HubBrands = [.. _settings.HubBrands.Intersect(HubBrandKeys(HubKinds))];
        _settings.Save();
        HubFilterLabels();
        HubSearch();
    }

    // "Select All" (or "Deselect All" when every entry is on) and a line, pinned (PinnedHeaderMenu: the menu's Tag), then a
    // checkable item per entry, 9 showing (Tag <tag>:<key>, <tag>:all for the first). Toggling keeps the menu open and saves
    // the keys that are on.
    private ContextMenu HubCheckMenu(UIElement anchor, string tag, List<(string Key, object Header)> entries, HashSet<string> on, Action<HashSet<string>> save)
    {
        var menu = NewPresetMenu(anchor);
        menu.Style = (Style)FindResource("PinnedHeaderMenu");
        MenuItem Item(object header, string key) => new() { Header = header, Tag = tag + ":" + key, Style = (Style)FindResource(typeof(MenuItem)), StaysOpenOnClick = true, Height = HubMenuRow };
        var all = Item("", "all");
        var items = entries.Select(e => (e.Key, Item: Item(e.Header, e.Key))).ToList();
        void Sync()
        {
            foreach (var (key, item) in items)
                item.IsChecked = on.Contains(key);
            all.Header = items.All(i => i.Item.IsChecked) ? Loc.T("hub.deselect_all") : Loc.T("hub.select_all");
        }
        void Toggled()
        {
            save(on);
            Sync();
        }
        all.Click += (_, _) =>
        {
            if (items.All(i => i.Item.IsChecked))
                on.Clear();
            else
                on.UnionWith(items.Select(i => i.Key));
            Toggled();
        };
        foreach (var (key, item) in items)
            item.Click += (_, _) =>
            {
                if (!on.Remove(key))
                    on.Add(key);
                Toggled();
            };
        Sync();
        menu.Tag = new StackPanel { Children = { all, new Separator { Style = (Style)FindResource("MenuSeparator") } } };
        foreach (var (_, item) in items)
            menu.Items.Add(item);
        return menu;
    }

    private ContextMenu BuildHubKindsMenu(UIElement anchor) =>
        HubCheckMenu(anchor, "hubkind", [.. HubKindDefs.Select(k => (k.Kind.ToString(), (object)HubKindLabel(k.Key)))],
            [.. HubKindDefs.Where(k => HubKinds.HasFlag(k.Kind)).Select(k => k.Kind.ToString())],
            on =>
            {
                _settings.HubKinds = (int)HubKindDefs.Where(k => on.Contains(k.Kind.ToString())).Aggregate((HubKind)0, (a, k) => a | k.Kind);
                HubFiltersChanged();
            });

    // The brands of the picked types (logo and name) and Other.
    private ContextMenu BuildHubBrandMenu(UIElement anchor)
    {
        static object Header(Border badge, string label)
        {
            badge.Margin = new Thickness(0, 0, 10, 0);
            return new StackPanel { Orientation = Orientation.Horizontal, Children = { badge, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } } };
        }
        var entries = HubLogic.BrandsFor(HubKinds).Select(b => (b.Key, Header(RemoteBadge(b.Label, b.IconKey), b.Label))).Append(("other", Header(RemoteBadge("?"), Loc.T("hub.brand.other")))).ToList();
        return HubCheckMenu(anchor, "hubbrand", entries, [.. _settings.HubBrands], on =>
        {
            _settings.HubBrands = [.. on];
            HubFiltersChanged();
        });
    }

    // ---- search, paging, cache

    private void HubSearch(bool fresh = false)
    {
        _hubDebounce?.Stop();
        _hubCts?.Cancel();
        var cts = _hubCts = new CancellationTokenSource();
        _hubTask = HubSearchAsync((_hubSearch.Text.Trim(), _settings.HubSort, HubKinds, string.Join(",", _settings.HubBrands.Order(StringComparer.Ordinal))), fresh, cts.Token);
    }

    private static HashSet<string> HubBrandSet(string brands) => [.. brands.Split(',', StringSplitOptions.RemoveEmptyEntries)];

    // The rows to show: matching the query, ranked, of the picked types and makers.
    private static List<HubModel> HubVisible(IEnumerable<HubModel> all, (string Query, string Sort, HubKind Kinds, string Brands) key) =>
        HubLogic.FilterBrands(HubLogic.FilterKinds(HubLogic.Rank(HubLogic.FuzzyFilter(all, key.Query), key.Query, key.Sort, DateTimeOffset.UtcNow), key.Kinds), HubBrandSet(key.Brands));

    // The first page: each query variant in turn (QueryVariants) until enough rows show; with no query and makers picked, each
    // maker's word (BrandQueries; Other: the plain listing). Text is asked for without a pipeline_tag (FilterKinds keeps it),
    // the other types with one request per tag. "latest" also asks for the trending ones (Rank re-orders the union). Paging
    // follows the first request's Link header. Cached per (query, sort, types, makers) for 5 minutes. No type: nothing asked.
    private async Task HubSearchAsync((string Query, string Sort, HubKind Kinds, string Brands) key, bool fresh, CancellationToken ct)
    {
        var (query, sort) = (key.Query, key.Sort);
        _hubKey = key;
        _hubNext = null;
        _hubFooter.Visibility = Visibility.Collapsed;
        if (key.Kinds == 0)
        {
            (_hubAll, _hubShown) = ([], []);
            _hubList.Children.Clear();
            HubStatus(Loc.T("hub.status.pick_type"));
            return;
        }
        try
        {
            if (fresh || !_hubPageCache.TryGetValue(_hubKey, out var hit) || DateTime.UtcNow - hit.At > HubCacheFor)
            {
                HubStatus(Loc.T("hub.status.searching"));
                _hubList.Children.Clear();
                var rows = new List<HubModel>();
                Uri? next = null;
                var first = true;
                string[] sorts = sort == "latest" ? ["latest", "trending"] : [sort];
                string?[] tags = [.. key.Kinds.HasFlag(HubKind.Text) ? [null] : Array.Empty<string?>(), .. HubLogic.PipelineTagsFor(key.Kinds & ~HubKind.Text)];
                var brands = HubBrandSet(key.Brands);
                var picked = HubLogic.Brands.Where(b => brands.Contains(b.Key)).ToList();
                List<string> words = query.Length > 0 ? [.. HubLogic.QueryVariants(query)]
                    : picked.Count == 0 || HubBrandKeys(key.Kinds).All(brands.Contains) ? [""]
                    : [.. HubLogic.BrandQueries(picked), .. brands.Contains("other") ? [""] : Array.Empty<string>()];
                foreach (var word in words)
                {
                    foreach (var s in sorts)
                        foreach (var tag in tags)
                        {
                            var (page, link) = await HubFetchAsync(HubLogic.SearchUrl(word, s, pipelineTag: tag), ct);
                            if (first)
                                (next, first) = (link, false);
                            HubMerge(rows, page);
                        }
                    var snapshot = rows.ToList();
                    if (query.Length > 0 && await Task.Run(() => HubVisible(snapshot, key).Count, ct) >= HubEnoughRows)
                        break;
                }
                hit = _hubPageCache[_hubKey] = (DateTime.UtcNow, rows, next);
            }
            (_hubAll, _hubNext, _hubPages) = (hit.Rows.ToList(), hit.Next, 1);
            await HubRenderAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or JsonException)
        {
            HubError(e);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // a newer search took over
    }

    private void HubLoadMore()
    {
        if (_hubNext is not { } next || _hubLoadingMore || _hubPages >= HubMaxPages || _hubCts is not { } cts || cts.IsCancellationRequested)
            return;
        _hubTask = HubLoadMoreAsync(next, cts.Token);
    }

    private async Task HubLoadMoreAsync(Uri url, CancellationToken ct)
    {
        _hubLoadingMore = true;
        _hubNext = null;
        _hubFooter.Visibility = Visibility.Visible;
        try
        {
            var (page, next) = await HubFetchAsync(url, ct);
            _hubPages++;
            _hubNext = _hubPages < HubMaxPages ? next : null;
            HubMerge(_hubAll, page);
            await HubRenderAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or JsonException)
        {
            HubError(e);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _hubLoadingMore = false;
            if (!ct.IsCancellationRequested)
                _hubFooter.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<(List<HubModel> Models, Uri? Next)> HubFetchAsync(Uri url, CancellationToken ct)
    {
        using var response = await HubHttp.GetAsync(url, ct);
        response.EnsureSuccessStatusCode(); // 429 and the rest: HttpRequestException with its StatusCode
        var json = await response.Content.ReadAsStringAsync(ct);
        var link = response.Headers.TryGetValues("Link", out var values) ? string.Join(", ", values) : null;
        var models = await Task.Run(() => HubLogic.ParseModels(json), ct);
        ct.ThrowIfCancellationRequested();
        return (models, HubLogic.NextPage(link));
    }

    private static void HubMerge(List<HubModel> into, IEnumerable<HubModel> page)
    {
        var seen = into.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        into.AddRange(page.Where(m => seen.Add(m.Id)));
    }

    private async Task HubRenderAsync(CancellationToken ct)
    {
        var (all, key) = (_hubAll.ToList(), _hubKey);
        var shown = await Task.Run(() => HubVisible(all, key), ct);
        await _hubMachine; // the fit filter and the dots need it
        ct.ThrowIfCancellationRequested();
        _hubShown = shown;
        HubFillRows();
        HubFetchSizes();
    }

    // Fits my GPU on (and the VRAM known): fetch the shown repos' sizes, unless this search's fetch already runs (it picks up
    // the rows shown since). Off, nothing is fetched: up to 100 repos a page would invite Hugging Face's 429s.
    private void HubFetchSizes()
    {
        if (!_settings.HubFitsGpu || !_hubMachine.IsCompletedSuccessfully || _hubMachine.Result.VramGiB is not > 0 || _hubCts is not { IsCancellationRequested: false } cts ||
            !_hubSizeTask.IsCompleted && _hubSizeFor == cts)
            return;
        _hubSizeFor = cts;
        _hubSizeTask = HubFetchSizesAsync(cts.Token);
    }

    // HubSizeBatch repos at a time with a pause between batches (the 5-minute text cache serves the detail too); the rows are
    // refilled at most once a second and at the end; failures stay shown. A 429 (too many requests) stops the fetch: the next
    // page or search starts it again.
    private const int HubSizeBatch = 4;

    private async Task HubFetchSizesAsync(CancellationToken ct)
    {
        var refilled = DateTime.UtcNow;
        var limited = false;
        while (!limited && _settings.HubFitsGpu && !ct.IsCancellationRequested &&
               _hubShown.Where(m => !_hubSmallest.ContainsKey(m.Id) && !_hubSizeTried.Contains(m.Id)).Take(HubSizeBatch).ToList() is { Count: > 0 } batch)
        {
            await Task.WhenAll(batch.Select(async m =>
            {
                try
                {
                    var json = await HubGetTextAsync(HubBlobsUrl(m.Id), TimeSpan.FromSeconds(15), ct)
                        ?? throw new HttpRequestException("Not found", null, HttpStatusCode.NotFound);
                    _hubSmallest[m.Id] = HubLogic.SmallestWeights(await Task.Run(() => HubLogic.ParseVariants(json), ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests) { limited = true; }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { _hubSizeTried.Add(m.Id); }
            }));
            if (ct.IsCancellationRequested)
                return;
            if (DateTime.UtcNow - refilled > TimeSpan.FromSeconds(1))
            {
                HubFillRows();
                refilled = DateTime.UtcNow;
            }
            try { await Task.Delay(250, ct); }
            catch (OperationCanceledException) { return; }
        }
        if (!ct.IsCancellationRequested)
            HubFillRows();
    }

    private static string HubBlobsUrl(string id) => $"https://huggingface.co/api/models/{id}?blobs=true";

    // The rows of _hubShown less the repos known to have no GGUF and, with Fits my GPU on, those larger than the GPU.
    // ponytail: rebuilds every row on each page (up to 10 x 100); a virtualizing list if that ever drags.
    private void HubFillRows()
    {
        var machine = _hubMachine.IsCompletedSuccessfully ? _hubMachine.Result : null;
        var rows = HubLogic.FilterFetched(_hubShown, _hubSmallest, _settings.HubFitsGpu, machine?.VramGiB);
        _hubList.Children.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var m in rows)
            _hubList.Children.Add(HubRow(m, now));
        var query = _hubKey.Query;
        if (rows.Count == 0 && _hubShown.Count == 0 && (_hubKey.Kinds != HubKind.Text || _hubKey.Brands.Length > 0))
            HubStatus(Loc.T("hub.status.no_filter_match"), clearFilters: true);
        else
            HubStatus(rows.Count > 0 ? "" : (query.Length == 0 ? Loc.T("hub.status.none_found") : Loc.T("hub.status.none_match", query))
                + (rows.Count == 0 && _hubShown.Count > 0 && _settings.HubFitsGpu ? Loc.T("hub.status.none_fit_gpu_suffix") : ""));
        // a short list does not scroll: load the next page only while the rows do not fill the view (after layout); a full list
        // waits for the user to scroll, so a search no longer chains through every page at once
        Dispatcher.BeginInvoke(() =>
        {
            if (_hubScroll is { } s && s.ExtentHeight <= s.ViewportHeight + 300)
                HubLoadMore();
        }, DispatcherPriority.Background);
    }

    private ScrollViewer? _hubScroll;

    private bool HubNearEnd() => _hubScroll is { } s && s.VerticalOffset + s.ViewportHeight >= s.ExtentHeight - 300;

    // clearFilters: a "Clear filters" link after it (back to Text & vision, every maker).
    private void HubStatus(string text, bool clearFilters = false)
    {
        _hubStatus.Children.Clear();
        _hubStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (text.Length == 0)
            return;
        var line = RemoteMuted(text);
        if (clearFilters)
        {
            var link = new Hyperlink(new Run(Loc.T("hub.clear_filters"))) { Tag = "HubClearFilters" };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
            link.Click += (_, _) =>
            {
                (_settings.HubKinds, _settings.HubBrands) = ((int)HubKind.Text, []);
                HubFiltersChanged();
            };
            line.Inlines.Add(new Run("   "));
            line.Inlines.Add(link);
        }
        _hubStatus.Children.Add(line);
    }

    private void HubError(Exception e)
    {
        _hubStatus.Children.Clear();
        _hubStatus.Children.Add(HubNotice(HubErrorText(e), "Hub", () => HubSearch(fresh: true)));
        _hubStatus.Visibility = Visibility.Visible;
    }

    private static string HubErrorText(Exception e, int timeoutSeconds = 15) => e switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => Loc.T("hub.err.rate_limit"),
        HttpRequestException { StatusCode: { } code } => Loc.T("hub.err.http", (int)code, code),
        OperationCanceledException => Loc.T("hub.err.timeout", timeoutSeconds),
        JsonException => Loc.T("hub.err.bad_json"),
        _ => Loc.T("hub.err.reach", e.Message),
    };

    // A red message with Retry on its right; tagged <tag>Error and <tag>Retry.
    private DockPanel HubNotice(string text, string tag, Action retry)
    {
        var message = new TextBlock { Text = text, Tag = tag + "Error", FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0x7A)) };
        var button = new Button { Content = Loc.T("common.retry"), Tag = tag + "Retry", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(10, 0, 0, 0) };
        button.Click += (_, _) => retry();
        DockPanel.SetDock(button, Dock.Right);
        return new DockPanel { Children = { button, message } };
    }

    // ---- rows

    private static readonly uint[] HubTileColors = [0x2B6CD4, 0x10806A, 0xB05A36, 0x6A3FC2, 0xC4520E, 0x1F7A9C, 0xA3407A, 0x4E7A00, 0xC2185B, 0x384B8F];

    // FNV-1a over the lower-cased owner: the same owner gets the same colour on every run.
    internal static uint HubOwnerColor(string owner)
    {
        var h = 2166136261u;
        foreach (var c in owner.ToLowerInvariant())
            h = (h ^ c) * 16777619u;
        return HubTileColors[h % (uint)HubTileColors.Length];
    }

    // The maker's logo (RemoteBadge): the brand named in the repo name (HubLogic.BrandOf), else the owner's; with neither, the
    // owner's initial on a colour from its name.
    private static FrameworkElement HubBadge(HubModel m) => HubBadge(m.Id, m.Owner);

    // Also the Installed tab's, from a file's model name (no owner: the tile takes the name's initial and colour).
    private static FrameworkElement HubBadge(string id, string owner)
    {
        if ((HubLogic.BrandOf(id)?.IconKey ?? RemoteVendorIcon(id)) is { } icon && VendorIconImage(icon) is not null)
            return RemoteBadge(id, icon);
        var initial = owner.Length > 0 ? char.ToUpperInvariant(owner[0]).ToString() : "?";
        var rgb = HubOwnerColor(owner);
        return new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(5), Tag = "hubtile:" + initial,
            Background = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
            Child = new TextBlock { Text = initial, Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
    }

    private static string HubStats(HubModel m) => $"♡ {HubLogic.FormatCount(m.Likes)}   ↓ {HubLogic.FormatCount(m.Downloads)}";

    // Badge, name over owner, likes and downloads over the age. Checked: the keyboard's row (Up/Down), and the one shown.
    private ToggleButton HubRow(HubModel m, DateTimeOffset now)
    {
        TextBlock Line(string text, bool strong = false)
        {
            var t = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = strong ? 13 : 11.5 };
            if (strong)
                t.FontWeight = FontWeights.SemiBold;
            else
                t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            return t;
        }
        // the logo, with a green dot on its top-left corner when the repo is on disk
        var dot = new System.Windows.Shapes.Ellipse
        {
            Tag = "HubRowOnDisk", Width = 7, Height = 7, ToolTip = Loc.T("hub.downloaded"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-2, -2, 0, 0), Fill = new SolidColorBrush(Color.FromRgb(0x3F, 0xBF, 0x7F)), Visibility = HubRowOnDisk(m.Id) ? Visibility.Visible : Visibility.Collapsed,
        };
        var badge = new Grid { VerticalAlignment = VerticalAlignment.Center, Children = { HubBadge(m), dot } };
        var stats = Line(HubStats(m));
        stats.Tag = "hubstats";
        var age = Line(HubLogic.FormatAge(m.LastModified, now));
        var right = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { stats, age } };
        (stats.HorizontalAlignment, age.HorizontalAlignment) = (HorizontalAlignment.Right, HorizontalAlignment.Right);
        var names = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { Line(m.Name, strong: true), Line(m.Owner) } };
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        Grid.SetColumn(names, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(badge);
        grid.Children.Add(names);
        grid.Children.Add(right);
        var row = new ToggleButton
        {
            Content = grid, Tag = "hubrow:" + m.Id, DataContext = m, IsChecked = m.Id == _hubSelected?.Id, ToolTip = m.Id,
            Padding = new Thickness(12, 7, 10, 7), Margin = new Thickness(0, 0, 0, 1), HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        row.SetResourceReference(StyleProperty, "NavToggle");
        row.Click += (_, _) => HubSelect(row);
        return row;
    }

    private List<ToggleButton> HubRows() => _hubList.Children.OfType<ToggleButton>().ToList();

    private void HubCursor(ToggleButton row)
    {
        foreach (var r in HubRows())
            r.IsChecked = r == row;
        row.BringIntoView();
        row.Focus();
    }

    private void HubSelect(ToggleButton row)
    {
        HubCursor(row);
        _hubSelected = (HubModel)row.DataContext;
        _hubDetailCts?.Cancel();
        _hubDetailCts = new CancellationTokenSource();
        _hubDetail.Child = BuildHubDetail(_hubSelected, _hubDetailCts.Token);
        _hubDetailScroll.ScrollToTop();
    }

    // Up/Down move the checked row, Enter shows it (in the search box: searches now). Up from the first row goes to the box.
    private bool HubKey(Key key, bool inSearch)
    {
        if (key == Key.Enter && inSearch)
        {
            HubSearch();
            return true;
        }
        var rows = HubRows();
        if (rows.Count == 0)
            return false;
        var at = inSearch ? -1 : rows.FindIndex(r => r.IsChecked == true);
        switch (key)
        {
            case Key.Down:
                HubCursor(rows[Math.Min(rows.Count - 1, at + 1)]);
                return true;
            case Key.Up when at <= 0:
                if (inSearch)
                    return false;
                _hubSearch.Focus();
                return true;
            case Key.Up:
                HubCursor(rows[at - 1]);
                return true;
            case Key.Enter when at >= 0:
                HubSelect(rows[at]);
                return true;
        }
        return false;
    }

    // ---- detail pane

    private static TextBlock HubEmptyDetail()
    {
        var t = RemoteMuted(Loc.T("hub.detail.empty"));
        t.Tag = "HubDetailEmpty";
        return t;
    }

    private static Border HubPill(string text, Brush? foreground = null, string? tag = null)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5 };
        if (foreground is null)
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        else
            t.Foreground = foreground;
        var pill = new Border { Tag = "HubTag:" + (tag ?? text), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(8), Child = t };
        if (foreground is SolidColorBrush status) // a status pill (Downloaded, Gated): a tint of its own colour, as the site's status chips
            pill.Background = new SolidColorBrush(Color.FromArgb(0x26, status.Color.R, status.Color.G, status.Color.B));
        else // a tag: a hairline chip
        {
            pill.SetResourceReference(Border.BackgroundProperty, "Hover");
            pill.SetResourceReference(Border.BorderBrushProperty, "Border");
            pill.BorderThickness = new Thickness(1);
        }
        return pill;
    }

    private static TextBlock HubNote(string text, string tag)
    {
        var t = RemoteMuted(text);
        (t.Tag, t.Margin, t.VerticalAlignment) = (tag, new Thickness(10, 8, 10, 8), VerticalAlignment.Center);
        return t;
    }

    private static readonly FontFamily HubIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    // Green fits, amber marginal, sky partial, rose too big, grey unknown.
    internal static Color? HubFitColor(Fit fit) => fit switch
    {
        Fit.Fits => Color.FromRgb(0x4A, 0xDE, 0x80),
        Fit.Marginal => Color.FromRgb(0xF5, 0xB9, 0x42),
        Fit.Partial => Color.FromRgb(0x38, 0xBD, 0xF8),
        Fit.Oom => Color.FromRgb(0xFB, 0x71, 0x85),
        _ => null,
    };

    private static TextBlock HubFitIcon(Fit fit)
    {
        var icon = new TextBlock { Text = "", FontFamily = HubIconFont, FontSize = 13, Tag = "hubfit:" + fit, ToolTip = HubLogic.FitTip(fit), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        if (HubFitColor(fit) is { } c)
            icon.Foreground = new SolidColorBrush(c);
        else
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return icon;
    }

    // A size's "normal" blue: the same in every theme (the accent is terracotta in some), readable on light and dark.
    internal static readonly Color HubSizeBlue = Color.FromRgb(0x4A, 0x8F, 0xE7);

    // A file's size coloured by its share of the GPU's memory (HubLogic.SizeToneOf): blue, amber, rose; muted when VRAM is
    // unknown. The tip says the share. Per file only: a total stays muted.
    private TextBlock HubSizeLabel(long bytes)
    {
        var (tone, tip) = HubLogic.SizeToneOf(bytes, _hubFitFor.Vram);
        var label = RemoteMuted(HubLogic.FormatSize(bytes));
        label.ToolTip = tip;
        if (tone == HubLogic.SizeTone.Normal)
            label.Foreground = new SolidColorBrush(HubSizeBlue);
        else if (tone != HubLogic.SizeTone.Neutral)
            label.Foreground = new SolidColorBrush(HubFitColor(tone == HubLogic.SizeTone.Warning ? Fit.Marginal : Fit.Oom)!.Value);
        return label;
    }

    private Fit HubFitOf(HubVariant v) => HubLogic.FitOf(v.DownloadBytes, _hubFitFor.Vram, _hubFitFor.Ram);

    // The selected model: logo, name, owner, copy id and its Hugging Face page; chips; the download card (weights picker and
    // Download); facts; the README. The weights and README load in the background, cancelled by ct (another row selected).
    private FrameworkElement BuildHubDetail(HubModel model, CancellationToken ct)
    {
        var name = new TextBlock { Text = model.Name, Tag = "HubDetailName", FontFamily = (FontFamily)FindResource("DisplayFont"), FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var owner = RemoteMuted(model.Owner);
        owner.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Viewbox { Width = 40, Height = 40, Margin = new Thickness(0, 2, 14, 0), VerticalAlignment = VerticalAlignment.Top, Child = HubBadge(model) };
        DockPanel.SetDock(badge, Dock.Left);
        var url = "https://huggingface.co/" + model.Id;
        var link = new Hyperlink(new Run(Loc.T("hub.open_hf"))) { Tag = "HubOpenHf", ToolTip = url };
        link.SetResourceReference(TextElement.ForegroundProperty, "AccentLight");
        link.Click += (_, _) => _openExternal(url);
        var copy = new Button { Content = Loc.T("hub.copy_id"), Tag = "HubCopyId", ToolTip = Loc.T("hub.copy_tip", model.Id), Style = (Style)FindResource("GhostButton"), FontSize = 11.5, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(14, 0, 0, 0) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(model.Id); }
            catch (System.Runtime.InteropServices.COMException) { } // another app holds the clipboard
        };
        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0), Children = { owner, new TextBlock { Margin = new Thickness(14, 0, 0, 0), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Inlines = { link } }, copy } };

        _hubChips = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        if (model.PipelineTag is { Length: > 0 } pipeline)
            _hubChips.Children.Add(HubPill(pipeline));
        if (model.Gated)
            _hubChips.Children.Add(HubPill(Loc.T("hub.tag.gated"), new SolidColorBrush(Color.FromRgb(0xD9, 0x9A, 0x2B)), tag: "Gated"));
        _hubWeights = new Border { Tag = "HubWeightsCard", CornerRadius = new CornerRadius(14), Padding = new Thickness(6), Margin = new Thickness(0, 8, 0, 0), MinHeight = 46 };
        _hubWeights.SetResourceReference(Border.BackgroundProperty, "Panel"); // Hover barely differs from the Card around it
        _hubFacts = RemoteMuted("");
        (_hubFacts.Tag, _hubFacts.Margin) = ("HubDetailCounts", new Thickness(4, 10, 0, 0));
        _hubReadme = new Border { Tag = "HubReadmeHost", Margin = new Thickness(0, 22, 0, 0) };
        _hubDlNotice = new Border { Tag = "HubDownloadNotice", Margin = new Thickness(4, 8, 0, 0), Visibility = Visibility.Collapsed };
        _hubSaveTo = new Border { Tag = "HubSaveTo", Margin = new Thickness(4, 14, 0, 0) };
        HubShowSaveTo();
        (_hubVariant, _hubVariantList, _hubSha) = (null, [], "");
        (_hubRecipe, _hubEncoders, _hubEncoder, _hubLora) = (null, [], null, null);
        HubFacts();
        _hubDetailTask = Task.WhenAll(HubLoadWeightsAsync(model, ct), HubLoadReadmeAsync(model, ct));
        return new StackPanel
        {
            Tag = "HubDetail:" + model.Id,
            Children = { new DockPanel { Children = { badge, new StackPanel { Children = { name, actions } } } }, _hubChips, _hubSaveTo, _hubWeights, _hubDlNotice, _hubFacts, _hubReadme },
        };
    }

    // Updated, the chosen weights' download, downloads, likes, parameters.
    private void HubFacts()
    {
        if (_hubSelected is not { } m)
            return;
        var facts = new List<string>();
        if (m.LastModified is not null)
            facts.Add(Loc.T("hub.facts.updated", HubLogic.FormatAge(m.LastModified, DateTimeOffset.UtcNow)));
        if (_hubVariant is { } v)
            facts.Add(Loc.T("hub.facts.download_size", HubLogic.FormatSize(v.DownloadBytes)));
        facts.Add(Loc.T("hub.facts.downloads", HubLogic.FormatCount(m.Downloads)));
        facts.Add(Loc.T("hub.facts.likes", HubLogic.FormatCount(m.Likes)));
        if (m.ParamCount is { } p)
            facts.Add(Loc.T("hub.facts.params", HubLogic.FormatCount(p)));
        _hubFacts.Text = string.Join("   ·   ", facts);
    }

    // GET through the page's client, cached 5 minutes by address; 404 gives (and caches) null; other failures throw.
    private async Task<string?> HubGetTextAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        if (_hubTextCache.TryGetValue(url, out var hit) && DateTime.UtcNow - hit.At < HubCacheFor)
            return hit.Text;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var response = await HubHttp.GetAsync(url, cts.Token);
        var text = response.StatusCode == HttpStatusCode.NotFound ? null : await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cts.Token);
        _hubTextCache[url] = (DateTime.UtcNow, text);
        return text;
    }

    // The repo's GGUF variants (?blobs=true for sizes) in fit order; the first is picked. mmproj: the Vision chip.
    private async Task HubLoadWeightsAsync(HubModel model, CancellationToken ct)
    {
        _hubWeights.Child = HubNote(Loc.T("hub.weights.loading"), "HubWeightsLoading");
        try
        {
            var json = await HubGetTextAsync(HubBlobsUrl(model.Id), TimeSpan.FromSeconds(15), ct)
                ?? throw new HttpRequestException("Not found", null, HttpStatusCode.NotFound);
            var variants = await Task.Run(() => HubLogic.ParseVariants(json), ct);
            _hubSmallest[model.Id] = HubLogic.SmallestWeights(variants);
            var machine = await _hubMachine;
            await HubLoadImagePartsAsync(model, ct);
            ct.ThrowIfCancellationRequested(); // another row was selected meanwhile
            if (variants.Variants.Count == 0)
            {
                // no GGUF: the row goes (HubFillRows drops it) and the one now in its place is shown
                var at = HubRows().FindIndex(r => ((HubModel)r.DataContext).Id == model.Id);
                HubFillRows();
                if (HubRows() is { Count: > 0 } rows)
                    HubSelect(rows[Math.Clamp(at, 0, rows.Count - 1)]);
                else
                    (_hubSelected, _hubDetail.Child) = (null, HubEmptyDetail());
                return;
            }
            _hubFitFor = (machine.VramGiB, machine.RamGiB > 0 ? machine.RamGiB : null);
            _hubVariantList = HubLogic.OrderByFit(variants.Variants, _hubFitFor.Vram, _hubFitFor.Ram, v => HubIsDownloaded(model.Id, v));
            (_hubSha, _hubVariant) = (variants.Sha, _hubVariantList.FirstOrDefault());
            if (variants.HasVision)
                _hubChips.Children.Insert(model.PipelineTag is { Length: > 0 } ? 1 : 0, HubPill(Loc.T("hub.tag.vision"), tag: "Vision"));
            HubShowVariant();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            _hubWeights.Child = HubNotice(HubErrorText(e), "HubWeights", () => _hubDetailTask = HubLoadWeightsAsync(model, ct));
        }
    }

    // The download card: the chosen weights (fit, quant, GGUF, size, chevron: opens the variants) and Download.
    private void HubShowVariant()
    {
        HubFacts();
        if (_hubVariant is not { } v)
            return;
        var label = new TextBlock { Text = v.Label, Tag = "HubWeightsLabel", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary"); // not the ghost button's muted text
        var gguf = HubPill("GGUF");
        (gguf.Margin, gguf.VerticalAlignment) = (new Thickness(10, 0, 0, 0), VerticalAlignment.Center);
        var size = HubSizeLabel(v.SizeBytes);
        (size.Tag, size.Margin, size.VerticalAlignment) = ("HubWeightsSize", new Thickness(10, 0, 0, 0), VerticalAlignment.Center);
        var chevron = new TextBlock { Text = "", FontFamily = HubIconFont, FontSize = 10, Margin = new Thickness(12, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var selector = new Button
        {
            Tag = "HubWeights", ToolTip = Loc.T("hub.choose_weights"), Style = (Style)FindResource("GhostButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 6, 12, 6),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { HubFitIcon(HubFitOf(v)), label, gguf, size, chevron } },
        };
        selector.Click += (_, _) => BuildHubVariantMenu(selector).IsOpen = true;
        _hubDownloadButton = new Button { Content = Loc.T("hub.download"), Tag = "HubDownload", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(22, 7, 22, 7), VerticalAlignment = VerticalAlignment.Center };
        _hubDownloadButton.Click += (_, _) => HubDownloadChosen();
        _hubDlSlot = new Border { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_hubDlSlot, Dock.Right);
        if (_hubRecipe is { } recipe)
            _hubWeights.Child = HubImageCard(recipe, v, selector);
        else if (_hubSelected is { } image && HubLogic.KindOf(image) == HubKind.Image)
        {
            var unknown = RemoteMuted(Loc.T("hub.image.unknown_family"));
            (unknown.Tag, unknown.TextWrapping, unknown.Margin) = ("HubImageUnknown", TextWrapping.Wrap, new Thickness(12, 8, 12, 4));
            _hubWeights.Child = new StackPanel { Children = { new DockPanel { Children = { _hubDlSlot, selector } }, unknown } };
        }
        else
            _hubWeights.Child = new DockPanel { Children = { _hubDlSlot, selector } };
        if (HubInstalledFile() is { } file)
        {
            var card = _hubWeights.Child;
            _hubWeights.Child = null;
            _hubWeights.Child = new StackPanel { Children = { card, HubInstalledLine(file, v.SizeBytes) } };
        }
        UpdateHubDownloadButton();
    }

    // The chosen weights' main file when they are on this PC (an image model in its own folder), else null.
    private string? HubInstalledFile()
    {
        if (_hubSelected is not { } m || _hubVariant is not { } v)
            return null;
        if (_hubRecipe is { } r)
            return HubImageInstalled() ? ImageGen.ModelFolderPath(ImageHubRoot(), m.Id, HubImageModel(r, v)) : null;
        if (!HubIsDownloaded(m.Id, v))
            return null;
        var (root, layout) = HubTarget();
        var name = v.Files[0].Name.Replace('/', Path.DirectorySeparatorChar);
        if (layout == HubLayout.Flat)
            return Path.Combine(root, m.Id.Split('/')[^1], name);
        var snapshots = Path.Combine(HubDownloader.RepoFolder(root, m.Id), "snapshots");
        return Directory.EnumerateDirectories(snapshots).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }

    // "Installed in <folder> · size" with Show (the folder in Explorer) and Delete… (the delete dialog).
    private DockPanel HubInstalledLine(string file, long bytes)
    {
        var folder = Path.GetDirectoryName(file)!;
        var text = RemoteMuted(Loc.T("hub.installed_in", HubShortPath(folder), HubLogic.FormatSize(bytes)));
        (text.Tag, text.ToolTip, text.VerticalAlignment, text.TextTrimming) = ("HubInstalledIn", folder, VerticalAlignment.Center, TextTrimming.CharacterEllipsis);
        Button Ghost(string tag, string content, Action click)
        {
            var b = new Button { Tag = tag, Content = content, Style = (Style)FindResource("GhostButton"), FontSize = 12, Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            b.Click += (_, _) => click();
            DockPanel.SetDock(b, Dock.Right);
            return b;
        }
        var delete = Ghost("HubDeleteModel", Loc.T("hub.delete_btn"), () => HubDeleteFromBrowse(file));
        delete.Foreground = new SolidColorBrush(HubFitColor(Fit.Oom)!.Value);
        var show = Ghost("HubInstalledShow", Loc.T("hub.show"), () => _openExternal(folder));
        var line = new DockPanel { Tag = "HubInstalledLine", Margin = new Thickness(12, 10, 6, 0), Children = { show, text } };
        if (!HubInCache(file, LauncherLogic.HubCache())) // the cache is read-only here
            line.Children.Insert(0, delete);
        return line;
    }

    // The selected image model's family (ImageGen.FamilyOf), its text encoder's quants and the chosen encoder and LoRA; a null
    // recipe: not an image model, or one AO doesn't know (today's single Download).
    private ImageRecipe? _hubRecipe;
    private List<ImageFile> _hubEncoders = [];
    private ImageFile? _hubEncoder, _hubLora;
    private TextBlock? _hubImageError;

    // An image model's family and its encoder's quants from the encoder repo's tree (only the recipe's own when that fails).
    private async Task HubLoadImagePartsAsync(HubModel model, CancellationToken ct)
    {
        if (HubLogic.KindOf(model) != HubKind.Image || ImageGen.FamilyOf(model.Id) is not { } recipe)
            return;
        List<ImageFile> encoders = [];
        if (recipe.Files.FirstOrDefault(f => f.Flag == "--llm") is { } llm)
            try { encoders = ImageGen.Quants(llm, await HubGetTextAsync($"https://huggingface.co/api/models/{llm.Repo}/tree/main", TimeSpan.FromSeconds(15), ct) ?? "[]"); }
            catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                encoders = [llm];
            }
        ct.ThrowIfCancellationRequested();
        (_hubRecipe, _hubEncoders) = (recipe, encoders);
    }

    // ponytail: a sharded image GGUF downloads its first file only; image models ship as one file.
    private ImageFile HubImageModel(ImageRecipe recipe, HubVariant v) => recipe.Files[0] with { Repo = _hubSelected!.Id, Path = v.Files[0].Name, Size = v.Files[0].Size };

    private List<(string Repo, HubDownloadFile File, string Target)>? HubImagePlan() =>
        _hubRecipe is { } r && _hubVariant is { } v ? ImageGen.HubPlan(r, HubImageModel(r, v), _hubEncoder, _hubLora, ImageHubRoot(), _imgFolderFiles, ImageGen.ModelsRoot) : null;

    private bool HubImageInstalled() =>
        _hubRecipe is { } r && _hubVariant is { } v && File.Exists(ImageGen.ModelFolderPath(ImageHubRoot(), _hubSelected!.Id, HubImageModel(r, v)));

    // A part already on this PC: the plan with it as the encoder leaves it out (HubPlan's own test of what is here).
    private bool HubPartHere(ImageFile f) =>
        _hubRecipe is { } r && _hubVariant is { } v && ImageGen.HubPlan(r, HubImageModel(r, v), f, null, ImageHubRoot(), _imgFolderFiles, ImageGen.ModelsRoot)!.All(p => p.Repo != f.Repo || p.File.Name != f.Path);

    private static string HubPartRole(ImageFile f) => f.Flag switch
    {
        "--llm" => "Text encoder", ImageGen.LoraFlag => "LoRA", "--vae" => "VAE", ImageGen.TaesdFlag => "Preview decoder", "--tokenizer" => "Tokenizer", _ => "Model",
    };

    // The download button: the plan, or with no encoder chosen or here, the inline error and nothing starts.
    private void HubDownloadChosen()
    {
        if (_hubSelected is not { } m || _hubVariant is not { } v)
            return;
        if (_hubRecipe is null)
            HubStartDownload(m, _hubSha, v);
        else if (HubImagePlan() is { } plan)
            HubStartDownload(m, _hubSha, v, plan);
        else if (_hubImageError is { } error)
            error.Visibility = Visibility.Visible;
    }

    // An image model's card: Model (the weights), Text encoder (required), LoRA (optional) and the parts it includes, each with
    // its size; a warning while no encoder is chosen or here; what will download, its total and the button.
    private FrameworkElement HubImageCard(ImageRecipe recipe, HubVariant v, Button selector)
    {
        var model = HubImageModel(recipe, v);
        var plan = HubImagePlan();
        DockPanel Row(string tag, TextBlock label, UIElement content)
        {
            (label.Width, label.VerticalAlignment) = (110, VerticalAlignment.Center);
            DockPanel.SetDock(label, Dock.Left);
            return new DockPanel { Tag = tag, Margin = new Thickness(12, 4, 6, 4), Children = { label, content } };
        }
        var card = new StackPanel { Children = { Row("HubImageModelRow", RemoteMuted(HubPartRoleLabel("Model")), selector) } };
        if (recipe.Files.Any(f => f.Flag == "--llm"))
        {
            var label = RemoteMuted(HubPartRoleLabel("Text encoder"));
            label.Inlines.Add(new Run(" *") { Foreground = new SolidColorBrush(HubFitColor(Fit.Oom)!.Value) });
            label.ToolTip = Loc.T("hub.required");
            card.Children.Add(Row("HubEncoderRow", label, HubPartButton("HubEncoder", _hubEncoder, Loc.T("hub.image.choose_encoder"), a => BuildHubImageMenu(a, lora: false))));
            var here = new WrapPanel { Tag = "HubEncodersHere", Margin = new Thickness(122, 2, 0, 0) };
            foreach (var q in _hubEncoders.Where(HubPartHere))
                here.Children.Add(HubPill(Loc.T("hub.image.on_pc", ImageGen.QuantName(q.Path)), new SolidColorBrush(HubFitColor(Fit.Fits)!.Value)));
            if (here.Children.Count > 0)
                card.Children.Add(here);
        }
        if (recipe.Files.Any(f => f.Flag == ImageGen.LoraFlag))
            card.Children.Add(Row("HubLoraRow", RemoteMuted(HubPartRoleLabel("LoRA")), HubPartButton("HubLora", _hubLora, Loc.T("hub.image.none"), a => BuildHubImageMenu(a, lora: true))));
        var included = new WrapPanel();
        foreach (var f in recipe.Files.Skip(1).Where(f => f.Flag is not "--llm" and not ImageGen.LoraFlag))
        {
            var name = new TextBlock { Text = (included.Children.Count > 0 ? "  ·  " : "") + HubPartRoleLabel(HubPartRole(f)), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            var size = HubSizeLabel(f.Size);
            (size.Margin, size.VerticalAlignment) = (new Thickness(6, 0, 0, 0), VerticalAlignment.Center);
            included.Children.Add(name);
            included.Children.Add(size);
        }
        card.Children.Add(Row("HubIncludedRow", RemoteMuted(Loc.T("hub.image.included")), included));
        if (_hubEncoder is null && plan is null)
        {
            var text = new TextBlock { Text = Loc.T("hub.image.encoder_warning"), TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            var amber = HubFitColor(Fit.Marginal)!.Value;
            card.Children.Add(new Border
            {
                Tag = "HubEncoderWarning", Child = text, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12, 8, 6, 2), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(amber), Background = new SolidColorBrush(Color.FromArgb(0x1F, amber.R, amber.G, amber.B)),
            });
        }
        _hubImageError = new TextBlock { Tag = "HubImageError", Text = Loc.T("hub.image.encoder_error"), FontSize = 12.5, Margin = new Thickness(12, 6, 6, 0), Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(HubFitColor(Fit.Oom)!.Value) };
        card.Children.Add(_hubImageError);
        var parts = new[] { model, _hubEncoder, _hubLora }.OfType<ImageFile>().Concat(recipe.Files.Skip(1)).ToList();
        var summary = RemoteMuted(plan switch
        {
            null => "",
            [] => Loc.T("hub.image.everything_on_pc"),
            _ => Loc.T("hub.image.downloads_summary", string.Join(", ", plan.Select(p => HubPartRoleLabel(HubPartRole(parts.First(f => f.Repo == p.Repo && f.Path == p.File.Name))))), HubLogic.FormatSize(plan.Sum(p => p.File.Size))),
        });
        (summary.Tag, summary.TextWrapping, summary.VerticalAlignment, summary.Margin) = ("HubImagePlan", TextWrapping.Wrap, VerticalAlignment.Center, new Thickness(12, 0, 12, 0));
        card.Children.Add(new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { _hubDlSlot, summary } });
        return card;
    }

    // An encoder or LoRA picker: the chosen part's quant (or the empty choice) and size, chevron; opens its menu.
    private Button HubPartButton(string tag, ImageFile? chosen, string none, Func<UIElement, ContextMenu> menu)
    {
        var label = new TextBlock { Text = chosen is null ? none : ImageGen.QuantName(chosen.Path), Tag = tag + "Label", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Children = { label } };
        if (chosen is not null)
        {
            var size = HubSizeLabel(chosen.Size);
            (size.Tag, size.Margin, size.VerticalAlignment) = (tag + "Size", new Thickness(10, 0, 0, 0), VerticalAlignment.Center);
            content.Children.Add(size);
        }
        var chevron = new TextBlock { Text = "", FontFamily = HubIconFont, FontSize = 10, Margin = new Thickness(12, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        content.Children.Add(chevron);
        var button = new Button { Tag = tag, Style = (Style)FindResource("GhostButton"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 6, 12, 6), Content = content };
        button.Click += (_, _) => menu(button).IsOpen = true;
        return button;
    }

    // The encoder's quants after "Choose a text encoder…", or "None" and the recipe's LoRA; those here marked. --ui-smoke
    // clicks its items without opening it.
    private ContextMenu BuildHubImageMenu(UIElement anchor, bool lora)
    {
        var menu = NewPresetMenu(anchor);
        void Pick(ImageFile? f)
        {
            if (lora)
                _hubLora = f;
            else
                _hubEncoder = f;
        }
        var chosen = lora ? _hubLora : _hubEncoder;
        var none = PresetItem(lora ? Loc.T("hub.image.none") : Loc.T("hub.image.choose_encoder"), () => { Pick(null); HubShowVariant(); });
        (none.IsChecked, none.Tag) = (chosen is null, lora ? "hublora:none" : "hubencoder:none");
        menu.Items.Add(none);
        foreach (var f in lora ? _hubRecipe!.Files.Where(f => f.Flag == ImageGen.LoraFlag).ToList() : _hubEncoders)
        {
            var name = lora ? Path.GetFileNameWithoutExtension(f.Path) : ImageGen.QuantName(f.Path);
            var item = PresetItem(name + (HubPartHere(f) ? lora ? Loc.T("hub.image.part_installed") : Loc.T("hub.image.part_on_pc") : ""), () => { Pick(f); HubShowVariant(); });
            (item.IsChecked, item.Tag, item.InputGestureText) = (f == chosen, (lora ? "hublora:" : "hubencoder:") + name, HubLogic.FormatSize(f.Size));
            menu.Items.Add(item);
        }
        return menu;
    }

    // Every variant in fit order: fit icon (its tip says why), quant, size on the right; the chosen one checked.
    // --ui-smoke clicks its items without opening it.
    private ContextMenu BuildHubVariantMenu(UIElement anchor)
    {
        var menu = NewPresetMenu(anchor);
        foreach (var v in _hubVariantList)
        {
            var item = PresetItem(v.Label, () =>
            {
                _hubVariant = v;
                HubShowVariant();
            });
            var downloaded = _hubSelected is { } m && HubIsDownloaded(m.Id, v);
            item.Header = new StackPanel { Orientation = Orientation.Horizontal, Children = { HubFitIcon(HubFitOf(v)), new TextBlock { Text = v.Label + (downloaded ? "  ✓" : ""), Tag = downloaded ? "hubdownloaded" : null, VerticalAlignment = VerticalAlignment.Center } } };
            (item.IsChecked, item.Tag, item.InputGestureText) = (ReferenceEquals(v, _hubVariant), "hubvariant:" + v.Label, HubLogic.FormatSize(v.SizeBytes));
            menu.Items.Add(item);
        }
        return menu;
    }

    private bool HubIsDownloaded(string repo, HubVariant v)
    {
        var (root, layout) = HubTarget();
        return v.Files.Concat(v.Companions).All(f => HubDownloader.IsDownloaded(root, layout, repo, f.Name));
    }

    // ponytail: any *.incomplete file of the repo counts, whichever weights it belongs to.
    private bool HubHasPartial(string repo)
    {
        var (root, layout) = HubTarget();
        var dir = layout == HubLayout.Flat ? Path.Combine(root, HubDownloadedKey(repo, layout)) : Path.Combine(HubDownloader.RepoFolder(root, repo), "blobs");
        return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.incomplete", SearchOption.AllDirectories).Any();
    }

    // The card's right side: the progress pill (this model's download running), "Downloaded ✓", "Resume" (a partial file
    // left by a cancel or a failure) or "Download"; under the card, the failed download's notice with Retry.
    private void UpdateHubDownloadButton()
    {
        if (_hubSelected is not { } m || _hubVariant is not { } v)
        {
            _hubDownloadButton.IsEnabled = false;
            return;
        }
        var dl = _hubDl is { } d && d.Repo == m.Id ? d : null;
        // the pill under the weights (beside them it squeezed the selector), the button beside them
        DockPanel.SetDock(_hubDlSlot, dl is { State: HubDlState.Running } ? Dock.Bottom : Dock.Right);
        if (dl is { State: HubDlState.Running })
            _hubDlSlot.Child = HubProgressPill();
        else if (_hubRecipe is not null)
        {
            (_hubDownloadButton.Content, _hubDownloadButton.IsEnabled, _hubDownloadButton.ToolTip) =
                (HubImageInstalled() ? Loc.T("hub.dl.selected_files") : Loc.T("hub.dl.model_and_files"), HubImagePlan() is not { Count: 0 }, null);
            _hubDlSlot.Child = _hubDownloadButton;
        }
        else
        {
            var done = HubIsDownloaded(m.Id, v);
            (_hubDownloadButton.Content, _hubDownloadButton.IsEnabled) = done ? (Loc.T("hub.dl.done"), false) : (HubHasPartial(m.Id) ? Loc.T("hub.dl.resume") : Loc.T("hub.download"), true);
            _hubDownloadButton.ToolTip = done ? null : Loc.T("hub.dl.tip", v.Label, HubLogic.FormatSize(v.DownloadBytes));
            _hubDlSlot.Child = _hubDownloadButton;
        }
        _hubDlNotice.Child = dl is { State: HubDlState.Failed } ? HubNotice(dl.Error, "HubDownload", HubDownloadChosen) : null;
        _hubDlNotice.Visibility = _hubDlNotice.Child is null ? Visibility.Collapsed : Visibility.Visible;
        HubDlShowProgress();
    }

    // Bar, "42%  ·  1.2 GB / 2.9 GB  ·  12 MB/s  ·  2m left", Cancel; HubDlShowProgress fills it in.
    private Border HubProgressPill()
    {
        _hubDlFill = new Border { Width = 0, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2) };
        _hubDlFill.SetResourceReference(Border.BackgroundProperty, "Accent");
        var track = new Border { Width = 90, Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Child = _hubDlFill };
        track.SetResourceReference(Border.BackgroundProperty, "Hover");
        _hubDlText = new TextBlock { Tag = "HubDownloadProgress", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _hubDlText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var cancel = new Button { Content = "✕", Tag = "HubDownloadCancel", ToolTip = Loc.T("hub.dl.cancel_tip"), Style = (Style)FindResource("GhostButton"), Width = 26, Height = 26, Padding = new Thickness(0), FontSize = 11, Margin = new Thickness(6, 0, 0, 0) };
        cancel.Click += (_, _) => _hubDlCts?.Cancel();
        var pill = new Border
        {
            Tag = "HubDownloadPill", Padding = new Thickness(14, 3, 4, 3), CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { track, _hubDlText, cancel } },
        };
        pill.SetResourceReference(Border.BackgroundProperty, "Card");
        return pill;
    }

    // The strip (any row) and the pill (the downloading model's detail) from _hubDl.
    private void HubDlShowProgress()
    {
        var running = _hubDl is { State: HubDlState.Running } dl ? dl : null;
        _hubStrip.Visibility = running is null ? Visibility.Collapsed : Visibility.Visible;
        _hubSaveTo.IsEnabled = running is null;
        if (running is null)
            return;
        var p = running.Progress;
        var percent = p is { TotalBytes: > 0 } ? (int)(p.DoneBytes * 100 / p.TotalBytes) : 0;
        _hubStripText.Text = Loc.T("hub.dl.downloading_strip", running.Repo, running.Label, percent);
        var parts = new List<string> { percent + "%" };
        if (p is not null)
        {
            parts.Add($"{HubLogic.FormatSize(p.DoneBytes)} / {HubLogic.FormatSize(p.TotalBytes)}"); // "0.0 / 0.0 GB" under 50 MB
            if (HubLogic.FormatSpeed(p.BytesPerSecond) is { Length: > 0 } speed)
                parts.Add(speed);
            if (HubLogic.FormatEta(p.TotalBytes - p.DoneBytes, p.BytesPerSecond) is { Length: > 0 } eta)
                parts.Add(eta + " " + Loc.T("hub.dl.left"));
        }
        _hubDlText.Text = string.Join("  ·  ", parts);
        _hubDlFill.Width = 90 * percent / 100.0;
    }

    // One download at a time, off the UI thread, with its own cancel (only Cancel and closing the app stop it). The token
    // comes from the environment only (HF_TOKEN), never stored or shown.
    // plan: an image model's parts (ImageGen.HubPlan) into its own folder under ImageHubRoot.
    private void HubStartDownload(HubModel model, string sha, HubVariant variant, List<(string Repo, HubDownloadFile File, string Target)>? plan = null)
    {
        if (_hubDl is { State: HubDlState.Running })
        {
            Toast(Loc.T("hub.dl.already_running"), "#F7C873");
            return;
        }
        var (root, layout) = HubTarget();
        var files = variant.Files.Concat(variant.Companions).Select(f => new HubDownloadFile(f.Name, f.Size)).ToList();
        var missing = files.Where(f => !HubDownloader.IsDownloaded(root, layout, model.Id, f.Name)).Sum(f => f.Size);
        if (plan is not null)
            (root, missing) = (ImageHubRoot(), plan.Sum(p => p.File.Size));
        if (HubDownloader.CheckDiskSpace(root, missing) is { } full)
        {
            _hubDl = new HubDl(model.Id, variant.Label, null, HubDlState.Failed, full);
            UpdateHubDownloadButton();
            return;
        }
        _hubDlCts?.Dispose();
        _hubDlCts = new CancellationTokenSource();
        _hubDl = new HubDl(model.Id, variant.Label, null, HubDlState.Running);
        _hubDlTask = HubDownloadAsync(model.Id, sha, variant.Label, files, root, layout, _hubDlCts.Token, plan);
        UpdateHubDownloadButton();
    }

    private async Task HubDownloadAsync(string repo, string sha, string label, List<HubDownloadFile> files, string root, HubLayout layout, CancellationToken ct,
        List<(string Repo, HubDownloadFile File, string Target)>? plan = null)
    {
        var progress = new Progress<HubProgress>(p =>
        {
            if (_hubDl is { State: HubDlState.Running } dl && dl.Repo == repo)
            {
                _hubDl = dl with { Progress = p };
                HubDlShowProgress();
            }
        });
        var downloader = plan is null ? new HubDownloader(HubDlHttp, root, layout, HubDownloader.EnvToken())
            : new HubDownloader(HubDlHttp, root, HubLayout.Flat, HubDownloader.EnvToken(), folder: Path.Combine(root, repo.Split('/')[^1]));
        try
        {
            await Task.Run(() => plan is null ? downloader.DownloadAsync(repo, sha, files, progress, ct) : downloader.DownloadAllAsync([.. plan.Select(p => (p.Repo, p.File))], progress, ct), ct);
            _hubDl = new HubDl(repo, label, _hubDl?.Progress, HubDlState.Done);
            if (_hubMachine.IsCompletedSuccessfully)
                _hubMachine.Result.OnDisk.Add(HubDownloadedKey(repo, layout));
            _localModelsVersion++;
            if (plan is not null)
                ScanImageFolder(); // the Images page finds the model and its parts
            Toast(Loc.T("hub.dl.toast_done", repo, label));
            HubShowOnDisk();
            if (_hubSelected?.Id == repo && _hubVariantList.Count > 0)
            {
                _hubVariantList = HubLogic.OrderByFit(_hubVariantList, _hubFitFor.Vram, _hubFitFor.Ram, v => HubIsDownloaded(repo, v));
                HubShowVariant();
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _hubDl = null; // the partial file stays: Resume
        }
        catch (Exception e)
        {
            _hubDl = new HubDl(repo, label, null, HubDlState.Failed, HubDownloadErrorText(e));
        }
        if (_hubSelected?.Id == repo && _hubVariant is not null)
            UpdateHubDownloadButton();
        else
            HubDlShowProgress();
    }

    private static string HubDownloadErrorText(Exception e) => e switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            Loc.T("hub.dl.err.auth", e.Message),
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => Loc.T("hub.dl.err.not_found"),
        HttpRequestException { StatusCode: not null } => e.Message + ".",
        HttpRequestException => Loc.T("hub.err.reach", e.Message),
        OperationCanceledException => Loc.T("hub.dl.err.stopped"),
        IOException or UnauthorizedAccessException => Loc.T("hub.dl.err.write", e.Message),
        _ => Loc.T("hub.dl.err.failed", e.Message),
    };

    // README.md from the repo, cleaned (HubLogic.CleanReadme) and rendered; the wheel scrolls the detail pane.
    private async Task HubLoadReadmeAsync(HubModel model, CancellationToken ct)
    {
        _hubReadme.Child = HubNote(Loc.T("hub.readme.loading"), "HubReadmeLoading");
        try
        {
            var md = await HubGetTextAsync($"https://huggingface.co/{model.Id}/resolve/main/README.md", TimeSpan.FromSeconds(10), ct);
            var clean = md is null ? "" : await Task.Run(() => HubLogic.CleanReadme(md), ct);
            ct.ThrowIfCancellationRequested();
            if (clean.Trim().Length == 0)
            {
                _hubReadme.Child = HubNote(Loc.T("hub.readme.empty"), "HubNoReadme");
                return;
            }
            var view = new RichTextBox
            {
                IsReadOnly = true, IsDocumentEnabled = true, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                FontFamily = FontFamily, Cursor = Cursors.IBeam, Tag = "HubReadme", Document = Markdown.ToDocument(clean, 13),
            };
            Markdown.NoTopMargin(view.Document.Blocks.FirstBlock);
            view.SetResourceReference(TextBoxBase.SelectionBrushProperty, "AccentLight");
            view.PreviewMouseWheel += (_, e) =>
            {
                e.Handled = true;
                _hubDetailScroll.ScrollToVerticalOffset(_hubDetailScroll.VerticalOffset - e.Delta);
            };
            _hubReadme.Child = view;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            _hubReadme.Child = HubNotice(HubErrorText(e, 10), "HubReadme", () => _hubDetailTask = HubLoadReadmeAsync(model, ct));
        }
    }

    // ---- --ui-smoke

    // The sidebar's Models Hub (under Remote API) opens the page in place of Code, Chat and Remote API; on canned replies the
    // rows show (the diffusion repo dropped) with their counts and tiles; a row fills the detail; Up/Down/Enter; a typo finds
    // its model; the first page is cached; each sort asks HF for its own order; the fit filter (downloaded repos stay);
    // paging; a 429 and Retry; Remote API and New chat close it.
    private async Task<bool> ModelHubSmoke(Action<string, FrameworkElement?> snap)
    {
        static bool Fail(string what) { Console.Error.WriteLine($"ui-smoke: model hub: {what}"); return false; }
        var fake = new HubFakeHandler();
        var (factory, vramWas, ramWas, open, sortWas, fitWas, cacheWas) = (HubHttpHandlerFactory, HubVramGiBOverride, HubRamGiBOverride, _openExternal, _settings.HubSort, _settings.HubFitsGpu, Environment.GetEnvironmentVariable("HF_HUB_CACHE"));
        var recycleWas = _hubRecycle;
        var (sdWas, sdContextWas) = (_sdServer, _sdContext);
        System.Diagnostics.Process? fakeSd = null;
        var (remoteHttp, helpShown) = (_remoteHttp, _settings.RemoteHelpShown);
        var (kindsWas, brandsWas) = (_settings.HubKinds, _settings.HubBrands);
        var (hubFolderWas, modelsWas, pickWas, choiceWas) = (_settings.HubDownloadFolder, _settings.ModelsFolder, _codeFolderPick, _codeChoice);
        var opened = new List<string>();
        var cache = Path.Combine(AppSettings.DataRoot, "hub-smoke-cache");
        var (saveDir, modelsDir) = (Path.Combine(AppSettings.DataRoot, "hub-smoke-saveto"), Path.Combine(AppSettings.DataRoot, "hub-smoke-models"));
        var (onDiskDir, tinyCached) = (Path.Combine(AppSettings.DataRoot, "hub-smoke-ondisk"), Path.Combine(cache, "models--zyxlab--Tiny-1B-GGUF"));
        var (imagesDir, mossAt, imgLocalWas, imgFilesWas) = (Path.Combine(AppSettings.DataRoot, "hub-smoke-images"), Array.FindIndex(ImageGen.Recipes, r => r.Id == "moss-image-sft"), _imgLocal, _imgFolderFiles);
        var mossWas = ImageGen.Recipes[mossAt];
        string Url(string query, string sort, string? pipelineTag = null) => HubLogic.SearchUrl(query, sort, pipelineTag: pipelineTag).AbsoluteUri;
        string Rows() => string.Join(", ", HubRows().Select(r => ((HubModel)r.DataContext).Id));
        T? Find<T>(string tag) where T : FrameworkElement => SmokeFind<T>(ModelHubView, e => e.Tag as string == tag);
        async Task Settled()
        {
            await Task.Delay(450); // the 300 ms debounce
            for (var i = 0; i < 100 && _hubDebounce?.IsEnabled == true; i++) // a busy dispatcher fires the timer late: wait for it, not a fixed time
                await Task.Delay(50);
            await _hubTask;
            await Task.Delay(100); // a page the short list asks for next
            await _hubTask;
        }
        async Task Type(string text)
        {
            for (var i = 0; i <= text.Length; i++)
                _hubSearch.Text = text[..i];
            await Settled();
        }
        string Status() => string.Join(" ", SmokeVisuals(_hubStatus).OfType<TextBlock>().Select(t => t.Text));
        async Task Menu(string tag)
        {
            var item = BuildHubSortMenu(this).Items.OfType<MenuItem>().First(i => i.Tag as string == tag);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Settled();
        }
        async Task<bool> OpenFromSidebar()
        {
            var items = SidebarList.Children.OfType<FrameworkElement>().Select(e => e.Tag as string).ToList();
            var at = items.IndexOf("+Remote API");
            if (at < 0 || at + 1 >= items.Count || items[at + 1] != "+Models Hub")
                return false;
            SmokeClick((Button)SidebarList.Children[at + 1]);
            await Settled();
            await Task.Delay(300); // the views' fades
            return true;
        }
        const string Qwen = HubFakeHandler.Qwen, Tiny = HubFakeHandler.Tiny;
        try
        {
            HubHttpHandlerFactory = () => fake;
            _hubHttp = null;
            _hubPageCache.Clear();
            HubVramGiBOverride = 4;
            HubRamGiBOverride = 16;
            _hubTextCache.Clear();
            _openExternal = opened.Add;
            Environment.SetEnvironmentVariable("HF_HUB_CACHE", cache);
            (_settings.HubSort, _settings.HubFitsGpu, _settings.HubDownloadFolder, _settings.HubKinds, _settings.HubBrands) = ("trending", false, "", (int)HubKind.Text, []);

            if (!await OpenFromSidebar())
                return Fail("no Models Hub right under Remote API in the sidebar");
            if (ModelHubView.Visibility != Visibility.Visible || CodeView.Visibility == Visibility.Visible || ChatView.Visibility == Visibility.Visible || RemoteApiView.Visibility == Visibility.Visible)
                return Fail($"page {ModelHubView.Visibility}, code {CodeView.Visibility}, chat {ChatView.Visibility}, remote api {RemoteApiView.Visibility}");
            if (Rows() != $"{Qwen}, {Tiny}" || !fake.Seen.Contains(Url("", "trending")) || fake.Seen.Any(u => !u.Contains("filter=gguf")))
                return Fail($"rows [{Rows()}] from [{string.Join(", ", fake.Seen)}]");
            var stats = HubRows().Select(r => SmokeFind<TextBlock>(r, t => t.Tag as string == "hubstats")?.Text).ToList();
            if (stats[0] != "♡ 1.4K   ↓ 61K" || stats[1] != "♡ 12   ↓ 1.3M")
                return Fail("row counts: " + string.Join(" / ", stats));
            // unsloth's Qwen3.8 gets Qwen's logo (the brand in its name); zyxlab, no brand and no logo, its initial
            if (SmokeFind<Border>(HubRows()[0], b => b.Tag as string == "icon:qwen-color") is null || SmokeFind<Border>(HubRows()[1], b => b.Tag as string == "hubtile:Z") is null)
                return Fail("the brand logo and the owner's initial tile");
            var hint = Find<TextBlock>("HubSearchHint")!;
            var caretX = _hubSearch.TransformToAncestor(ModelHubView).Transform(_hubSearch.GetRectFromCharacterIndex(0).TopLeft).X;
            var hintX = hint.TransformToAncestor(ModelHubView).Transform(new Point(0, 0)).X;
            if (Math.Abs(caretX - hintX) > 1)
                return Fail($"the search hint starts at {hintX:0.#}, the caret at {caretX:0.#}");
            if (Find<TextBlock>("HubChip:VRAM")?.Text != "4 GB" || Find<TextBlock>("HubChip:CPU")?.Text != Environment.ProcessorCount + " threads" || Find<TextBlock>("HubSortLabel")?.Text != "↑↓  Trending  ▾")
                return Fail($"header: VRAM {Find<TextBlock>("HubChip:VRAM")?.Text}, CPU {Find<TextBlock>("HubChip:CPU")?.Text}, sort {Find<TextBlock>("HubSortLabel")?.Text}");

            // a row fills the detail; Down moves the checked row, Enter shows it
            SmokeClick(HubRows()[0]);
            await _hubDetailTask;
            await Task.Delay(200);
            string? Text(string tag) => SmokeFind<TextBlock>(_hubDetail, t => t.Tag as string == tag)?.Text;
            string Chips() => string.Join(",", _hubChips.Children.OfType<Border>().Select(b => b.Tag as string));
            if (SmokeFind<StackPanel>(_hubDetail, p => p.Tag as string == "HubDetail:" + Qwen) is null || Text("HubDetailName") != "Qwen3.8-480B-GGUF" ||
                Chips() != "HubTag:text-generation,HubTag:Vision,HubTag:Gated" || Text("HubDetailCounts")?.Contains("♡ 1.4K likes", StringComparison.Ordinal) != true)
                return Fail($"the detail of the clicked row: chips {Chips()}, facts {Text("HubDetailCounts")}");
            // the weights: the biggest that fits 4 GB (RAM 16 GB) is picked; the menu lists them in fit order with sizes
            if (_hubVariant?.Label != "Q2_K" || Text("HubWeightsLabel") != "Q2_K" || Text("HubWeightsSize") != "1.5 GB" || _hubSha != "qwensha" ||
                SmokeFind<TextBlock>(_hubDetail, t => t.Tag as string == "hubfit:Fits") is null || Text("HubDetailCounts")?.Contains("2.1 GB download", StringComparison.Ordinal) != true ||
                Find<Button>("HubDownload") is not { IsEnabled: true })
                return Fail($"default weights {_hubVariant?.Label}: {Text("HubWeightsLabel")} {Text("HubWeightsSize")} {Text("HubDetailCounts")}");
            var variantItems = BuildHubVariantMenu(this).Items.OfType<MenuItem>().ToList();
            string Item(MenuItem i)
            {
                var icon = ((Panel)i.Header).Children.OfType<TextBlock>().First();
                var tipOk = Equals(icon.ToolTip, HubLogic.FitTip(Enum.Parse<Fit>(((string)icon.Tag)["hubfit:".Length..])));
                return $"{i.Tag} {i.InputGestureText} {icon.Tag} {((SolidColorBrush)icon.Foreground).Color} {tipOk} {i.IsChecked}";
            }
            var wantItems = string.Join(" | ",
                $"hubvariant:Q2_K 1.5 GB hubfit:Fits {HubFitColor(Fit.Fits)} True True", $"hubvariant:Q3_K_M 2.1 GB hubfit:Marginal {HubFitColor(Fit.Marginal)} True False",
                $"hubvariant:UD-Q4_K_XL 5.0 GB hubfit:Partial {HubFitColor(Fit.Partial)} True False", $"hubvariant:BF16 20 GB hubfit:Oom {HubFitColor(Fit.Oom)} True False");
            if (string.Join(" | ", variantItems.Select(Item)) != wantItems)
                return Fail("weights menu: " + string.Join(" | ", variantItems.Select(Item)));
            variantItems[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (_hubVariant?.Label != "UD-Q4_K_XL" || _hubVariant.Files.Count != 2 || Text("HubWeightsLabel") != "UD-Q4_K_XL" || Text("HubWeightsSize") != "5.0 GB" ||
                SmokeFind<TextBlock>(_hubDetail, t => t.Tag as string == "hubfit:Partial") is null || Text("HubDetailCounts")?.Contains("5.6 GB download", StringComparison.Ordinal) != true ||
                BuildHubVariantMenu(this).Items.OfType<MenuItem>().Single(i => i.IsChecked).Tag as string != "hubvariant:UD-Q4_K_XL")
                return Fail($"switching weights: {_hubVariant?.Label} {Text("HubWeightsLabel")} {Text("HubWeightsSize")} {Text("HubDetailCounts")}");
            // the README: front matter and the HTML block gone, heading and paragraph rendered
            var readme = SmokeFind<RichTextBox>(_hubDetail, r => r.Tag as string == "HubReadme");
            var blocks = readme?.Document.Blocks.OfType<Paragraph>().Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text).ToList() ?? [];
            if (blocks.Count != 2 || blocks[0] != "Qwen3.8 480B" || blocks[1] != "Run it with llama.cpp on your own machine.")
                return Fail("README: " + string.Join(" / ", blocks));
            await Task.Delay(200); // the switched card's layout
            snap("20-model-hub", null);
            SmokeFind<Hyperlink>(_hubDetail, h => h.Tag as string == "HubOpenHf")?.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            if (!opened.SequenceEqual(["https://huggingface.co/" + Qwen]))
                return Fail("Open on Hugging Face: " + string.Join(", ", opened));
            if (!HubKey(Key.Down, false) || HubRows()[1].IsChecked != true || HubRows()[0].IsChecked == true || _hubSelected?.Id != Qwen)
                return Fail("Down did not move to the next row (or changed the detail)");
            if (!HubKey(Key.Enter, false) || _hubSelected?.Id != Tiny || SmokeFind<StackPanel>(_hubDetail, p => p.Tag as string == "HubDetail:" + Tiny) is null)
                return Fail("Enter did not show the row");
            await _hubDetailTask;
            if (Text("HubNoReadme") != "No README available." || _hubVariant?.Label != "Q8_0" || Chips() != "HubTag:text-generation")
                return Fail($"Tiny: README {Text("HubNoReadme")}, weights {_hubVariant?.Label}, chips {Chips()}");

            // another row selected while the first one's weights are still loading: only the new model shows, even when the
            // old reply lands afterwards
            _hubTextCache.Clear();
            fake.Hold = new TaskCompletionSource();
            SmokeClick(HubRows()[0]);
            var stale = _hubDetailTask;
            await Task.Delay(100);
            if (Find<TextBlock>("HubWeightsLoading")?.Text != "Loading weights…")
                return Fail("no skeleton while the weights load");
            SmokeClick(HubRows()[1]);
            await _hubDetailTask;
            fake.Hold.SetResult();
            fake.Hold = null;
            await stale;
            await Task.Delay(100);
            if (_hubSelected?.Id != Tiny || SmokeFind<StackPanel>(_hubDetail, p => p.Tag as string == "HubDetail:" + Tiny) is null || _hubVariant?.Label != "Q8_0" ||
                Text("HubWeightsLabel") != "Q8_0" || _hubSha != "tinysha" || Chips() != "HubTag:text-generation" || Text("HubNoReadme") != "No README available.")
                return Fail($"a stale load showed: {_hubSelected?.Id}, weights {_hubVariant?.Label} {Text("HubWeightsLabel")}, sha {_hubSha}, chips {Chips()}");

            // a typo finds its model (the query's variants asked in turn); no match says so; the clear button
            await Type("qwn 3.8");
            if (Rows() != Qwen || !fake.Seen.Contains(Url("qwn 3.8", "trending")) || !fake.Seen.Contains(Url("qwn3.8", "trending")))
                return Fail($"\"qwn 3.8\": rows [{Rows()}] from [{string.Join(", ", fake.Seen)}]");
            await Type("zzzzzz");
            if (Rows() != "" || !Status().Contains("No GGUF models match “zzzzzz”"))
                return Fail("no-match state: " + Status());
            var asked = fake.Seen.Count;
            SmokeClick(Find<Button>("HubClear")!);
            await Settled();
            if (_hubSearch.Text != "" || Rows() != $"{Qwen}, {Tiny}" || fake.Seen.Count != asked)
                return Fail($"clear: \"{_hubSearch.Text}\", rows [{Rows()}], {fake.Seen.Count - asked} requests (the first page is cached)");

            // makers' logos from the repo name (DeepSeek and Qwen uploaded by others, LiquidAI's account has none); the detail's too
            fake.BrandRows = true;
            _hubPageCache.Clear();
            HubSearch();
            await Settled();
            foreach (var (id, icon) in new[] { (HubFakeHandler.DeepSeek, "deepseek-color"), (HubFakeHandler.Huihui, "qwen-color"), (HubFakeHandler.Liquid, "liquid") })
                if (Row(id) is not { } brandRow || SmokeFind<Border>(brandRow, b => b.Tag as string == "icon:" + icon) is null)
                    return Fail($"{id}: no {icon} logo in [{Rows()}]");
            SmokeClick(Row(HubFakeHandler.DeepSeek)!);
            await Task.Delay(200);
            if (SmokeFind<Border>(_hubDetail, b => b.Tag as string == "icon:deepseek-color") is null)
                return Fail("no DeepSeek logo in the detail");

            // the filter menus: Select All / Deselect All and its line pinned above the items (the menu's Tag)
            async Task Toggle(ContextMenu menu, string tag)
            {
                menu.Items.OfType<MenuItem>().Concat(((Panel)menu.Tag).Children.OfType<MenuItem>()).First(i => i.Tag as string == tag)
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Settled();
            }
            string? AllHeader(ContextMenu menu) => ((Panel)menu.Tag).Children.OfType<MenuItem>().Single().Header as string;
            string? KindsLabel() => Find<TextBlock>("HubKindsLabel")?.Text;

            // the type pill: Text & vision; Image adds the diffusion repo, asked with its pipeline_tag; All types; none
            if (KindsLabel() != "Text & vision  ▾" || Rows().Contains("art/flux-gguf"))
                return Fail($"type pill \"{KindsLabel()}\", rows [{Rows()}]");
            await Toggle(BuildHubKindsMenu(this), "hubkind:Image");
            if (KindsLabel() != "Text, Image  ▾" || !Rows().Contains("art/flux-gguf") || !fake.Seen.Contains(Url("", "trending", "text-to-image")) ||
                AppSettings.Load().HubKinds != (int)(HubKind.Text | HubKind.Image))
                return Fail($"Image: \"{KindsLabel()}\", rows [{Rows()}], saved {AppSettings.Load().HubKinds}");
            await Toggle(BuildHubKindsMenu(this), "hubkind:all");
            var kindsMenu = BuildHubKindsMenu(this);
            if (KindsLabel() != "All types  ▾" || AllHeader(kindsMenu) != "Deselect All" || AppSettings.Load().HubKinds != (int)HubAllKinds)
                return Fail($"all types: \"{KindsLabel()}\", \"{AllHeader(kindsMenu)}\", saved {AppSettings.Load().HubKinds}");
            kindsMenu.IsOpen = true;
            await Task.Delay(400);
            snap("20a-hub-type-menu", kindsMenu);
            kindsMenu.IsOpen = false;
            await Toggle(kindsMenu, "hubkind:all");
            if (Rows() != "" || !Status().Contains("Pick at least one model type") || AppSettings.Load().HubKinds != 0)
                return Fail($"no type: rows [{Rows()}], \"{Status()}\", saved {AppSettings.Load().HubKinds}");
            await Toggle(BuildHubKindsMenu(this), "hubkind:Text");

            // the maker menu: the brands of the picked types and Other, 9 rows showing under the pinned Select All
            var brandMenu = BuildHubBrandMenu(this);
            var brandTags = brandMenu.Items.OfType<MenuItem>().Select(i => i.Tag as string).ToList();
            if (!brandTags.SequenceEqual(HubLogic.BrandsFor(HubKind.Text).Select(b => "hubbrand:" + b.Key).Append("hubbrand:other")) || AllHeader(brandMenu) != "Select All")
                return Fail($"maker menu: {string.Join(", ", brandTags)}");
            brandMenu.IsOpen = true;
            await Task.Delay(400);
            var list = brandMenu.Template.FindName("Rows", brandMenu) as ScrollViewer;
            var allItem = ((Panel)brandMenu.Tag).Children.OfType<MenuItem>().Single();
            if (list is null || list.ViewportHeight != 9 * HubMenuRow || list.ExtentHeight <= list.ViewportHeight || !allItem.IsVisible || allItem.IsDescendantOf(list) ||
                !SmokeVisuals(list).OfType<System.Windows.Controls.Primitives.ScrollBar>().Any(b => b.Orientation == Orientation.Vertical && b.IsVisible))
                return Fail($"maker menu: {list?.ViewportHeight / HubMenuRow:0.##} rows showing of {list?.ExtentHeight / HubMenuRow:0.##}, Select All pinned {allItem.IsVisible && list is not null && !allItem.IsDescendantOf(list)}");
            snap("20b-hub-maker-menu", brandMenu);            brandMenu.IsOpen = false;

            // a maker keeps its rows, asked for by its word, and dots the filter button; a maker with none says so
            await Toggle(BuildHubBrandMenu(this), "hubbrand:deepseek");
            if (Rows() != HubFakeHandler.DeepSeek || !fake.Seen.Contains(Url("deepseek", "trending")) || Find<System.Windows.Shapes.Ellipse>("HubBrandDot")?.Visibility != Visibility.Visible ||
                !AppSettings.Load().HubBrands.SequenceEqual(["deepseek"]))
                return Fail($"DeepSeek: rows [{Rows()}], dot {Find<System.Windows.Shapes.Ellipse>("HubBrandDot")?.Visibility}, saved [{string.Join(", ", AppSettings.Load().HubBrands)}]");
            snap("20c-hub-maker-filtered", null);
            await Toggle(BuildHubBrandMenu(this), "hubbrand:deepseek");
            await Toggle(BuildHubBrandMenu(this), "hubbrand:kimi");
            if (Rows() != "" || !Status().Contains("No models match these filters") || !AppSettings.Load().HubBrands.SequenceEqual(["kimi"]))
                return Fail($"Kimi: rows [{Rows()}], \"{Status()}\"");
            SmokeVisuals(_hubStatus).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<Hyperlink>()).First(h => h.Tag as string == "HubClearFilters")
                .RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            await Settled();
            if (Find<System.Windows.Shapes.Ellipse>("HubBrandDot")?.Visibility == Visibility.Visible || KindsLabel() != "Text & vision  ▾" ||
                AppSettings.Load() is not { HubBrands.Count: 0, HubKinds: (int)HubKind.Text } || Row(HubFakeHandler.DeepSeek) is null)
                return Fail($"clear filters: rows [{Rows()}], \"{KindsLabel()}\"");
            fake.BrandRows = false;
            _hubPageCache.Clear();
            HubSearch();
            await Settled();
            if (Rows() != $"{Qwen}, {Tiny}")
                return Fail($"after the filters: rows [{Rows()}]");

            // each sort asks HF for its own order (Latest: newest and trending), is checked, labelled and saved
            foreach (var sort in HubLogic.Sorts)
            {
                _hubPageCache.Clear();
                lock (fake.Seen)
                    fake.Seen.Clear();
                await Menu("hubsort:" + sort.Id);
                string[] want = sort.Id == "latest" ? [Url("", "latest"), Url("", "trending")] : [Url("", sort.Id)];
                if (!fake.Seen.Order().SequenceEqual(want.Order()) || Rows() != $"{Qwen}, {Tiny}" && Rows() != $"{Tiny}, {Qwen}")
                    return Fail($"{sort.Label}: asked [{string.Join(", ", fake.Seen)}], rows [{Rows()}]");
                if (Find<TextBlock>("HubSortLabel")?.Text != $"↑↓  {HubSortName(sort.Id, sort.Label)}  ▾" || AppSettings.Load().HubSort != sort.Id ||
                    BuildHubSortMenu(this).Items.OfType<MenuItem>().Where(i => i.IsChecked).Select(i => i.Tag as string).SingleOrDefault() != "hubsort:" + sort.Id)
                    return Fail($"{sort.Label}: label, check mark or saved sort");
            }

            // the green dot: a GGUF in the hub cache (Tiny) or in a Models folder (Qwen, by its folder name)
            System.Windows.Shapes.Ellipse? Dot(string id) => Row(id) is { } r ? SmokeFind<System.Windows.Shapes.Ellipse>(r, e => e.Tag as string == "HubRowOnDisk") : null;
            if (Dot(Qwen) is not { Visibility: Visibility.Collapsed } || Dot(Tiny) is not { Visibility: Visibility.Collapsed })
                return Fail("a dot on a model not on disk");
            Directory.CreateDirectory(Path.Combine(tinyCached, "snapshots", "x"));
            File.WriteAllBytes(Path.Combine(tinyCached, "snapshots", "x", "Tiny-1B-Q8_0.gguf"), [1]);
            Directory.CreateDirectory(Path.Combine(onDiskDir, "Qwen3.8-480B-GGUF"));
            File.WriteAllBytes(Path.Combine(onDiskDir, "Qwen3.8-480B-GGUF", "Qwen3.8-480B-Q2_K.gguf"), [1]);
            _settings.ModelsFolder = onDiskDir;
            await OpenFromSidebar();
            if (Dot(Qwen) is not { Visibility: Visibility.Visible } qwenDot || Dot(Tiny) is not { Visibility: Visibility.Visible } || qwenDot.ToolTip as string != "Downloaded")
                return Fail($"dots: Qwen {Dot(Qwen)?.Visibility} \"{Dot(Qwen)?.ToolTip}\", Tiny {Dot(Tiny)?.Visibility}");
            snap("20d-hub-on-disk", null);
            Directory.Delete(tinyCached, recursive: true);
            Directory.Delete(onDiskDir, recursive: true);
            _settings.ModelsFolder = modelsWas;

            // Fits my GPU: off by default; disabled while the GPU memory is unknown
            Button Fits() => Find<Button>("HubFitsGpu")!;
            if (Fits().Content as string != "Fits my GPU" || !Fits().IsEnabled)
                return Fail($"Fits my GPU: \"{Fits().Content}\", enabled {Fits().IsEnabled}");
            HubVramGiBOverride = 0;
            await OpenFromSidebar();
            if (Fits().IsEnabled || Fits().ToolTip as string != "GPU memory is unknown" || !ToolTipService.GetShowOnDisabled(Fits()))
                return Fail($"Fits my GPU, VRAM unknown: enabled {Fits().IsEnabled}, \"{Fits().ToolTip}\"");
            // 1.2 GB: on, the sizes fetched hide Qwen (smallest 1.5 GB) and keep Tiny (1.1 GB); off, Qwen is back
            HubVramGiBOverride = 1.2;
            await OpenFromSidebar();
            _hubSmallest.Clear(); // known from the clicks above: the fetch must find them
            _hubTextCache.Clear();
            SmokeClick(Fits());
            await _hubSizeTask;
            if (Rows() != Tiny || Fits().Content as string != "✓ Fits my GPU" || !AppSettings.Load().HubFitsGpu || !fake.Seen.Contains(HubBlobsUrl(Qwen)))
                return Fail($"Fits my GPU on: rows [{Rows()}], \"{Fits().Content}\", saved {AppSettings.Load().HubFitsGpu}");
            SmokeClick(Fits());
            if (Row(Qwen) is null || Row(Tiny) is null || AppSettings.Load().HubFitsGpu)
                return Fail($"Fits my GPU off: rows [{Rows()}]");
            HubVramGiBOverride = 4;
            await OpenFromSidebar();

            // paging: the Link header's next page is fetched while the list is short, its rows appended once each
            fake.Paged = true;
            _hubPageCache.Clear();
            await Menu("hubsort:trending");
            fake.Paged = false;
            if (Rows() != $"{Qwen}, {Tiny}, {HubFakeHandler.PageTwo}" || !fake.Seen.Contains(HubFakeHandler.NextUrl))
                return Fail($"paging: rows [{Rows()}]");

            // a repo without GGUF files leaves the list and the row now in its place shows; a failing load shows a red notice
            // and Retry loads it
            SmokeClick(HubRows()[2]);
            await _hubDetailTask;
            await _hubDetailTask;
            if (Rows() != $"{Qwen}, {Tiny}" || _hubSelected?.Id != Tiny || SmokeFind<StackPanel>(_hubDetail, p => p.Tag as string == "HubDetail:" + Tiny) is null || _hubVariant?.Label != "Q8_0")
                return Fail($"no-GGUF repo: rows [{Rows()}], showing {_hubSelected?.Id} {_hubVariant?.Label}");
            _hubTextCache.Clear();
            fake.Status = HttpStatusCode.InternalServerError;
            SmokeClick(HubRows()[0]);
            await _hubDetailTask;
            fake.Status = HttpStatusCode.OK;
            if (Text("HubWeightsError") != "Hugging Face answered 500 (InternalServerError)." || Find<Button>("HubWeightsRetry") is not { } weightsRetry || Find<Button>("HubDownload") is not null)
                return Fail("failed weights: " + Text("HubWeightsError"));
            SmokeClick(weightsRetry);
            await _hubDetailTask;
            if (_hubVariant?.Label != "Q2_K" || Text("HubWeightsError") is not null || Find<Button>("HubDownload") is null)
                return Fail($"weights Retry: {_hubVariant?.Label}, {Text("HubWeightsError")}");

            // HTTP 429: a readable error with Retry
            fake.Status = HttpStatusCode.TooManyRequests;
            await Type("tiny");
            if (Rows() != "" || Find<TextBlock>("HubError")?.Text.Contains("rate limiting") != true || Find<Button>("HubRetry") is not { } retry)
                return Fail("429: " + Status());
            fake.Status = HttpStatusCode.OK;
            SmokeClick(retry);
            await Settled();
            if (Rows() != Tiny || Find<TextBlock>("HubError") is not null)
                return Fail($"Retry: rows [{Rows()}], {Status()}");

            // downloads: Mini's Q4_K_M (with its mmproj) stops half-way; the pill and the strip show it
            const string Mini = HubFakeHandler.Mini, Locked = HubFakeHandler.Locked;
            var repo = HubDownloader.RepoFolder(cache, Mini);
            if (Directory.Exists(repo))
                Directory.Delete(repo, recursive: true);
            (fake.Downloads, _hubDlHttp, fake.Gate) = (true, null, new TaskCompletionSource());
            _hubPageCache.Clear();
            await Type("");
            ToggleButton? Row(string id) => HubRows().FirstOrDefault(r => r.Tag as string == "hubrow:" + id);
            async Task Show(string id)
            {
                SmokeClick(Row(id)!);
                await _hubDetailTask;
                await Task.Delay(100);
            }
            string Button() => $"{Find<Button>("HubDownload")?.Content} {Find<Button>("HubDownload")?.IsEnabled}";
            if (Row(Mini) is null || Row(Locked) is null)
                return Fail($"download rows: [{Rows()}]");
            await Show(Mini);
            if (_hubVariant?.Label != "Q4_K_M" || Button() != "Download True")
                return Fail($"Mini: weights {_hubVariant?.Label}, button {Button()}");
            // the weights' size in the fixed blue (3 MB of a 4 GB GPU; not the theme's accent), its share in the tip
            if (Find<TextBlock>("HubWeightsSize") is not { } weightsSize || (weightsSize.Foreground as SolidColorBrush)?.Color != Color.FromRgb(0x4A, 0x8F, 0xE7) || (weightsSize.ToolTip as string)?.EndsWith(" MB · 0% of your 4 GB GPU", StringComparison.Ordinal) != true)
                return Fail($"Mini's size colour: {Find<TextBlock>("HubWeightsSize")?.Foreground}, tip {Find<TextBlock>("HubWeightsSize")?.ToolTip}");
            var versionWas = _localModelsVersion;
            SmokeClick(Find<Button>("HubDownload")!);
            await fake.AtGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(400); // the last progress report
            var pill = Find<TextBlock>("HubDownloadProgress")?.Text ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(pill, @"^\d+%  ·  [\d.]+ [KM]B / 3\.5 MB  ·  [\d.]+ MB/s") || _hubStrip.Visibility != Visibility.Visible ||
                !_hubStripText.Text.StartsWith("Downloading zyxlab/Mini-GGUF Q4_K_M", StringComparison.Ordinal))
                return Fail($"while downloading: pill \"{pill}\", strip {_hubStrip.Visibility} \"{_hubStripText.Text}\"");
            snap("21-hub-downloading", null);
            // another row keeps the strip; a second download is refused; back on Mini the pill is there
            await Show(Tiny);
            SmokeClick(Find<Button>("HubDownload")!);
            if (_hubStrip.Visibility != Visibility.Visible || _hubDl?.Repo != Mini || !ToastsOf("A download is running — wait for it to finish or cancel it first.").Any())
                return Fail($"another row while downloading: strip {_hubStrip.Visibility}, download {_hubDl?.Repo}");
            await Show(Mini);
            if (Find<Border>("HubDownloadPill") is null)
                return Fail("no progress pill back on the downloading row");
            // closing the page does not stop it: the strip is back on reopening
            CloseModelHub();
            await Task.Delay(300);
            if (_hubDlTask.IsCompleted || _hubDlCts?.IsCancellationRequested != false)
                return Fail("closing the page stopped the download");
            await OpenFromSidebar();
            if (_hubStrip.Visibility != Visibility.Visible || !_hubStripText.Text.StartsWith("Downloading zyxlab/Mini-GGUF", StringComparison.Ordinal))
                return Fail($"reopened: strip {_hubStrip.Visibility} \"{_hubStripText.Text}\"");
            // cancel mid-file: Resume asks for the rest (Range) and the bytes match
            await Show(Mini);
            SmokeClick(Find<Button>("HubDownloadCancel")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(10));
            if (Button() != "Resume True" || _hubDl is not null || _hubStrip.Visibility == Visibility.Visible)
                return Fail($"cancelled: button {Button()}, download {_hubDl?.State}, strip {_hubStrip.Visibility}");
            fake.Gate = null;
            lock (fake.Seen)
                fake.Seen.Clear();
            SmokeClick(Find<Button>("HubDownload")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            if (!fake.Seen.Any(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"^Range: bytes=[1-9]\d*-$")))
                return Fail("Resume sent no Range: " + string.Join(", ", fake.Seen));
            var snapshot = Path.Combine(repo, "snapshots", "minisha");
            foreach (var file in new[] { "Mini-Q4_K_M.gguf", "mmproj-F16.gguf" })
            {
                var bytes = HubFakeHandler.MiniFiles[file];
                var blob = Path.Combine(repo, "blobs", HubFakeHandler.Sha256(bytes));
                if (!File.Exists(blob) && !File.Exists(Path.Combine(snapshot, file)) || !File.ReadAllBytes(Path.Combine(snapshot, file)).AsSpan().SequenceEqual(bytes))
                    return Fail($"downloaded {file}: blob or snapshot missing or different");
            }
            if (File.Exists(Path.Combine(snapshot, "Mini-Q2_K.gguf")) || !File.Exists(Path.Combine(repo, "refs", "main")) || File.ReadAllText(Path.Combine(repo, "refs", "main")) != "minisha")
                return Fail("the cache layout: refs/main or an extra file");
            // done: the toast, "Downloaded ✓", the menu's check, the row's dot, the pickers' rescan
            var checkedItems = BuildHubVariantMenu(this).Items.OfType<MenuItem>().Where(i => ((Panel)i.Header).Children.OfType<TextBlock>().Any(t => t.Tag as string == "hubdownloaded")).Select(i => i.Tag as string);
            if (!ToastsOf("zyxlab/Mini-GGUF Q4_K_M downloaded").Any() || Button() != "Downloaded ✓ False" || string.Join(",", checkedItems) != "hubvariant:Q4_K_M" ||
                Dot(Mini) is not { Visibility: Visibility.Visible } || _localModelsVersion <= versionWas ||
                !LauncherLogic.FindLocalGgufs("", cache).Any(g => g.File == Path.Combine(snapshot, "Mini-Q4_K_M.gguf")) || _hubStrip.Visibility == Visibility.Visible)
                return Fail($"downloaded: button {Button()}, menu ✓ [{string.Join(",", checkedItems)}], models version {_localModelsVersion} (was {versionWas})");
            snap("22-hub-downloaded", null);
            // a file Hugging Face does not have; a repo that refuses without a token
            BuildHubVariantMenu(this).Items.OfType<MenuItem>().First(i => i.Tag as string == "hubvariant:Q3_K_S").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            SmokeClick(Find<Button>("HubDownload")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(10));
            if (Find<TextBlock>("HubDownloadError")?.Text != "File not found on Hugging Face." || Find<Button>("HubDownloadRetry") is null)
                return Fail("404: " + Find<TextBlock>("HubDownloadError")?.Text);
            await Show(Locked);
            SmokeClick(Find<Button>("HubDownload")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(10));
            if (Find<TextBlock>("HubDownloadError")?.Text.Contains("Set the HF_TOKEN environment variable", StringComparison.Ordinal) != true || Find<Button>("HubDownloadRetry") is null)
                return Fail("401: " + Find<TextBlock>("HubDownloadError")?.Text);
            snap("23-hub-download-refused", null);

            // Save to: the cache by default; a chosen folder is flat (folder\Mini-GGUF\<file>) and moves the chip, the menu's
            // check and the button with it (the dot stays: Mini is still in the cache)
            foreach (var dir in new[] { saveDir, modelsDir })
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            await Show(Mini);
            string? Chip() => Find<TextBlock>("HubChip:Folder")?.Text;
            string? SaveTo() => Find<TextBlock>("HubSaveToPath")?.ToolTip as string;
            Hyperlink? Reset() => SmokeFind<Hyperlink>(_hubDetail, h => h.Tag as string == "HubSaveToReset");
            bool Badge() => Dot(Mini) is { Visibility: Visibility.Visible };
            string Marks() => string.Join(",", BuildHubVariantMenu(this).Items.OfType<MenuItem>().Where(i => ((Panel)i.Header).Children.OfType<TextBlock>().Any(t => t.Tag as string == "hubdownloaded")).Select(i => i.Tag as string));
            if (HubTarget() != (cache, HubLayout.HfCache) || SaveTo() != cache || Chip() != HubShortPath(cache) || Reset() is not null || Find<DockPanel>("HubModelsNotice") is not null)
                return Fail($"default Save to: target {HubTarget()}, line {SaveTo()}, chip {Chip()}, reset {Reset() is not null}");
            var replaceAsked = new List<string>();
            (_codeFolderPick, _codeChoice, _settings.ModelsFolder) = (() => saveDir, title => { replaceAsked.Add(title); return replaceAsked.Count == 1 ? null : "replace"; }, modelsDir);
            SmokeClick(Find<Button>("HubSaveToChange")!);
            if (HubTarget() != (saveDir, HubLayout.Flat) || SaveTo() != saveDir || Chip() != HubShortPath(saveDir) || _hubFolderChip.ToolTip as string != "Downloads go to " + saveDir ||
                Reset() is null || !Badge() || Marks() != "" || Button() != "Download True" || AppSettings.Load().HubDownloadFolder != saveDir)
                return Fail($"chosen folder: target {HubTarget()}, line {SaveTo()}, chip {Chip()} ({_hubFolderChip.ToolTip}), badge {Badge()}, marks [{Marks()}], button {Button()}");
            var notice = Find<DockPanel>("HubModelsNotice");
            if (notice?.Children.OfType<TextBlock>().FirstOrDefault()?.Text != $"The model picker looks in {modelsDir}." || Find<Button>("HubUseAsModels") is null)
                return Fail("no Models-folder notice for a folder outside it");
            await Task.Delay(300); // the layout pass the snapshot draws
            snap("24-hub-save-to", null);
            BuildHubVariantMenu(this).Items.OfType<MenuItem>().First(i => i.Tag as string == "hubvariant:Q4_K_M").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            SmokeClick(Find<Button>("HubDownload")!);
            if (_hubSaveTo.IsEnabled)
                return Fail("Save to stays enabled while downloading");
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            foreach (var file in new[] { "Mini-Q4_K_M.gguf", "mmproj-F16.gguf" })
                if (Path.Combine(saveDir, "Mini-GGUF", file) is var at && (!File.Exists(at) || !File.ReadAllBytes(at).AsSpan().SequenceEqual(HubFakeHandler.MiniFiles[file])))
                    return Fail($"flat download {file}: missing or different");
            if (!_hubSaveTo.IsEnabled || !Badge() || Marks() != "hubvariant:Q4_K_M" || Button() != "Downloaded ✓ False")
                return Fail($"flat downloaded: save to {_hubSaveTo.IsEnabled}, badge {Badge()}, marks [{Marks()}], button {Button()}");
            // the notice adds the folder to the Models folders (the one already there stays), with no question
            var modelsVersion = _localModelsVersion;
            SmokeClick(Find<Button>("HubUseAsModels")!);
            if (replaceAsked.Count != 0 || _settings.ModelsFolder != modelsDir + ";" + saveDir || _localModelsVersion <= modelsVersion || Find<DockPanel>("HubModelsNotice") is not null ||
                !LauncherLogic.FindLocalGgufs(saveDir, cache).Any(g => g.File == Path.Combine(saveDir, "Mini-GGUF", "Mini-Q4_K_M.gguf")))
                return Fail($"accepted the Models folder: folder {_settings.ModelsFolder}, version {_localModelsVersion} (was {modelsVersion}), notice {Find<DockPanel>("HubModelsNotice") is not null}");
            // a folder inside the Models folder needs no notice
            var inside = Path.Combine(modelsDir, "hub");
            (_codeFolderPick, _settings.ModelsFolder) = (() => inside, modelsDir);
            SmokeClick(Find<Button>("HubSaveToChange")!);
            if (HubTarget() != (inside, HubLayout.Flat) || Find<DockPanel>("HubModelsNotice") is not null)
                return Fail($"inside the Models folder: target {HubTarget()}, notice {Find<DockPanel>("HubModelsNotice") is not null}");
            // Reset: the cache again, where Mini is downloaded too
            Reset()!.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            if (HubTarget() != (cache, HubLayout.HfCache) || SaveTo() != cache || Chip() != HubShortPath(cache) || Reset() is not null || !Badge() || Button() != "Downloaded ✓ False" ||
                AppSettings.Load().HubDownloadFolder != "")
                return Fail($"reset: target {HubTarget()}, line {SaveTo()}, chip {Chip()}, badge {Badge()}, button {Button()}");

            // an image model (MOSS): Text encoder (required) and LoRA rows; no encoder: the warning, and Download only says so
            const string Moss = HubFakeHandler.Moss;
            var mossFolder = Path.Combine(imagesDir, "MOSS-Image-SFT-GGUF");
            if (Directory.Exists(imagesDir))
                Directory.Delete(imagesDir, recursive: true);
            ImageGen.Recipes[mossAt] = mossWas with { Files = [.. mossWas.Files.Select(f => f with { Size = HubFakeHandler.ImageFiles.TryGetValue(Path.GetFileName(f.Path), out var b) ? b.Length : f.Size })] };
            (fake.Images, _imgFolderFiles, _settings.HubDownloadFolder, _settings.HubKinds) = (true, [], imagesDir, (int)(HubKind.Text | HubKind.Image));
            _hubPageCache.Clear();
            HubSearch();
            await Settled();
            if (Row(Moss) is null)
                return Fail($"image rows: [{Rows()}]");
            await Show(Moss);
            string? Plan() => Text("HubImagePlan");
            if (_hubRecipe?.Id != "moss-image-sft" || Find<DockPanel>("HubEncoderRow") is null || Find<Border>("HubEncoderWarning") is null || Find<DockPanel>("HubLoraRow") is null ||
                Button() != "Download model and required files True" || Plan() != "")
                return Fail($"MOSS's card: recipe {_hubRecipe?.Id}, encoder row {Find<DockPanel>("HubEncoderRow") is not null}, warning {Find<Border>("HubEncoderWarning") is not null}, LoRA row {Find<DockPanel>("HubLoraRow") is not null}, button {Button()}, plan \"{Plan()}\"");
            SmokeClick(Find<Button>("HubDownload")!);
            if (Find<TextBlock>("HubImageError")?.Visibility != Visibility.Visible || _hubDl?.Repo == Moss || Directory.Exists(mossFolder))
                return Fail($"Download with no encoder: error {Find<TextBlock>("HubImageError")?.Visibility}, download {_hubDl?.Repo}");
            // an encoder: the plan is the model, it and the included parts (no LoRA), into the model's own folder
            var encoderItems = BuildHubImageMenu(this, lora: false).Items.OfType<MenuItem>().ToList();
            if (string.Join(",", encoderItems.Select(i => i.Tag)) != "hubencoder:none,hubencoder:Q4_K_M,hubencoder:Q8_0")
                return Fail("encoder menu: " + string.Join(",", encoderItems.Select(i => i.Tag)));
            encoderItems[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Task.Delay(200);
            if (Text("HubEncoderLabel") != "Q4_K_M" || Find<Border>("HubEncoderWarning") is not null || Plan()?.StartsWith("Downloads Model, Text encoder, VAE, Tokenizer, Preview decoder  ·  ", StringComparison.Ordinal) != true ||
                Button() != "Download model and required files True")
                return Fail($"encoder chosen: {Text("HubEncoderLabel")}, warning {Find<Border>("HubEncoderWarning") is not null}, plan \"{Plan()}\", button {Button()}");
            snap("25-hub-image-detail", null);
            SmokeClick(Find<Button>("HubDownload")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            string? Wrong(params string[] names) => names.FirstOrDefault(n => Path.Combine(mossFolder, n) is var at && (!File.Exists(at) || !File.ReadAllBytes(at).AsSpan().SequenceEqual(HubFakeHandler.ImageFiles[n])));
            var parts = new[] { "MOSS-Image-SFT-Q4_K.gguf", "Qwen3.5-9B-Q4_K_M.gguf", "flux2-vae.safetensors", "tokenizer.json", "taef2.safetensors" };
            const string MossLora = "HaDeS-MOSS-Turbo-8steps-v0.7.safetensors";
            if (_hubDl is not { State: HubDlState.Done } || Wrong(parts) is not null || File.Exists(Path.Combine(mossFolder, MossLora)))
                return Fail($"MOSS downloaded: {_hubDl?.State} {_hubDl?.Error}, {Wrong(parts)} missing or different, LoRA {File.Exists(Path.Combine(mossFolder, MossLora))}");
            // reopened: installed, the encoder here (its chip), nothing left; the LoRA alone downloads, beside the rest
            await Show(Mini);
            await Show(Moss);
            if (Button() != "Download selected files False" || Plan() != "Everything is on this PC" || Find<Border>("HubEncoderWarning") is not null ||
                Find<WrapPanel>("HubEncodersHere") is not { } here || SmokeFind<TextBlock>(here, t => t.Text == "Q4_K_M on this PC") is null)
                return Fail($"MOSS reopened: button {Button()}, plan \"{Plan()}\", chip {Find<WrapPanel>("HubEncodersHere") is not null}");
            var loraItems = BuildHubImageMenu(this, lora: true).Items.OfType<MenuItem>().ToList();
            if (string.Join(",", loraItems.Select(i => i.Tag)) != "hublora:none,hublora:HaDeS-MOSS-Turbo-8steps-v0.7")
                return Fail("LoRA menu: " + string.Join(",", loraItems.Select(i => i.Tag)));
            loraItems[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Task.Delay(200);
            if (Plan()?.StartsWith("Downloads LoRA  ·  ", StringComparison.Ordinal) != true || Button() != "Download selected files True")
                return Fail($"LoRA chosen: plan \"{Plan()}\", button {Button()}");
            lock (fake.Seen)
                fake.Seen.Clear();
            SmokeClick(Find<Button>("HubDownload")!);
            await _hubDlTask.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            List<string> fetched;
            lock (fake.Seen)
                fetched = [.. fake.Seen.Where(s => s.Contains("/resolve/", StringComparison.Ordinal))];
            if (Wrong(MossLora) is not null || fetched is not [var only] || !only.EndsWith("/" + MossLora, StringComparison.Ordinal) ||
                Plan() != "Everything is on this PC" || Button() != "Download selected files False" ||
                !BuildHubImageMenu(this, lora: true).Items.OfType<MenuItem>().Any(i => i.Header as string == "HaDeS-MOSS-Turbo-8steps-v0.7  (installed)"))
                return Fail($"LoRA downloaded: {Wrong(MossLora)}, fetched [{string.Join(", ", fetched)}], plan \"{Plan()}\", button {Button()}");
            // installed: where, with Show and Delete…
            if (Text("HubInstalledIn")?.StartsWith($"Installed in {HubShortPath(mossFolder)}  ·  ", StringComparison.Ordinal) != true || Find<Button>("HubDeleteModel") is null || Find<Button>("HubInstalledShow") is null)
                return Fail($"MOSS installed line: \"{Text("HubInstalledIn")}\", Delete… {Find<Button>("HubDeleteModel") is not null}");
            // Installed: MOSS (opened: its model and 5 parts, sizes), Mini (a chat GGUF in the cache), the filters, the folder
            // total; a second MOSS model elsewhere uses the same encoder and LoRA: they're "shared", the VAE beside MOSS is not
            var otherMoss = Path.Combine(imagesDir, "Other", "MOSS-Image-SFT-Q8_0.gguf");
            Directory.CreateDirectory(Path.GetDirectoryName(otherMoss)!);
            File.WriteAllBytes(otherMoss, new byte[1000]);
            var (mossFile, miniFile) = (Path.Combine(mossFolder, "MOSS-Image-SFT-Q4_K.gguf"), Path.Combine(snapshot, "Mini-Q4_K_M.gguf"));
            Border? Installed(string path) => Find<Border>("HubInstalled:" + path);
            string InstalledRows() => string.Join(", ", (Find<StackPanel>("HubInstalledRows")?.Children.OfType<Border>() ?? []).Select(r => Path.GetFileName(((string)r.Tag)["HubInstalled:".Length..])));
            if (Find<Button>("HubModeInstalled") is not { } installedTab)
                return Fail("no Installed switch");
            SmokeClick(installedTab);
            for (var i = 0; i < 100 && Installed(otherMoss) is null; i++)
                await Task.Delay(50);
            if (Installed(mossFile) is not { } mossRow || Installed(miniFile) is null || Installed(otherMoss) is null ||
                installedTab.Content as string != $"Installed · {Find<StackPanel>("HubInstalledRows")!.Children.Count}" ||
                SmokeFind<TextBlock>(Installed(miniFile)!, t => t.Tag as string == "HubInstalledSize")?.Text != HubLogic.FormatSize(HubFakeHandler.MiniFiles["Mini-Q4_K_M.gguf"].Length) || Find<ScrollViewer>("HubScroll")?.IsVisible == true)
                return Fail($"Installed: [{InstalledRows()}], switch \"{installedTab.Content}\"");
            if (SmokeFind<Button>(mossRow, b => b.Tag as string == "HubInstalledExpand") is { } expand)
                SmokeClick(expand);
            await Task.Delay(200);
            var mossParts = SmokeFind<StackPanel>(mossRow, p => p.Tag as string == "HubInstalledParts") is { Visibility: Visibility.Visible } partsPanel
                ? string.Join(", ", partsPanel.Children.OfType<DockPanel>().Select(d => $"{((string)d.Tag)["HubInstalledPart:".Length..]} {SmokeFind<TextBlock>(d, t => t.Tag as string == "HubInstalledPartSize")?.Text}"))
                : "";
            var wantParts = string.Join(", ", new[] { "MOSS-Image-SFT-Q4_K.gguf", "flux2-vae.safetensors", "Qwen3.5-9B-Q4_K_M.gguf", "tokenizer.json", MossLora, "taef2.safetensors" }
                .Select(n => $"{n} {HubLogic.FormatSize(HubFakeHandler.ImageFiles[n].Length)}"));
            bool Shared(string part) => SmokeFind<DockPanel>(mossRow, d => d.Tag as string == "HubInstalledPart:" + part) is { } d && SmokeFind<Border>(d, t => t.Tag as string == "HubTag:shared") is not null;
            if (mossParts != wantParts || !Shared("Qwen3.5-9B-Q4_K_M.gguf") || !Shared(MossLora) || Shared("flux2-vae.safetensors"))
                return Fail($"MOSS's parts: [{mossParts}], encoder shared {Shared("Qwen3.5-9B-Q4_K_M.gguf")}, VAE shared {Shared("flux2-vae.safetensors")}");
            var imagesBytes = HubFakeHandler.ImageFiles.Values.Sum(v => (long)v.Length) + 1000;
            if (Find<TextBlock>("HubInstalledFolder:" + imagesDir + "Size")?.Text != HubLogic.FormatSize(imagesBytes) || string.IsNullOrEmpty(Find<TextBlock>("HubInstalledTotalSize")?.Text))
                return Fail($"Installed totals: {imagesDir} {Find<TextBlock>("HubInstalledFolder:" + imagesDir + "Size")?.Text} (want {HubLogic.FormatSize(imagesBytes)}), total {Find<TextBlock>("HubInstalledTotalSize")?.Text}");
            snap("26-hub-installed", null);
            Find<TextBox>("HubInstalledFilter")!.Text = "mini";
            var filtered = InstalledRows();
            Find<TextBox>("HubInstalledFilter")!.Text = "";
            SmokeClick(Find<Button>("HubInstalledKind:Image")!);
            var images = InstalledRows();
            SmokeClick(Find<Button>("HubInstalledKind:Chat")!);
            var chats = InstalledRows();
            SmokeClick(Find<Button>("HubInstalledKind:All")!);
            if (filtered != "Mini-Q4_K_M.gguf" || images.Contains("Mini") || !images.Contains("MOSS-Image-SFT-Q8_0") || chats.Contains("MOSS") || !chats.Contains("Mini-Q4_K_M"))
                return Fail($"Installed filters: \"mini\" [{filtered}], Image [{images}], Chat [{chats}]");

            // deleting (through the seam): the LoRA's trash ticks it alone and only it goes, MOSS stays
            var (recycled, recycleFlags) = (new List<string>(), new List<ushort>());
            DialogShell? deleteDialog = null;
            (_hubRecycle, _hubDeleteTest) = ((p, f) => { recycled.Add(p); recycleFlags.Add(f); File.Delete(p); }, d => { deleteDialog = d; d.Show(); });
            static bool Gone(int pid)
            {
                try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.WaitForExit(5000); return p.HasExited; }
                catch (ArgumentException) { return true; }
            }
            Visibility? Loaded() => deleteDialog is null ? null : SmokeFind<TextBlock>(deleteDialog, t => t.Tag as string == "HubDeleteLoaded")?.Visibility;
            List<CheckBox> Boxes() => deleteDialog is null ? [] : [.. SmokeVisuals(deleteDialog).OfType<CheckBox>()];
            string Ticked() => string.Join(", ", Boxes().Where(b => b.IsChecked == true).Select(b => ((string)b.Tag)["HubDeleteFile:".Length..]));
            async Task Rescanned(Func<bool> done)
            {
                for (var i = 0; i < 100 && !done(); i++)
                    await Task.Delay(50);
            }
            var (loraFile, encoderFile) = (Path.Combine(mossFolder, MossLora), Path.Combine(mossFolder, "Qwen3.5-9B-Q4_K_M.gguf"));
            // a stand-in sd-server has MOSS and its encoder loaded: the LoRA alone leaves it running
            fakeSd = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 600 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
            var fakeSdPid = fakeSd.Id;
            (_sdServer, _sdContext) = (fakeSd, [mossFile, encoderFile]);
            SmokeClick(SmokeFind<Button>(Installed(mossFile)!, b => b.Tag as string == "HubInstalledTrash:" + MossLora)!);
            await Task.Delay(200);
            if (deleteDialog?.Title != "Delete from MOSS-Image-SFT-Q4_K?" || Ticked() != MossLora || Boxes().Count != 6 || Loaded() != Visibility.Collapsed ||
                SmokeFind<Button>(deleteDialog, b => b.Tag as string == "HubDeleteConfirm")?.Content as string != "Delete 1 file  ·  " + HubLogic.FormatSize(HubFakeHandler.ImageFiles[MossLora].Length))
                return Fail($"LoRA's delete: \"{deleteDialog?.Title}\", ticked [{Ticked()}] of {Boxes().Count}, loaded note {Loaded()}");
            SmokeClick(SmokeFind<Button>(deleteDialog, b => b.Tag as string == "HubDeleteConfirm")!);
            await Rescanned(() => Installed(mossFile) is { } r && SmokeFind<DockPanel>(r, d => d.Tag as string == "HubInstalledPart:" + MossLora) is null);
            if (recycled is not [var gone] || gone != loraFile || File.Exists(loraFile) || !File.Exists(mossFile) || Installed(mossFile) is null || deleteDialog.IsVisible)
                return Fail($"LoRA deleted: recycled [{string.Join(", ", recycled)}], model {File.Exists(mossFile)}, row {Installed(mossFile) is not null}");
            if (_sdServer != fakeSd || fakeSd.HasExited)
                return Fail($"the LoRA's delete stopped sd-server: server kept {_sdServer == fakeSd}");
            // the Recycle Bin, never silently for good: undo on, Windows asks before a permanent delete, not silent
            if (recycleFlags is not [var flags] || (flags & 0x40) == 0 || (flags & 0x4000) == 0 || (flags & 0x4) != 0)
                return Fail($"recycle flags [{string.Join(", ", recycleFlags.Select(f => "0x" + f.ToString("X")))}]");
            // the whole model: the encoder the other MOSS uses (a chat row too) starts unticked and stays; the rest go
            (recycled, deleteDialog) = ([], null);
            SmokeClick(SmokeFind<Button>(Installed(mossFile)!, b => b.Tag as string == "HubInstalledTrash")!);
            await Task.Delay(300);
            var wasTicked = Boxes().Where(b => b.IsChecked == true).Select(b => (string)b.ToolTip).ToList();
            if (deleteDialog?.Title != "Delete MOSS-Image-SFT-Q4_K?" || Boxes().FirstOrDefault(b => (string)b.ToolTip == encoderFile) is not { IsChecked: false } ||
                SmokeFind<TextBlock>(deleteDialog, t => t.Tag as string == "HubDeleteNote:Qwen3.5-9B-Q4_K_M.gguf")?.Text != "Text encoder  ·  Also used by MOSS-Image-SFT-Q8_0, Qwen3.5-9B-Q4_K_M" || !wasTicked.Contains(mossFile) ||
                Loaded() != Visibility.Visible)
                return Fail($"MOSS's delete: \"{deleteDialog?.Title}\", ticked [{Ticked()}], loaded note {Loaded()}, encoder note \"{(deleteDialog is null ? null : SmokeFind<TextBlock>(deleteDialog, t => t.Tag as string == "HubDeleteNote:Qwen3.5-9B-Q4_K_M.gguf")?.Text)}\"");
            snap("27-hub-delete", deleteDialog.Content as FrameworkElement);
            SmokeClick(SmokeFind<Button>(deleteDialog, b => b.Tag as string == "HubDeleteConfirm")!);
            await Rescanned(() => Installed(mossFile) is null);
            if (!recycled.Order().SequenceEqual(wasTicked.Order()) || File.Exists(mossFile) || !File.Exists(encoderFile) || Installed(mossFile) is not null)
                return Fail($"MOSS deleted: recycled [{string.Join(", ", recycled)}], model {File.Exists(mossFile)}, encoder {File.Exists(encoderFile)}");
            if (_sdServer is not null || !Gone(fakeSdPid))
                return Fail($"MOSS's delete left sd-server running: server set {_sdServer is not null}");
            // the other MOSS: the encoder left alone in MOSS's folder is still a chat GGUF, so it starts unticked; ticked
            // by hand, both emptied folders go and the Save to folder stays
            (recycled, deleteDialog) = ([], null);
            SmokeClick(SmokeFind<Button>(Installed(otherMoss)!, b => b.Tag as string == "HubInstalledTrash")!);
            await Task.Delay(300);
            if (Boxes().FirstOrDefault(b => (string)b.ToolTip == otherMoss) is not { IsChecked: true } || Boxes().FirstOrDefault(b => (string)b.ToolTip == encoderFile) is not { IsChecked: false } encoderBox)
                return Fail($"other MOSS's delete: ticked [{Ticked()}] of {Boxes().Count}");
            encoderBox.IsChecked = true;
            SmokeClick(encoderBox);
            SmokeClick(SmokeFind<Button>(deleteDialog!, b => b.Tag as string == "HubDeleteConfirm")!);
            await Rescanned(() => Installed(otherMoss) is null);
            if (File.Exists(encoderFile) || Directory.Exists(Path.GetDirectoryName(otherMoss)) || Directory.Exists(mossFolder) || !Directory.Exists(imagesDir))
                return Fail($"emptied folders: Other {Directory.Exists(Path.GetDirectoryName(otherMoss))}, MOSS's {Directory.Exists(mossFolder)}, Save to {Directory.Exists(imagesDir)}");
            // a file outside the model folders is refused, and stays
            var outsideFile = Path.Combine(Path.GetTempPath(), $"ao-hub-outside-{Environment.ProcessId}.gguf");
            File.WriteAllBytes(outsideFile, new byte[4]);
            (recycled, deleteDialog) = ([], null);
            HubDelete(new("Outside", false, outsideFile, 4, [new("Part", outsideFile, 4, false, false)]), null);
            SmokeClick(SmokeFind<Button>(deleteDialog!, b => b.Tag as string == "HubDeleteConfirm")!);
            var refused = SmokeFind<TextBlock>(deleteDialog!, t => t.Tag as string == "HubDeleteError");
            var outsideKept = File.Exists(outsideFile);
            deleteDialog!.Close();
            File.Delete(outsideFile);
            if (recycled.Count != 0 || !outsideKept || refused is not { Visibility: Visibility.Visible } || !refused.Text.StartsWith("AO only deletes files inside the model folders", StringComparison.Ordinal))
                return Fail($"outside the model folders: recycled [{string.Join(", ", recycled)}], kept {outsideKept}, \"{refused?.Text}\"");
            // a junction in a model folder leading out of them: its files are refused too, and stay
            var (away, link) = (Path.Combine(Path.GetTempPath(), $"ao-hub-away-{Environment.ProcessId}"), Path.Combine(imagesDir, "linked"));
            var awayFile = Path.Combine(away, "away-Q4_K_M.gguf");
            Directory.CreateDirectory(away);
            File.WriteAllBytes(awayFile, new byte[4]);
            try
            {
                using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{away}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                    mklink.WaitForExit(10000);
                if (!Directory.Exists(link))
                    Console.Error.WriteLine("ui-smoke: model hub: mklink /J failed, the junction check is skipped");
                else
                {
                    var linked = Path.Combine(link, Path.GetFileName(awayFile));
                    (recycled, deleteDialog) = ([], null);
                    HubDelete(new("Linked", false, linked, 4, [new("Part", linked, 4, false, false)]), null);
                    SmokeClick(SmokeFind<Button>(deleteDialog!, b => b.Tag as string == "HubDeleteConfirm")!);
                    var linkRefused = SmokeFind<TextBlock>(deleteDialog!, t => t.Tag as string == "HubDeleteError") is { Visibility: Visibility.Visible };
                    deleteDialog!.Close();
                    if (!linkRefused || recycled.Count != 0 || !File.Exists(awayFile))
                        return Fail($"through a junction: refused {linkRefused}, recycled [{string.Join(", ", recycled)}], kept {File.Exists(awayFile)}");
                }
            }
            finally
            {
                if (Directory.Exists(link))
                    Directory.Delete(link); // the junction only, before its target
                Directory.Delete(away, recursive: true);
            }
            // a chat GGUF an image model beside it uses as its encoder stays a chat row (its part "shared"); the image model's
            // delete leaves it unticked and names the chat model
            var (zFile, chatFile) = (Path.Combine(modelsDir, "z_image_turbo-Q8_0.gguf"), Path.Combine(modelsDir, "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"));
            File.WriteAllBytes(zFile, new byte[2000]);
            File.WriteAllBytes(chatFile, new byte[3000]);
            HubRescanInstalled();
            await Rescanned(() => Installed(zFile) is not null);
            var zShared = _hubInstalled.Result.Models.FirstOrDefault(m => m.Path == zFile)?.Parts.Any(p => p.Path == chatFile && p.Shared) == true;
            (recycled, deleteDialog) = ([], null);
            if (Installed(chatFile) is null || Installed(zFile) is not { } zRow || !zShared)
                return Fail($"z-image beside a chat GGUF: [{InstalledRows()}], encoder shared {zShared}");
            SmokeClick(SmokeFind<Button>(zRow, b => b.Tag as string == "HubInstalledTrash")!);
            await Task.Delay(300);
            var zNote = deleteDialog is null ? null : SmokeFind<TextBlock>(deleteDialog, t => t.Tag as string == "HubDeleteNote:Qwen3-4B-Instruct-2507-Q4_K_M.gguf")?.Text;
            var chatBox = Boxes().FirstOrDefault(b => (string)b.ToolTip == chatFile);
            deleteDialog?.Close();
            if (chatBox is not { IsChecked: false } || zNote != "Text encoder  ·  Also used by Qwen3-4B-Instruct-2507-Q4_K_M")
                return Fail($"z-image's delete: chat file box {chatBox?.IsChecked}, note \"{zNote}\"");
            // the Hugging Face cache is read-only: Mini there has no trash but a note, its box is off, and a forced tick is refused
            if (Installed(miniFile) is not { } miniRow || SmokeFind<Button>(miniRow, b => b.Tag as string == "HubInstalledTrash") is not null ||
                SmokeFind<TextBlock>(miniRow, t => t.Tag as string == "HubInstalledCached") is null)
                return Fail("the cache's Mini: a trash button or no note");
            (recycled, deleteDialog) = ([], null);
            HubDelete(_hubInstalled.Result.Models.First(m => m.Path == miniFile), null);
            var miniBox = Boxes().FirstOrDefault(b => (string)b.ToolTip == miniFile);
            var miniOff = miniBox is { IsChecked: false, IsEnabled: false };
            if (miniBox is not null)
            {
                miniBox.IsChecked = true;
                SmokeClick(miniBox);
            }
            SmokeClick(SmokeFind<Button>(deleteDialog!, b => b.Tag as string == "HubDeleteConfirm")!);
            var miniRefused = SmokeFind<TextBlock>(deleteDialog!, t => t.Tag as string == "HubDeleteError") is { Visibility: Visibility.Visible };
            deleteDialog!.Close();
            if (!miniOff || !miniRefused || recycled.Count != 0 || !File.Exists(miniFile))
                return Fail($"the cache's Mini deleted: box off {miniOff}, refused {miniRefused}, recycled [{string.Join(", ", recycled)}]");
            SmokeClick(Find<Button>("HubModeBrowse")!);
            await Task.Delay(100);

            // an image repo of a family AO doesn't know: today's single Download and the note
            await Show(HubFakeHandler.Flux);
            if (Find<TextBlock>("HubImageUnknown") is null || Find<DockPanel>("HubEncoderRow") is not null || Button() != "Download True" || Find<Button>("HubDeleteModel") is not null)
                return Fail($"unknown family: note {Find<TextBlock>("HubImageUnknown") is not null}, encoder row {Find<DockPanel>("HubEncoderRow") is not null}, button {Button()}");
            (fake.Images, _settings.HubDownloadFolder, _settings.HubKinds) = (false, "", (int)HubKind.Text);
            fake.Downloads = false;

            // Remote API takes its place (and back); New chat leaves it
            _remoteHttp = new HttpClient(new RemoteApiFakeHandler());
            _settings.RemoteHelpShown = true;
            SmokeClick(SmokeFind<Button>(SidebarList, b => b.Tag as string == "+Remote API")!);
            await Task.WhenAll(_remoteModelsTask, _remoteProvidersTask);
            await Task.Delay(400);
            if (ModelHubView.Visibility == Visibility.Visible || RemoteApiView.Visibility != Visibility.Visible)
                return Fail($"Remote API: hub {ModelHubView.Visibility}, remote api {RemoteApiView.Visibility}");
            await OpenFromSidebar();
            if (ModelHubView.Visibility != Visibility.Visible || RemoteApiView.Visibility == Visibility.Visible)
                return Fail($"back to the hub: hub {ModelHubView.Visibility}, remote api {RemoteApiView.Visibility}");
            SmokeClick(SmokeFind<Button>(SidebarList, b => b.Tag as string == "+New")!);
            await Task.Delay(400);
            if (ModelHubView.Visibility == Visibility.Visible || (CodeView.Visibility != Visibility.Visible && ChatView.Visibility != Visibility.Visible))
                return Fail($"New chat left hub {ModelHubView.Visibility}, code {CodeView.Visibility}, chat {ChatView.Visibility}");
            return true;
        }
        finally
        {
            CloseModelHub();
            _hubDlCts?.Cancel();
            (_hubRecycle, _hubDeleteTest) = (recycleWas, null);
            if (fakeSd is not null && _sdServer == fakeSd) // never stopped: kill the stand-in
            {
                try { fakeSd.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                fakeSd.Dispose();
            }
            (_sdServer, _sdContext) = (sdWas, sdContextWas);
            (HubHttpHandlerFactory, HubVramGiBOverride, HubRamGiBOverride, _openExternal, _hubHttp, _hubDlHttp) = (factory, vramWas, ramWas, open, null, null);
            _hubTextCache.Clear();
            (_settings.HubSort, _settings.HubFitsGpu, _remoteHttp, _settings.RemoteHelpShown) = (sortWas, fitWas, remoteHttp, helpShown);
            (_settings.HubKinds, _settings.HubBrands) = (kindsWas, brandsWas);
            (_settings.HubDownloadFolder, _settings.ModelsFolder, _codeFolderPick, _codeChoice) = (hubFolderWas, modelsWas, pickWas, choiceWas);
            _settings.Save();
            (ImageGen.Recipes[mossAt], _imgLocal, _imgFolderFiles) = (mossWas, imgLocalWas, imgFilesWas);
            foreach (var dir in new[] { saveDir, modelsDir, onDiskDir, tinyCached, imagesDir })
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _hubPageCache.Clear();
            Environment.SetEnvironmentVariable("HF_HUB_CACHE", cacheWas);
        }
    }
}

// Canned /api/models replies for --ui-smoke and --screenshots, whatever the query: a big unsloth model (gated), a small one
// from an owner with no logo, and a diffusion repo the hub drops. Paged: the first page links to a second (one row repeated,
// one new). Status: every reply fails with it. Records every address asked.
internal sealed class HubFakeHandler : HttpMessageHandler
{
    public const string Qwen = "unsloth/Qwen3.8-480B-GGUF", Tiny = "zyxlab/Tiny-1B-GGUF", PageTwo = "zyxlab/Page-Two-GGUF";
    public const string NextUrl = "https://huggingface.co/api/models?filter=gguf&cursor=2";
    public List<string> Seen { get; } = [];
    public HttpStatusCode Status = HttpStatusCode.OK;
    public bool Paged;

    private const string QwenJson = """{"id":"unsloth/Qwen3.8-480B-GGUF","downloads":61000,"likes":1400,"lastModified":"2026-11-01T00:00:00.000Z","createdAt":"2026-10-20T00:00:00.000Z","trendingScore":120,"gguf":{"total":480000000000},"pipeline_tag":"text-generation","gated":"manual","tags":["gguf"]}""";
    private const string Models = "[" + QwenJson + """,{"id":"zyxlab/Tiny-1B-GGUF","downloads":1300000,"likes":12,"lastModified":"2026-10-01T00:00:00.000Z","createdAt":"2026-09-01T00:00:00.000Z","trendingScore":3,"gguf":{"total":1000000000},"pipeline_tag":"text-generation","tags":["gguf"]},{"id":"art/flux-gguf","library_name":"diffusers","pipeline_tag":"text-to-image","tags":["gguf"],"downloads":5,"likes":1}]""";
    private const string SecondPage = "[" + QwenJson + """,{"id":"zyxlab/Page-Two-GGUF","downloads":10,"likes":1,"lastModified":"2026-08-01T00:00:00.000Z","gguf":{"total":2000000000},"tags":["gguf"]}]""";

    // One repo's files (?blobs=true): Qwen has a sharded variant, three plain ones and an mmproj; Tiny one plain variant;
    // Page-Two no GGUF at all. Only Qwen has a README (with front matter and HTML to clean); the others 404.
    public const string QwenBlobs = """{"sha":"qwensha","siblings":[{"rfilename":"README.md","size":900},{"rfilename":"UD-Q4_K_XL/Qwen3.8-480B-UD-Q4_K_XL-00001-of-00002.gguf","size":3000000000},{"rfilename":"UD-Q4_K_XL/Qwen3.8-480B-UD-Q4_K_XL-00002-of-00002.gguf","size":2000000000},{"rfilename":"Qwen3.8-480B-Q2_K.gguf","size":1500000000},{"rfilename":"Qwen3.8-480B-Q3_K_M.gguf","size":2100000000},{"rfilename":"Qwen3.8-480B-BF16.gguf","size":20000000000},{"rfilename":"mmproj-BF16.gguf","size":600000000}]}""";
    private const string TinyBlobs = """{"sha":"tinysha","siblings":[{"rfilename":"Tiny-1B-Q8_0.gguf","size":1100000000}]}""";
    private const string NoGgufBlobs = """{"sha":"p2","siblings":[{"rfilename":"README.md","size":10},{"rfilename":"model.safetensors","size":2000000000}]}""";
    public const string QwenReadme = "---\nlicense: apache-2.0\ntags: [gguf]\n---\n<div align=\"center\">\n<img src=\"logo.png\">\n</div>\n\n# Qwen3.8 480B\n\nRun it with **llama.cpp** on your own machine.\n";
    // Set: Qwen's ?blobs=true reply waits for it, ignoring cancellation (a reply already on its way).
    public TaskCompletionSource? Hold;

    // Downloads: the listing adds Mini (Q4_K_M, Q2_K, an mmproj, and a Q3_K_S whose file 404s) and Locked (401). The hub
    // answers like huggingface.co (302 to cdn.test with X-Linked-Etag); cdn.test serves the bytes slowly, with Range. Gate set:
    // a file stops half-way (AtGate completes) until the gate opens or the read is cancelled.
    public const string Mini = "zyxlab/Mini-GGUF", Locked = "zyxlab/Locked-GGUF";
    public bool Downloads;
    public TaskCompletionSource? Gate;
    public readonly TaskCompletionSource AtGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static readonly Dictionary<string, byte[]> MiniFiles = new()
    {
        ["Mini-Q4_K_M.gguf"] = SeededBytes(3_000_000, 1), ["Mini-Q2_K.gguf"] = SeededBytes(1_000_000, 2), ["mmproj-F16.gguf"] = SeededBytes(500_000, 3),
    };
    // Images: the listing adds MOSS (an image family AO knows, with a LoRA); art/flux-gguf (no family) gets a GGUF; the text
    // encoder's repo lists two quants. ImageFiles: MOSS's model and parts, small (the smoke sizes its recipe copy to them).
    public const string Moss = "leejet/MOSS-Image-SFT-GGUF", Flux = "art/flux-gguf";
    public bool Images;
    public static readonly Dictionary<string, byte[]> ImageFiles = new()
    {
        ["MOSS-Image-SFT-Q4_K.gguf"] = SeededBytes(300_000, 4), ["Qwen3.5-9B-Q4_K_M.gguf"] = SeededBytes(200_000, 5), ["flux2-vae.safetensors"] = SeededBytes(100_000, 6),
        ["tokenizer.json"] = SeededBytes(50_000, 7), ["HaDeS-MOSS-Turbo-8steps-v0.7.safetensors"] = SeededBytes(60_000, 8), ["taef2.safetensors"] = SeededBytes(70_000, 9),
    };
    private const string ImageRows = """,{"id":"leejet/MOSS-Image-SFT-GGUF","downloads":60,"likes":3,"pipeline_tag":"text-to-image","tags":["gguf"]}]""";
    private const string MossBlobs = """{"sha":"mosssha","siblings":[{"rfilename":"MOSS-Image-SFT-Q4_K.gguf","size":300000}]}""";
    private const string FluxBlobs = """{"sha":"fluxsha","siblings":[{"rfilename":"flux-Q4_0.gguf","size":1000}]}""";
    private const string EncoderTree = """[{"type":"file","path":"Qwen3.5-9B-Q4_K_M.gguf","size":200000},{"type":"file","path":"Qwen3.5-9B-Q8_0.gguf","size":400000},{"type":"file","path":"README.md","size":10}]""";
    private static readonly Dictionary<string, byte[]> Cdn = MiniFiles.Values.Concat(ImageFiles.Values).ToDictionary(Sha256);
    private const string DownloadRows = """,{"id":"zyxlab/Mini-GGUF","downloads":50,"likes":2,"lastModified":"2026-07-01T00:00:00.000Z","gguf":{"total":3000000},"pipeline_tag":"text-generation","tags":["gguf"]},{"id":"zyxlab/Locked-GGUF","downloads":40,"likes":1,"lastModified":"2026-07-01T00:00:00.000Z","gguf":{"total":1000},"gated":"manual","pipeline_tag":"text-generation","tags":["gguf"]}]""";
    private static readonly string MiniBlobs = """{"sha":"minisha","siblings":[""" + string.Join(",", MiniFiles.Select(f => $$"""{"rfilename":"{{f.Key}}","size":{{f.Value.Length}}}"""))
        + """,{"rfilename":"Mini-Q3_K_S.gguf","size":800000}]}""";
    private const string LockedBlobs = """{"sha":"lockedsha","siblings":[{"rfilename":"Locked-Q4_0.gguf","size":1000}]}""";

    // BrandRows: the listing adds repos named for a maker that another account uploaded (and LiquidAI, whose account has no logo).
    public const string DeepSeek = "ISTA-DASLab/DeepSeek-V4-Flash-GGUF", Huihui = "huihui-ai/Huihui-Qwen3.8-30B-GGUF", Liquid = "LiquidAI/LFM3-8B-GGUF";
    public bool BrandRows;
    private const string BrandRowsJson = """,{"id":"ISTA-DASLab/DeepSeek-V4-Flash-GGUF","downloads":30,"likes":3,"pipeline_tag":"text-generation","tags":["gguf"]},{"id":"huihui-ai/Huihui-Qwen3.8-30B-GGUF","downloads":20,"likes":2,"pipeline_tag":"text-generation","tags":["gguf"]},{"id":"LiquidAI/LFM3-8B-GGUF","downloads":10,"likes":1,"pipeline_tag":"text-generation","tags":["gguf"]}]""";

    public static string Sha256(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
    private static byte[] SeededBytes(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        lock (Seen)
        {
            Seen.Add(url);
            if (request.Headers.Range is { } range)
                Seen.Add("Range: " + range);
        }
        if (Status != HttpStatusCode.OK)
            return new HttpResponseMessage(Status) { Content = new StringContent("") };
        var path = request.RequestUri.AbsolutePath;
        if (request.RequestUri.Host == "cdn.test")
        {
            var data = Cdn[path[1..]];
            var from = (int)(request.Headers.Range?.Ranges.First().From ?? 0);
            var ok = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(new Slow(this, data[from..], from, data.Length / 2)) };
            if (from > 0)
                ok.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return ok;
        }
        if (path.Contains("/resolve/", StringComparison.Ordinal) && !path.EndsWith("/resolve/main/README.md", StringComparison.Ordinal))
        {
            if (path.StartsWith("/" + Locked + "/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            if (!MiniFiles.TryGetValue(name, out var file) && !ImageFiles.TryGetValue(name, out file))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new Uri("https://cdn.test/" + Sha256(file));
            moved.Headers.Add("X-Linked-Etag", $"\"{Sha256(file)}\"");
            return moved;
        }
        if (path.StartsWith("/api/models/", StringComparison.Ordinal) || path.EndsWith("/resolve/main/README.md", StringComparison.Ordinal))
        {
            if (Hold is { } hold && path == "/api/models/" + Qwen)
                await hold.Task;
            var body = path switch
            {
                "/api/models/" + Qwen => QwenBlobs,
                "/api/models/" + Tiny => TinyBlobs,
                "/api/models/" + PageTwo => NoGgufBlobs,
                "/api/models/" + Mini => MiniBlobs,
                "/api/models/" + Locked => LockedBlobs,
                "/" + Qwen + "/resolve/main/README.md" => QwenReadme,
                "/api/models/" + Moss when Images => MossBlobs,
                "/api/models/" + Flux when Images => FluxBlobs,
                "/api/models/unsloth/Qwen3.5-9B-GGUF/tree/main" when Images => EncoderTree,
                _ => null,
            };
            return new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "") };
        }
        var second = url == NextUrl;
        var listing = Downloads ? Models[..^1] + DownloadRows : Models;
        if (BrandRows)
            listing = listing[..^1] + BrandRowsJson;
        if (Images)
            listing = listing[..^1] + ImageRows;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(second ? SecondPage : listing) };
        if (Paged && !second)
            response.Headers.TryAddWithoutValidation("Link", $"<{NextUrl}>; rel=\"next\"");
        return response;
    }

    // 64 KB per 20 ms read (so the meter measures a speed); past half the file it waits for an open Gate.
    private sealed class Slow(HubFakeHandler hub, byte[] rest, long start, long half) : MemoryStream(rest, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(20, cancellationToken);
            if (hub.Gate is { } gate && start + Position >= half)
            {
                hub.AtGate.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            }
            return Read(buffer.Span[..Math.Min(buffer.Length, 1 << 16)]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
