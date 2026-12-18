using System.Runtime.InteropServices;

namespace WinTile;

/// <summary>
/// Low-level keyboard hook on its own thread. The callback only does a dictionary
/// lookup and posts the action, so keys never lag and Windows never drops the hook.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    volatile Dictionary<uint, string> binds = new();
    public volatile bool Paused;
    readonly Action<string> dispatch;
    readonly Action<Action> post;
    volatile Action<uint, uint>? recorder;

    /// <summary>The next key combination pressed is swallowed and reported instead of run (settings: "record keys").</summary>
    public void RecordNext(Action<uint, uint> onCombo) => recorder = onCombo;
    public void CancelRecord() => recorder = null;
    readonly HashSet<uint> swallowed = new();
    Native.LowLevelKeyboardProc? proc;
    Thread? thread;
    uint threadId;

    public KeyboardHook(Action<string> dispatch, Action<Action> post) { this.dispatch = dispatch; this.post = post; }

    public void SetBinds(Dictionary<uint, string> b) => binds = b;

    public void Start()
    {
        using var ready = new ManualResetEventSlim();
        thread = new Thread(() =>
        {
            threadId = Native.GetCurrentThreadId();
            proc = Callback;
            var hook = Native.SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) Log.Write($"keyboard hook failed: {Marshal.GetLastWin32Error()}");
            ready.Set();
            while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessage(ref msg);
            }
            Native.UnhookWindowsHookEx(hook);
        })
        { IsBackground = true, Name = "wintile-keyboard", Priority = ThreadPriority.Highest };
        thread.Start();
        ready.Wait();
    }

    public void Dispose()
    {
        if (threadId != 0) Native.PostThreadMessage(threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    static uint CurrentMods()
    {
        uint m = 0;
        if (Down(0x5B) || Down(0x5C)) m |= Config.ModWin;
        if (Down(0x10)) m |= Config.ModShift;
        if (Down(0x11)) m |= Config.ModCtrl;
        if (Down(0x12)) m |= Config.ModAlt;
        return m;
    }

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool injected = (k.flags & 0x10) != 0;
            int msg = (int)wParam;
            if (!injected)
            {
                if (msg is 0x100 or 0x104) // keydown / syskeydown
                {
                    if (!IsModifier(k.vkCode))
                    {
                        uint mods = CurrentMods();
                        var rec = recorder;
                        if (rec != null)
                        {
                            recorder = null;
                            swallowed.Add(k.vkCode);
                            if ((mods & (Config.ModWin | Config.ModAlt)) != 0) Native.SendDummyKey();
                            uint vk = k.vkCode;
                            post(() => rec(vk, mods));
                            return 1;
                        }
                        if (binds.TryGetValue(Config.BindKey(k.vkCode, mods), out var action) &&
                            (!Paused || action.StartsWith("pause") || action.StartsWith("quit")))
                        {
                            swallowed.Add(k.vkCode);
                            if ((mods & (Config.ModWin | Config.ModAlt)) != 0) Native.SendDummyKey();
                            dispatch(action);
                            return 1;
                        }
                    }
                }
                else if (msg is 0x101 or 0x105) // keyup
                {
                    if (swallowed.Remove(k.vkCode)) return 1;
                }
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }
}
