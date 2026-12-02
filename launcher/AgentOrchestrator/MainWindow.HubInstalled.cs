using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Fit = AgentOrchestrator.HubLogic.Fit;

namespace AgentOrchestrator;

// The Model Hub's Installed view (the Browse | Installed switch): every model on this PC in the Models folders, the hub's
// Save to, the Images page's folder, the image models folder and the Hugging Face cache. Chat GGUFs as the model picker
// finds them (a split model is one row, its parts summed); image models (ImageGen.ScanFolder) with their parts. A name
// filter, an All/Chat/Image filter, each folder's total and the grand total.
public partial class MainWindow
{
    // Role: Model, Text encoder, LoRA, VAE...; InUse: the Images page runs with this file; Shared: another installed image
    // model lists it too. A chat model's parts are its split files.
    internal sealed record HubInstalledPart(string Role, string Path, long Bytes, bool InUse, bool Shared);
    internal sealed record HubInstalledModel(string Name, bool Image, string Path, long Bytes, List<HubInstalledPart> Parts);
    internal sealed record HubInstalledScan(List<HubInstalledModel> Models, List<(string Folder, long Bytes)> Folders, long Total);

    private Task<HubInstalledScan> _hubInstalled = Task.FromResult(new HubInstalledScan([], [], 0));
    private bool _hubShowInstalled;
    private string _hubInstalledKind = "All";
    private readonly HashSet<string> _hubExpanded = new(StringComparer.OrdinalIgnoreCase);
    private UIElement[] _hubBrowseOnly = [];
    private FrameworkElement _hubInstalledHost = new Border();
    private TextBox _hubInstalledFilter = new();
    private StackPanel _hubInstalledRows = new(), _hubInstalledTotals = new(), _hubInstalledKinds = new();
    private Button _hubModeBrowse = new(), _hubModeInstalled = new();

