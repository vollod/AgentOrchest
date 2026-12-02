using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace AgentOrchestrator;

// --screenshots <folder>: the README's pictures. The caller seeds the data folder (AGENT_ORCHESTRATOR_DATA) with a chat
// and a Code conversation; they are rendered off-screen in several looks, as --ui-smoke's snapshots are.
public partial class MainWindow
{
    // Saves a picture of target (rendered without a screen) as a PNG.
    internal static void SavePicture(FrameworkElement target, string path) => SavePicture(Picture(target, target), path);

    // At the monitor's DPI, or at 96 DPI (one pixel per DIP: --screenshots' 1920x1080 window is 1920x1080 px whatever the scaling).
    private static RenderTargetBitmap Picture(Visual visual, FrameworkElement size, bool at96 = false)
    {
        var dpi = at96 ? new DpiScale(1, 1) : VisualTreeHelper.GetDpi(size);
        var bitmap = new RenderTargetBitmap((int)Math.Round(size.ActualWidth * dpi.DpiScaleX), (int)Math.Round(size.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static void SavePicture(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        encoder.Save(file);
    }

    // A project run part-way through, as the events of a Start project run draw it: the Lead works an item, the Reviewer
    // checks it, and a rule marks each switch from one model to the other.
    private async Task RunPictureAsync(Func<Task> settle)
    {
        foreach (var json in new[]
        {
            """{"e":"model","role":"planner","id":"Qwen3.5-4B Q4_K_M"}""",
            """{"e":"message","role":"planner","text":"Item 2 of 4: the forecast fetch. The page skeleton is in place, so I'll add `weather.js` and call it from `index.html`.","final":false}""",
            """{"e":"tool","role":"planner","name":"write_file","args":"{\"path\":\"weather.js\"}","result":"Wrote weather.js (38 lines)"}""",
            """{"e":"tool","role":"planner","name":"run_checks","args":"{}","result":"fetch test: passed (4 of 4)"}""",
            """{"e":"message","role":"planner","text":"weather.js fetches the forecast, caches it for ten minutes and the fetch test passes. Item 2 is ready for review.","final":false}""",
            """{"e":"model","role":"reviewer","id":"Qwen3.5-4B Q4_K_M"}""",
            """{"e":"message","role":"reviewer","text":"PASS. The fetch is cached, errors fall back to the last forecast, and nothing outside weather.js changed.","final":false}""",
            """{"e":"model","role":"planner","id":"Qwen3.5-4B Q4_K_M"}""",
            """{"e":"message","role":"planner","text":"Item 2 is recorded in STATE.md. Item 3 of 4: the today card.","final":false}""",
        })
            _lines.Enqueue(LauncherLogic.EventPrefix + json);
        DrainLines();
        await settle();
    }

    internal async Task RunScreenshotsAsync(string folder)
    {
        _settingsShow = window => { window.ShowActivated = false; window.Show(); };
        _dialogsQuiet = true;
        // Paths a picture may show stay neutral: the Hugging Face cache (Model Hub's folder chip, the Images page's models line).
        Environment.SetEnvironmentVariable("HF_HUB_CACHE", @"C:\Models\huggingface\hub");
        // and the sidebar's profile row: a sample name, never the Windows user name it falls back to (memory only, never saved).
        _settings.ProfileName = "Sam";
        RefreshProfile();
        static Task Settle() => Task.Delay(800);
        var view = _store.View();
        var entries = view.Ungrouped.Concat(view.Groups.SelectMany(g => g.Items)).ToList();
        var chat = entries.FirstOrDefault(e => e.Kind == "chat");
        var code = entries.FirstOrDefault(e => e.Kind != "chat");
        void Look(string theme, string accent)
        {
            _settings.Theme = theme;
            _settings.ThemeAccents[theme] = accent;
            ApplyTheme();
        }
        void Snap(string name) => SavePicture(Picture(this, this, at96: true), Path.Combine(folder, name + ".png"));
        // A dialog as it shows on screen: centred over the window's picture.
        void SnapDialog(string name, Window dialog)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(Picture(this, this, at96: true), new Rect(0, 0, ActualWidth, ActualHeight));
                dc.DrawImage(Picture(dialog, dialog, at96: true), new Rect((ActualWidth - dialog.ActualWidth) / 2, (ActualHeight - dialog.ActualHeight) / 2, dialog.ActualWidth, dialog.ActualHeight));
            }
            SavePicture(Picture(visual, this, at96: true), Path.Combine(folder, name + ".png"));
        }
        // The browser's page is a WebView2 window, which a WPF picture leaves blank: its own capture is drawn over that spot.
        async Task SnapBrowser(string name)
        {
            if (_web?.CoreWebView2 is not { } core)
                return;
            using var shot = new MemoryStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, shot);
            shot.Position = 0;
            var page = BitmapFrame.Create(shot, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var window = Picture(this, this, at96: true);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(window, new Rect(0, 0, ActualWidth, ActualHeight));
                dc.DrawImage(page, new Rect(_web.TranslatePoint(new Point(), this), new Size(_web.ActualWidth, _web.ActualHeight)));
            }
            SavePicture(Picture(visual, this, at96: true), Path.Combine(folder, name + ".png"));
        }

        await Settle();
        // Graphite with its light-gray accent (the app's default look) comes first: chat-Graphite is the README's opening picture.
        foreach (var (theme, accent) in new[] { ("Graphite", "Silver"), ("ParchmentDark", "Clay"), ("Parchment", "Clay"), ("Oled", "Purple"), ("Glass", "LightBlue"), ("Gold", "Gold") })
        {
            Look(theme, accent);
            if (chat is not null)
            {
                OpenChatConversation(chat.Id);
                ShowView(chat: true);
                await Settle();
                ChatScroll.ScrollToTop(); // from the first message, headings and all
                await Settle();
                Snap("chat-" + theme);
            }
        }
        Look("Graphite", "Silver");
        if (code is not null)
        {
            ShowView();
            OpenCodeConversation(code.Id);
            await Settle();
            Snap("code");
            await RunPictureAsync(Settle);
            Snap("project");
            OpenWorkerTab(CardFor("planner"));
            await Settle();
            Snap("workers");
            ShowView();
            OpenBrowser("https://github.com/ggml-org/llama.cpp");
            await Task.Delay(8000); // the page loads from the network
            await SnapBrowser("browser");
            CloseBrowser();
        }
        // Search over the Code view: a seeded word, All conversations.
        OpenSearch();
        SearchBox.Text = "dashboard";
        await Settle();
        await _searchRun;
        Snap("search");
        CloseSearch();
        // The call view over the chat, speaking: the visualizer fed made-up levels (no microphone, no model, no call).
        if (chat is not null)
        {
            OpenChatConversation(chat.Id);
            ShowView(chat: true);
            ShowCallState(CallState.Speaking);
            var random = new Random(7);
            for (var i = 0; i < 40; i++)
            {
                CallVisual.Feed(Enumerable.Range(0, 16).Select(b => (float)(0.25 + 0.6 * random.NextDouble() * Math.Exp(-b / 6.0))).ToArray(), true);
                await Task.Delay(50);
            }
            Snap("voice");
            ShowCallState(CallState.Idle);
            await Settle();
            ShowView();
        }
        // The Images page on the seeded pictures (<data>\images); each model's quant list as shipped, so nothing asks Hugging Face.
        foreach (var recipe in ImageGen.Recipes)
            _imgQuantLists.TryAdd(recipe.Id, [recipe.Files[0]]);
        OpenImages();
        await Settle();
        Snap("images");
        CloseImages();
        CloseTts();
        CloseSystemMonitor();
        // Model Hub on the canned /api/models replies, the first model's detail open.
        HubHttpHandlerFactory = () => new HubFakeHandler();
        (_hubHttp, HubVramGiBOverride, HubRamGiBOverride) = (null, 16, 64);
        _hubPageCache.Clear();
        OpenModelHub();
        await _hubTask;
        await Settle();
        if (HubRows().FirstOrDefault() is { } first)
        {
            SmokeClick(first);
            await _hubDetailTask;
        }
        await Settle();
        Snap("model-hub");
        CloseModelHub();
        // Memory & Knowledge on the seeded learning folder (<data>\learning), read by memory.py and knowledge.py: Memory on top, then scrolled to Knowledge.
        OpenMemoryKnowledge();
        for (var i = 0; i < 150 && !MemoryKnowledgeDrawn; i++)
            await Task.Delay(100);
        await Settle();
        Snap("memory");
        _knowledgePart!.BringIntoView();
        await Settle();
        Snap("knowledge");
        CloseLearning();
        OpenSkills();
        await Settle();
        Snap("skills");
        CloseSkills();
        // The Remote API page on the canned OpenRouter replies, a model chosen, two providers ticked, enough providers to scroll,
        // the table sorted by input price, Cheapest on and a max output price.
        _remoteHttp = new HttpClient(new RemoteApiFakeHandler { ExtraProviders = 6, PricedModels = true }); // max out 0.5 below hides two models and the Extras
        _settings.RemoteHelpShown = true; // memory only: no first-use popup over the picture
        OpenRemoteApi("reviewer", new LauncherLogic.RemoteRole("https://openrouter.ai/api/v1", "z-ai/glm-5.3-flash", "OPENROUTER_API_KEY", "", "relace/fp4, gmicloud/fp8", SortPrice: true, MaxOutput: "0.5"));
        await Task.WhenAll(_remoteModelsTask, _remoteProvidersTask);
        if (SmokeFind<Button>(RemoteApiView, b => b.Tag as string == "sort:3") is { } byInput)
            SmokeClick(byInput);
        await Settle();
        Snap("remote-api");
        ShowView();
        OpenSettings();
        await Settle();
        if (_settingsWindow is { } settings)
        {
            foreach (var tab in SettingsTabs.Children.OfType<RadioButton>().Where(t => t.Tag as string == "Appearance"))
                tab.IsChecked = true;
            await Settle();
            SnapDialog("settings-appearance", settings);
            settings.Close();
        }
    }
}
