using KeyboardMixer.Core.Processes;
using NAudio.CoreAudioApi;

namespace KeyboardMixer.Core.Audio;

/// <summary>An application with one or more audio sessions.</summary>
public sealed record AudioApp(string ExeName, string DisplayName, string? ExePath, int VolumePercent, int SessionCount, bool IsMuted = false);

/// <summary>An app the focused-app shortcut might control: its exe name, or just its process id when the name isn't known.</summary>
public sealed record AudioCandidate(int Pid, string? ExeName);

/// <summary>Result of a microphone mute toggle. <see cref="DeviceCount"/> is 0 when there's no microphone.</summary>
public sealed record MicrophoneChange(bool IsMuted, int DeviceCount);

/// <summary>Result of a volume step or mute toggle. <see cref="VolumePercent"/> is null when the app has no audio sessions.</summary>
public sealed record VolumeChange(string ExeName, string DisplayName, string? ExePath, int? VolumePercent, bool IsMuted = false);

/// <summary>
/// Reads and changes per-application volume through the Windows Core Audio session APIs.
/// Sessions are gathered from every active playback device, not just the default one, and are
/// grouped by executable name so multi-process apps (browsers, Discord, Spotify) act as one.
///
/// Not thread-safe: create and use it from a single MTA thread (see AudioWorker in the app).
/// </summary>
public sealed class AudioSessionService : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();

    // The last app's sessions, kept for up to a second between changes. Holding a shortcut key
    // (auto-repeat) or dragging the flyout slider changes the same app many times a second; with
    // this, each change is a few cheap COM calls instead of enumerating every device and session.
    private static readonly TimeSpan SessionCacheLifetime = TimeSpan.FromSeconds(1);
    private Snapshot? _cachedSnapshot;
    private List<SessionEntry> _cachedMatches = [];
    private string? _cachedExe;
    private DateTime _cachedAtUtc;

    /// <summary>Apps that currently have an audio session, sorted by display name.</summary>
    public IReadOnlyList<AudioApp> GetApps()
    {
        using var snapshot = TakeSnapshot();
        return snapshot.Sessions
            .GroupBy(s => s.ExeName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var path = g.Select(s => s.ExePath).FirstOrDefault(p => p is not null);
                return new AudioApp(
                    first.ExeName,
                    ProcessInfo.GetDisplayName(path, first.ExeName),
                    path,
                    VolumeMath.ToPercent(first.Control.SimpleAudioVolume.Volume),
                    g.Count(),
                    first.Control.SimpleAudioVolume.Mute);
            })
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Steps the volume of every session belonging to <paramref name="exeName"/>. All sessions are
    /// set to the same new level, computed from the first session's current level. Like the
    /// Windows volume keys, a step also unmutes the app.
    /// </summary>
    public VolumeChange StepVolume(string exeName, string? knownExePath, int stepPercent, bool up) =>
        Apply(exeName, knownExePath, matches =>
        {
            float next = VolumeMath.Step(matches[0].Control.SimpleAudioVolume.Volume, stepPercent, up);
            ForEachSession(matches, v =>
            {
                v.Volume = next;
                if (v.Mute) v.Mute = false;
            });
            return (VolumeMath.ToPercent(next), false);
        });

    /// <summary>
    /// Toggles mute for every session belonging to <paramref name="exeName"/>. The new state is
    /// the opposite of the first session's, and all sessions are set to it.
    /// </summary>
    public VolumeChange ToggleMute(string exeName, string? knownExePath) =>
        Apply(exeName, knownExePath, matches =>
        {
            var first = matches[0].Control.SimpleAudioVolume;
            bool mute = !first.Mute;
            ForEachSession(matches, v => v.Mute = mute);
            return (VolumeMath.ToPercent(first.Volume), mute);
        });

    /// <summary>
    /// Sets every session of <paramref name="exeName"/> to <paramref name="percent"/>, and unmutes
    /// it unless the new level is 0, like dragging the Windows volume slider.
    /// </summary>
    public VolumeChange SetVolume(string exeName, string? knownExePath, int percent) =>
        Apply(exeName, knownExePath, matches =>
        {
            percent = Math.Clamp(percent, 0, 100);
            float level = percent / 100f;
            ForEachSession(matches, v =>
            {
                v.Volume = level;
                if (percent > 0 && v.Mute) v.Mute = false;
            });
            bool muted = percent == 0 && matches[0].Control.SimpleAudioVolume.Mute;
            return (percent, muted);
        });

    /// <summary>Lets go of the sessions kept between changes. Called when the flyout hides.</summary>
    public void ReleaseAdjustSessions()
    {
        _cachedSnapshot?.Dispose();
        _cachedSnapshot = null;
        _cachedMatches = [];
        _cachedExe = null;
    }

    /// <summary>
    /// The sessions of <paramref name="exeName"/>, reused from the last call when it was for the
    /// same app less than a second ago. An empty result is never reused, so an app that just
    /// started playing is found right away.
    /// </summary>
    private List<SessionEntry> GetMatches(string exeName, bool forceRefresh)
    {
        var now = DateTime.UtcNow;
        if (forceRefresh || _cachedSnapshot is null || _cachedMatches.Count == 0 ||
            !ExeName.Matches(_cachedExe, exeName) || now - _cachedAtUtc > SessionCacheLifetime)
        {
            ReleaseAdjustSessions();
            _cachedSnapshot = TakeSnapshot();
            _cachedMatches = _cachedSnapshot.Sessions.Where(s => ExeName.Matches(s.ExeName, exeName)).ToList();
            _cachedExe = exeName;
            _cachedAtUtc = now;
        }
        return _cachedMatches;
    }

    /// <summary>
    /// Mutes or unmutes microphones (whole recording devices, not app sessions).
    /// With <paramref name="allDevices"/> false, it acts on the default recording device and the
    /// default communications device (usually the same one). The new state is "muted" unless every
    /// affected microphone is already muted, so a mixed state always resolves to muted first.
    /// </summary>
    public MicrophoneChange ToggleMicrophoneMute(bool allDevices)
    {
        var devices = new List<MMDevice>();
        try
        {
            if (allDevices)
            {
                devices.AddRange(_enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active));
            }
            else
            {
                foreach (var role in new[] { Role.Console, Role.Communications })
                {
                    try
                    {
                        var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                        if (devices.Any(d => d.ID == device.ID)) device.Dispose();
                        else devices.Add(device);
                    }
                    catch (Exception)
                    {
                        // No default device for this role (no microphone at all).
                    }
                }
            }

            if (devices.Count == 0) return new MicrophoneChange(false, 0);

            bool mute = !devices.All(d => d.AudioEndpointVolume.Mute);
            foreach (var device in devices)
            {
                try
                {
                    device.AudioEndpointVolume.Mute = mute;
                }
                catch (Exception)
                {
                    // The device went away mid-change; the rest still apply.
                }
            }
            return new MicrophoneChange(mute, devices.Count);
        }
        finally
        {
            foreach (var d in devices) d.Dispose();
        }
    }

    /// <summary>
    /// Puts KeyboardMixer's own audio back to full volume and unmuted. Windows remembers each
    /// app's level, so a level set before KeyboardMixer excluded itself would otherwise stick.
    /// </summary>
    public void ResetOwnVolume()
    {
        int ownPid = Environment.ProcessId;
        foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                SessionCollection sessions;
                try { sessions = device.AudioSessionManager.Sessions; }
                catch (Exception) { continue; }

                for (int i = 0; i < sessions.Count; i++)
                {
                    using var control = sessions[i];
                    try
                    {
                        if (control.GetProcessID != ownPid) continue;
                        if (control.SimpleAudioVolume.Volume < 1f) control.SimpleAudioVolume.Volume = 1f;
                        if (control.SimpleAudioVolume.Mute) control.SimpleAudioVolume.Mute = false;
                    }
                    catch (Exception)
                    {
                        // Session went away; nothing to reset.
                    }
                }
            }
        }
    }

    /// <summary>
    /// Picks which app the focused-app shortcut should control. <paramref name="candidates"/>
    /// starts with the focused app, then recently focused apps, most recent first. The first one
    /// actively playing audio wins; if none is, the first one with any audio session (paused or
    /// idle). Null when none of them has audio.
    /// </summary>
    public ProcessIdentity? PickAudioApp(IReadOnlyList<AudioCandidate> candidates)
    {
        using var snapshot = TakeSnapshot();
        foreach (bool activeOnly in new[] { true, false })
        {
            foreach (var candidate in candidates)
            {
                var match = snapshot.Sessions.FirstOrDefault(s =>
                    (candidate.ExeName is not null ? ExeName.Matches(s.ExeName, candidate.ExeName) : s.Pid == candidate.Pid) &&
                    (!activeOnly || IsActive(s)));
                if (match is not null) return new ProcessIdentity(match.Pid, match.ExeName, match.ExePath);
            }
        }
        return null;
    }

    private static bool IsActive(SessionEntry session)
    {
        try { return session.Control.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The executable behind the audio sessions of process <paramref name="pid"/>, or null if it
    /// has none. Used when the focused process can't be opened directly: the audio service still
    /// knows which program a session belongs to.
    /// </summary>
    public ProcessIdentity? FindProcess(int pid)
    {
        if (pid <= 0) return null;
        using var snapshot = TakeSnapshot();
        var match = snapshot.Sessions.FirstOrDefault(s => s.Pid == pid);
        return match is null ? null : new ProcessIdentity(pid, match.ExeName, match.ExePath);
    }

    private VolumeChange Apply(string exeName, string? knownExePath, Func<List<SessionEntry>, (int Volume, bool Muted)> change)
    {
        for (int attempt = 0; ; attempt++)
        {
            var matches = GetMatches(exeName, forceRefresh: attempt > 0);
            var path = matches.Select(s => s.ExePath).FirstOrDefault(p => p is not null) ?? knownExePath;
            var displayName = ProcessInfo.GetDisplayName(path, exeName);

            if (matches.Count == 0)
                return new VolumeChange(exeName, displayName, path, null);

            try
            {
                var (volume, muted) = change(matches);
                return new VolumeChange(exeName, displayName, path, volume, muted);
            }
            catch (Exception) when (attempt == 0)
            {
                // A reused session may have ended since it was cached; look again and retry once.
            }
        }
    }

    private static void ForEachSession(List<SessionEntry> sessions, Action<SimpleAudioVolume> set)
    {
        foreach (var session in sessions)
        {
            try
            {
                set(session.Control.SimpleAudioVolume);
            }
            catch (Exception)
            {
                // The session can expire between enumeration and the set call; ignore it.
            }
        }
    }

    public void Dispose()
    {
        ReleaseAdjustSessions();
        _enumerator.Dispose();
    }

    private sealed record SessionEntry(AudioSessionControl Control, int Pid, string ExeName, string? ExePath);

    /// <summary>Owns the COM objects for one enumeration pass and releases them on dispose.</summary>
    private sealed class Snapshot : IDisposable
    {
        public List<MMDevice> Devices { get; } = [];
        public List<SessionEntry> Sessions { get; } = [];
        public List<AudioSessionControl> Skipped { get; } = [];

        public void Dispose()
        {
            foreach (var s in Sessions) s.Control.Dispose();
            foreach (var s in Skipped) s.Dispose();
            foreach (var d in Devices) d.Dispose();
        }
    }

    private Snapshot TakeSnapshot()
    {
        var snapshot = new Snapshot();
        try
        {
            foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                snapshot.Devices.Add(device);
                SessionCollection sessions;
                try
                {
                    sessions = device.AudioSessionManager.Sessions;
                }
                catch (Exception)
                {
                    continue; // device went away mid-enumeration
                }

                for (int i = 0; i < sessions.Count; i++)
                {
                    var control = sessions[i];
                    // KeyboardMixer never mixes itself: its own tick sounds would get quieter or
                    // muted along with whatever it was "controlling".
                    if (!TryDescribe(control, out int pid, out var exeName, out var exePath) || pid == Environment.ProcessId)
                    {
                        snapshot.Skipped.Add(control);
                        continue;
                    }
                    snapshot.Sessions.Add(new SessionEntry(control, pid, exeName, exePath));
                }
            }
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
        return snapshot;
    }

    private static bool TryDescribe(AudioSessionControl control, out int pid, out string exeName, out string? exePath)
    {
        pid = 0;
        exeName = "";
        exePath = null;
        try
        {
            if (control.IsSystemSoundsSession || control.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired)
                return false;

            pid = (int)control.GetProcessID;
            // Protected processes (many anti-cheat games) can't be opened, but the session's own
            // identifier still names the executable.
            exePath = ProcessInfo.GetExePath(pid) ?? ProcessInfo.GetExePathFromSessionIdentifier(control.GetSessionIdentifier);
            if (exePath is null) return false;
            exeName = Path.GetFileName(exePath);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
