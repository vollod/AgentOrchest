using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentOrchestrator;

// Call mode's face in the sidebar: the call button above the profile row (disabled with CallReady's reason), the mute toggle
// beside it during a call, and the visualizer with its state text, which grows in above the button (250 ms, scale from 0.85 and
// fade, the list giving room) and leaves the same way.
public partial class MainWindow
{
    private const double CallPanelHeight = 216; // the visualizer (185), the state text and their margins

    private void InitCallUi()
    {
        CallStateChanged += ShowCallState;
        CallLevels += CallVisual.Feed;
        Activated += (_, _) => RefreshCallButton(); // the models may have been downloaded meanwhile
        RefreshCallButton();
        InitControlsPage();
    }

    private void RefreshCallButton()
    {
        var ready = CallReady(out var reason);
        CallButton.IsEnabled = InCall || ready;
        var tip = InCall ? Loc.T("call.end") : ready ? Loc.T("call.start") : reason;
        CallButton.ToolTip = tip;
        AutomationProperties.SetName(CallButton, Loc.T(InCall ? "call.end" : "call.start"));
    }

    private void CallButton_Click(object sender, RoutedEventArgs e)
    {
        if (InCall)
            EndCall();
        else
            StartCall();
    }

    private void CallMute_Click(object sender, RoutedEventArgs e) => ToggleCallMute();

    private void CallVisual_MouseUp(object sender, MouseButtonEventArgs e) => InterruptCall();

