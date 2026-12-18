using KeyboardMixer.Core;
using System.Diagnostics;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Processes;
using KeyboardMixer.Native;
using KeyboardMixer.Views;

namespace KeyboardMixer.Services;

/// <summary>
/// Turns hotkey presses into volume and mute changes and shows the result in the flyout.
///
/// Presses never pile up. Changes are applied one at a time, in order; volume presses for the same
/// app that arrive while an earlier change is still being applied are combined into one step
/// (three queued presses of 2% become one 6% change). Holding a key therefore lands exactly where
/// the individual presses would have, with no backlog to play out after you let go.
/// </summary>
internal sealed class MixerController
{
    private readonly SettingsService _settings;
    private readonly AudioWorker _audio;
    private readonly FlyoutWindow _flyout;
    private readonly ForegroundTracker _focusHistory;
    private readonly ExePathRepair _pathRepair;

    // The focused-app fallback's last pick, reused briefly so holding a key doesn't re-check
    // every audio session on every auto-repeat.
    private static readonly TimeSpan FallbackPickLifetime = TimeSpan.FromSeconds(1);
    private (int FocusedPid, ProcessIdentity? Chosen, DateTime AtUtc)? _lastPick;

    /// <summary>One queued change. Steps is the net number of volume presses (+up, -down); 0 for mute.</summary>
    private sealed class PendingChange(Binding binding, string exeName, string? exePath, BindingAction action)
    {
        public Binding Binding { get; } = binding;
        public string ExeName { get; } = exeName;
        public string? ExePath { get; } = exePath;
        public BindingAction Action { get; } = action;
        public int Steps { get; set; }
    }

    private readonly List<PendingChange> _queue = [];
    private bool _applying;

    public MixerController(SettingsService settings, HotkeyService hotkeys, AudioWorker audio, FlyoutWindow flyout, ForegroundTracker focusHistory, ExePathRepair pathRepair)
    {
        _pathRepair = pathRepair;
        _settings = settings;
        _audio = audio;
        _flyout = flyout;
        _focusHistory = focusHistory;
        hotkeys.Pressed += OnPressed;
    }

    private async void OnPressed(Guid bindingId, BindingAction action)
    {
        try
        {
            var binding = _settings.Current.AllShortcuts.FirstOrDefault(b => b.Id == bindingId);
            if (binding is null)
            {
                Log.Info($"Hotkey {action} for unknown binding {bindingId}");
                return;
            }
            Log.Detail($"Hotkey {action} for {binding.Describe()}");

            if (binding.Target == BindingTarget.Microphone)
            {
                await ToggleMicrophoneAsync();
                return;
            }

            string exeName;
            string? exePath;
            if (binding.Target == BindingTarget.FocusedApp)
            {
                var foreground = ForegroundApp.Get();
                if (_settings.Current.FocusedAppFallback)
                    foreground = await PickWithFallbackAsync(foreground) ?? foreground;
                if (foreground is null)
                {
                    // The process couldn't be opened (common with anti-cheat games). Its audio
                    // session still says which program it is.
                    int pid = ForegroundApp.GetProcessId();
                    foreground = await _audio.RunAsync(audio => audio.FindProcess(pid));
                    if (foreground is null) Log.Info($"Couldn't identify the focused app (pid {pid})");
                    else Log.Detail($"Identified focused pid {pid} as {foreground.ExeName} from its audio session");
                }
                if (foreground is null)
                {
                    // Say so instead of doing nothing, so a press never looks ignored.
                    _flyout.ShowChange(new VolumeChange("", "Couldn't identify this app", null, null), action);
                    return;
                }
                exeName = foreground.ExeName;
                exePath = foreground.ExePath;
            }
            else
            {
                exeName = binding.ExeName!;
                exePath = binding.ExePath;
            }

            Enqueue(binding, exeName, exePath, action);
        }
        catch (Exception ex)
        {
            Log.Error("Volume change failed", ex);
        }
    }

