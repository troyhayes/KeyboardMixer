using KeyboardMixer.Core;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Processes;

namespace KeyboardMixer.Services;

/// <summary>
/// Fixes a specific-app shortcut's saved path when the app has moved (usually an update into a
/// new version folder), so its icon shows again. Lazy: it only looks when the saved file is
/// missing, does the looking on a background thread, and tries each app at most once a minute.
/// Called when that shortcut is pressed and when the settings page shows it. Use on the UI thread.
/// </summary>
internal sealed class ExePathRepair(SettingsService settings)
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, DateTime> _lastTried = new(StringComparer.OrdinalIgnoreCase);

    public async Task RepairAsync(Binding binding)
    {
        if (binding.Target != BindingTarget.Application || binding.ExeName is not { } exeName) return;
        string? saved = binding.ExePath;
        if (!string.IsNullOrEmpty(saved) && File.Exists(saved)) return;

        var now = DateTime.UtcNow;
        if (_lastTried.TryGetValue(exeName, out var last) && now - last < RetryAfter) return;
        _lastTried[exeName] = now;

        string? found;
        try
        {
            found = await Task.Run(() => ExeLocator.FindMoved(exeName, saved));
        }
        catch (Exception ex)
        {
            Log.Error($"Couldn't look for the new location of {exeName}", ex);
            return;
        }
        if (found is null || binding.ExePath != saved) return; // nothing found, or changed meanwhile

        Log.Info($"{exeName} moved; now using {found}");
        binding.ExePath = found;
        _lastTried.Remove(exeName);
        settings.Save(); // the settings page reloads the icon from the new path
    }
}
