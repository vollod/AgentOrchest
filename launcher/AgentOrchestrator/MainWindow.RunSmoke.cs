using System.IO;
using System.Text.Json.Nodes;
using System.Windows;

namespace AgentOrchestrator;

// --run-smoke: starting a project run from Code, in the off-screen window (App.xaml.cs). No engine starts: _startProjectHook
// stands in for StartCodeProject, and the run's request is only built.
public partial class MainWindow
{
    internal async Task<bool> RunSmoke()
    {
        await Task.Delay(300); // the window's first layout
        bool Fail(string why) { Console.Error.WriteLine("run-smoke: " + why); return false; }
        var folder = Path.Combine(Path.GetTempPath(), $"AgentOrchestrator-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var (choice, pick) = (_codeChoice, _codeFolderPick);
        var (asked, started, answer) = (new List<string>(), 0, (string?)null);
        var card = new RoleCard("cw-smoke-deepseek", "Smoke DeepSeek", custom: true)
            { Config = new WorkerSetting { Id = "cw-smoke-deepseek", Title = "Smoke DeepSeek", Custom = true, Remote = new LauncherLogic.RemoteRole("https://openrouter.ai/api/v1", "deepseek/deepseek-chat", "OPENROUTER_API_KEY", "600") } };
        try
        {
            (_codeFolderPick, _codeChoice, _startProjectHook) = (() => folder, title => { asked.Add(title); return answer; }, () => started++);
            NewCodeConversation(folder, preset: false);
            if (_codeConv is null || !SameFolder(SelectedProjectPath(), _codeConv.Folder))
                return Fail("no Code conversation in the smoke folder");

            // Start project sits in the header row between the View thinking toggle and the folder chip.
            if (CodeStartButton.Parent is not System.Windows.Controls.Panel row || CodeFolderText.Parent != row ||
                row.Children.IndexOf((System.Windows.UIElement)CodeThinkingToggle.Parent) is var t && (t < 0 || t >= row.Children.IndexOf(CodeStartButton) || row.Children.IndexOf(CodeStartButton) >= row.Children.IndexOf(CodeFolderText)))
                return Fail("Start project is not between the View thinking toggle and the folder chip");

            // The model's start_project asks first: Not now starts nothing, Start starts the run.
            foreach (var (reply, runs) in new[] { ("later", 0), ("start", 1) })
            {
                (asked, answer) = ([], reply);
                _codeStartRequested = true;
                CodeTurnFinished();
                if (string.Join("|", asked) != "Start the project run?" || _codeChoiceSeen.Labels != "Start|Not now" ||
                    !_codeChoiceSeen.Message.Contains(Path.GetFileName(folder)) || started != runs || _codeStartRequested)
                    return Fail($"answering {reply}: asked [{string.Join("|", asked)}] \"{_codeChoiceSeen.Message}\" [{_codeChoiceSeen.Labels}], runs {started}, expected {runs}");
            }
            // The Start project button is the user's own: it starts at once, nothing asked.
            asked = [];
            CodeStart_Click(this, new RoutedEventArgs());
            if (asked.Count != 0 || started != 2)
                return Fail($"Start project asked [{string.Join("|", asked)}], runs {started}, expected none asked and a run");

            // The conversation's worker (a custom Remote API one) leads the run; the saved Lead is unchanged.
            _cards.Add(card);
            var settingsFile = Path.Combine(AppSettings.DataRoot, "settings.json");
            _settings.Save();
            var (savedBefore, leadBefore) = (File.ReadAllText(settingsFile), CardFor("planner")!.Config.Clone());
            _codeConv.Worker = card.Role;
            var request = JsonNode.Parse(RunRequest(folder))!;
            if ((string?)request["worker"] != card.Role || (string?)request["effort"] != EffortFor(card))
                return Fail($"the run's request has worker {request["worker"]} and effort {request["effort"]}; expected {card.Role} and {EffortFor(card)}");
            if (File.ReadAllText(settingsFile) != savedBefore || System.Text.Json.JsonSerializer.Serialize(CardFor("planner")!.Config) != System.Text.Json.JsonSerializer.Serialize(leadBefore))
                return Fail("building the run's request changed the saved Lead");
            _codeConv.Worker = "planner";
            if ((string?)JsonNode.Parse(RunRequest(folder))!["worker"] != "planner")
                return Fail("a conversation with the Lead: the run's worker is not the planner");
            return true;
        }
        finally
        {
            _cards.Remove(card);
            (_codeChoice, _codeFolderPick, _startProjectHook) = (choice, pick, null);
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    // --run-smoke too: a Code reply keeps running while the user opens another Code conversation. Its view is parked and keeps
    // streaming (and its to-do list stays its own); its end saves to its own conversation; opening it again shows it live.
    internal async Task<bool> CodeParkSmoke()
    {
        await Task.Delay(100);
        bool Fail(string why) { Console.Error.WriteLine("codepark-smoke: " + why); return false; }
        var folder = Path.Combine(Path.GetTempPath(), $"AgentOrchestrator-smoke-{Guid.NewGuid():N}");
        string extraA = Path.Combine(folder, "extraA"), folderB = Path.Combine(folder, "b");
        Directory.CreateDirectory(extraA);
        Directory.CreateDirectory(folderB);
        ConversationStore.Conversation? a = null, b = null, third = null;
        void Ev(string json) { _lines.Enqueue(LauncherLogic.EventPrefix + json); DrainLines(); }
        var sent = new List<(Conversation Into, string Text)>();
        // RunTurn's end: FinishChatTurn, then AfterTurn (the interruption or the next queued message, sent by SendQueued)
        async Task EndTurn(bool stopped)
        {
            FinishChatTurn(stopped ? -1 : 0, stopped, null);
            if (_chatBusy)
                SetChatBusy(false);
            RefreshCodeFolder();
            AfterTurn(!stopped);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle); // SendQueued has run
        }
        try
        {
            if (_workflowRoot is null)
                return Fail("no Agent Orchestrator folder: SendQueued sends nothing");
            _sendQueuedHook = (c, m) => sent.Add((c, m.Text));
            NewCodeConversation(folder, preset: false);
            if ((a = _codeConv) is null)
                return Fail("no Code conversation A");
            CodeExtraFolders.Add(new LauncherLogic.CodeFolder(extraA, "read"));
            SaveCodeConversation();
            b = _store.Create(folderB)!;
            (b.Title, b.Messages) = ("Other", [new("user", "Earlier"), new("assistant", "Before")]);
            _store.Save(b);
            StartTurn(_code, "Hello A", "planner");
            var viewA = _code;
            ToastStack.Children.Clear();
            OpenCodeConversation(b.Id);
            if (_codeConv != b || _code == viewA || ToastStack.Children.Count != 0 || !_chatBusy || RunningId != a.Id || _code.History.Count != 2)
                return Fail($"opening B during A's reply: shown {_codeConv?.Title}, toasts {ToastStack.Children.Count}, running {RunningId}");
            var shownB = CodePanel.Children.Count;
            Ev("""{"e":"delta","role":"planner","kind":"text","text":"Parked reply"}""");
            bool InA(DependencyObject? o) { while (o is not null && o != viewA.Panel) o = LogicalTreeHelper.GetParent(o); return o is not null; }
            if (_reply is not { } reply || !InA(reply.Content) || reply.Block?.Text.ToString() != "Parked reply" || CodePanel.Children.Count != shownB)
                return Fail($"the delta did not land in A's parked view: in A {_reply is { } r && InA(r.Content)}, block \"{_reply?.Block?.Text}\", B's panel {shownB} -> {CodePanel.Children.Count}");
            Ev("""{"e":"tool","role":"planner","name":"todo","args":"{\"items\":[\"[x] one\",\"[-] two\"]}","result":"ok"}""");
            if (a.Todo is not { Count: 2 } || b.Todo is not null || CodeTodo.Visibility == Visibility.Visible)
                return Fail("the to-do list is not A's alone");
            // Enter in B while A replies: queued for B, A's reply is not stopped
            CodeInput.Text = "for B";
            SendOrQueue(_code, interrupts: true);
            if (_codeQueue.Count != 1 || _interruption is not null || !_chatBusy)
                return Fail("a message typed in B during A's reply was not queued");
            _codeQueue.Clear();
            RefreshQueue(_code);
            await EndTurn(stopped: false);
            if (_store.Get(a.Id)?.Messages is not [{ Content: "Hello A" }, { Role: "assistant" } said] || !said.Content.Contains("Parked reply"))
                return Fail("A's saved messages lack the reply");
            if (_store.Get(b.Id)?.Messages is not { Count: 2 } bSaved || bSaved.Any(m => m.Content.Contains("Parked reply")) || _codeConv != b || _code.History.Count != 2 || sent.Count != 0)
                return Fail($"the reply reached B (sent into B: {sent.Count})");
            // its changes list A's folders, not B's (shown when it finished)
            if (said.Changes?.Folders is not { } folders || !folders.Contains(extraA) || folders.Any(f => SameFolder(f, folderB)))
                return Fail($"A's changes have the folders [{string.Join(", ", said.Changes?.Folders ?? [])}]");
            // B replies, A (finished, parked) is opened: A is shown, B parked and still running; B's end saves to B
            StartTurn(_code, "Hello B", "planner");
            var viewB = _code;
            OpenCodeConversation(a.Id);
            if (_codeConv != a || _code != viewA || CodePanel != viewA.Panel || _code.History.Count != 2 || !InA(reply.Content) || ParkedOf(viewB) is null || !_chatBusy || RunningId != b.Id)
                return Fail($"opening A while B replies shows {_codeConv?.Title}; B parked {ParkedOf(viewB) is not null}, running {RunningId}");
            Ev("""{"e":"delta","role":"planner","kind":"text","text":"B's reply"}""");
            await EndTurn(stopped: false);
            if (_store.Get(b.Id)?.Messages is not [.., { Content: "Hello B" }, { Role: "assistant" } saidB] || !saidB.Content.Contains("B's reply") ||
                _store.Get(a.Id)?.Messages.Count != 2 || _codeConv != a || _code.History.Count != 2 || sent.Count != 0)
                return Fail("B's parked reply did not save to B alone");
            // Enter in A interrupts it, A is left before its turn ends: the message stays A's (its input), nothing goes into B
            StartTurn(_code, "Again A", "planner");
            CodeInput.Text = "Use red";
            SendOrQueue(_code, interrupts: true);
            if (_interruption?.Text != "Use red")
                return Fail("Enter in A did not interrupt its reply");
            OpenCodeConversation(b.Id);
            if (_codeConv != b || ParkedOf(viewA) is null)
                return Fail("opening B while A stops did not park A");
            await EndTurn(stopped: true);
            if (sent.Count != 0 || _codeQueue.Count != 0 || _interruption is not null || CodeInput.Text.Contains("Use red"))
                return Fail($"A's interruption went to B: sent [{string.Join(", ", sent.Select(s => s.Text))}], queued {_codeQueue.Count}, B's input \"{CodeInput.Text}\"");
            // B replies and a third conversation is opened: B is parked in A's place, A's interruption stays A's
            StartTurn(_code, "Hello B again", "planner");
            var viewB2 = _code;
            third = _store.Create(folderB)!;
            third.Title = "Third";
            _store.Save(third);
            OpenCodeConversation(third.Id);
            if (_codeConv != third || ParkedOf(viewB2) is null || ParkedOf(viewA) is not null)
                return Fail($"opening a third conversation while B replies: shown {_codeConv?.Title}, B parked {ParkedOf(viewB2) is not null}");
            Ev("""{"e":"delta","role":"planner","kind":"text","text":"B again"}""");
            await EndTurn(stopped: false);
            if (sent.Count != 0 || CodeInput.Text.Contains("Use red"))
                return Fail($"A's interruption went elsewhere: sent [{string.Join(", ", sent.Select(s => s.Text))}], the third's input \"{CodeInput.Text}\"");
            OpenCodeConversation(a.Id);
            if (_codeConv != a || CodeInput.Text != "Use red")
                return Fail($"reopening A: its input is \"{CodeInput.Text}\"");
            return true;
        }
        finally
        {
            if (_chatBusy)
                SetChatBusy(false);
            (_sendQueuedHook, _interruption) = (null, null);
            _codeQueue.Clear();
            CodeInput.Clear();
            CloseCodeConversation();
            _codeParked = null;
            _codeUnsent.Clear();
            foreach (var conv in new[] { a, b, third })
                if (conv is not null)
                    _store.Delete(conv.Id);
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
