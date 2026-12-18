using CommunityToolkit.Mvvm.ComponentModel;
using KeyboardMixer.Core.Hotkeys;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace KeyboardMixer.ViewModels;

/// <summary>One shortcut card on the Shortcuts page.</summary>
public sealed partial class BindingItemViewModel : ObservableObject
{
    internal static readonly ImageSource GenericAppIcon = new SvgImageSource(new Uri("ms-appx:///Assets/generic-app.svg"));

    private readonly Action _save;
    private string? _iconPath; // the path the current icon was loaded from

    internal BindingItemViewModel(Binding model, Action save)
    {
        Model = model;
        _save = save;
        Icon = GenericAppIcon;
        _ = LoadIconAsync();
    }

    internal Binding Model { get; }

    public string Title => Model.Describe();

    public string Subtitle => Model.Target switch
    {
        BindingTarget.FocusedApp => "Changes the volume of the app you're currently using.",
        BindingTarget.Microphone => Model.MuteKey == 0
            ? "No shortcut yet. Set one to mute and unmute your microphone from anywhere."
            : "Mutes and unmutes your microphone. A rising or falling tone tells you which.",
        _ => Model.ExeName ?? "",
    };

    /// <summary>For the microphone shortcut: whether a key has been chosen, so it can be switched on.</summary>
    public bool HasKey => Model.GetKeys().Any();

    /// <summary>Key chips: the modifiers, then "Volume" for the media keys or the custom keys, e.g. "F10 / F9 / F11".</summary>
    public IReadOnlyList<string> Keys => HasKey ? [.. Model.Modifiers.ToKeyNames(), ActionKeysChip] : ["Not set"];

    public string KeysDescription => Model.DescribeKeys();

    private string ActionKeysChip => Model.UsesMediaKeys
        ? "Volume"
        : string.Join(" / ", Model.GetKeys().Select(k => VirtualKeys.GetName(k.Key)));

    [ObservableProperty]
    private ImageSource _icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    public bool HasError => Error is not null;

    public bool Enabled
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged();
            _save();
        }
    }

    /// <summary>Reloads the icon if the shortcut's saved path has changed (for example after an app update).</summary>
    internal void RefreshIcon()
    {
        if (!string.Equals(_iconPath, Model.ExePath, StringComparison.OrdinalIgnoreCase)) _ = LoadIconAsync();
    }

    private async Task LoadIconAsync()
    {
        if (Model.Target != BindingTarget.Application) return;
        string? path = Model.ExePath;
        _iconPath = path;
        if (!string.IsNullOrEmpty(path) && !File.Exists(path))
        {
            // The app moved; once the new path is saved, RefreshIcon loads the icon from it.
            _ = App.Current.PathRepair.RepairAsync(Model);
            return;
        }
        var icon = await App.Current.Icons.GetAsync(path);
        if (icon is not null && _iconPath == path) Icon = icon;
    }
}
