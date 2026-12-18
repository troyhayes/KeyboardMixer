using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Flyout;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Processes;
using KeyboardMixer.Core.Settings;
using KeyboardMixer.Native;
using System.Collections.ObjectModel;
using KeyboardMixer.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT.Interop;
using static KeyboardMixer.Native.Win32;

namespace KeyboardMixer.Views;

/// <summary>
/// The on-screen volume indicator. It never takes focus (WS_EX_NOACTIVATE), never shows in
/// Alt+Tab or the taskbar (WS_EX_TOOLWINDOW), and hides itself after a short delay.
///
/// Being "always on top" isn't enough over games: borderless games are often topmost too, and
/// among topmost windows the most recently activated one wins, so the flyout pushes itself to the
/// top of the topmost band every time it shows, and keeps doing so while it's visible in case
/// the game raises itself again. Nothing can draw over a game in true exclusive fullscreen; for
/// that case there's an optional tick sound instead.
///
/// It also works with the mouse, like the Windows volume flyout: drag or click the slider, scroll
/// over it, or click the icon to mute. It stays open while the mouse is over it. Mouse changes
/// never play the tick sound; only shortcuts do.
///
/// The arrow at the top right expands it into a small mixer with every other app playing audio,
/// each with its own slider. It grows away from the screen edge it sits on (upward at the bottom
/// of the screen, downward at the top) and collapses again when the flyout hides.
/// </summary>
public sealed partial class FlyoutWindow : Window
{
    private const double WidthDip = 320;
    private const double HeightDip = 72;
    private const double MarginDip = 16;
    private const double MixerRowDip = 56;
    private const int MaxVisibleMixerRows = 6;
    private const string GlyphVolume = "\uE767";
    private const string GlyphMute = "\uE74F";
    private const string GlyphChevronUp = "\uE70E";
    private const string GlyphChevronDown = "\uE70D";
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RaiseInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MixerRefreshInterval = TimeSpan.FromSeconds(2);

    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _hideTimer;
    private readonly DispatcherQueueTimer _raiseTimer;
    private readonly DispatcherQueueTimer _mixerTimer;
    private string? _currentIconPath;
    private bool _isShown;
    private bool _raiseFailureLogged;

    /// <summary>
    /// Mouse changes to the app in the main row. Its target is null when there's nothing to
    /// control (preview, app not playing audio, app not identified).
    /// </summary>
    private readonly VolumeAdjuster _main;

    /// <summary>Set while code (not the user) moves the slider, so ValueChanged ignores it.</summary>
    private bool _updatingSlider;
    private bool _pointerDown;
    private double _wheelRemainder;

    // Expanded mixer
    private readonly ObservableCollection<MixerRow> _rows = [];
    private bool _expanded;
    private bool _refreshingMixer;

    // Where the flyout was placed when it appeared; resizing for the mixer keeps it there.
    private DisplayArea? _area;
    private bool _growsUp = true;

    public FlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
        exStyle = (exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, (nint)exStyle);

