using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KeyboardMixer.Core.Processes;

/// <summary>Looks up executable paths and friendly names for process IDs.</summary>
public static partial class ProcessInfo
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly ConcurrentDictionary<string, string> s_displayNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Full path of the process's executable, or null if it can't be read (exited, protected, etc.).</summary>
    public static string? GetExePath(int pid)
    {
        if (pid <= 0) return null;

        using SafeProcessHandle handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle.IsInvalid) return null;

        Span<char> buffer = stackalloc char[1024];
        uint size = (uint)buffer.Length;
        unsafe
        {
            fixed (char* p = buffer)
            {
                if (!QueryFullProcessImageNameW(handle, 0, p, ref size)) return null;
            }
        }
        return new string(buffer[..(int)size]);
    }

    /// <summary>
    /// The executable path recorded in an audio session's identifier, for when the process itself
    /// can't be opened (anti-cheat and other protected processes). Windows writes identifiers like
    /// <c>{0.0.0.00000000}.{guid}|\Device\HarddiskVolume3\Games\game.exe%b{00000000-...}</c>;
    /// the kernel device path is translated to a drive letter where possible.
    /// </summary>
    public static string? GetExePathFromSessionIdentifier(string? identifier)
    {
        var devicePath = ParseSessionIdentifierPath(identifier);
        return devicePath is null ? null : DevicePathToDosPath(devicePath);
    }

    /// <summary>The raw path between '|' and '%b' in an audio session identifier, or null.</summary>
    public static string? ParseSessionIdentifierPath(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier)) return null;
        int bar = identifier.IndexOf('|');
        if (bar < 0) return null;
        var rest = identifier[(bar + 1)..];
        int end = rest.IndexOf("%b", StringComparison.Ordinal);
        if (end >= 0) rest = rest[..end];
        return rest.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? rest : null;
    }

    /// <summary>Turns <c>\Device\HarddiskVolume3\x.exe</c> into <c>C:\x.exe</c>; returns the input if no drive matches.</summary>
    private static unsafe string DevicePathToDosPath(string devicePath)
    {
        if (!devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return devicePath;

        Span<char> target = stackalloc char[512];
        foreach (var drive in Environment.GetLogicalDrives())
        {
            string letter = drive.TrimEnd('\\'); // "C:"
            uint length;
            fixed (char* t = target) length = QueryDosDeviceW(letter, t, (uint)target.Length);
            if (length == 0) continue;
            var device = new string(target[..(int)length]).Split('\0')[0];
            if (device.Length > 0 && devicePath.Length > device.Length && devicePath[device.Length] == '\\' &&
                devicePath.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                return letter + devicePath[device.Length..];
        }
        return devicePath;
    }

    public static string? GetExeName(int pid)
    {
        var path = GetExePath(pid);
        return path is null ? null : Path.GetFileName(path);
    }

    /// <summary>The executable's file description ("Google Chrome"), falling back to its file name ("Chrome").</summary>
    public static string GetDisplayName(string? exePath, string exeName)
    {
        if (string.IsNullOrEmpty(exePath)) return ExeName.ToFriendlyName(exeName);

        return s_displayNames.GetOrAdd(exePath, static (path, exe) =>
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription.Trim();
                if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName.Trim();
            }
            catch (Exception) { /* file unreadable; fall through */ }
            return ExeName.ToFriendlyName(exe);
        }, exeName);
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDeviceW(string deviceName, char* targetPath, uint max);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* exeName, ref uint size);
}