    /// <summary>
    /// The focused app if it's playing audio, otherwise the most recently focused app that is
    /// (see AudioSessionService.PickAudioApp for the exact order). Null when no candidate has audio.
    /// </summary>
    private async Task<ProcessIdentity?> PickWithFallbackAsync(ProcessIdentity? focused)
    {
        int focusedPid = focused?.Pid ?? ForegroundApp.GetProcessId();
        var now = DateTime.UtcNow;
        if (_lastPick is { } last && last.FocusedPid == focusedPid && now - last.AtUtc < FallbackPickLifetime)
            return last.Chosen;

        var candidates = new List<AudioCandidate> { new(focusedPid, focused?.ExeName) };
        candidates.AddRange(_focusHistory.Recent.Where(c =>
            !(c.ExeName is not null ? ExeName.Matches(c.ExeName, focused?.ExeName) : c.Pid == focusedPid)));

        var chosen = await _audio.RunAsync(audio => audio.PickAudioApp(candidates));
        if (chosen is not null && !ExeName.Matches(chosen.ExeName, focused?.ExeName))
            Log.Detail($"Focused app {focused?.ExeName ?? $"pid {focusedPid}"} isn't playing audio; using {chosen.ExeName}");

        _lastPick = (focusedPid, chosen, now);
        return chosen;
    }

    /// <summary>No flyout for the microphone: the sound is the feedback.</summary>
    private async Task ToggleMicrophoneAsync()
    {
        bool all = _settings.Current.Microphone.Scope == Core.Settings.MicrophoneScope.AllMicrophones;
        var change = await _audio.RunAsync(audio => audio.ToggleMicrophoneMute(all));
        Log.Detail(change.DeviceCount == 0
            ? "Microphone shortcut: no microphone found"
            : $"Microphone {(change.IsMuted ? "muted" : "unmuted")} ({change.DeviceCount} device(s))");
        TickSound.PlayMicrophone(change);
    }

    private void Enqueue(Binding binding, string exeName, string? exePath, BindingAction action)
    {
        int direction = action switch
        {
            BindingAction.VolumeUp => 1,
            BindingAction.VolumeDown => -1,
            _ => 0,
        };

        // Fold a volume press into the last queued change if it's a volume change for the same app.
        var last = _queue.Count > 0 ? _queue[^1] : null;
        if (direction != 0 && last is not null && last.Action != BindingAction.ToggleMute &&
            ExeName.Matches(last.ExeName, exeName))
        {
            last.Steps += direction;
        }
        else
        {
            _queue.Add(new PendingChange(binding, exeName, exePath, action) { Steps = direction });
        }

        if (!_applying) _ = ApplyQueueAsync();
    }

    private async Task ApplyQueueAsync()
    {
        _applying = true;
        try
        {
            while (_queue.Count > 0)
            {
                var next = _queue[0];
                _queue.RemoveAt(0);
                try
                {
                    await ApplyAsync(next);
                }
                catch (Exception ex)
                {
                    Log.Error("Volume change failed", ex);
                }
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task ApplyAsync(PendingChange pending)
    {
        string exeName = pending.ExeName;
        string? exePath = pending.ExePath;
        VolumeChange change;
        BindingAction shown;

        if (pending.Action == BindingAction.ToggleMute)
        {
            change = await _audio.RunAsync(audio => audio.ToggleMute(exeName, exePath));
            shown = BindingAction.ToggleMute;
        }
        else if (pending.Steps == 0)
        {
            return; // up and down presses cancelled out
        }
        else
        {
            int total = _settings.Current.VolumeStep * Math.Abs(pending.Steps);
            bool up = pending.Steps > 0;
            if (Math.Abs(pending.Steps) > 1) Log.Detail($"Combined {Math.Abs(pending.Steps)} presses into one {total}% step");
            change = await _audio.RunAsync(audio => audio.StepVolume(exeName, exePath, total, up));
            shown = up ? BindingAction.VolumeUp : BindingAction.VolumeDown;
        }

        // Remember where a bound app lives so its icon shows even when it isn't running.
        var binding = pending.Binding;
        if (binding.Target == BindingTarget.Application && change.ExePath is not null &&
            !string.Equals(binding.ExePath, change.ExePath, StringComparison.OrdinalIgnoreCase))
        {
            binding.ExePath = change.ExePath;
            _settings.Save();
        }
        else
        {
            // Not playing audio, so the session can't say where it lives; if the saved path is
            // gone (the app updated into a new folder), look for it in the background.
            _ = _pathRepair.RepairAsync(binding);
        }

        _flyout.ShowChange(change, shown);
    }
}