        unsafe
        {
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &corner, sizeof(int));
        }

        SystemBackdrop = new AlwaysActiveAcrylicBackdrop();

        _hideTimer = DispatcherQueue.CreateTimer();
        _hideTimer.Interval = HideDelay;
        _hideTimer.IsRepeating = false;
        _hideTimer.Tick += (_, _) => OnHideTimer();

        _raiseTimer = DispatcherQueue.CreateTimer();
        _raiseTimer.Interval = RaiseInterval;
        _raiseTimer.IsRepeating = true;
        _raiseTimer.Tick += (_, _) => BringToTop();

        _mixerTimer = DispatcherQueue.CreateTimer();
        _mixerTimer.Interval = MixerRefreshInterval;
        _mixerTimer.IsRepeating = true;
        _mixerTimer.Tick += async (_, _) => await RefreshMixerAsync();

        _main = new VolumeAdjuster(App.Current.Audio);
        _main.Applied += change =>
        {
            if (change.VolumePercent is int volume) ShowLevel(volume, change.IsMuted);
            else UpdateDisplay(change, moveSlider: false); // the app's audio went away
        };

        VolumeSlider.ValueChanged += OnSliderValueChanged;
        // handledEventsToo: sliders handle their own pointer events, but we still need to see
        // them to keep the flyout open while anything in it is being dragged.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _pointerDown = true), true);
        Root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => OnPointerUp()), true);
        Root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => OnPointerUp()), true);
        Root.PointerExited += (_, _) => KeepOpen(); // full delay after the mouse leaves
        // Only over the main row: over the mixer list the wheel scrolls the list.
        MainRow.PointerWheelChanged += OnPointerWheelChanged;
        IconArea.Tapped += OnIconTapped;
        ExpandButton.Click += (_, _) => SetExpanded(!_expanded);
        MixerList.ItemsSource = _rows;
        MixerScroll.MaxHeight = MaxVisibleMixerRows * MixerRowDip;

        // Never actually close: the app reuses this window. App.ExitApp disposes the process.
        AppWindow.Closing += (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                HideFlyout();
            }
        };
    }

    private bool _allowClose;

    public new void Close()
    {
        _allowClose = true;
        _mixerTimer.Stop();
        base.Close();
    }

    /// <param name="action">The key that caused the change, for the tick sound; null shows it silently.</param>
    internal void ShowChange(VolumeChange change, BindingAction? action = null)
    {
        bool controllable = change.VolumePercent is not null && !string.IsNullOrEmpty(change.ExeName);
        string? previousTarget = _main.ExeName;
        _main.SetTarget(controllable ? change.ExeName : null, change.ExePath);

        UpdateDisplay(change, moveSlider: true);
        _ = UpdateIconAsync(change.ExePath);

        var foreground = ForegroundWindowState.Capture();
        Log.Detail($"Flyout: {change.DisplayName} {VolumeText.Text}; {foreground}");
        if (action is BindingAction a && ShouldTick(foreground)) TickSound.Play(a, change.VolumePercent);

        ShowFlyout();

        // The mixer lists every app except the one in the main row.
        if (_expanded && !ExeName.Matches(previousTarget, _main.ExeName)) _ = RefreshMixerAsync();
    }

    /// <param name="moveSlider">False while the user is dragging, so a late result can't yank the thumb back.</param>
    private void UpdateDisplay(VolumeChange change, bool moveSlider)
    {
        AppName.Text = change.DisplayName;

        if (change.VolumePercent is int volume)
        {
            if (moveSlider) SetSliderQuietly(volume);
            VolumeSlider.Visibility = Visibility.Visible;
            NoAudioText.Visibility = Visibility.Collapsed;
            ShowLevel(volume, change.IsMuted);
        }
        else
        {
            VolumeSlider.Visibility = Visibility.Collapsed;
            NoAudioText.Visibility = Visibility.Visible;
            VolumeText.Text = "";
            FallbackIcon.Glyph = GlyphVolume;
        }
    }

    private void ShowLevel(int volume, bool muted)
    {
        VolumeSlider.Opacity = muted ? 0.4 : 1.0;
        VolumeText.Text = muted ? "Muted" : volume.ToString();
        FallbackIcon.Glyph = muted || volume == 0 ? GlyphMute : GlyphVolume;
    }

    private void SetSliderQuietly(int volume)
    {
        _updatingSlider = true;
        VolumeSlider.Value = volume;
        _updatingSlider = false;
    }

    private void OnSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _main.ExeName is null) return;
        RequestVolume((int)Math.Round(e.NewValue));
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_main.ExeName is null || VolumeSlider.Visibility != Visibility.Visible) return;
        e.Handled = true;

        // One notch (120) is one volume step. Touchpads send smaller deltas, so add them up.
        _wheelRemainder += e.GetCurrentPoint(MainRow).Properties.MouseWheelDelta / 120.0;
        int notches = (int)_wheelRemainder;
        if (notches == 0) return;
        _wheelRemainder -= notches;

        int current = _main.Pending ?? (int)Math.Round(VolumeSlider.Value);
        int next = Math.Clamp(current + notches * App.Current.Settings.Current.VolumeStep, 0, 100);
        SetSliderQuietly(next);
        RequestVolume(next);
    }

    private async void OnIconTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_main.ExeName is not string exe) return;
        string? path = _main.ExePath;
        KeepOpen();
        try
        {
            var change = await App.Current.Audio.RunAsync(audio => audio.ToggleMute(exe, path));
            if (_main.ExeName == exe) UpdateDisplay(change, moveSlider: true);
        }
        catch (Exception ex)
        {
            Log.Error("Mute from the flyout failed", ex);
        }
    }

    private void OnPointerUp()
    {
        _pointerDown = false;
        KeepOpen();
    }

    /// <summary>Shows the new level right away and queues it for the audio thread.</summary>
    private void RequestVolume(int volume)
    {
        ShowLevel(volume, muted: false); // moving the volume unmutes, as in Windows
        KeepOpen();
        _main.Request(volume);
    }

    private void SetExpanded(bool expanded)
    {
        if (_expanded == expanded) return;
        _expanded = expanded;
        MixerPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateExpandButton();
        KeepOpen();

        if (expanded)
        {
            _ = RefreshMixerAsync();
            _mixerTimer.Start();
        }
        else
        {
            _mixerTimer.Stop();
            _rows.Clear();
            Resize();
        }
    }

    /// <summary>
    /// Updates the mixer in place: adds apps that started playing, removes ones that stopped,
    /// moves the rest to the latest volume (unless being dragged), and resizes the flyout to fit.
    /// </summary>
    private async Task RefreshMixerAsync()
    {
        if (!_expanded || _refreshingMixer) return;
        _refreshingMixer = true;
        try
        {
            string? mainExe = _main.ExeName;
            var apps = (await App.Current.Audio.RunAsync(audio => audio.GetApps()))
                .Where(a => !ExeName.Matches(a.ExeName, mainExe))
                .ToList();
            if (!_expanded) return;

            var wanted = apps.Select(a => a.ExeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = _rows.Count - 1; i >= 0; i--)
                if (!wanted.Contains(_rows[i].ExeName)) _rows.RemoveAt(i);

            for (int i = 0; i < apps.Count; i++)
            {
                var app = apps[i];
                int existing = -1;
                for (int j = 0; j < _rows.Count; j++)
                    if (string.Equals(_rows[j].ExeName, app.ExeName, StringComparison.OrdinalIgnoreCase)) { existing = j; break; }

                if (existing < 0)
                {
                    var row = new MixerRow(app, App.Current.Audio);
                    row.UserChanged += KeepOpen;
                    _rows.Insert(i, row);
                    _ = row.LoadIconAsync();
                }
                else
                {
                    if (existing != i) _rows.Move(existing, i);
                    _rows[i].Update(app);
                }
            }

            NoOtherAppsText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MixerScroll.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Resize();
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't refresh the flyout mixer", ex);
        }
        finally
        {
            _refreshingMixer = false;
        }
    }

    private void UpdateExpandButton()
    {
        // The arrow points the way the flyout will move: toward the mixer to open it, back to close it.
        bool pointUp = _growsUp != _expanded;
        ExpandGlyph.Glyph = pointUp ? GlyphChevronUp : GlyphChevronDown;
        string label = _expanded ? "Hide other apps" : "Show all apps";
        ToolTipService.SetToolTip(ExpandButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandButton, label);
    }

    /// <summary>Puts the mixer on the side away from the screen edge the flyout sits on.</summary>
    private void ApplyGrowDirection()
    {
        Grid.SetRow(MixerPanel, _growsUp ? 0 : 2);
        // The divider sits between the mixer and the main row.
        MixerPanel.Children.Remove(MixerDivider);
        if (_growsUp) MixerPanel.Children.Add(MixerDivider);
        else MixerPanel.Children.Insert(0, MixerDivider);
        UpdateExpandButton();
    }

    private void KeepOpen()
    {
        if (!_isShown) return;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void OnHideTimer()
    {
        // Don't disappear while the mouse is on the flyout or dragging one of its sliders.
        if (_pointerDown || IsCursorOverFlyout())
        {
            KeepOpen();
            return;
        }
        HideFlyout();
    }

    private bool IsCursorOverFlyout() =>
        GetCursorPos(out var p) && GetWindowRect(_hwnd, out var r) &&
        p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;

    private static bool ShouldTick(ForegroundWindowState foreground) =>
        App.Current.Settings.Current.Flyout.Sound switch
        {
            FeedbackSound.Always => true,
            FeedbackSound.WhenFlyoutHidden => foreground.IsExclusiveFullscreen,
            _ => false,
        };

    /// <summary>Shows sample content so the position can be checked from settings.</summary>
    internal void ShowPreview()
    {
        ShowChange(new VolumeChange("keyboardmixer.exe", "KeyboardMixer", Environment.ProcessPath, 50));
        _main.SetTarget(null, null); // sample content: the main slider has nothing real to control
        // Let the preview button try out the sound too, whenever it's turned on at all.
        if (App.Current.Settings.Current.Flyout.Sound != FeedbackSound.Off) TickSound.Play(BindingAction.VolumeUp, 50);
    }

    private async Task UpdateIconAsync(string? exePath)
    {
        if (string.Equals(exePath, _currentIconPath, StringComparison.OrdinalIgnoreCase)) return;
        _currentIconPath = exePath;
        AppIcon.Source = null;
        FallbackIcon.Visibility = Visibility.Visible;

        var icon = await App.Current.Icons.GetAsync(exePath);
        if (string.Equals(exePath, _currentIconPath, StringComparison.OrdinalIgnoreCase))
        {
            AppIcon.Source = icon;
            // The glyph is only a placeholder; icons with transparency would show it through.
            FallbackIcon.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowFlyout()
    {
        if (!_isShown)
        {
            PlaceOnScreen();
            AppWindow.Show(activateWindow: false);
            _isShown = true;
            _raiseFailureLogged = false;
            _raiseTimer.Start();
            if (App.Current.Settings.Current.Flyout.AlwaysShowAllApps) SetExpanded(true);
        }
        // Every press, not only the first: the game may have come back on top in between.
        BringToTop();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    /// <summary>Moves the flyout to the top of the topmost windows without activating it.</summary>
    private void BringToTop()
    {
        if (!_isShown) return;
        if (!SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER) &&
            !_raiseFailureLogged)
        {
            // The timer retries every 200 ms; once per flyout is enough for the log.
            _raiseFailureLogged = true;
            Log.Info($"SetWindowPos(HWND_TOPMOST) failed ({System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
        }
    }

    private void HideFlyout()
    {
        _hideTimer.Stop();
        _raiseTimer.Stop();
        if (!_isShown) return;
        AppWindow.Hide();
        _isShown = false;
        _pointerDown = false;
        _wheelRemainder = 0;

        // Next time it opens compact.
        _expanded = false;
        _mixerTimer.Stop();
        _rows.Clear();
        MixerPanel.Visibility = Visibility.Collapsed;

        _ = App.Current.Audio.RunAsync(audio => { audio.ReleaseAdjustSessions(); return 0; });
    }

    /// <summary>Picks the monitor and places the flyout there, compact.</summary>
    private void PlaceOnScreen()
    {
        var settings = App.Current.Settings.Current.Flyout;
        _area = GetDisplayArea(settings.Monitor);
        _growsUp = settings.Position is FlyoutPosition.BottomCenter or FlyoutPosition.BottomLeft or FlyoutPosition.BottomRight;
        ApplyGrowDirection();
        Resize(moving: true);
    }

    /// <summary>Sizes the flyout for its content, keeping it anchored to its edge of the screen.</summary>
    private void Resize(bool moving = false)
    {
        if (_area is null || (!_isShown && !moving)) return;
        var settings = App.Current.Settings.Current.Flyout;
        double scale = GetScale(_area);

        double heightDip = HeightDip;
        if (_expanded)
        {
            int rows = Math.Min(_rows.Count, MaxVisibleMixerRows);
            heightDip += (rows == 0 ? MixerRowDip : rows * MixerRowDip) + 1; // + divider
        }

        int width = (int)Math.Round(WidthDip * scale);
        int height = (int)Math.Round(heightDip * scale);
        int margin = (int)Math.Round(MarginDip * scale);

        var work = _area.WorkArea;
        var (x, y) = FlyoutPlacement.Compute(
            new PixelRect(work.X, work.Y, work.Width, work.Height), width, height, settings.Position, margin);

        // Move twice: the first move may cross into a monitor with a different DPI, which makes
        // Windows rescale the window; the second puts it exactly where we want it.
        var rect = new RectInt32(x, y, width, height);
        AppWindow.MoveAndResize(rect);
        if (moving) AppWindow.MoveAndResize(rect);
    }

    private static DisplayArea GetDisplayArea(FlyoutMonitor monitor)
    {
        switch (monitor)
        {
            case FlyoutMonitor.WithCursor when GetCursorPos(out var point):
                return DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Primary);

            case FlyoutMonitor.WithFocusedWindow:
                nint foreground = GetForegroundWindow();
                if (foreground != 0)
                    return DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(foreground), DisplayAreaFallback.Primary);
                break;
        }
        return DisplayArea.Primary;
    }

    private static double GetScale(DisplayArea area)
    {
        nint monitor = Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
        return GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpi, out _) == 0 && dpi > 0
            ? dpi / 96.0
            : 1.0;
    }
}