    // Space or Esc in a call interrupts the speech (not while typing: a text box keeps its keys).
    private bool CallKey(KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Escape) || Keyboard.Modifiers != ModifierKeys.None || CallNow is not (CallState.Speaking or CallState.Thinking)
            || Keyboard.FocusedElement is TextBoxBase or PasswordBox or ICSharpCode.AvalonEdit.Editing.TextArea)
            return false;
        InterruptCall();
        return true;
    }

    private void ShowCallState(CallState state)
    {
        if (_pttHeld && CallPtt && !_callMuted && state != CallState.Idle) // the push-to-talk key held: the orb listens whatever the turn does
            state = CallState.Listening;
        CallVisual.State = state;
        if (state is not (CallState.Thinking or CallState.Speaking) || _callMuted) // speaking may be the "let me check" before a step: it stays
            HideCallStep();
        CallStateText.Text = state switch
        {
            CallState.Listening when CallPtt && !_pttHeld && !_callCatchingUp && !_callPreparing => Loc.T("call.hold_ptt", _settings.PushToTalkKey),
            CallState.Listening or CallState.Thinking when _callCatchingUp => Loc.T("call.catching_up"), // the chat's worker summarizes it (CallCatchUp)
            CallState.Thinking when _callPreparing => Loc.T("call.getting_voice_ready"), // the phrase waits for the warm-up (CallWhenReady)
            CallState.Thinking => Loc.T("call.thinking"),
            CallState.Speaking => Loc.T("call.speaking"),
            CallState.Paused => Loc.T("call.paused"),
            CallState.Listening when _callPreparing => Loc.T("call.getting_ready"), // the call's model and voice (PrepareCallAsync); speaking is already heard
            _ => Loc.T("call.listening"),
        };
        CallButton.Tag = state == CallState.Idle ? "" : "on";
        CallGlyph.Text = state == CallState.Idle ? "" : ""; // phone, hang up
        CallMuteButton.Visibility = state == CallState.Idle ? Visibility.Collapsed : Visibility.Visible;
        var muted = _callMuted;
        CallMuteGlyph.Text = muted ? "" : ""; // mic off, mic
        CallMuteButton.ToolTip = Loc.T(muted ? "call.unmute_mic" : "call.mute_mic");
        AutomationProperties.SetName(CallMuteButton, (string)CallMuteButton.ToolTip);
        ShowCallMicMode();
        RefreshCallButton();
        ShowCallPanel(state != CallState.Idle);
    }

    private bool _callPanelShown;

    private void ShowCallPanel(bool show)
    {
        if (show == _callPanelShown)
            return;
        _callPanelShown = show;
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var time = TimeSpan.FromMilliseconds(250);
        DoubleAnimation To(double value) => new(value, time) { EasingFunction = ease };
        if (show)
            CallPanel.Visibility = Visibility.Visible;
        var height = To(show ? CallPanelHeight : 0);
        if (!show)
            height.Completed += (_, _) =>
            {
                if (!_callPanelShown)
                    CallPanel.Visibility = Visibility.Collapsed; // stops the visualizer's frames
            };
        CallPanel.BeginAnimation(HeightProperty, height);
        CallPanel.BeginAnimation(OpacityProperty, To(show ? 1 : 0));
        CallPanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, To(show ? 1 : 0.85));
        CallPanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, To(show ? 1 : 0.85));
    }

    // --ui-smoke: the button above the profile row, disabled with the reason without the models; in a call the visualizer shows
    // at ~185 px and draws frames, the state text follows the state, Space interrupts, the mute toggle mutes, a voice that starts
    // while the model speaks interrupts it when Interrupt by talking is on, End hides it all after the animation, opening another
    // chat ends a call, and the microphone failing mid-call ends it. Stubs as in CallSmoke: never the real mic, GPU or a model.
    private async Task<bool> CallUiSmoke()
    {
        static bool Fail(string what) { Console.Error.WriteLine($"ui-smoke: call ui: {what}"); return false; }
        async Task<bool> Until(Func<bool> done)
        {
            for (var i = 0; i < 100 && !done(); i++)
                await Task.Delay(40);
            return done();
        }
        var (player, test, bargeIn, micMode) = (_speechPlayer, _speechTest, _settings.Tts.CallBargeIn, _settings.CallMicMode);
        Action<float[]>? feed = null;
        var reply = "";
        var spoken = new List<string>();
        string[] Spoken() { lock (spoken) return spoken.ToArray(); }
        float[] Stub(string text, VoiceChoice voice, float speed, CancellationToken ct)
        {
            lock (spoken)
                spoken.Add(text);
            if (text.StartsWith("Slow"))
                ct.WaitHandle.WaitOne(10_000);
            return Enumerable.Repeat(0.3f, Tts.Rate / 2).ToArray();
        }
        void Phrase()
        {
            for (var i = 0; i < 10; i++)
                feed!(Enumerable.Repeat(0.5f, 1600).ToArray());
            for (var i = 0; i < 8; i++)
                feed!(new float[1600]);
        }
        string Ev(string json) => LauncherLogic.EventPrefix + json;
        try
        {
            ShowView(chat: true);
            if (CallButton.Parent is not Grid row || row.Parent is not StackPanel bottom || ProfileButton.Parent is not DockPanel profile
                || bottom.Children.IndexOf(row) >= bottom.Children.IndexOf(profile) || bottom.Children.IndexOf(CallPanel) >= bottom.Children.IndexOf(row))
                return Fail("the call button is not right above the profile row, or the visualizer not above it");
            RefreshCallButton();
            if (CallReady(out var why) || CallButton.IsEnabled || CallButton.ToolTip as string != why || !why.Contains("Settings › Voice"))
                return Fail($"without the models: enabled {CallButton.IsEnabled}, tooltip {CallButton.ToolTip}");
            _dictationFeed = f => feed = f;
            var heard = "Hello there";
            _dictationTranscribe = _ => heard;
            _speechPlayer = new SpeechPlayer(Stub, () => new Tts.FakeOutput());
            _speechTest = true;
            bool toolTurn = false, interruptTurn = false, holdTurn = false; // holdTurn: the turn starts and keeps running (Thinking)
            bool refuse = false; // the turn is refused before it starts (as RunTurn without a runtime)
            var turns = new List<string>(); // each phrase's turn on the call's worker (CallSend), in order
            var steps = new List<string>(); // the step bubble as the tool turn went: running, ran, the reply
            string Bubble() => $"{(CallStepShown && CallStepBubble.Visibility == Visibility.Visible ? "shown" : "hidden")}|{CallStepTitle.Text}|{CallStepDetail.Text}|"
                + $"{(CallStepGlyph.Text == CallStepDoneGlyph ? "done" : "running")}|{CallStepTrack.Visibility}";
            _callTurnStub = text =>
            {
                turns.Add(text);
                if (refuse)
                    return;
                StartChatTurn(text);
                if (holdTurn)
                    return;
                if (toolTurn) // the reply reads a file first
                {
                    _lines.Enqueue(Ev("""{"e":"delta","role":"planner","kind":"tool","index":0,"name":"read_file","text":"{\"path\":\"src/a.js\"}"}"""));
                    DrainLines();
                    steps.Add(Bubble());
                    if (interruptTurn) // the user interrupts mid-step: the turn streams on without them
                        InterruptCall();
                    _lines.Enqueue(Ev("""{"e":"done","role":"planner","final":false}"""));
                    _lines.Enqueue(Ev("""{"e":"tool","role":"planner","name":"read_file","args":"{\"path\":\"src/a.js\"}","result":"OK"}"""));
                    DrainLines();
                    steps.Add(Bubble());
                }
                foreach (var word in reply.Split(' '))
                    _lines.Enqueue(Ev($$"""{"e":"delta","role":"planner","kind":"text","text":"{{word}} "}"""));
                DrainLines();
                if (toolTurn)
                    steps.Add(Bubble());
                _lines.Enqueue(Ev($$"""{"e":"chat_reply","role":"planner","text":"{{reply}}"}"""));
                DrainLines();
                FinishChatTurn(0, false, null);
            };
            RefreshCallButton();
            if (!CallButton.IsEnabled)
                return Fail("ready with the stubs, yet disabled");
            SmokeClick(CallButton);
            var frames = CallVisual.RenderCount;
            await Task.Delay(400);
            if (!InCall || CallPanel.Visibility != Visibility.Visible || Math.Abs(CallPanel.ActualHeight - CallPanelHeight) > 1 || CallPanel.Opacity < 0.99
                || Math.Abs(CallVisual.ActualWidth - 185) > 1 || CallVisual.RenderCount < frames + 5 || CallStateText.Text != "Listening…"
                || (string)CallButton.Tag != "on" || CallGlyph.Text != "" || CallMuteButton.Visibility != Visibility.Visible || CallButton.ToolTip as string != "End call")
                return Fail($"in a call: panel {CallPanel.Visibility} {CallPanel.ActualHeight:0}/{CallPanel.Opacity:0.00}, visualizer {CallVisual.ActualWidth:0} px, "
                    + $"{CallVisual.RenderCount - frames} frames, state \"{CallStateText.Text}\", tag {CallButton.Tag}");
            // a reply: Thinking, then Speaking; Space interrupts it
            reply = "Quick one. Slow sentence here. Never said.";
            await Task.Run(Phrase);
            if (!await Until(() => CallNow == CallState.Speaking && CallStateText.Text == "Speaking…" && CallVisual.State == CallState.Speaking))
                return Fail($"speaking: {CallNow}, \"{CallStateText.Text}\"");
            Keyboard.ClearFocus();
            var space = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, Key.Space) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            RaiseEvent(space);
            if (!space.Handled || CallNow != CallState.Listening || CallStateText.Text != "Listening…" || Spoken().Contains("Never said."))
                return Fail($"Space did not interrupt: {CallNow}, \"{CallStateText.Text}\"");
            // muted: Paused, the glyph and the text say so
            SmokeClick(CallMuteButton);
            if (CallNow != CallState.Paused || CallStateText.Text != "Paused" || CallMuteGlyph.Text != "")
                return Fail($"mute: {CallNow}, \"{CallStateText.Text}\"");
            SmokeClick(CallMuteButton);
            // Interrupt by talking: the user's voice while the model speaks stops it, and their phrase is sent
            _settings.Tts.CallBargeIn = true;
            await Task.Run(Phrase);
            if (!await Until(() => CallNow == CallState.Speaking))
                return Fail($"the second reply did not start speaking: {CallNow}");
            var users = _chatHistory.Count(m => m.Role == "user");
            reply = "Okay then.";
            await Task.Run(Phrase);
            if (!await Until(() => CallNow == CallState.Listening && Spoken().Contains("Okay then.")) || _chatHistory.Count(m => m.Role == "user") != users + 1 || Spoken().Contains("Never said."))
                return Fail($"talking over the speech did not interrupt it: {CallNow}, {_chatHistory.Count(m => m.Role == "user") - users} new messages, spoken [{string.Join("|", Spoken())}]");
            _settings.Tts.CallBargeIn = false;
            // a tool call in the reply: the bubble above the orb names it while it runs, checks it once it ran, leaves when the reply talks
            toolTurn = true;
            reply = "Here it is.";
            await Task.Run(Phrase);
            if (!await Until(() => steps.Count == 3))
                return Fail($"the tool turn did not run: [{string.Join(" / ", steps)}]");
            var seen = steps.Select(s => s.Split('|')).ToArray();
            if (seen[0] is not ["shown", "Reading a file", var detail, "running", "Visible"] || !detail.Contains("a.js")
                || seen[1] is not ["shown", "Reading a file", _, "done", "Collapsed"] || seen[2][0] != "hidden")
                return Fail($"the step bubble (running / ran / replying): [{string.Join(" / ", steps)}]");
            if (!await Until(() => CallNow == CallState.Listening && CallStepBubble.Visibility == Visibility.Collapsed))
                return Fail($"after the tool turn: {CallNow}, the bubble {CallStepBubble.Visibility}");
            // interrupted while the step runs: the tool's result arrives after, and the bubble stays away
            (interruptTurn, reply) = (true, "Done anyway.");
            steps.Clear();
            await Task.Run(Phrase);
            if (!await Until(() => steps.Count == 3) || !steps[0].StartsWith("shown|") || !steps[1].StartsWith("hidden|") || !steps[2].StartsWith("hidden|"))
                return Fail($"the step bubble after an interrupt (running / ran / replying): [{string.Join(" / ", steps)}]");
            (toolTurn, interruptTurn) = (false, false);
            if (!await Until(() => CallNow == CallState.Listening && CallStepBubble.Visibility == Visibility.Collapsed))
                return Fail($"after the interrupted tool turn: {CallNow}, the bubble {CallStepBubble.Visibility}");
            // open mic, a turn running: noise that transcribes to nothing leaves it; a phrase interrupts it (InterruptWith), a second
            // one while the stop is under way joins it, and after the stop (RunTurn's end, as InterruptSmoke) the turn that goes
            // on with them runs on the call's worker (CallSend) and is spoken (CallTurnStarted)
            holdTurn = true;
            turns.Clear();
            await Task.Run(Phrase);
            if (!await Until(() => CallNow == CallState.Thinking && _chatBusy))
                return Fail($"the held turn did not start: {CallNow}");
            heard = "";
            await Task.Run(Phrase);
            await Task.Delay(300);
            heard = "Hello there";
            if (_interruption is not null || CallNow != CallState.Thinking)
                return Fail($"noise interrupted the turn: {_interruption?.Text}, {CallNow}");
            await Task.Run(Phrase);
            if (!await Until(() => _interruption is not null) || _interruption is not { Text: "Hello there", Call: true } || CallNow != CallState.Thinking || ToastsOf("Wait for the current reply to finish before starting a call.").Count != 0)
                return Fail($"a phrase while thinking did not interrupt: {_interruption}, {CallNow}");
            heard = "and more";
            await Task.Run(Phrase);
            var joined = await Until(() => _interruption?.Text == "Hello there and more"); // transcribed on the feeding thread
            heard = "Hello there";
            if (!joined || _chatQueue.Count != 0)
                return Fail($"a phrase during the stop did not join the first: {_interruption}, {_chatQueue.Count} queued");
            FinishChatTurn(-1, true, null);
            AfterTurn(completed: false);
            if (!await Until(() => turns.Count == 2 && _chatBusy) || turns[1] != "Hello there and more" || _chatQueue.Count != 0 || ChatInput.Text.Length != 0)
                return Fail($"routing: the turn after the stop did not run on the call's worker: turns [{string.Join("|", turns)}], {_chatQueue.Count} queued, input '{ChatInput.Text}'");
            // the held turn completes on its own just as a phrase interrupts it: the phrase still runs on the call's worker
            await Task.Run(Phrase);
            if (!await Until(() => _interruption is { Call: true }))
                return Fail($"the second interrupt: {_interruption}, {CallNow}");
            FinishChatTurn(0, false, null);
            AfterTurn(completed: true);
            if (!await Until(() => turns.Count == 3 && _chatBusy) || turns[2] != "Hello there")
                return Fail($"routing: a phrase after a turn that completed anyway did not run on the call's worker: turns [{string.Join("|", turns)}]");
            // a phrase whose turn is refused: the call listens again, nothing goes into the input
            await Task.Run(Phrase);
            if (!await Until(() => _interruption is { Call: true }))
                return Fail($"the third interrupt: {_interruption}, {CallNow}");
            refuse = true;
            FinishChatTurn(-1, true, null);
            AfterTurn(completed: false);
            if (!await Until(() => turns.Count == 4 && CallNow == CallState.Listening) || _chatBusy || _chatQueue.Count != 0 || ChatInput.Text.Length != 0)
                return Fail($"a refused phrase left the call {CallNow}: turns {turns.Count}, busy {_chatBusy}, {_chatQueue.Count} queued, input '{ChatInput.Text}'");
            (refuse, holdTurn, reply) = (false, false, "Carrying on.");
            await Task.Run(Phrase);
            if (!await Until(() => CallNow == CallState.Listening && Spoken().Contains("Carrying on.")))
                return Fail($"the turn after the interruptions was not spoken: {CallNow}, [{string.Join("|", Spoken())}]");
            // the mic-mode button: push to talk (saved, the key in its tooltip); the voice is heard only while the key is held, and
            // letting go sends what it held, without the silence that ends an open-mic phrase
            if (CallMicModeButton.Visibility != Visibility.Visible || CallMicModeGlyph.Text != "")
                return Fail($"the mic-mode button in a call: {CallMicModeButton.Visibility}, \"{CallMicModeGlyph.Text}\"");
            SmokeClick(CallMicModeButton);
            if (_settings.CallMicMode != "hotkey" || CallMicModeGlyph.Text != "" || CallMicModeButton.ToolTip as string is not { } pttTip || !pttTip.Contains("hold " + _settings.PushToTalkKey)
                || CallStateText.Text != $"Hold {_settings.PushToTalkKey} to talk")
                return Fail($"push to talk: {_settings.CallMicMode}, \"{CallMicModeButton.ToolTip}\", \"{CallStateText.Text}\"");
            users = _chatHistory.Count(m => m.Role == "user");
            reply = "Pushed.";
            await Task.Run(Phrase);
            await Task.Delay(300);
            if (_chatHistory.Count(m => m.Role == "user") != users || CallNow != CallState.Listening)
                return Fail($"push to talk heard the voice without the key: {CallNow}");
            PushToTalk(true);
            if (CallStateText.Text != "Listening…")
                return Fail($"the key held: \"{CallStateText.Text}\"");
            await Task.Run(() => { for (var i = 0; i < 10; i++) feed!(Enumerable.Repeat(0.5f, 1600).ToArray()); });
            PushToTalk(false);
            if (!await Until(() => Spoken().Contains("Pushed.") && CallNow == CallState.Listening) || _chatHistory.Count(m => m.Role == "user") != users + 1)
                return Fail($"the key let go did not send the phrase: {CallNow}, {_chatHistory.Count(m => m.Role == "user") - users} new messages");
            // switching to open mic mid-hold ends the hold: what it held is sent
            users = _chatHistory.Count(m => m.Role == "user");
            reply = "Switched.";
            PushToTalk(true);
            await Task.Run(() => { for (var i = 0; i < 10; i++) feed!(Enumerable.Repeat(0.5f, 1600).ToArray()); });
            SmokeClick(CallMicModeButton);
            if (!await Until(() => Spoken().Contains("Switched.") && CallNow == CallState.Listening) || _chatHistory.Count(m => m.Role == "user") != users + 1 || _pttHeld)
                return Fail($"switching mid-hold did not send the hold: {CallNow}, {_chatHistory.Count(m => m.Role == "user") - users} new messages, held {_pttHeld}");
            if (_settings.CallMicMode != "open" || CallStateText.Text != "Listening…")
                return Fail($"back to open mic: {_settings.CallMicMode}, \"{CallStateText.Text}\"");
            // a step still shown when the call ends leaves with it; shown, it sits centred on the orb, its tail 6 px above it
            ShowCallStep("", "Reading a file", "a.js", null, running: true, swap: false);
            await Task.Delay(350);
            var tip = CallStepBubble.TranslatePoint(new Point(CallStepBubble.ActualWidth / 2, CallStepBubble.ActualHeight), CallVisual);
            if (CallStepBubble.Visibility != Visibility.Visible || Math.Abs(tip.X - CallVisual.ActualWidth / 2) > 1 || Math.Abs(tip.Y + 6) > 1.5 || CallStepBubble.ActualWidth > 206.5)
                return Fail($"the step bubble: {CallStepBubble.Visibility}, its tail at {tip.X:0.0},{tip.Y:0.0} from the orb's corner, {CallStepBubble.ActualWidth:0} px wide");
            // End: the panel animates out, then collapses (its frames stop), the step bubble with it
            SmokeClick(CallButton);
            if (CallStepShown)
                return Fail("end: the step bubble stayed");
            if (InCall || (string)CallButton.Tag != "" || CallGlyph.Text != "" || CallMuteButton.Visibility != Visibility.Collapsed)
                return Fail("end: the button did not return");
            await Task.Delay(450);
            if (CallPanel.Visibility != Visibility.Collapsed || CallPanel.ActualHeight > 0.5 || CallStepBubble.Visibility != Visibility.Collapsed)
                return Fail($"end: the panel is still {CallPanel.Visibility}, {CallPanel.ActualHeight:0} px, the step bubble {CallStepBubble.Visibility}");
            var stopped = CallVisual.RenderCount;
            await Task.Delay(150);
            if (CallVisual.RenderCount != stopped)
                return Fail("hidden, the visualizer still draws");
            // opening another chat ends the call (its toast as usual)
            var other = _store.Create("", "chat");
            NewChat_Click(this, new RoutedEventArgs()); // a fresh call chat (the one shown, with messages, would go on as the call)
            StartCall();
            if (!InCall || other is null)
                return Fail("the second call did not start");
            OpenChatConversation(other.Id);
            if (InCall || ToastsOf("Call ended").Count == 0)
                return Fail("opening another chat did not end the call");
            _store.Delete(other.Id);
            // the microphone failing mid-call ends it
            StartCall();
            var mic = _callMic = new NAudio.Wave.WaveInEvent(); // never started: no device is opened
            MicrophoneStopped(mic, new InvalidOperationException("unplugged"));
            if (InCall || ToastsOf("Microphone capture stopped unexpectedly.").Count == 0)
                return Fail("the microphone failing did not end the call");
            return true;
        }
        finally
        {
            EndCall();
            _settings.Tts.CallBargeIn = bargeIn;
            (_dictationFeed, _dictationTranscribe, _callTurnStub, _speechPlayer, _speechTest) = (null, null, null, player, test);
            _interruption = null;
            _settings.CallMicMode = micMode;
            NewChat_Click(this, new RoutedEventArgs());
        }
    }
}
