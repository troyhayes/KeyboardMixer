using KeyboardMixer.Core;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Processes;
using KeyboardMixer.Native;
using KeyboardMixer.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;

namespace KeyboardMixer.Views;

/// <summary>An entry in the dialog's "apps playing audio" list.</summary>
public sealed partial class AppChoice : ObservableObject
{
    public AppChoice(string exeName, string displayName, string? exePath)
    {
        ExeName = exeName;
        DisplayName = displayName;
        ExePath = exePath;
        Icon = BindingItemViewModel.GenericAppIcon;
    }

    public string ExeName { get; }
    public string DisplayName { get; }
    public string? ExePath { get; }

    [ObservableProperty]
    private ImageSource _icon;
}

/// <summary>Add/edit a shortcut: choose modifier keys, the action keys and (for app shortcuts) the target app.</summary>
public sealed partial class ShortcutDialog : ContentDialog
{
    /// <summary>How often the "apps playing audio" list is refreshed while the dialog is open.</summary>
    private static readonly TimeSpan AppRefreshInterval = TimeSpan.FromSeconds(2);

    private readonly IReadOnlyList<Binding> _existing;
    private readonly ObservableCollection<AppChoice> _choices = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refreshTimer;
    private bool _refreshing;
    private bool _refreshFailureLogged;
    private bool _suppressTextChanged;

    /// <summary>The action whose key is being recorded, or null when not recording.</summary>
    private BindingAction? _recording;

    /// <summary>
    /// Captures keys while recording, before Windows or other shortcuts act on them, so recording
    /// Ctrl + Mute doesn't also mute the system. Created on first use, removed when the dialog closes.
    /// </summary>
    private KeyRecorder? _recorder;

    /// <summary>Swallow the key-up of a captured key so it can't click the focused button.</summary>
    private bool _swallowKeyUp;

    internal ShortcutDialog(Binding working, IReadOnlyList<Binding> existing, bool isNew)
    {
        InitializeComponent();
        Result = working;
        _existing = existing;

        Title = working.Target switch
        {
            BindingTarget.FocusedApp => "Edit focused app shortcut",
            BindingTarget.Microphone => "Microphone mute shortcut",
            _ => isNew ? "Add shortcut" : "Edit shortcut",
        };

        if (working.Target == BindingTarget.Microphone)
        {
            // One key that toggles the microphone; no volume keys.
            KeysHint.Text = "Pick the keys to hold, then click the key below and press the key that mutes and unmutes your microphone.";
            UpLabel.Visibility = UpKeyButton.Visibility = Visibility.Collapsed;
            DownLabel.Visibility = DownKeyButton.Visibility = Visibility.Collapsed;
            MuteLabel.Text = "Mute / unmute";
        }

        WinToggle.IsChecked = working.Modifiers.HasFlag(HotkeyModifiers.Win);
        CtrlToggle.IsChecked = working.Modifiers.HasFlag(HotkeyModifiers.Ctrl);
        AltToggle.IsChecked = working.Modifiers.HasFlag(HotkeyModifiers.Alt);
        ShiftToggle.IsChecked = working.Modifiers.HasFlag(HotkeyModifiers.Shift);
        UpdateKeyButtons();

        // Preview (tunneling) events see keys before the focused button or the dialog's own
        // Esc/Enter handling, so any key can be recorded.
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Closed += (_, _) => _recorder?.Dispose();

        if (working.Target != BindingTarget.Application)
        {
            AppSection.Visibility = Visibility.Collapsed;
        }
        else
        {
            SetExeText(working.ExeName ?? "");
            AppList.ItemsSource = _choices;
            Opened += OnOpenedForApps;
            Closed += (_, _) => _refreshTimer?.Stop();
        }

        Validate();
    }

    /// <summary>The edited binding. Only meaningful when the dialog returns Primary.</summary>
    internal Binding Result { get; }

    private void OnModifierToggled(object sender, RoutedEventArgs e)
    {
        var modifiers = HotkeyModifiers.None;
        if (WinToggle.IsChecked == true) modifiers |= HotkeyModifiers.Win;
        if (CtrlToggle.IsChecked == true) modifiers |= HotkeyModifiers.Ctrl;
        if (AltToggle.IsChecked == true) modifiers |= HotkeyModifiers.Alt;
        if (ShiftToggle.IsChecked == true) modifiers |= HotkeyModifiers.Shift;
        Result.Modifiers = modifiers;
        Validate();
    }

