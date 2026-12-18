using System.Diagnostics;

namespace KeyboardMixer.Core.Processes;

/// <summary>
/// Finds where an app lives now when the path saved for it no longer exists. Some apps install
/// each version into its own folder and delete the old one on update (Discord, Slack and other
/// Squirrel-installed apps: <c>...\Discord\app-1.0.9273\Discord.exe</c> becomes
/// <c>...\Discord\app-1.0.9274\Discord.exe</c>), which leaves a saved path pointing at nothing.
/// </summary>
public static class ExeLocator
{
    /// <summary>
    /// A current path for <paramref name="exeName"/>, or null when the saved path still exists or
    /// nothing better can be found. Tries a running copy of the app first, then a sibling folder
    /// of the saved one that has the same program in it (the newest, if several).
    /// </summary>
    public static string? FindMoved(string exeName, string? savedPath)
    {
        if (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath)) return null;
        return FromRunningProcess(exeName) ?? FromSiblingFolder(savedPath);
    }

    private static string? FromRunningProcess(string exeName)
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName)); }
        catch (Exception) { return null; }

        try
        {
            foreach (var process in processes)
            {
                var path = ProcessInfo.GetExePath(process.Id);
                if (path is not null && ExeName.Matches(Path.GetFileName(path), exeName)) return path;
            }
            return null;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    /// <summary>For <c>C:\X\app-1\a.exe</c>, looks for <c>C:\X\*\a.exe</c>.</summary>
    public static string? FromSiblingFolder(string? savedPath)
    {
        if (string.IsNullOrEmpty(savedPath)) return null;
        try
        {
            string fileName = Path.GetFileName(savedPath);
            string? versionFolder = Path.GetDirectoryName(savedPath);
            string? appFolder = Path.GetDirectoryName(versionFolder);
            // A drive root has too many unrelated folders to guess from.
            if (string.IsNullOrEmpty(fileName) || appFolder is null || Path.GetPathRoot(appFolder) == appFolder) return null;
            if (!Directory.Exists(appFolder)) return null;

            return Directory.EnumerateDirectories(appFolder)
                .Select(dir => new FileInfo(Path.Combine(dir, fileName)))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => file.FullName)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null; // access denied, odd paths: just keep the old path
        }
    }
}
