using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AgentOrchestrator;

// Messages typed while a reply (or the end-of-turn unload) uses the models. Enter queues them, one list per view, shown above
// the input. When a turn completes, the next queued message is sent as the next turn (the finished view's first). A stopped
// or failed turn, or a refused send, puts the queued messages back in the input instead, so nothing goes out unseen.
// While a turn runs, Send now steers a message queued in its view into it (the model reads it after its current tool calls).
// In the running turn's view, Enter (and Send) interrupts it with the message instead, and Ctrl+Enter steers the message in.
public partial class MainWindow
{
    // Resumes: InterruptWith's message after a turn it cut off; its request tells the model so (ForModel).
    // Call: a call's spoken phrase. It goes on the call's worker (CallSend), never into the input: one dropped or refused
    // returns the call to listening (DropCallPhrases).
    private sealed record QueuedMessage(string Text, List<string> Attachments, bool Resumes = false, bool Call = false);

    private readonly List<QueuedMessage> _chatQueue = new(), _codeQueue = new();

    private bool _turnSteers; // the running turn has a user message that is no command: it takes steered messages
    private readonly Dictionary<string, (QueuedMessage Item, string Text, List<string> Images)> _steering = new(); // by key: written, not delivered yet

    private List<QueuedMessage> QueueOf(Conversation c) => c.IsCode ? _codeQueue : _chatQueue;

    // While this is true, Send queues instead of sending.
    private bool Queues => _chatBusy;

    private QueuedMessage? _interruption; // InterruptWith's message, sent when the stopped turn has finished up (AfterTurn)
    private bool _resuming; // set while SendQueued sends a Resumes message: ForModel adds the interrupted note to its request
    private Action<Conversation, QueuedMessage>? _sendQueuedHook; // --ui-smoke: stands in for SendQueued's send

    // Enter while a reply runs (and a call's phrase): the reply stops, what it said and did so far is kept (FinishChatTurn, as the
    // stop icon), and text goes as the next turn, which picks the work up again with it. No turn running: it simply sends.
    private void InterruptWith(Conversation c, string text) => InterruptWith(c, new QueuedMessage(text, []));

    // The turn's end sends it (AfterTurn), so a stop that takes a moment, or a turn that ends on its own meanwhile, sends it once.
    // Only from there, after the old turn's FinishChatTurn returned (a call's CallTurnFinished closes that turn's sentence queue
    // before the new turn's CallTurnStarted makes one); !_chatBusy means FinishChatTurn is past both.
    // Another view's turn, or a second message while the stop is under way: queued behind; a call's phrase then joins the
    // call's phrase already waiting, so the phrases go as one message in the order they were spoken.
    private void InterruptWith(Conversation c, QueuedMessage message)
    {
        if (message.Call && _interruption is { Call: true } waiting)
        {
            _interruption = waiting with { Text = waiting.Text + " " + message.Text };
            return;
        }
        if (!_chatBusy)
        {
            QueueOf(c).Insert(0, message);
            SendQueued();
            return;
        }
        if (c != _turn || _interruption is not null)
        {
            QueueOf(c).Add(message);
            RefreshQueue(c);
            return;
        }
        _interruption = message;
        StopTurn();
    }

    // A view with messages still queued queues the next one too (between a turn's end and SendQueued), so none jumps ahead.
    // interrupts (Enter, Send): in the running turn's view, InterruptWith; steers (Ctrl+Enter): queued and steered into it at once
    // (queued only when it takes none). Neither for a command: a turn of its own, it queues.
    private void SendOrQueue(Conversation c, bool interrupts = false, bool steers = false)
    {
        StopDictation(); // the phrase in progress still lands in the box, after this message
        if (RunLocalCommand(c))
            return;
        var behind = QueueOf(c).Count > 0;
        if (!Queues && !behind)
        {
            Send(c);
            return;
        }
        var typed = c.Input.Text.Trim();
        var attachments = AttachmentsOf(c);
        if (typed.Length == 0 && attachments.Count == 0)
            return;
        var item = new QueuedMessage(typed, attachments.ToList());
        attachments.Clear();
        c.Input.Clear();
        RefreshAttachments(c);
        var running = Queues && c == _turn && !IsCommand(typed);
        if (running && steers && _turnSteers && IsTurnRunning)
        {
            QueueOf(c).Add(item);
            Steer(item);
            return;
        }
        if (running && interrupts)
        {
            InterruptWith(c, item);
            return;
        }
        QueueOf(c).Add(item);
        RefreshQueue(c);
        if (!Queues)
            Dispatcher.InvokeAsync(SendQueued, DispatcherPriority.Background);
    }