    private void SetModifiers(HotkeyModifiers modifiers)
    {
        Result.Modifiers = modifiers;
        WinToggle.IsChecked = modifiers.HasFlag(HotkeyModifiers.Win);
        CtrlToggle.IsChecked = modifiers.HasFlag(HotkeyModifiers.Ctrl);
        AltToggle.IsChecked = modifiers.HasFlag(HotkeyModifiers.Alt);
        ShiftToggle.IsChecked = modifiers.HasFlag(HotkeyModifiers.Shift);
    }

    private void OnKeyButtonClick(object sender, RoutedEventArgs e)
    {
        var action = Enum.Parse<BindingAction>((string)((FrameworkElement)sender).Tag);
        SetRecording(_recording == action ? null : action);
    }

    private void OnKeyButtonLostFocus(object sender, RoutedEventArgs e)
    {
        if (_recording is null) return;
        SetRecording(null);
    }

    private void SetRecording(BindingAction? action)
    {
        _recording = action;
        if (action is null)
        {
            _recorder?.Disarm();
        }
        else
        {
            if (_recorder is null)
            {
                _recorder = new KeyRecorder(DispatcherQueue);
                _recorder.KeyRecorded += OnKeyRecorded;
                _recorder.Cancelled += () => SetRecording(null);
            }
            // If the hook can't be installed, OnPreviewKeyDown still records keys inside the dialog.
            _recorder.Arm();
        }
        UpdateKeyButtons();
    }

    private void OnKeyRecorded(int vk, HotkeyModifiers held)
    {
        if (_recording is not BindingAction action) return;
        // If modifiers are held while pressing the key, take those as the shortcut's modifiers.
        if (held != HotkeyModifiers.None) SetModifiers(held);
        Result.SetKey(action, vk);
        SetRecording(null);
        Validate();
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recording is not BindingAction action) return;
        e.Handled = true;

        int vk = (int)e.Key;
        if (e.Key == VirtualKey.Escape)
        {
            _recording = null;
            UpdateKeyButtons();
            return;
        }
        if (!VirtualKeys.IsAllowed(vk)) return; // a modifier on its own: keep waiting for the main key

        // If modifiers are held while pressing the key, take those as the shortcut's modifiers.
        var held = HeldModifiers();
        if (held != HotkeyModifiers.None) SetModifiers(held);

