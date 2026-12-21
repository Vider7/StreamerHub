using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace StreamerHub;

// Media controls from the keyboard and from Bluetooth headsets/remotes.
// mpv is told not to grab them itself so every press flows through the
// queue logic instead.
//
// Three routes are watched because devices differ:
//   1. RegisterHotKey      - standard VK_MEDIA_* keys while the app is focused
//   2. WH_KEYBOARD_LL      - the same keys globally (Bluetooth headsets, keyboards)
//   3. WH_CALLWNDPROC      - WM_APPCOMMAND consumer-control buttons (headsets/remotes)
// Duplicate presses are debounced so one click never skips two tracks.
sealed class MediaKeys : IDisposable
{
    const int WM_HOTKEY = 0x0312;
    const int WM_APPCOMMAND = 0x0319;
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;

    const int WH_CALLWNDPROC = 4;
    const int WH_KEYBOARD_LL = 13;

    const uint VK_MEDIA_NEXT_TRACK = 0xB0;
    const uint VK_MEDIA_PREV_TRACK = 0xB1;
    const uint VK_MEDIA_PLAY_PAUSE = 0xB3;

    const int APPCOMMAND_MEDIA_NEXTTRACK = 11;
    const int APPCOMMAND_MEDIA_PREVIOUSTRACK = 12;
    const int APPCOMMAND_MEDIA_STOP = 13;
    const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
    const int APPCOMMAND_MEDIA_PLAY = 46;
    const int APPCOMMAND_MEDIA_PAUSE = 47;

    const int DebounceMs = 250;

    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, CallWndProcDelegate lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    delegate IntPtr CallWndProcDelegate(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct CwpStruct
    {
        public IntPtr LParam;
        public IntPtr WParam;
        public int Message;
        public IntPtr Hwnd;
    }

    sealed class HotkeyWindow : NativeWindow
    {
        readonly Action<int> _pressed;

        public HotkeyWindow(Action<int> pressed)
        {
            _pressed = pressed;
            CreateHandle(new CreateParams());
            Register(1, VK_MEDIA_PLAY_PAUSE, "play/pause");
            Register(2, VK_MEDIA_NEXT_TRACK, "next");
            Register(3, VK_MEDIA_PREV_TRACK, "previous");
        }

        void Register(int id, uint vk, string name)
        {
            if (!RegisterHotKey(Handle, id, 0, vk))
                Log.Info("media keys: '" + name + "' hotkey unavailable (headset/keyboard hook still active)");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY) _pressed(m.WParam.ToInt32());
            base.WndProc(ref m);
        }
    }

    readonly HotkeyWindow _window;
    readonly Action _playPause;
    readonly Action _next;
    readonly Action _prev;
    readonly Action _play;
    readonly Action _pause;
    readonly SynchronizationContext? _ctx;
    readonly ConcurrentDictionary<string, long> _lastPress = new();

    // Hook delegates must stay rooted for the lifetime of the hooks.
    readonly LowLevelKeyboardProc _keyboardProc;
    readonly CallWndProcDelegate _callWndProc;
    IntPtr _keyboardHook;
    IntPtr _callWndHook;

    public MediaKeys(Action onPlayPause, Action onNext, Action onPrev, Action? onPlay = null, Action? onPause = null)
    {
        _playPause = onPlayPause;
        _next = onNext;
        _prev = onPrev;
        _play = onPlay ?? onPlayPause;
        _pause = onPause ?? onPlayPause;
        _ctx = SynchronizationContext.Current;

        _window = new HotkeyWindow(id =>
        {
            if (id == 1) PlayPause();
            else if (id == 2) Next();
            else if (id == 3) Prev();
        });

        _keyboardProc = KeyboardProc;
        _callWndProc = CallWndProc;

        // Global low-level hook: catches media keys even when another window
        // (OBS, a game, a browser) has focus.
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
        if (_keyboardHook == IntPtr.Zero)
            Log.Warn("media keys: global keyboard hook unavailable (" + Marshal.GetLastWin32Error() + ")");

        // Thread hook: catches WM_APPCOMMAND sent to our own windows, which is
        // what many Bluetooth headsets emit for their media buttons.
        _callWndHook = SetWindowsHookEx(WH_CALLWNDPROC, _callWndProc, IntPtr.Zero, GetCurrentThreadId());
        if (_callWndHook == IntPtr.Zero)
            Log.Warn("media keys: app-command hook unavailable (" + Marshal.GetLastWin32Error() + ")");

        if (_keyboardHook != IntPtr.Zero || _callWndHook != IntPtr.Zero)
            Log.Info("media keys: Bluetooth/global media hooks installed");
    }

    void Fire(string key, Action action)
    {
        var now = Environment.TickCount64;
        lock (_lastPress)
        {
            if (_lastPress.TryGetValue(key, out var last) && now - last < DebounceMs) return;
            _lastPress[key] = now;
        }
        void Run()
        {
            try { action(); }
            catch (Exception ex) { Log.Warn("media keys: press failed: " + ex.Message); }
        }
        try
        {
            if (_ctx != null) _ctx.Post(_ => Run(), null);
            else ThreadPool.QueueUserWorkItem(_ => Run());
        }
        catch { Run(); }
    }

    void PlayPause() => Fire("toggle", _playPause);
    void Next() => Fire("next", _next);
    void Prev() => Fire("prev", _prev);
    void Play() => Fire("toggle", _play);
    void Pause() => Fire("toggle", _pause);

    IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var vk = (uint)Marshal.ReadInt32(lParam);
                var flags = (uint)Marshal.ReadInt32(lParam, 8);
                if ((flags & 0x40000000) == 0) // ignore auto-repeat
                {
                    if (vk == VK_MEDIA_PLAY_PAUSE) PlayPause();
                    else if (vk == VK_MEDIA_NEXT_TRACK) Next();
                    else if (vk == VK_MEDIA_PREV_TRACK) Prev();
                }
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    IntPtr CallWndProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var msg = Marshal.PtrToStructure<CwpStruct>(lParam);
                if (msg.Message == WM_APPCOMMAND)
                {
                    var command = (int)(((long)msg.LParam.ToInt64() >> 16) & 0xFFFF);
                    switch (command)
                    {
                        case APPCOMMAND_MEDIA_NEXTTRACK: Next(); break;
                        case APPCOMMAND_MEDIA_PREVIOUSTRACK: Prev(); break;
                        case APPCOMMAND_MEDIA_PLAY_PAUSE: PlayPause(); break;
                        case APPCOMMAND_MEDIA_PLAY: Play(); break;
                        case APPCOMMAND_MEDIA_PAUSE:
                        case APPCOMMAND_MEDIA_STOP: Pause(); break;
                    }
                }
            }
            catch (Exception ex) { Log.Warn("media keys: app-command parse failed: " + ex.Message); }
        }
        return CallNextHookEx(_callWndHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) { try { UnhookWindowsHookEx(_keyboardHook); } catch { } _keyboardHook = IntPtr.Zero; }
        if (_callWndHook != IntPtr.Zero) { try { UnhookWindowsHookEx(_callWndHook); } catch { } _callWndHook = IntPtr.Zero; }
        for (var id = 1; id <= 3; id++)
        {
            try { UnregisterHotKey(_window.Handle, id); } catch { }
        }
        try { _window.DestroyHandle(); } catch { }
    }
}
