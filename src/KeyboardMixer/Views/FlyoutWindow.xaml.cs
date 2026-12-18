using KeyboardMixer.Core;
using KeyboardMixer.Core.Audio;
using KeyboardMixer.Core.Flyout;
using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Settings;
using KeyboardMixer.Native;
using KeyboardMixer.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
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
/// </summary>
public sealed partial class FlyoutWindow : Window
{
    private const double WidthDip = 320;
    private const double HeightDip = 72;
    private const double MarginDip = 16;
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RaiseInterval = TimeSpan.FromMilliseconds(200);

    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _hideTimer;
    private readonly DispatcherQueueTimer _raiseTimer;
    private string? _currentIconPath;
    private bool _isShown;
    private bool _raiseFailureLogged;

    // The app the flyout is showing, which mouse changes apply to. Null when there's nothing to
    // control (preview, app not playing audio, app not identified).
    private string? _targetExe;
    private string? _targetPath;

    /// <summary>Set while code (not the user) moves the slider, so ValueChanged ignores it.</summary>
    private bool _updatingSlider;
    private bool _sliderPressed;
    private double _wheelRemainder;

    // Mouse volume changes go through a "latest value wins" pipeline: while one change is being
    // applied on the audio thread, newer values just replace the pending one. However fast the
    // mouse moves, at most one change is in flight and one waiting, so nothing ever piles up.
    private int? _pendingVolume;
    private bool _applying;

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

        VolumeSlider.ValueChanged += OnSliderValueChanged;
        // handledEventsToo: the slider handles its own pointer events, but we still need to see them.
        VolumeSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _sliderPressed = true), true);
        VolumeSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => OnSliderReleased()), true);
        VolumeSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => OnSliderReleased()), true);
        Root.PointerExited += (_, _) => KeepOpen(); // full delay after the mouse leaves
        Root.PointerWheelChanged += OnPointerWheelChanged;
        IconArea.Tapped += OnIconTapped;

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
        base.Close();
    }

    /// <param name="action">The key that caused the change, for the tick sound; null shows it silently.</param>
    internal void ShowChange(VolumeChange change, BindingAction? action = null)
    {
        bool controllable = change.VolumePercent is not null && !string.IsNullOrEmpty(change.ExeName);
        _targetExe = controllable ? change.ExeName : null;
        _targetPath = change.ExePath;
        _pendingVolume = null;

        UpdateDisplay(change, moveSlider: true);
        _ = UpdateIconAsync(change.ExePath);

        var foreground = ForegroundWindowState.Capture();
        Log.Detail($"Flyout: {change.DisplayName} {VolumeText.Text}; {foreground}");
        if (action is BindingAction a && ShouldTick(foreground)) TickSound.Play(a, change.VolumePercent);

        ShowFlyout();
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
            FallbackIcon.Glyph = "";
        }
    }

    private void ShowLevel(int volume, bool muted)
    {
        VolumeSlider.Opacity = muted ? 0.4 : 1.0;
        VolumeText.Text = muted ? "Muted" : volume.ToString();
        FallbackIcon.Glyph = muted || volume == 0 ? "" : ""; // Mute / Volume
    }

    private void SetSliderQuietly(int volume)
    {
        _updatingSlider = true;
        VolumeSlider.Value = volume;
        _updatingSlider = false;
    }

    private void OnSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _targetExe is null) return;
        RequestVolume((int)Math.Round(e.NewValue));
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_targetExe is null || VolumeSlider.Visibility != Visibility.Visible) return;
        e.Handled = true;

        // One notch (120) is one volume step. Touchpads send smaller deltas, so add them up.
        _wheelRemainder += e.GetCurrentPoint(Root).Properties.MouseWheelDelta / 120.0;
        int notches = (int)_wheelRemainder;
        if (notches == 0) return;
        _wheelRemainder -= notches;

        int current = _pendingVolume ?? (int)Math.Round(VolumeSlider.Value);
        int next = Math.Clamp(current + notches * App.Current.Settings.Current.VolumeStep, 0, 100);
        SetSliderQuietly(next);
        RequestVolume(next);
    }

    private async void OnIconTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_targetExe is not string exe) return;
        string? path = _targetPath;
        KeepOpen();
        try
        {
            var change = await App.Current.Audio.RunAsync(audio => audio.ToggleMute(exe, path));
            if (_targetExe == exe) UpdateDisplay(change, moveSlider: true);
        }
        catch (Exception ex)
        {
            Log.Error("Mute from the flyout failed", ex);
        }
    }

    private void OnSliderReleased()
    {
        _sliderPressed = false;
        KeepOpen();
    }

    /// <summary>Shows the new level right away and queues it for the audio thread.</summary>
    private void RequestVolume(int volume)
    {
        ShowLevel(volume, muted: false); // moving the volume unmutes, as in Windows
        KeepOpen();
        _pendingVolume = volume;
        if (!_applying) _ = ApplyPendingAsync();
    }

    private async Task ApplyPendingAsync()
    {
        _applying = true;
        try
        {
            while (_pendingVolume is int volume && _targetExe is string exe)
            {
                _pendingVolume = null;
                string? path = _targetPath;
                var change = await App.Current.Audio.RunAsync(audio => audio.SetVolume(exe, path, volume));

                // Only the newest result matters; if more is queued, it will show its own.
                if (_pendingVolume is null && _targetExe == exe)
                {
                    if (change.VolumePercent is null) UpdateDisplay(change, moveSlider: false); // the app's audio went away
                    else ShowLevel(volume, change.IsMuted);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Volume change from the flyout failed", ex);
        }
        finally
        {
            _applying = false;
        }
    }

    private void KeepOpen()
    {
        if (!_isShown) return;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void OnHideTimer()
    {
        // Don't disappear while the mouse is on the flyout or dragging its slider.
        if (_sliderPressed || IsCursorOverFlyout())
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
        _targetExe = null; // sample content: the mouse has nothing real to control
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
        _sliderPressed = false;
        _wheelRemainder = 0;
        _ = App.Current.Audio.RunAsync(audio => { audio.ReleaseAdjustSessions(); return 0; });
    }

    private void PlaceOnScreen()
    {
        var settings = App.Current.Settings.Current.Flyout;
        var area = GetDisplayArea(settings.Monitor);
        double scale = GetScale(area);

        int width = (int)Math.Round(WidthDip * scale);
        int height = (int)Math.Round(HeightDip * scale);
        int margin = (int)Math.Round(MarginDip * scale);

        var work = area.WorkArea;
        var (x, y) = FlyoutPlacement.Compute(
            new PixelRect(work.X, work.Y, work.Width, work.Height), width, height, settings.Position, margin);

        // Move twice: the first move may cross into a monitor with a different DPI, which makes
        // Windows rescale the window; the second puts it exactly where we want it.
        var rect = new RectInt32(x, y, width, height);
        AppWindow.MoveAndResize(rect);
        AppWindow.MoveAndResize(rect);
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
