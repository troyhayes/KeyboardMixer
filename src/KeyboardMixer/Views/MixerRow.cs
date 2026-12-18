using CommunityToolkit.Mvvm.ComponentModel;
using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Services;
using KeyboardMixer.ViewModels;
using Microsoft.UI.Xaml.Media;

namespace KeyboardMixer.Views;

/// <summary>One app in the flyout's expanded mixer: icon (click to mute), name and a volume slider.</summary>
public sealed partial class MixerRow : ObservableObject
{
    private readonly VolumeAdjuster _adjuster;

    /// <summary>Set while the volume is updated from the audio system, not by the user.</summary>
    private bool _quiet;

    internal MixerRow(AudioApp app, AudioWorker audio)
    {
        ExeName = app.ExeName;
        ExePath = app.ExePath;
        DisplayName = app.DisplayName;
        _icon = BindingItemViewModel.GenericAppIcon;
        _adjuster = new VolumeAdjuster(audio);
        _adjuster.SetTarget(app.ExeName, app.ExePath);
        _adjuster.Applied += change =>
        {
            if (change.VolumePercent is not null) IsMuted = change.IsMuted;
        };
        Update(app);
    }

    public string ExeName { get; }
    public string? ExePath { get; }
    public string DisplayName { get; }

    [ObservableProperty]
    private ImageSource _icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LevelText), nameof(SliderOpacity))]
    private double _volume;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LevelText), nameof(SliderOpacity))]
    private bool _isMuted;

    public string LevelText => IsMuted ? "Muted" : ((int)Math.Round(Volume)).ToString();

    public double SliderOpacity => IsMuted ? 0.4 : 1.0;

    /// <summary>Raised when the user changes this row, so the flyout can stay open.</summary>
    internal event Action? UserChanged;

    /// <summary>Takes the latest level from the audio system, unless the user is mid-change.</summary>
    internal void Update(AudioApp app)
    {
        if (_adjuster.IsBusy) return;
        _quiet = true;
        Volume = app.VolumePercent;
        _quiet = false;
        IsMuted = app.IsMuted;
    }

    partial void OnVolumeChanged(double value)
    {
        if (_quiet) return;
        int volume = (int)Math.Round(value);
        if (volume > 0) IsMuted = false; // moving the volume unmutes, as in Windows
        _adjuster.Request(volume);
        UserChanged?.Invoke();
    }

    /// <summary>Clicking the icon mutes or unmutes the app.</summary>
    public async void ToggleMute()
    {
        UserChanged?.Invoke();
        try
        {
            string exe = ExeName;
            string? path = ExePath;
            var change = await App.Current.Audio.RunAsync(a => a.ToggleMute(exe, path));
            if (change.VolumePercent is int volume)
            {
                _quiet = true;
                Volume = volume;
                _quiet = false;
                IsMuted = change.IsMuted;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Mute from the flyout mixer failed", ex);
        }
    }

    internal async Task LoadIconAsync()
    {
        var icon = await App.Current.Icons.GetAsync(ExePath);
        if (icon is not null) Icon = icon;
    }
}