    // One row per queued message: its text (and attachment count), Edit (back into the input) and remove; Send now while a turn
    // runs in this view (not a parked chat's). A row being steered waits for the engine's "steered" event with its buttons off.
    private void RefreshQueue(Conversation c)
    {
        var panel = c.IsCode ? CodeQueueList : ChatQueueList;
        panel.Children.Clear();
        foreach (var item in QueueOf(c))
        {
            var steering = _steering.Values.Any(s => s.Item == item);
            var label = new TextBlock { Text = Loc.T(steering ? "queue.steering" : "queue.queued"), FontSize = 11, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var files = item.Attachments.Count switch { 0 => "", 1 => Loc.T("queue.one_attachment"), var n => Loc.T("queue.many_attachments", n) };
            var text = new TextBlock { Text = (item.Text.Length > 0 ? item.Text.ReplaceLineEndings(" ") : Loc.T("queue.attachments_only")) + files, FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = item.Text };
            var edit = new Button { Content = Loc.T("common.edit"), Padding = new Thickness(6, 0, 6, 0), FontSize = 11, ToolTip = Loc.T("queue.edit_tip"), Tag = "EditQueued" };
            edit.SetResourceReference(StyleProperty, "GhostButton");
            edit.Click += (_, _) => Unqueue(c, item);
            var remove = new Button { Content = "×", Padding = new Thickness(6, 0, 4, 0), FontSize = 13, ToolTip = Loc.T("queue.remove_tip"), Tag = "RemoveQueued" };
            remove.SetResourceReference(StyleProperty, "GhostButton");
            remove.Click += (_, _) =>
            {
                QueueOf(c).Remove(item);
                RefreshQueue(c);
            };
            edit.IsEnabled = remove.IsEnabled = !steering;
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(edit, Dock.Right);
            DockPanel.SetDock(label, Dock.Left);
            var dock = new DockPanel { Children = { remove, edit } };
            if (c == _turn && _chatBusy && _turnSteers && !IsCommand(item.Text)) // a command is a turn of its own, not a message
            {
                var now = new Button { Content = Loc.T("queue.send_now"), Padding = new Thickness(6, 0, 6, 0), FontSize = 11, IsEnabled = !steering,
                    ToolTip = Loc.T("queue.send_now_tip"), Tag = "SteerQueued" };
                now.SetResourceReference(StyleProperty, "GhostButton");
                now.Click += (_, _) => Steer(item);
                DockPanel.SetDock(now, Dock.Right);
                dock.Children.Add(now);
            }
            dock.Children.Add(label);
            dock.Children.Add(text);
            var row = new Border { Padding = new Thickness(8, 3, 2, 3), Margin = new Thickness(0, 0, 0, 4), CornerRadius = new CornerRadius(8),
                Child = dock };
            row.SetResourceReference(Border.BackgroundProperty, "Hover");
            panel.Children.Add(row);
        }
        panel.Visibility = panel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshChatInput(); // the "n queued" status
    }

    // Send now: one line on the turn's stdin, which the engine hands to the lead (or Pi). Composing sets _turnImages, which the running
    // turn no longer reads (RunTurn wrote its request before starting it). One never delivered is queued again at the turn's end.
    private void Steer(QueuedMessage item)
    {
        if (CurrentChatAsker is not { } asker)
            return;
        var key = Guid.NewGuid().ToString("N");
        var text = ComposeMessage(_turn, item.Text, item.Attachments);
        ToTurn(asker, JsonSerializer.Serialize(new { steer = text, images = _turnImages, key })); // a failed write: the turn ended, which reverts the row
        _steering[key] = (item, text, _turnImages.ToList()); // its photos show (and are saved) with the steered message
        RefreshQueue(_turn);
    }

    // Takes queued messages (all when item is null) out of the queue and puts their text before whatever is typed, and
    // their attachments back with the composer's.
    private void Unqueue(Conversation c, QueuedMessage? item = null)
    {
        if (!c.IsCode)
            DropCallPhrases();
        var queue = QueueOf(c);
        // (the running turn may still deliver one in Send now's flight: it stays queued, and the turn's end sorts it out)
        var taken = item is null ? queue.Where(m => !_steering.Values.Any(s => s.Item == m)).ToList() : queue.Contains(item) ? [item] : [];
        if (taken.Count == 0)
            return;
        queue.RemoveAll(taken.Contains);
        var texts = taken.Select(m => m.Text).Where(t => t.Length > 0).ToList();
        if (c.Input.Text.Trim().Length > 0)
            texts.Add(c.Input.Text.Trim());
        c.Input.Text = string.Join("\n\n", texts);
        c.Input.CaretIndex = c.Input.Text.Length;
        var attachments = AttachmentsOf(c);
        foreach (var path in taken.SelectMany(m => m.Attachments))
            if (!attachments.Contains(path, StringComparer.OrdinalIgnoreCase))
                attachments.Add(path);
        RefreshAttachments(c);
        RefreshQueue(c);
    }

    // A call's phrases still queued never go into the input: dropped, and with no turn running the call listens again (it was
    // left Thinking by the phrase, CallPhrase).
    private void DropCallPhrases()
    {
        if (_chatQueue.RemoveAll(m => m.Call) == 0)
            return;
        Log("Call: a phrase was not sent");
        RefreshQueue(_chat);
        if (!_chatBusy)
            CallFire(CallEvent.Done);
    }

    // RunTurn's end (only the latest turn's). Completed: send the next queued message once the dispatcher is idle (after the
    // turn's own saving); otherwise every queued message goes back into its input.
    // An interruption goes first, the queue stays behind it; it carries the interrupted note unless the turn completed anyway.
    private void AfterTurn(bool completed)
    {
        if (_interruption is { } next)
        {
            _interruption = null;
            QueueOf(_turn).Insert(0, next with { Resumes = !completed });
            RefreshQueue(_turn);
            Dispatcher.InvokeAsync(SendQueued, DispatcherPriority.Background);
            return;
        }
        if (completed)
        {
            if (_chatQueue.Count == 0 && _codeQueue.Count == 0) // fully finished: nothing queued goes next
                NotifyDone(Loc.T(_turn.IsCode ? "notify.code_reply_finished" : "notify.chat_reply_finished"),
                    Preview(TypedText(_turn.History.LastOrDefault(m => m.Role == "assistant")?.Content ?? "")));
            Dispatcher.InvokeAsync(SendQueued, DispatcherPriority.Background);
            return;
        }
        Unqueue(_chat);
        Unqueue(_code);
    }

    // The start of the request's user message after an interruption (ForModel).
    internal const string InterruptedNote = "(Your previous reply was interrupted by this message. Carry on with the work, taking it into account.)";

    internal static string Resumed(string said) => $"{InterruptedNote}\n\n{said}";

    internal static void InterruptSelfTest()
    {
        if (Resumed("Use red") is not { } said || !said.StartsWith("(Your previous reply was interrupted") || !said.EndsWith("\n\nUse red"))
            throw new InvalidOperationException("Interrupt self-test failed: the resumed message carries the interrupted note");
    }

    private bool _sendingQueued; // a send's checks may open a dialog, whose message loop could run SendQueued again

    // A send that is refused (no llama-server, no folder, ...) leaves the app
    // idle: that view's queue then goes back into its input and the other view's is tried. A project run (a Code turn may
    // start one) has no queue: both go back into their inputs.
    private async Task SendQueuedAfterApiLoad()
    {
        await LocalApiLoadDone();
        SendQueued();
    }

    private void SendQueued()
    {
        if (_sendingQueued || _chatBusy)
            return;
        if (_workflowRoot is null)
        {
            DropCallPhrases();
            return;
        }
        if (_localApiLoading) // an app's model load (MainWindow.LocalApi.cs): the queue goes on once it is done, not back into the input
        {
            Forget(SendQueuedAfterApiLoad());
            return;
        }
        if (IsProjectRunning)
        {
            Unqueue(_chat);
            Unqueue(_code);
            return;
        }
        _sendingQueued = true;
        try
        {
            foreach (var c in _turn.IsCode ? new[] { _code, _chat } : [_chat, _code])
            {
                var queue = QueueOf(c);
                if (queue.Count == 0)
                    continue;
                var next = queue[0];
                queue.RemoveAt(0);
                RefreshQueue(c);
                _resuming = next.Resumes; // RunTurn builds the request before its first await
                try
                {
                    if (_sendQueuedHook is { } hook)
                        hook(c, next);
                    else if (c.IsCode)
                        Forget(SendCode(queued: next));
                    else if (next.Call)
                    {
                        if (InCall) // ended meanwhile: dropped below
                            Forget(CallSend(next.Text)); // the call's own worker (VOICE), as a phrase heard while listening
                    }
                    else
                        SendChat(next);
                }
                finally
                {
                    _resuming = false;
                }
                if (_chatBusy)
                    return;
                queue.Insert(0, next);
                Unqueue(c);
            }
        }
        finally
        {
            _sendingQueued = false;
        }
    }
}