        Result.SetKey(action, vk);
        _recording = null;
        _swallowKeyUp = true;
        UpdateKeyButtons();
        Validate();
    }

    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!_swallowKeyUp) return;
        e.Handled = true;
        _swallowKeyUp = false;
    }

    private static HotkeyModifiers HeldModifiers()
    {
        static bool Down(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

        var modifiers = HotkeyModifiers.None;
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) modifiers |= HotkeyModifiers.Win;
        if (Down(VirtualKey.Control)) modifiers |= HotkeyModifiers.Ctrl;
        if (Down(VirtualKey.Menu)) modifiers |= HotkeyModifiers.Alt;
        if (Down(VirtualKey.Shift)) modifiers |= HotkeyModifiers.Shift;
        return modifiers;
    }

    private void OnClearMuteClick(object sender, RoutedEventArgs e)
    {
        Result.MuteKey = 0;
        _recording = null;
        UpdateKeyButtons();
        Validate();
    }

    private void OnResetKeysClick(object sender, RoutedEventArgs e)
    {
        Result.ResetKeys();
        _recording = null;
        UpdateKeyButtons();
        Validate();
    }

    private void UpdateKeyButtons()
    {
        if (_recording is null) _recorder?.Disarm(); // every way of ending recording comes through here

        UpKeyButton.Content = KeyLabel(BindingAction.VolumeUp);
        DownKeyButton.Content = KeyLabel(BindingAction.VolumeDown);
        MuteKeyButton.Content = KeyLabel(BindingAction.ToggleMute);
        bool isMicrophone = Result.Target == BindingTarget.Microphone;
        ClearMuteButton.Visibility = Result.MuteKey == 0 || isMicrophone ? Visibility.Collapsed : Visibility.Visible;
        ResetKeysButton.Visibility = isMicrophone || (Result.UsesMediaKeys && Result.MuteKey != 0) ? Visibility.Collapsed : Visibility.Visible;
    }

    private string KeyLabel(BindingAction action)
    {
        if (_recording == action) return "Press a key…";
        int vk = Result.GetKey(action);
        return vk == 0 ? "None" : VirtualKeys.GetName(vk);
    }

    private void OnExeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged) return;

        string text = ExeBox.Text.Trim().Trim('"');
        if (AppList.SelectedItem is AppChoice selected && ExeName.Matches(selected.ExeName, text))
            return;

        AppList.SelectedItem = null;
        Result.ExeName = text;
        bool valid = text.Length > 0 && ExeName.IsValid(text);
        Result.ExePath = valid && Path.IsPathRooted(text) && File.Exists(text) ? text : null;
        Result.DisplayName = valid ? ProcessInfo.GetDisplayName(Result.ExePath, ExeName.Normalize(text)) : null;
        Validate();
    }

    private void OnAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (AppList.SelectedItem is not AppChoice choice) return;
        Result.ExeName = choice.ExeName;
        Result.DisplayName = choice.DisplayName;
        Result.ExePath = choice.ExePath;
        SetExeText(choice.ExeName);
        Validate();
    }

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                CommitButtonText = "Choose",
            };
            picker.FileTypeFilter.Add(".exe");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            AppList.SelectedItem = null;
            string exe = Path.GetFileName(file.Path);
            Result.ExeName = exe;
            Result.ExePath = file.Path;
            Result.DisplayName = ProcessInfo.GetDisplayName(file.Path, exe);
            SetExeText(exe);
            Validate();
        }
        catch (Exception ex)
        {
            Log.Error("File picker failed", ex);
        }
    }

    private async void OnOpenedForApps(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        await RefreshAppsAsync(firstLoad: true);

        // Keep the list current so you can leave the dialog open, start an app, and pick it.
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = AppRefreshInterval;
        _refreshTimer.IsRepeating = true;
        _refreshTimer.Tick += async (_, _) => await RefreshAppsAsync(firstLoad: false);
        _refreshTimer.Start();
    }

    /// <summary>
    /// Updates the list in place: adds apps that started playing, removes ones whose audio went
    /// away, and leaves the rest (and the scroll position) alone. The selected app is never
    /// removed out from under you.
    /// </summary>
    private async Task RefreshAppsAsync(bool firstLoad)
    {
        if (_refreshing) return;
        _refreshing = true;
        if (firstLoad) LoadingRing.IsActive = true;
        try
        {
            // KeyboardMixer's own audio is never listed (the audio service skips it).
            var apps = await App.Current.Audio.RunAsync(audio => audio.GetApps());

            var present = apps.Select(a => a.ExeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = _choices.Count - 1; i >= 0; i--)
            {
                if (!present.Contains(_choices[i].ExeName) && !ReferenceEquals(_choices[i], AppList.SelectedItem))
                    _choices.RemoveAt(i);
            }

            var added = new List<AppChoice>();
            foreach (var app in apps)
            {
                if (_choices.Any(c => string.Equals(c.ExeName, app.ExeName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var choice = new AppChoice(app.ExeName, app.DisplayName, app.ExePath);
                int index = 0;
                while (index < _choices.Count &&
                       string.Compare(_choices[index].DisplayName, choice.DisplayName, StringComparison.CurrentCultureIgnoreCase) <= 0)
                    index++;
                _choices.Insert(index, choice);
                added.Add(choice);
            }

            NoAppsText.Visibility = _choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            AppList.Visibility = _choices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (firstLoad)
            {
                var current = _choices.FirstOrDefault(c => ExeName.Matches(c.ExeName, Result.ExeName));
                if (current is not null) AppList.SelectedItem = current;
            }

            foreach (var choice in added)
            {
                var icon = await App.Current.Icons.GetAsync(choice.ExePath);
                if (icon is not null) choice.Icon = icon;
            }
        }
        catch (Exception ex)
        {
            // The timer retries every couple of seconds; one log entry is enough.
            if (!_refreshFailureLogged)
            {
                _refreshFailureLogged = true;
                Log.Error("Couldn't list audio apps", ex);
            }
            if (_choices.Count == 0) NoAppsText.Visibility = Visibility.Visible;
        }
        finally
        {
            LoadingRing.IsActive = false;
            _refreshing = false;
        }
    }

    private void SetExeText(string text)
    {
        _suppressTextChanged = true;
        ExeBox.Text = text;
        _suppressTextChanged = false;
    }

    private void Validate()
    {
        var result = BindingValidator.Validate(Result, _existing);
        IsPrimaryButtonEnabled = result.IsValid;

        // Don't nag about the app before the user has had a chance to pick one.
        bool appNotChosenYet = Result.Target == BindingTarget.Application && string.IsNullOrWhiteSpace(Result.ExeName);
        bool micKeyNotChosenYet = Result.Target == BindingTarget.Microphone && Result.MuteKey == 0;
        ErrorBar.Message = result.Error ?? "";
        ErrorBar.IsOpen = !result.IsValid && !micKeyNotChosenYet &&
            !(appNotChosenYet && BindingValidator.ValidateKeys(Result) is null);
    }
}