    private static readonly Regex HubSplitPart = new(@"-\d{5}-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);

    // The installed models under these folders and the cache. An image model's parts: for each of its recipe's files, those
    // ImageGen.Choices finds in the model's own folder, the file of that name there (a tokenizer.json is not a scanned kind)
    // and what Paths picks over the Images page's files (imageFolders, as ImageGen.ScanImages sees them). In use: the parts of
    // the Images page's model as it runs (its picks, its Turbo switch). Every chat GGUF stays a chat row, even one an image
    // model uses as its encoder (that part is "shared"); only an image model's own file is not a chat row.
    internal static HubInstalledScan HubScanInstalled(string[] folders, string[] imageFolders, string hubCache, string modelsRoot, ImageSettings images,
        IReadOnlyDictionary<string, Dictionary<string, string>> picks, ISet<string> loraOff)
    {
        // a cache snapshot's file may be a link to its blob
        static long Size(string p) { try { var f = new FileInfo(p); return (f.ResolveLinkTarget(true) as FileInfo ?? f).Length; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; } }
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static string Full(string p) => Path.GetFullPath(p).TrimEnd('\\');
        var roots = folders.Append(hubCache).Where(f => f.Length > 0 && Directory.Exists(f)).Select(Full).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var (found, files) = ImageGen.ScanFolder(roots);
        var imgFiles = ImageGen.ScanImages(modelsRoot, imageFolders).Files;
        var local = found.FirstOrDefault(m => images.LocalModel.Length > 0 && Same(m.Path, images.LocalModel));
        var running = local?.Recipe ?? ImageGen.Recipe(images.RecipeId);
        var inUse = ImageGen.Paths(running.Turbo(!loraOff.Contains(running.Id)), local?.Path ?? "", imgFiles, modelsRoot, picks.GetValueOrDefault(running.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var models = new List<HubInstalledModel>();
        foreach (var g in LauncherLogic.FindLocalGgufs(LauncherLogic.JoinModelFolders(roots.Where(r => !Same(r, Full(hubCache)))), hubCache).DistinctBy(g => g.File, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(g.File);
            if (ImageGen.FamilyOf(name) is not null)
                continue;
            List<string> split = HubSplitPart.IsMatch(name) ? [.. Directory.EnumerateFiles(Path.GetDirectoryName(g.File)!, HubSplitPart.Replace(name, "-*-of-$1.gguf")).Order()] : [g.File];
            models.Add(new(HubSplitPart.Replace(name, ".gguf")[..^5], false, g.File, split.Sum(Size), [.. split.Select(p => new HubInstalledPart("Part", p, Size(p), false, false))]));
        }
        var chatFiles = models.SelectMany(m => m.Parts).Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var imageParts = found.Select(m =>
        {
            var paths = ImageGen.Paths(m.Recipe, m.Path, imgFiles, modelsRoot, picks.GetValueOrDefault(m.Recipe.Id));
            var own = Path.GetDirectoryName(m.Path)!;
            List<(string Role, string Path)> list = [("Model", m.Path)];
            for (var i = 1; i < m.Recipe.Files.Length; i++)
            {
                var f = m.Recipe.Files[i];
                var mine = ImageGen.Choices(f, m.Path, files).Where(p => Same(Path.GetDirectoryName(p)!, own)).Concat([Path.Combine(own, Path.GetFileName(f.Path)), paths[i]]);
                list.AddRange(mine.Where(File.Exists).Select(p => (HubPartRole(f), p)));
            }
            return (Model: m, Parts: list.DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList());
        }).ToList();
        models.AddRange(imageParts.Select(x => new HubInstalledModel(Path.GetFileNameWithoutExtension(x.Model.Path), true, x.Model.Path, Size(x.Model.Path),
            [.. x.Parts.Select(p => new HubInstalledPart(p.Role, p.Path, Size(p.Path), inUse.Contains(p.Path),
                p.Role != "Model" && (chatFiles.Contains(p.Path) || imageParts.Any(o => o.Model != x.Model && o.Parts.Any(q => Same(q.Path, p.Path))))))])));
        models = [.. models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

        // a file under two folders (one inside the other) counts in both folders' totals, once in the grand total
        var all = models.SelectMany(m => m.Parts).DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var perFolder = roots.Select(r => (Folder: r, Bytes: all.Where(p => p.Path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)).Sum(p => p.Bytes))).Where(f => f.Bytes > 0).ToList();
        return new(models, perFolder, all.Sum(p => p.Bytes));
    }

    // "Browse | Installed · N" above the search row.
    private FrameworkElement HubModeSwitch()
    {
        Button Segment(string tag, string text, bool installed)
        {
            var b = new Button { Tag = tag, Content = text, Style = (Style)FindResource("GhostButton"), Height = 28, Padding = new Thickness(14, 0, 14, 0), FontSize = 12.5 };
            b.Click += (_, _) => HubMode(installed);
            return b;
        }
        (_hubModeBrowse, _hubModeInstalled) = (Segment("HubModeBrowse", Loc.T("hub.mode.browse"), false), Segment("HubModeInstalled", Loc.T("hub.mode.installed"), true));
        var segments = new Border
        {
            Padding = new Thickness(3), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _hubModeBrowse, _hubModeInstalled } },
        };
        segments.SetResourceReference(Border.BackgroundProperty, "Card");
        segments.SetResourceReference(Border.BorderBrushProperty, "ControlBorder");
        return segments;
    }

    private static void HubSegmentOn(Button b, bool on)
    {
        b.SetResourceReference(BackgroundProperty, on ? "Hover" : "Card");
        b.SetResourceReference(ForegroundProperty, on ? "TextPrimary" : "Muted");
    }

    // Browse (search, results, detail) or Installed (rescanned each time it is shown).
    private void HubMode(bool installed)
    {
        _hubShowInstalled = installed;
        HubSegmentOn(_hubModeBrowse, !installed);
        HubSegmentOn(_hubModeInstalled, installed);
        foreach (var e in _hubBrowseOnly)
            e.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        _hubInstalledHost.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        if (installed)
            HubRescanInstalled();
    }

    // The folders the Installed view lists (with the cache) and, less the cache (HubDeleteRoots), the only ones a delete may touch.
    private string[] HubModelFolders() => [.. LauncherLogic.ModelFolders(_settings.ModelsFolder), _settings.HubDownloadFolder, ImageModelsFolder, ImageGen.ModelsRoot];

    // The Hugging Face cache is read-only here (the engine's downloads, linked blobs): the cache itself or a path inside it.
    internal static bool HubInCache(string path, string cache)
    {
        static string Full(string p) => Path.GetFullPath(p).TrimEnd('\\');
        if (path.Length == 0 || cache.Length == 0)
            return false;
        var (f, c) = (Full(path), Full(cache));
        return string.Equals(f, c, StringComparison.OrdinalIgnoreCase) || f.StartsWith(c + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // Where a delete may touch: the model folders less any that is (or is inside) the cache; ImageModelsFolder unset is the cache.
    internal static string[] HubDeleteRoots(IEnumerable<string> folders, string cache) => [.. folders.Where(f => f.Length > 0 && !HubInCache(f, cache))];

    // Scans off the UI thread; the switch's count and the list follow.
    private void HubRescanInstalled()
    {
        var (folders, imageFolders) = (HubModelFolders(), new[] { ImageModelsFolder, _settings.HubDownloadFolder });
        var (cache, images, picks, off) = (LauncherLogic.HubCache(), _settings.ImageGen, new Dictionary<string, Dictionary<string, string>>(_settings.ImageParts), _settings.ImageLoraOff.ToHashSet());
        _hubInstalled = Task.Run(() =>
        {
            try { return HubScanInstalled(folders, imageFolders, cache, ImageGen.ModelsRoot, images, picks, off); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new HubInstalledScan([], [], 0); }
        });
        _hubInstalled.ContinueWith(t =>
        {
            _hubModeInstalled.Content = Loc.T("hub.mode.installed_count", t.Result.Models.Count);
            HubShowInstalled();
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static string HubInstalledKindLabel(string kind) => kind switch
    {
        "Chat" => Loc.T("hub.installed.kind.chat"),
        "Image" => Loc.T("hub.installed.kind.image"),
        _ => Loc.T("hub.installed.kind.all"),
    };

    private static string HubPartRoleLabel(string role) => role switch
    {
        "Model" => Loc.T("hub.part.model"),
        "Part" => Loc.T("hub.part.part"),
        "Text encoder" => Loc.T("hub.part.encoder"),
        "LoRA" => Loc.T("hub.part.lora"),
        "VAE" => Loc.T("hub.part.vae"),
        "Preview decoder" => Loc.T("hub.part.taesd"),
        "Tokenizer" => Loc.T("hub.part.tokenizer"),
        _ => role,
    };

    // The Installed view: the filter box and kind buttons over a card with the rows and the folders' totals.
    private FrameworkElement BuildHubInstalled()
    {
        _hubInstalledFilter = new TextBox { Tag = "HubInstalledFilter", Height = 34, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var hint = RemoteMuted(Loc.T("hub.installed.filter_hint"));
        (hint.IsHitTestVisible, hint.VerticalAlignment, hint.Margin) = (false, VerticalAlignment.Center, new Thickness(27, 0, 0, 0));
        _hubInstalledFilter.TextChanged += (_, _) =>
        {
            hint.Visibility = _hubInstalledFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            HubShowInstalled();
        };
        _hubInstalledKinds = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var kind in new[] { "All", "Chat", "Image" })
        {
            var b = new Button { Tag = "HubInstalledKind:" + kind, Content = HubInstalledKindLabel(kind), Style = (Style)FindResource("GhostButton"), Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(10, 0, 0, 0) };
            b.Click += (_, _) =>
            {
                _hubInstalledKind = kind;
                HubShowInstalled();
            };
            _hubInstalledKinds.Children.Add(b);
        }
        DockPanel.SetDock(_hubInstalledKinds, Dock.Right);
        var filters = new DockPanel { Children = { _hubInstalledKinds, new Grid { Children = { _hubInstalledFilter, hint } } } };
        DockPanel.SetDock(filters, Dock.Top);
        _hubInstalledRows = new StackPanel { Tag = "HubInstalledRows" };
        _hubInstalledTotals = new StackPanel { Tag = "HubInstalledTotals" };
        var totals = new Border { Child = _hubInstalledTotals, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(0, 8, 0, 0) };
        totals.SetResourceReference(Border.BorderBrushProperty, "ControlBorder");
        var scroll = new ScrollViewer { Content = new StackPanel { Children = { _hubInstalledRows, totals } }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var card = HubCard(scroll, new Thickness(14));
        card.Margin = new Thickness(0, 16, 0, 0);
        return new DockPanel { Tag = "HubInstalledHost", Margin = new Thickness(0, 16, 0, 0), Visibility = Visibility.Collapsed, Children = { filters, card } };
    }

    private void HubShowInstalled()
    {
        if (!_hubInstalled.IsCompletedSuccessfully)
            return;
        var scan = _hubInstalled.Result;
        foreach (var b in _hubInstalledKinds.Children.OfType<Button>())
            HubSegmentOn(b, b.Tag as string == "HubInstalledKind:" + _hubInstalledKind);
        var q = _hubInstalledFilter.Text.Trim();
        var shown = scan.Models.Where(m => _hubInstalledKind switch { "Chat" => !m.Image, "Image" => m.Image, _ => true } &&
            (q.Length == 0 || m.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        _hubInstalledRows.Children.Clear();
        if (scan.Models.Count == 0)
            _hubInstalledRows.Children.Add(HubNote(Loc.T("hub.installed.empty"), "HubInstalledEmpty"));
        else if (shown.Count == 0)
            _hubInstalledRows.Children.Add(HubNote(Loc.T("hub.installed.no_match"), "HubInstalledNoMatch"));
        foreach (var m in shown)
            _hubInstalledRows.Children.Add(HubInstalledRow(m));
        _hubInstalledTotals.Children.Clear();
        DockPanel Line(string tag, string label, string tip, long bytes, bool total)
        {
            var size = RemoteMuted(HubLogic.FormatSize(bytes));
            size.Tag = tag + "Size";
            DockPanel.SetDock(size, Dock.Right);
            var name = RemoteMuted(label);
            (name.ToolTip, name.TextTrimming) = (tip, TextTrimming.CharacterEllipsis);
            if (total)
                foreach (var t in new[] { size, name })
                {
                    t.FontWeight = FontWeights.SemiBold;
                    t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                }
            (size.Margin, size.VerticalAlignment, name.VerticalAlignment) = (new Thickness(16, 0, 0, 0), VerticalAlignment.Center, VerticalAlignment.Center);
            return new DockPanel { Tag = tag, MinHeight = 24, Margin = new Thickness(12, 1, 12, 1), Children = { size, name } };
        }
        if (scan.Models.Count > 0)
        {
            foreach (var (folder, bytes) in scan.Folders)
                _hubInstalledTotals.Children.Add(Line("HubInstalledFolder:" + folder, HubShortPath(folder), folder, bytes, false));
            _hubInstalledTotals.Children.Add(Line("HubInstalledTotal", Loc.T("hub.installed.total"), Loc.T("hub.installed.total_tip"), scan.Total, true));
        }
    }

    // A bordered row: name, kind, folder and size; an image model's row opens to its parts.
    private Border HubInstalledRow(HubInstalledModel m)
    {
        var size = HubSizeLabel(m.Bytes);
        (size.Tag, size.VerticalAlignment, size.Margin) = ("HubInstalledSize", VerticalAlignment.Center, new Thickness(10, 0, 0, 0));
        DockPanel.SetDock(size, Dock.Right);
        var name = new TextBlock { Text = m.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = m.Path };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var kind = HubPill(m.Image ? Loc.T("hub.installed.kind.image") : Loc.T("hub.installed.kind.chat"), tag: m.Image ? "Image" : "Chat");
        (kind.Margin, kind.VerticalAlignment) = (new Thickness(10, 0, 0, 0), VerticalAlignment.Center);
        var where = RemoteMuted(HubShortPath(Path.GetDirectoryName(m.Path)!));
        (where.Margin, where.VerticalAlignment, where.ToolTip, where.TextTrimming) = (new Thickness(10, 0, 0, 0), VerticalAlignment.Center, m.Path, TextTrimming.CharacterEllipsis);
        var badge = HubBadge(m.Name, m.Name);
        (badge.Margin, badge.VerticalAlignment) = (new Thickness(0, 0, 10, 0), VerticalAlignment.Center);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Children = { badge, name, kind, where } };
        var body = new StackPanel();
        var row = new Border { Tag = "HubInstalled:" + m.Path, Child = body, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6) };
        row.SetResourceReference(Border.BorderBrushProperty, "ControlBorder");
        FrameworkElement trash = HubInCache(m.Path, LauncherLogic.HubCache()) ? HubCachedNote() : HubTrash("HubInstalledTrash", Loc.T("hub.installed.delete_model_tip"), () => HubDelete(m, null));
        if (!m.Image)
        {
            body.Children.Add(new DockPanel { Children = { trash, size, line } });
            return row;
        }
        var open = _hubExpanded.Contains(m.Path);
        var chevron = new TextBlock { Text = open ? "" : "", FontFamily = HubIconFont, FontSize = 10, Width = 18, VerticalAlignment = VerticalAlignment.Center };
        chevron.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        line.Children.Insert(0, chevron);
        var parts = new StackPanel { Tag = "HubInstalledParts", Margin = new Thickness(18, 6, 0, 0), Visibility = open ? Visibility.Visible : Visibility.Collapsed };
        foreach (var p in m.Parts)
            parts.Children.Add(HubInstalledPartRow(m, p));
        var head = new Button
        {
            Tag = "HubInstalledExpand", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = Loc.T("hub.installed.show_parts_tip"),
            Content = new DockPanel { Children = { size, line } },
        };
        head.Click += (_, _) =>
        {
            open = !_hubExpanded.Remove(m.Path) && _hubExpanded.Add(m.Path);
            parts.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = open ? "" : "";
        };
        body.Children.Add(new DockPanel { Children = { trash, head } }); // beside the head, not in it: its click would open the row
        body.Children.Add(parts);
        return row;
    }

    // A part: its role, file name, "in use" and "shared", its size and, on an encoder or LoRA, a trash button (that part alone).
    private DockPanel HubInstalledPartRow(HubInstalledModel m, HubInstalledPart p)
    {
        UIElement trash = p.Role is "Text encoder" or "LoRA" && !HubInCache(p.Path, LauncherLogic.HubCache()) ? HubTrash("HubInstalledTrash:" + Path.GetFileName(p.Path), Loc.T("hub.installed.delete_file_tip"), () => HubDelete(m, p)) : new Border { Width = 34 };
        DockPanel.SetDock(trash, Dock.Right);
        var size = HubSizeLabel(p.Bytes);
        (size.Tag, size.VerticalAlignment, size.Margin) = ("HubInstalledPartSize", VerticalAlignment.Center, new Thickness(10, 0, 0, 0));
        DockPanel.SetDock(size, Dock.Right);
        var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (p.InUse)
            marks.Children.Add(HubPill(Loc.T("hub.installed.in_use"), new SolidColorBrush(HubFitColor(Fit.Fits)!.Value), tag: "in use"));
        if (p.Shared)
            marks.Children.Add(HubPill(Loc.T("hub.installed.shared"), tag: "shared"));
        foreach (Border pill in marks.Children)
            pill.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(marks, Dock.Right);
        var role = RemoteMuted(HubPartRoleLabel(p.Role));
        (role.Width, role.VerticalAlignment) = (110, VerticalAlignment.Center);
        DockPanel.SetDock(role, Dock.Left);
        var file = new TextBlock { Text = Path.GetFileName(p.Path), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = p.Path };
        file.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return new DockPanel { Tag = "HubInstalledPart:" + Path.GetFileName(p.Path), Margin = new Thickness(0, 3, 0, 3), Children = { trash, size, marks, role, file } };
    }

    private TextBlock HubCachedNote()
    {
        var note = RemoteMuted(Loc.T("hub.installed.in_cache"));
        (note.Tag, note.VerticalAlignment, note.Margin, note.ToolTip) = ("HubInstalledCached", VerticalAlignment.Center, new Thickness(10, 0, 0, 0), Loc.T("hub.installed.in_cache_tip"));
        DockPanel.SetDock(note, Dock.Right);
        return note;
    }

    private Button HubTrash(string tag, string tip, Action click)
    {
        var b = new Button { Tag = tag, Content = "", FontFamily = HubIconFont, FontSize = 12, Style = (Style)FindResource("GhostButton"), Width = 28, Height = 26, Padding = new Thickness(0),
            Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
        b.Click += (_, _) => click();
        DockPanel.SetDock(b, Dock.Right);
        return b;
    }

    // ---- deleting (the trash buttons here, Browse's Delete…)

    internal Action<DialogShell>? _hubDeleteTest; // --ui-smoke: gets the popup instead of showing it
    // --ui-smoke: its own stand-in, so the real Recycle Bin is never touched
    internal Action<string, ushort> _hubRecycle = HubRecycle;

    // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING: no "move to the Recycle Bin?" per file, but Windows still asks
    // before a file is deleted for good (too big for the bin, or a drive without one). No FOF_SILENT: its progress may show.
    internal const ushort HubRecycleFlags = 0x40 | 0x10 | 0x4000;

    // One file to the Recycle Bin. Declined (the permanent-delete question answered No) → OperationCanceledException, the file stays.
    private static void HubRecycle(string path, ushort flags)
    {
        // owned by AO's window, so Windows' permanent-delete question opens in front of it, not behind
        var op = new ShFileOpStruct { hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle, wFunc = 3 /* FO_DELETE */, pFrom = path + "\0\0", fFlags = flags };
        var result = SHFileOperation(ref op);
        if (op.fAnyOperationsAborted || result == 1223 /* ERROR_CANCELLED */)
            throw new OperationCanceledException();
        if (result != 0)
            throw new IOException(Loc.T("hub.recycle_refused", path, $"0x{result:X}"));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom; // double-null-terminated
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct op);

    // The first file not inside one of the folders (full paths, any case, links in their folder chains followed), or null.
    internal static string? HubOutside(IEnumerable<string> files, IEnumerable<string> folders)
    {
        var roots = folders.Where(f => f.Length > 0).Select(f => HubReal(f, false)).OfType<string>().Select(r => r + "\\").ToList();
        return files.FirstOrDefault(f => HubReal(f, true) is not { } real || !roots.Any(r => real.StartsWith(r, StringComparison.OrdinalIgnoreCase) && real.Length > r.Length));
    }

    // The full path with each directory junction or symlink in its folder chain followed, top-down and into link targets (8 deep
    // at most); null if it can't be resolved. A file itself isn't followed: recycling a file symlink removes only the link.
    private static string? HubReal(string path, bool isFile)
    {
        static string? Dir(string dir, int depth)
        {
            var root = Path.GetPathRoot(dir)!;
            var at = root;
            foreach (var part in dir[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                at = Path.Combine(at, part);
                if (new DirectoryInfo(at).ResolveLinkTarget(returnFinalTarget: true) is not { } target)
                    continue;
                if (depth >= 8 || Dir(Path.GetFullPath(target.FullName).TrimEnd('\\'), depth + 1) is not { } real)
                    return null;
                at = real;
            }
            return at.TrimEnd('\\');
        }
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            return isFile ? Dir(Path.GetDirectoryName(full)!, 0) is { } d ? Path.Combine(d, Path.GetFileName(full)) : null : Dir(full, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // Each emptied folder under a root (the root itself stays), and its parents while they are empty too.
    private static void HubRemoveEmptyFolders(IEnumerable<string> files, IEnumerable<string> folders)
    {
        var roots = folders.Where(f => f.Length > 0).Select(f => Path.GetFullPath(f).TrimEnd('\\')).ToList();
        foreach (var dir in files.Select(f => Path.GetDirectoryName(Path.GetFullPath(f))).Distinct(StringComparer.OrdinalIgnoreCase))
            for (var d = dir; d is not null && !roots.Contains(d, StringComparer.OrdinalIgnoreCase) && roots.Any(r => d.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) &&
                Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any(); d = Path.GetDirectoryName(d))
                try { Directory.Delete(d); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
    }

    // "Delete <model>?" (or "Delete from <model>?" for one part): a box per file with its size; the ticked ones go to the Recycle
    // Bin. A file another installed model uses starts unticked ("Also used by"); for a part only it is ticked. A server a ticked
    // file is loaded in (sd-server, llama-server) is stopped first. Nothing outside the model folders, nothing in the Hugging Face
    // cache (its boxes are off).
    private void HubDelete(HubInstalledModel m, HubInstalledPart? only)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var others = _hubInstalled.IsCompletedSuccessfully ? _hubInstalled.Result.Models.Where(o => !Same(o.Path, m.Path)).ToList() : [];
        // the servers a ticked file is loaded in
        bool Image(IEnumerable<string> files) => _sdServer is { HasExited: false } && files.Any(f => _sdContext.Contains(f, StringComparer.OrdinalIgnoreCase));
        bool Chat(IEnumerable<string> files) => files.Any(f => LauncherLogic.ServesModel(_llamaStateFile, f));
        var cache = LauncherLogic.HubCache();
        var boxes = new List<(CheckBox Box, HubInstalledPart Part)>();
        var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var p in m.Parts)
        {
            var usedBy = string.Join(", ", others.Where(o => o.Parts.Any(q => Same(q.Path, p.Path))).Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase));
            var cached = HubInCache(p.Path, cache);
            var file = new TextBlock { Text = Path.GetFileName(p.Path), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
            file.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            var what = RemoteMuted(HubPartRoleLabel(p.Role) + (usedBy.Length == 0 ? "" : "  ·  " + Loc.T("hub.delete.also_used", usedBy)) + (cached ? "  ·  " + Loc.T("hub.installed.in_cache") : ""));
            what.Tag = "HubDeleteNote:" + Path.GetFileName(p.Path);
            var box = new CheckBox { Tag = "HubDeleteFile:" + Path.GetFileName(p.Path), IsChecked = !cached && (only is null ? usedBy.Length == 0 : Same(p.Path, only.Path)), IsEnabled = !cached, ToolTip = p.Path,
                VerticalContentAlignment = VerticalAlignment.Center, Content = new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { file, what } } };
            var size = HubSizeLabel(p.Bytes);
            (size.VerticalAlignment, size.Margin) = (VerticalAlignment.Center, new Thickness(16, 0, 0, 0));
            DockPanel.SetDock(size, Dock.Right);
            list.Children.Add(new DockPanel { Margin = new Thickness(0, 4, 0, 4), Children = { size, box } });
            boxes.Add((box, p));
        }
        var panel = new StackPanel { Width = 520, Children = { new TextBlock { Text = Loc.T("hub.delete.intro"), TextWrapping = TextWrapping.Wrap } } };
        var loaded = new TextBlock { Tag = "HubDeleteLoaded", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Foreground = new SolidColorBrush(HubFitColor(Fit.Marginal)!.Value) };
        panel.Children.Add(loaded);
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var error = new TextBlock { Tag = "HubDeleteError", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(HubFitColor(Fit.Oom)!.Value) };
        panel.Children.Add(error);
        var bin = RemoteMuted(Loc.T("hub.delete.bin_note"));
        (bin.Margin, bin.TextWrapping) = (new Thickness(0, 10, 0, 0), TextWrapping.Wrap);
        panel.Children.Add(bin);
        // no danger style exists: the hub's red, as Restart project uses the error colour
        var delete = new Button { Tag = "HubDeleteConfirm", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), Foreground = new SolidColorBrush(HubFitColor(Fit.Oom)!.Value) };
        var cancel = new Button { Content = Loc.T("common.cancel"), Tag = "HubDeleteCancel", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), IsDefault = true, IsCancel = true };
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Children = { delete, cancel } });
        void Count()
        {
            var ticked = boxes.Where(b => b.Box.IsChecked == true).ToList();
            delete.Content = Loc.T(ticked.Count == 1 ? "hub.delete.confirm_one" : "hub.delete.confirm_many", ticked.Count, HubLogic.FormatSize(ticked.Sum(b => b.Part.Bytes)));
            delete.IsEnabled = ticked.Count > 0;
            var files = ticked.Select(b => b.Part.Path).ToList();
            var servers = string.Join($" {Loc.T("hub.delete.server_and")} ", new[] { Image(files) ? Loc.T("hub.delete.server_sd") : null, Chat(files) ? "llama-server" : null }.OfType<string>());
            (loaded.Text, loaded.Visibility) = (servers.Length == 0 ? "" : Loc.T("hub.delete.loaded_in", servers), servers.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        }
        foreach (var (box, _) in boxes)
            box.Click += (_, _) => Count();
        Count();
        var dialog = new DialogShell(this, only is null ? Loc.T("hub.delete.title", m.Name) : Loc.T("hub.delete.title_from", m.Name), panel) { ShowActivated = !_dialogsQuiet };
        cancel.Click += (_, _) => dialog.Close();
        delete.Click += (_, _) =>
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Part.Path).ToList();
            var roots = HubDeleteRoots(HubModelFolders(), cache);
            if (HubOutside(chosen, roots) is { } outside)
            {
                (error.Text, error.Visibility) = (Loc.T("hub.delete.outside", outside), Visibility.Visible);
                return;
            }
            if (Image(chosen))
                StopImageServer();
            if (Chat(chosen))
                StopLocalServer();
            var failed = new List<string>(); // one that fails or is declined stays; the rest still go
            foreach (var path in chosen)
                try { _hubRecycle(path, HubRecycleFlags); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { failed.Add(Path.GetFileName(path)); }
            HubRemoveEmptyFolders(chosen, roots);
            dialog.Close();
            Toast(failed.Count == 0 ? Loc.T(chosen.Count == 1 ? "hub.delete.done_one" : "hub.delete.done_many", chosen.Count, m.Name) : Loc.T("hub.delete.failed", string.Join(", ", failed)), failed.Count == 0 ? null : "#F7C873");
            ScanImageFolder();
            _localModelsVersion++; // the model picker's rescan
            HubRescanInstalled();
            if (!_hubShowInstalled)
                HubShowVariant();
        };
        if (_hubDeleteTest is { } test)
            test(dialog);
        else
            dialog.ShowDialog();
    }

    // Browse: the selected model as the Installed view sees it (a fresh scan), then the dialog.
    private async void HubDeleteFromBrowse(string file)
    {
        HubRescanInstalled();
        var scan = await _hubInstalled;
        if (scan.Models.FirstOrDefault(m => m.Parts.Any(p => string.Equals(p.Path, file, StringComparison.OrdinalIgnoreCase))) is { } model)
            HubDelete(model, null);
        else
            Toast(Loc.T("hub.delete.not_found"), "#F7C873");
    }
}
