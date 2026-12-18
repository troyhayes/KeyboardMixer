using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;

namespace KeyboardMixer.Services;

/// <summary>
/// Applies mouse volume changes (slider drags, wheel) to one app with "latest value wins":
/// while one change is being applied on the audio thread, newer values just replace the pending
/// one. However fast the mouse moves, at most one change is in flight and one waiting, so
/// nothing piles up. Use from the UI thread only.
/// </summary>
internal sealed class VolumeAdjuster(AudioWorker audio)
{
    private int? _pending;
    private bool _applying;

    public string? ExeName { get; private set; }
    public string? ExePath { get; private set; }

    /// <summary>The value waiting to be applied, if any.</summary>
    public int? Pending => _pending;

    /// <summary>True while a change is queued or being applied.</summary>
    public bool IsBusy => _applying || _pending is not null;

    /// <summary>
    /// Raised on the UI thread after a change is applied, but only when no newer value is waiting
    /// (that one will report its own result).
    /// </summary>
    public event Action<VolumeChange>? Applied;

    /// <summary>Points the adjuster at an app (null for nothing) and drops any waiting value.</summary>
    public void SetTarget(string? exeName, string? exePath)
    {
        ExeName = exeName;
        ExePath = exePath;
        _pending = null;
    }

    public void Request(int volume)
    {
        if (ExeName is null) return;
        _pending = Math.Clamp(volume, 0, 100);
        if (!_applying) _ = ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        _applying = true;
        try
        {
            while (_pending is int volume && ExeName is string exe)
            {
                _pending = null;
                string? path = ExePath;
                var change = await audio.RunAsync(a => a.SetVolume(exe, path, volume));
                if (_pending is null && ExeName == exe) Applied?.Invoke(change);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Volume change from the mouse failed", ex);
        }
        finally
        {
            _applying = false;
        }
    }
}
