using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Processes;
using System.Text.Json.Serialization;

namespace KeyboardMixer.Core.Settings;

public enum FlyoutMonitor
{
    Primary,
    WithCursor,
    WithFocusedWindow,
}

public enum FlyoutPosition
{
    BottomCenter,
    TopCenter,
    BottomRight,
    BottomLeft,
    TopRight,
    TopLeft,
}

/// <summary>When to play a short tick on a volume change.</summary>
public enum FeedbackSound
{
    Off,
    /// <summary>Only while an exclusive-fullscreen game is running, where no window can draw over it.</summary>
    WhenFlyoutHidden,
    Always,
}

public sealed class FlyoutSettings
{
    public FlyoutMonitor Monitor { get; set; } = FlyoutMonitor.Primary;
    public FlyoutPosition Position { get; set; } = FlyoutPosition.BottomCenter;
    public FeedbackSound Sound { get; set; } = FeedbackSound.Off;

    /// <summary>Open the flyout already expanded, listing every app playing audio.</summary>
    public bool AlwaysShowAllApps { get; set; }
}

/// <summary>Which microphones the mute shortcut affects.</summary>
public enum MicrophoneScope
{
    /// <summary>The default recording device (and the default communications device, if different).</summary>
    DefaultMicrophone,
    AllMicrophones,
}

public sealed class MicrophoneSettings
{
    public Binding Shortcut { get; set; } = Binding.CreateMicrophone();
    public MicrophoneScope Scope { get; set; } = MicrophoneScope.DefaultMicrophone;
}

public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>Percentage points to change per key press.</summary>
    public int VolumeStep { get; set; } = 2;

    /// <summary>
    /// When the focused app isn't playing audio, the focused-app shortcut controls the most
    /// recently focused app that is.
    /// </summary>
    public bool FocusedAppFallback { get; set; }

    /// <summary>Start in the tray instead of showing the settings window when launched manually.</summary>
    public bool LaunchMinimized { get; set; }

    public FlyoutSettings Flyout { get; set; } = new();

    /// <summary>Record every shortcut press and flyout in log.txt, for tracking down problems.</summary>
    public bool DetailedLogging { get; set; } = true;

    public List<Binding> Bindings { get; set; } = [];

    public MicrophoneSettings Microphone { get; set; } = new();

    /// <summary>Every shortcut to register: the app shortcuts plus the microphone mute shortcut.</summary>
    [JsonIgnore]
    public IEnumerable<Binding> AllShortcuts => Bindings.Append(Microphone.Shortcut);

    [JsonIgnore]
    public Binding FocusedAppBinding => Bindings.First(b => b.Target == BindingTarget.FocusedApp);

    [JsonIgnore]
    public IEnumerable<Binding> AppBindings => Bindings.Where(b => b.Target == BindingTarget.Application);

    public static AppSettings CreateDefault()
    {
        var settings = new AppSettings();
        settings.Normalize();
        return settings;
    }

    /// <summary>
    /// Repairs values from an older or hand-edited file: clamps ranges, guarantees exactly one
    /// focused-app binding, and drops broken or duplicate entries.
    /// </summary>
    public void Normalize()
    {
        Version = CurrentVersion;
        VolumeStep = VolumeMath.ClampStep(VolumeStep);
        Flyout ??= new FlyoutSettings();
        if (!Enum.IsDefined(Flyout.Monitor)) Flyout.Monitor = FlyoutMonitor.Primary;
        if (!Enum.IsDefined(Flyout.Position)) Flyout.Position = FlyoutPosition.BottomCenter;
        if (!Enum.IsDefined(Flyout.Sound)) Flyout.Sound = FeedbackSound.Off;

        var seenIds = new HashSet<Guid>();
        var cleaned = new List<Binding>();
        Binding? focused = null;

        foreach (var b in Bindings ?? [])
        {
            if (b is null || b.Target == BindingTarget.Microphone) continue; // the mic shortcut lives in Microphone
            if (b.Id == Guid.Empty || !seenIds.Add(b.Id)) b.Id = Guid.NewGuid();
            b.Modifiers &= HotkeyModifiers.Alt | HotkeyModifiers.Ctrl | HotkeyModifiers.Shift | HotkeyModifiers.Win;
            if (!VirtualKeys.IsAllowed(b.UpKey) || !VirtualKeys.IsAllowed(b.DownKey) ||
                (b.MuteKey != 0 && !VirtualKeys.IsAllowed(b.MuteKey)))
                b.ResetKeys();

            if (b.Target == BindingTarget.FocusedApp)
            {
                if (focused is not null) continue; // keep only the first
                b.ExeName = null;
                b.DisplayName = null;
                b.ExePath = null;
                focused = b;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(b.ExeName) || !ExeName.IsValid(b.ExeName)) continue;
                b.ExeName = ExeName.Normalize(b.ExeName);
            }
            cleaned.Add(b);
        }

        if (focused is null)
        {
            focused = new Binding { Target = BindingTarget.FocusedApp, Modifiers = HotkeyModifiers.Ctrl };
            cleaned.Insert(0, focused);
        }
        else if (cleaned[0] != focused)
        {
            cleaned.Remove(focused);
            cleaned.Insert(0, focused);
        }

        Bindings = cleaned;

        Microphone ??= new MicrophoneSettings();
        if (!Enum.IsDefined(Microphone.Scope)) Microphone.Scope = MicrophoneScope.DefaultMicrophone;
        var mic = Microphone.Shortcut ??= Binding.CreateMicrophone();
        mic.Target = BindingTarget.Microphone;
        mic.UpKey = 0;
        mic.DownKey = 0;
        mic.ExeName = null;
        mic.DisplayName = null;
        mic.ExePath = null;
        mic.Modifiers &= HotkeyModifiers.Alt | HotkeyModifiers.Ctrl | HotkeyModifiers.Shift | HotkeyModifiers.Win;
        if (mic.MuteKey != 0 && !VirtualKeys.IsAllowed(mic.MuteKey)) mic.MuteKey = 0;
        if (mic.Id == Guid.Empty || !seenIds.Add(mic.Id)) mic.Id = Guid.NewGuid();
    }
}
