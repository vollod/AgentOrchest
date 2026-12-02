using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace AgentOrchestrator;

// A call's push to talk: the mic-mode button (left of the call button) switches Open mic and Push to talk (settings.CallMicMode);
// in Push to talk a global low-level keyboard hook, installed only during the call, reports settings.PushToTalkKey held and let go
// to PushToTalk, so it works with AO in the background. A modifier-free function key (F1-F24) is swallowed (other apps never see
// it); any other key or combination passes through to them as well. Settings > Controls picks the key (a capture box).
public partial class MainWindow
{
    private const string DefaultPushToTalkKey = "F8";
    private IntPtr _pttHook;
    private LowLevelProc? _pttProc; // held: the hook calls it after the delegate would otherwise be collected

    // SetWindowsHookEx, CallNextHookEx, GetModuleHandle and LowLevelProc: MainWindow.Computer.cs
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    // "Ctrl+Alt+Shift+Key" (the modifiers in that order); null: not a key this can bind.
    internal static (Key Key, ModifierKeys Mods)? ParseKeyCombo(string text)
    {
        var mods = ModifierKeys.None;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts.SkipLast(1))
            mods |= part switch { "Ctrl" => ModifierKeys.Control, "Alt" => ModifierKeys.Alt, "Shift" => ModifierKeys.Shift, _ => (ModifierKeys)(-1) };
        if (parts.Length == 0 || mods < 0 || !Enum.TryParse<Key>(parts[^1], out var key) || key == Key.None || int.TryParse(parts[^1], out _) || IsModifier(key))
            return null;
        return (key, mods);
    }

    internal static string FormatKeyCombo(Key key, ModifierKeys mods) =>
        (mods.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (mods.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (mods.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + key;

    private static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    private (Key Key, ModifierKeys Mods) PushToTalkCombo => ParseKeyCombo(_settings.PushToTalkKey) ?? (Key.F8, ModifierKeys.None);

    // The key held (true) or let go: held, the mic is heard in every state (a reply being read stops at once); let go, an empty
    // buffer tells the feeding thread the hold ended, and what it held goes as the phrase (CallFeeding).
    internal void PushToTalk(bool down)
    {
        if (!InCall || !CallPtt || down == _pttHeld)
            return;
        _pttHeld = down;
        if (down && _callNow == CallState.Speaking)
            InterruptCall();
        if (!down)
            EndHold();
        ShowCallState(_callNow);
    }

    // The key let go, or the mic mode switched: an empty buffer tells the feeding thread to drop its session (an open mic's
    // too) and send what the hold held (CallFeeding).
    private void EndHold()
    {
        _pttHeld = false;
        try { _callQueue?.Add([]); }
        catch (InvalidOperationException) { } // the call ended meanwhile
    }

    // Installed during a call in Push to talk, removed otherwise (ShowCallState and the mic-mode button keep it in step).
    private void SyncPushToTalkHook()
    {
        if (InCall && CallPtt)
        {
            if (_pttHook != IntPtr.Zero || _dictationFeed is not null) // --ui-smoke drives PushToTalk itself, never the real hook
                return;
            _pttProc = PushToTalkHook;
            _pttHook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _pttProc, GetModuleHandle(null), 0);
            if (_pttHook == IntPtr.Zero)
                Log("Call: the push-to-talk key hook was refused");
        }
        else
            UnhookPushToTalk();
    }

    private void UnhookPushToTalk()
    {
        if (_pttHook != IntPtr.Zero)
            UnhookWindowsHookEx(_pttHook);
        (_pttHook, _pttProc, _pttHeld) = (IntPtr.Zero, null, false);
    }

    // Only decides whether the key is swallowed: Windows drops a hook that answers slowly, and an exception here would cross the
    // native frame (and end the app). The work is posted (PushToTalk).
    private IntPtr PushToTalkHook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0)
            {
                var vk = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
                var (key, mods) = PushToTalkCombo;
                if (vk == KeyInterop.VirtualKeyFromKey(key))
                {
                    var down = (int)wParam is 0x100 or 0x104; // WM_KEYDOWN, WM_SYSKEYDOWN (repeats included: PushToTalk ignores them)
                    static bool Held(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
                    var now = (Held(0x11) ? ModifierKeys.Control : 0) | (Held(0x12) ? ModifierKeys.Alt : 0) | (Held(0x10) ? ModifierKeys.Shift : 0);
                    if (!down || now == mods) // let go counts whatever modifiers are left
                    {
                        Dispatcher.BeginInvoke(() => PushToTalk(down));
                        if (mods == ModifierKeys.None && key is >= Key.F1 and <= Key.F24)
                            return 1;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Log($"Call: the push-to-talk key hook failed: {exception.Message}");
        }
        return CallNextHookEx(_pttHook, code, wParam, lParam);
    }

    private void CallMicMode_Click(object sender, RoutedEventArgs e)
    {
        _settings.CallMicMode = CallPtt ? "open" : "hotkey";
        _settings.Save();
        EndHold(); // a hold in progress ends here, its words sent; an open mic's phrase in progress is not carried into the hold
        ShowCallState(_callNow);
    }

    private void ShowCallMicMode()
    {
        CallMicModeButton.Visibility = InCall ? Visibility.Visible : Visibility.Collapsed;
        CallMicModeGlyph.Text = CallPtt ? "" : ""; // keyboard, microphone
        CallMicModeButton.ToolTip = CallPtt ? Loc.T("ptt.mode_hotkey_tip", _settings.PushToTalkKey)
            : Loc.T("ptt.mode_open_tip");
        AutomationProperties.SetName(CallMicModeButton, (string)CallMicModeButton.ToolTip);
        SyncPushToTalkHook();
    }

    // ---- Settings > Controls: the push-to-talk key's capture box (click, press a key with any Ctrl/Alt/Shift; Esc cancels)

    private bool _pttCapturing;

    private void RefreshControlsPage() => PttKeyBox.Content = _pttCapturing ? Loc.T("ptt.press_key") : _settings.PushToTalkKey;

    private void InitControlsPage()
    {
        PttKeyBox.Content = _settings.PushToTalkKey;
        PttKeyBox.Click += (_, _) => { _pttCapturing = true; PttKeyBox.Content = Loc.T("ptt.press_key"); };
        PttKeyBox.LostKeyboardFocus += (_, _) => { _pttCapturing = false; PttKeyBox.Content = _settings.PushToTalkKey; };
        PttKeyBox.PreviewKeyDown += (_, e) =>
        {
            if (!_pttCapturing)
                return;
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape)
            {
                _pttCapturing = false;
                PttKeyBox.Content = _settings.PushToTalkKey;
            }
            else if (!IsModifier(key))
                SetPushToTalkKey(FormatKeyCombo(key, Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)));
        };
        PttKeyReset.Click += (_, _) => SetPushToTalkKey(DefaultPushToTalkKey);
    }

    private void SetPushToTalkKey(string combo)
    {
        _pttCapturing = false;
        _settings.PushToTalkKey = combo;
        _settings.Save();
        PttKeyBox.Content = combo;
        if (InCall)
            ShowCallState(_callNow);
    }

    // --self-test: the key combination's text round-trips, in a fixed modifier order; the default parses.
    internal static void PushToTalkSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("Push-to-talk self-test failed: " + what);
        }
        Check(ParseKeyCombo(DefaultPushToTalkKey) == (Key.F8, ModifierKeys.None), "the default F8");
        Check(ParseKeyCombo("Ctrl+Shift+F8") is { } c && FormatKeyCombo(c.Key, c.Mods) == "Ctrl+Shift+F8", "Ctrl+Shift+F8 round-trips");
        Check(ParseKeyCombo("Shift+Alt+Ctrl+Space") is { } s && FormatKeyCombo(s.Key, s.Mods) == "Ctrl+Alt+Shift+Space", "modifiers in a fixed order");
        Check(ParseKeyCombo("") is null && ParseKeyCombo("Ctrl+") is null && ParseKeyCombo("Hyper+F8") is null && ParseKeyCombo("Ctrl+LeftShift") is null && ParseKeyCombo("5") is null,
            "not a key: none");
    }
}
