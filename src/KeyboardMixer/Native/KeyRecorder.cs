using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KeyboardMixer.Core;
using KeyboardMixer.Core.Hotkeys;
using Microsoft.UI.Dispatching;
using static KeyboardMixer.Native.Win32;

namespace KeyboardMixer.Native;

/// <summary>
/// Captures the next key press for the shortcut dialog, and swallows it so it does nothing else.
///
/// Recording inside the dialog alone isn't enough: Windows acts on the media keys (mute, volume)
/// and on registered hotkeys, KeyboardMixer's own included, before the dialog ever sees them, so
/// recording "Ctrl + Mute" would also mute the whole system. A low-level keyboard hook sees keys
/// first. It's installed only while the dialog is open and only acts while it's armed (waiting for
/// a key) and KeyboardMixer is the foreground app; modifier keys always pass through so they
/// can't get stuck. Removed again when the dialog closes.
/// </summary>
internal sealed unsafe class KeyRecorder : IDisposable
{
    private const byte UnassignedVk = 0xE8; // "unassigned"; used to stop a lone Win key-up opening Start

    private static KeyRecorder? s_active;

    private readonly DispatcherQueue _dispatcher;
    private nint _hook;
    private bool _armed;
    private int _swallowedVk;    // the recorded key, so its repeats and key-up are swallowed too
    private bool _maskWinKeyUp;  // a key was swallowed while Win was held

    public KeyRecorder(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    /// <summary>A key was pressed while armed, with the modifiers held at the time. Raised on the UI thread.</summary>
    public event Action<int, HotkeyModifiers>? KeyRecorded;

    /// <summary>Esc was pressed while armed. Raised on the UI thread.</summary>
    public event Action? Cancelled;

    /// <summary>Starts waiting for a key. Returns false if the hook couldn't be installed.</summary>
    public bool Arm()
    {
        if (_hook == 0)
        {
            if (s_active is not null && s_active != this) s_active.Dispose();
            s_active = this;
            _hook = SetWindowsHookExW(WH_KEYBOARD_LL, &HookProc, GetModuleHandleW(null), 0);
            if (_hook == 0)
            {
                Log.Info($"Couldn't install the key recording hook ({Marshal.GetLastWin32Error()})");
                s_active = null;
                return false;
            }
        }
        _armed = true;
        return true;
    }

    public void Disarm() => _armed = false;

    public void Dispose()
    {
        _armed = false;
        if (_hook != 0)
        {
            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
        if (s_active == this) s_active = null;
    }

    private static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C;

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static HotkeyModifiers HeldModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if (IsDown(0x5B) || IsDown(0x5C)) modifiers |= HotkeyModifiers.Win;
        if (IsDown(0x11)) modifiers |= HotkeyModifiers.Ctrl;
        if (IsDown(0x12)) modifiers |= HotkeyModifiers.Alt;
        if (IsDown(0x10)) modifiers |= HotkeyModifiers.Shift;
        return modifiers;
    }

    private static bool OurAppIsInFront()
    {
        nint foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        GetWindowThreadProcessId(foreground, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>Returns true to swallow the key.</summary>
    private bool Handle(uint message, in KBDLLHOOKSTRUCT key)
    {
        if ((key.flags & LLKHF_INJECTED) != 0) return false; // includes our own Win-key mask
        int vk = (int)key.vkCode;
        bool down = message is WM_KEYDOWN or WM_SYSKEYDOWN;

        if (!down)
        {
            if (vk == _swallowedVk)
            {
                _swallowedVk = 0;
                return true;
            }
            if (vk is 0x5B or 0x5C && _maskWinKeyUp)
            {
                // Windows opens Start when Win goes up with no other key in between. The swallowed
                // key doesn't count, so slip in a harmless one before letting Win-up through.
                _maskWinKeyUp = false;
                keybd_event(UnassignedVk, 0, 0, 0);
                keybd_event(UnassignedVk, 0, KEYEVENTF_KEYUP, 0);
            }
            return false;
        }

        if (vk == _swallowedVk) return true; // auto-repeat of the key just recorded
        if (!_armed || IsModifier(vk) || !OurAppIsInFront()) return false;

        if (vk == 0x1B) // Esc
        {
            _armed = false;
            _swallowedVk = vk;
            _dispatcher.TryEnqueue(() => Cancelled?.Invoke());
            return true;
        }

        if (!VirtualKeys.IsAllowed(vk)) return false; // Caps Lock etc.: let it do its normal thing

        var modifiers = HeldModifiers();
        _armed = false;
        _swallowedVk = vk;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) _maskWinKeyUp = true;
        _dispatcher.TryEnqueue(() => KeyRecorded?.Invoke(vk, modifiers));
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint HookProc(int code, nint wParam, nint lParam)
    {
        var instance = s_active;
        try
        {
            if (code >= 0 && instance is not null && instance.Handle((uint)wParam, in *(KBDLLHOOKSTRUCT*)lParam))
                return 1;
        }
        catch (Exception ex)
        {
            // An exception escaping an UnmanagedCallersOnly method would kill the process.
            Log.Error("Key recording hook failed", ex);
        }
        return CallNextHookEx(instance?._hook ?? 0, code, wParam, lParam);
    }
}
