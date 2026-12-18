using System.Runtime.InteropServices;
using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Hotkeys;
using static KeyboardMixer.Native.Win32;

namespace KeyboardMixer.Services;

/// <summary>
/// A short tick played on a volume change, for when the flyout can't be seen.
///
/// - Up is a higher tick, down a lower one, and mute a quick double tick.
/// - The tick gets louder or quieter with the app's new volume, so you can hear roughly where it is.
/// - Reaching 0% or 100% plays a different two-note sound (falling at 0%, rising at 100%) so the
///   limits are obvious. A press that changes nothing (no audio, unknown app) plays the 0% sound.
/// - The microphone shortcut has its own lower, longer sounds: falling for muted, rising for
///   unmuted, and a single low note when there's no microphone. These always play: they're the
///   only feedback the microphone shortcut gives.
///
/// Sounds are generated on first use into unmanaged memory (PlaySound with SND_ASYNC reads the
/// buffer after the call returns, so it must never move or be freed) and cached for the life of
/// the process. Only used from the UI thread.
/// </summary>
internal static class TickSound
{
    private const int SampleRate = 44100;

    // Loudness range in dBFS. Steps are spread evenly in decibels, which sounds even to the ear.
    private const double QuietestDb = -32;
    private const double LoudestDb = -10;
    private const double ZeroLimitDb = -20; // 0% must still be audible

    private const double MicrophoneDb = -14;

    private enum Kind { Up, Down, Mute, AtZero, AtMax, MicMuted, MicUnmuted, NoMicrophone }

    private static readonly Dictionary<(Kind, int), nint> s_cache = [];

    /// <param name="volumePercent">The app's volume after the change, or null if it isn't playing audio.</param>
    public static void Play(BindingAction action, int? volumePercent)
    {
        try
        {
            int level = Math.Clamp(volumePercent ?? 0, 0, 100);
            var kind = action switch
            {
                // Nothing changed (the app isn't playing audio, or couldn't be identified): play
                // the same "bump" as hitting 0% so a press never sounds like it worked.
                _ when volumePercent is null => Kind.AtZero,
                BindingAction.ToggleMute => Kind.Mute,
                _ when volumePercent == 100 => Kind.AtMax,
                _ when volumePercent == 0 => Kind.AtZero,
                BindingAction.VolumeUp => Kind.Up,
                _ => Kind.Down,
            };

            if (!s_cache.TryGetValue((kind, level), out nint sound))
                s_cache[(kind, level)] = sound = Build(kind, level);

            // SND_ASYNC also cuts off a tick still playing, so holding a key doesn't pile them up.
            PlaySound(sound, 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't play the tick sound", ex);
        }
    }

    /// <summary>
    /// Plays 20 ms of silence and waits for it. Windows only creates an app's audio session the
    /// first time it plays something; this makes KeyboardMixer's exist so its volume can be reset.
    /// </summary>
    public static void PlaySilenceAndWait()
    {
        const int samples = SampleRate / 50;
        int dataBytes = samples * sizeof(short);
        using var stream = new MemoryStream(44 + dataBytes);
        using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(SampleRate); w.Write(SampleRate * sizeof(short)); w.Write((short)sizeof(short)); w.Write((short)16);
            w.Write("data"u8); w.Write(dataBytes);
            w.Write(new byte[dataBytes]);
        }
        var bytes = stream.ToArray();
        nint buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            PlaySound(buffer, 0, SND_MEMORY | SND_NODEFAULT); // synchronous, so the buffer can be freed after
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Plays the microphone shortcut's sound for the new state.</summary>
    public static void PlayMicrophone(MicrophoneChange change)
    {
        var kind = change.DeviceCount == 0 ? Kind.NoMicrophone : change.IsMuted ? Kind.MicMuted : Kind.MicUnmuted;
        try
        {
            if (!s_cache.TryGetValue((kind, 0), out nint sound))
                s_cache[(kind, 0)] = sound = Build(kind, 0);
            PlaySound(sound, 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't play the microphone sound", ex);
        }
    }

    private static double Amplitude(Kind kind, int level)
    {
        if (kind is Kind.MicMuted or Kind.MicUnmuted or Kind.NoMicrophone) return Math.Pow(10, MicrophoneDb / 20);
        double db = kind == Kind.AtZero
            ? ZeroLimitDb
            : QuietestDb + (LoudestDb - QuietestDb) * Math.Max(level, 1) / 100.0;
        return Math.Pow(10, db / 20);
    }

    /// <summary>A 16-bit mono WAV made of one or two short decaying sine notes.</summary>
    private static nint Build(Kind kind, int level)
    {
        // (frequency Hz, length s) per note; limits are longer, two-note "bumps".
        (double Hz, double Seconds)[] notes = kind switch
        {
            Kind.Up => [(1760, 0.035)],
            Kind.Down => [(1175, 0.035)],
            Kind.Mute => [(990, 0.035), (990, 0.035)],
            Kind.AtMax => [(1760, 0.045), (2637, 0.07)],
            Kind.MicMuted => [(659, 0.08), (440, 0.11)],
            Kind.MicUnmuted => [(440, 0.08), (659, 0.11)],
            Kind.NoMicrophone => [(294, 0.16)],
            _ => [(880, 0.045), (587, 0.07)], // AtZero
        };
        const double gapSeconds = 0.03;
        double amplitude = Amplitude(kind, level);
        // Longer notes decay more slowly so the limit sounds ring a little.
        bool isLimit = kind is Kind.AtMax or Kind.AtZero;
        bool isMic = kind is Kind.MicMuted or Kind.MicUnmuted or Kind.NoMicrophone;

        var samples = new List<short>();
        for (int n = 0; n < notes.Length; n++)
        {
            if (n > 0) samples.AddRange(new short[(int)(SampleRate * gapSeconds)]);
            var (hz, seconds) = notes[n];
            int count = (int)(SampleRate * seconds);
            double decayTime = isMic ? 0.06 : isLimit ? 0.018 : 0.008;
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / SampleRate;
                double attack = Math.Min(1.0, i / (SampleRate * 0.002)); // 2 ms fade-in avoids a click
                double release = Math.Min(1.0, (count - i) / (SampleRate * 0.003)); // and a 3 ms fade-out
                double envelope = attack * release * Math.Exp(-t / decayTime);
                samples.Add((short)(Math.Sin(2 * Math.PI * hz * t) * envelope * amplitude * short.MaxValue));
            }
        }

        int dataBytes = samples.Count * sizeof(short);
        using var stream = new MemoryStream(44 + dataBytes);
        using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(SampleRate); w.Write(SampleRate * sizeof(short)); w.Write((short)sizeof(short)); w.Write((short)16);
            w.Write("data"u8); w.Write(dataBytes);
            foreach (var s in samples) w.Write(s);
        }

        var bytes = stream.ToArray();
        nint buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return buffer;
    }
}
