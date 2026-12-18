using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Processes;
using static KeyboardMixer.Native.Win32;

namespace KeyboardMixer.Native;

/// <summary>
/// Remembers the apps you've recently switched to, most recent first, for the focused-app
/// fallback ("control the last focused app that's playing audio").
///
/// Uses an out-of-context WinEvent hook for foreground changes: Windows posts a notification to
/// this thread's message loop when the foreground window changes. Nothing is injected into other
/// processes, and KeyboardMixer's own windows are skipped. Runs only while the fallback is on.
/// Create and use it on the UI thread.
/// </summary>
internal sealed unsafe class ForegroundTracker : IDisposable
{
    private const int MaxEntries = 16;

    private static ForegroundTracker? s_instance;

    private readonly List<AudioCandidate> _recent = [];
    private nint _hook;

    /// <summary>Recently focused apps, most recent first. Empty while stopped.</summary>
    public IReadOnlyList<AudioCandidate> Recent => _recent;

    public void SetEnabled(bool enabled)
    {
        if (enabled == (_hook != 0)) return;
        if (enabled)
        {
            s_instance = this;
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, &OnWinEvent,
                0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_hook == 0) Log.Info("Couldn't start tracking the focused app for the fallback");
            else Record(); // start with whatever is in front now
        }
        else
        {
            UnhookWinEvent(_hook);
            _hook = 0;
            _recent.Clear();
        }
    }

    private void Record()
    {
        // ForegroundApp also resolves UWP apps hosted in ApplicationFrameHost.
        var identity = ForegroundApp.Get();
        int pid = identity?.Pid ?? ForegroundApp.GetProcessId();
        if (pid == 0 || pid == Environment.ProcessId) return;

        // Protected processes can't be opened; remember their pid and match them by audio session.
        var entry = new AudioCandidate(pid, identity?.ExeName);
        _recent.RemoveAll(c => entry.ExeName is not null
            ? ExeName.Matches(c.ExeName, entry.ExeName)
            : c.ExeName is null && c.Pid == entry.Pid);
        _recent.Insert(0, entry);
        if (_recent.Count > MaxEntries) _recent.RemoveRange(MaxEntries, _recent.Count - MaxEntries);
    }

    public void Dispose() => SetEnabled(false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            s_instance?.Record();
        }
        catch (Exception ex)
        {
            // An exception escaping an UnmanagedCallersOnly method would kill the process.
            Log.Error("Focus tracking failed", ex);
        }
    }
}
