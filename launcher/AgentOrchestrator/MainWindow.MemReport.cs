using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AgentOrchestrator;

// --mem-report <file>: the off-screen window opens each sidebar page, the browser and the terminal in turn, back to Chat, then
// waits 70 s (past the web panes' idle release, shortened to 60 s here); one line per step: this process's working set and private
// bytes, and the summed working set of its msedgewebview2 descendants, after a full collect. Then checks (the idle shortened to 1 s):
// an opened and closed browser leaves no WebView2 alive; its freed tabs come back on reopening (addresses, the shown one, the
// model's); the model and the phone see them while freed, and the model's read brings them back; a download in progress keeps
// the browser from being freed; the phone's screenshot brings them back without opening the PC's browser. Exit 1 when a check fails.
public partial class MainWindow
{
    internal async Task<bool> MemReport(string file)
    {
        WebIdle = TimeSpan.FromSeconds(60); // 5 min in use
        using var output = new StreamWriter(file) { AutoFlush = true };
        output.WriteLine($"{"step",-22}{"working MB",12}{"private MB",12}{"webview2 MB",13}{"webview2 n",11}");
        async Task Line(string step)
        {
            await Task.Delay(1500); // the page's own loads settle
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(500);
            using var self = Process.GetCurrentProcess();
            var web = WebViewProcesses();
            long webSet = 0;
            foreach (var p in web)
                using (p)
                    try { webSet += p.WorkingSet64; } catch (InvalidOperationException) { }
            output.WriteLine($"{step,-22}{self.WorkingSet64 / 1048576.0,12:F1}{self.PrivateMemorySize64 / 1048576.0,12:F1}{webSet / 1048576.0,13:F1}{web.Count,11}");
        }
        await Task.Delay(300);
        await Line("start");
        foreach (var page in new[] { "Model Hub", "Model Settings", "Remote API", "Images", "Text to Speech", "Skills", "Learning", "Memory & Knowledge" })
        {
            var row = SidebarList.Children.OfType<Button>().First(r => r.Tag as string == "+" + page);
            row.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Line(page);
        }
        OpenBrowser("about:blank", trusted: true);
        await Line("Browser");
        OpenTerminal();
        await Line("Terminal");
        ShowWorkerRail();
        ShowView(chat: true);
        await Line("back to Chat");
        await Task.Delay(TimeSpan.FromSeconds(70));
        await Line("70 s later");

        // The check: the browser opened and closed, its idle shortened: no WebView2 alive after it.
        var idle = WebIdle;
        WebIdle = TimeSpan.FromSeconds(1);
        OpenBrowser("about:blank", trusted: true);
        var made = _tabs.Select(t => new WeakReference(t.Web)).ToList();
        for (var i = 0; i < 100 && _tab?.Web.CoreWebView2 is null; i++)
            await Task.Delay(100);
        var started = _tab?.Web.CoreWebView2 is not null;
        ShowWorkerRail();
        await Task.Delay(3000);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var alive = made.Count(w => w.IsAlive) + BrowserHost.Children.Count;
        output.WriteLine($"browser idle check: started {started}, WebView2 alive {alive}");

        // (a) Freed tabs come back: a blank tab, A (shown) and B (the model's following), freed with the browser closed, then reopened:
        // A and B with their addresses, A shown and loaded, B the model's and not loaded until shown.
        const string pageA = "data:text/html,<title>MemA</title>mem-page-a", pageB = "data:text/html,<title>MemB</title>mem-page-b";
        _parkedTabs = null; // the check's own tab
        OpenBrowser(null, navigate: false);
        NewTab();
        OpenTab(pageA, trusted: true);
        var a = _tab!;
        OpenTab(pageB, trusted: true);
        var b = _tab!;
        _followTabs.Add(b);
        SelectTab(a);
        await Until(() => a.Loaded?.Task.IsCompleted == true && b.Loaded?.Task.IsCompleted == true);
        var (urlA, urlB) = (a.Url, b.Url);
        ShowWorkerRail();
        var released = await Until(() => _tabs.Count == 0, 5000);
        OpenBrowser(null, navigate: false);
        var back = string.Join(", ", _tabs.Select(t => t.Url));
        var restored = released && back == $"{urlA}, {urlB}" && _tabs.Count == 2 && _tab == _tabs[0] && _tabs[1].Web.Source is null &&
                       _followTabs.Count == 1 && _followTabs[0] == _tabs[1];
        await BrowserReady();
        restored &= _tab?.Web.CoreWebView2 is not null && _tab.Url == urlA;
        output.WriteLine($"restore check: freed {released}, tabs [{back}], shown {(_tab is null ? -1 : _tabs.IndexOf(_tab))}, " +
                         $"B waits {_tabs.Count > 1 && _tabs[1].Web.Source is null}, follow {_followTabs.Count} -> {(restored ? "ok" : "FAILED")}");

        // (b) Freed again with the browser closed: the phone's list and the model's tabs show them without loading them; the model's
        // read loads the shown one, and of tab 2 that one.
        ShowWorkerRail();
        released = await Until(() => _tabs.Count == 0, 5000);
        var phone = JsonSerializer.Serialize(WebBrowser().Item2);
        _phoneBrowserAt = long.MinValue / 2; // not the phone's browsing: (c) needs the release
        var (list, _) = await BrowserAnswerAsync("tabs", "", false, 0, "");
        var listedFreed = _tabs.Count == 0;
        var (readA, _) = await BrowserAnswerAsync("read", "", false, 0, "");
        var (readB, _) = await BrowserAnswerAsync("read", "", false, 2, "");
        var model = released && listedFreed && phone.Contains("MemA") && phone.Contains("MemB") && list.Contains($"1. MemA - {urlA} (shown)") &&
                    list.Contains($"2. MemB - {urlB}") && readA.Contains("mem-page-a") && readB.Contains("mem-page-b");
        output.WriteLine($"model check: freed {released}, listed while freed {listedFreed}, tabs [{list.Replace('\n', ' ')}], " +
                         $"read A {readA.Contains("mem-page-a")}, read 2 {readB.Contains("mem-page-b")}, phone {phone.Contains("MemA")} -> {(model ? "ok" : "FAILED")}");

        // (c) A download in progress (faked: the engine's count of them) keeps the closed browser alive; once it ends the browser is freed.
        var busy = _tabs.FirstOrDefault();
        if (busy is not null)
            busy.Downloads = 1;
        ShowWorkerRail();
        await Task.Delay(3000);
        var keptBusy = busy is not null && _tabs.Count > 0;
        if (busy is not null)
            busy.Downloads = 0;
        var freedAfter = await Until(() => _tabs.Count == 0, 5000);
        output.WriteLine($"busy check: kept while downloading {keptBusy}, freed after {freedAfter} -> {(keptBusy && freedAfter ? "ok" : "FAILED")}");

        // (d) The phone's screenshot (its 3 s poll) of the freed browser brings the tabs back behind the closed pane: the PC's browser
        // stays closed with BrowserOpen false, and once the phone stops browsing they are freed again.
        var (shot, _) = await WebBrowserShot();
        var backTabs = _tabs.Count;
        var headless = !BrowserShown && !_settings.BrowserOpen && backTabs == 2;
        _phoneBrowserAt = long.MinValue / 2;
        var freedAgain = await Until(() => _tabs.Count == 0, 5000);
        output.WriteLine($"phone check: tabs back {backTabs}, pane shown {BrowserShown}, BrowserOpen {_settings.BrowserOpen}, " +
                         $"shot {shot}, freed again {freedAgain} -> {(headless && freedAgain ? "ok" : "FAILED")}");
        WebIdle = idle;

        // The release check: each page that rebuilds on every visit, once left (the next page opened), has no children in its host.
        var hosts = new[] { ("Model Hub", ModelHubView), ("Remote API", RemoteApiView), ("Skills", SkillsView), ("Learning", LearningView), ("Model Settings", (Grid?)null) };
        var kept = new List<string>();
        OpenPage(hosts[0].Item1);
        for (var i = 1; i < hosts.Length; i++)
        {
            OpenPage(hosts[i].Item1);
            await Task.Delay(1000); // the fade-out, then the release
            if (hosts[i - 1].Item2 is { Children.Count: > 0 } left)
                kept.Add($"{hosts[i - 1].Item1} ({left.Children.Count})");
        }
        output.WriteLine("released pages: " + (kept.Count == 0 ? "all four empty after leaving" : "still built: " + string.Join(", ", kept)));
        return started && made.Count > 0 && alive == 0 && restored && model && keptBusy && freedAfter && headless && freedAgain && kept.Count == 0;

        void OpenPage(string name) =>
            SidebarList.Children.OfType<Button>().First(r => r.Tag as string == "+" + name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        static async Task<bool> Until(Func<bool> done, int ms = 20000)
        {
            for (var t = 0; t < ms && !done(); t += 100)
                await Task.Delay(100);
            return done();
        }
    }

    // msedgewebview2 processes below this one (the browser process and its renderers).
    private static List<Process> WebViewProcesses()
    {
        var parents = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        try
        {
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32First(snap, ref entry); ok; ok = Process32Next(snap, ref entry))
                parents[entry.Pid] = entry.ParentPid;
        }
        finally { CloseHandle(snap); }
        var mine = new HashSet<int> { Environment.ProcessId };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (pid, parent) in parents)
                if (mine.Contains(parent) && mine.Add(pid))
                    grew = true;
        }
        mine.Remove(Environment.ProcessId);
        return Process.GetProcessesByName("msedgewebview2").Where(p => { var keep = mine.Contains(p.Id); if (!keep) p.Dispose(); return keep; }).ToList();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size, Usage, Pid;
        public IntPtr HeapId;
        public int ModuleId, Threads, ParentPid, BasePriority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(IntPtr snap, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(IntPtr snap, ref ProcessEntry entry);
}
