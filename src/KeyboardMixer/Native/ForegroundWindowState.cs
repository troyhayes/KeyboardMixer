using KeyboardMixer.Core.Processes;
using static KeyboardMixer.Native.Win32;

namespace KeyboardMixer.Native;

/// <summary>
/// What is in front of the user right now, as far as the flyout is concerned: whether a game is
/// running in exclusive fullscreen (which no window can draw over) and, for the log, what the
/// foreground window looks like.
/// </summary>
internal readonly record struct ForegroundWindowState(
    nint Hwnd, int Pid, string? ExeName, string ClassName, bool IsTopmost, bool CoversMonitor, int NotificationState)
{
    /// <summary>
    /// A Direct3D app owns the screen in exclusive mode. Windows reports this for true exclusive
    /// fullscreen; borderless and "fullscreen optimized" games usually report busy (2) instead,
    /// and those the flyout can still draw over.
    /// </summary>
    public bool IsExclusiveFullscreen => NotificationState == QUNS_RUNNING_D3D_FULL_SCREEN;

    public static unsafe ForegroundWindowState Capture()
    {
        nint hwnd = GetForegroundWindow();
        int quns = SHQueryUserNotificationState(out int state) == 0 ? state : -1;
        if (hwnd == 0) return new(0, 0, null, "", false, false, quns);

        GetWindowThreadProcessId(hwnd, out uint pid);
        string? exe = ProcessInfo.GetExePath((int)pid) is string path ? Path.GetFileName(path) : null;

        char* buffer = stackalloc char[128];
        int length = GetClassNameW(hwnd, buffer, 128);
        string className = length > 0 ? new string(buffer, 0, length) : "";

        bool topmost = (GetWindowLongPtr(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

        bool covers = false;
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (GetWindowRect(hwnd, out var rect) && GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref info))
        {
            var m = info.rcMonitor;
            covers = rect.Left <= m.Left && rect.Top <= m.Top && rect.Right >= m.Right && rect.Bottom >= m.Bottom;
        }

        return new(hwnd, (int)pid, exe, className, topmost, covers, quns);
    }

    public override string ToString() =>
        $"foreground {ExeName ?? "(unknown)"} pid {Pid} class '{ClassName}' topmost {IsTopmost} " +
        $"fullscreen-size {CoversMonitor} notification-state {NotificationState}";
}
