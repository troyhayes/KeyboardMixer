# KeyboardMixer

Per-app volume and microphone mute for Windows, from your keyboard.

<p align="center">
  <a href="https://github.com/troyhayes/KeyboardMixer/releases/latest/download/KeyboardMixer-Setup.exe"><img src="https://img.shields.io/github/v/release/troyhayes/KeyboardMixer?label=Download%20for%20Windows&style=for-the-badge&logo=windows&color=0078D4" alt="Download KeyboardMixer for Windows" height="40"></a>
</p>

<p align="center">
  <b><a href="https://github.com/troyhayes/KeyboardMixer/releases/latest/download/KeyboardMixer-Setup.exe">Download KeyboardMixer-Setup.exe</a></b><br>
  Windows 10 / 11 (x64) · about 21 MB · no admin rights needed · <a href="https://github.com/troyhayes/KeyboardMixer/releases/latest">release notes</a>
</p>

- **Ctrl + Volume Up/Down** changes the volume of the app you're using; **Ctrl + Mute** mutes or unmutes it.
- **Your own shortcuts** (for example Ctrl + Shift + Volume) always control one specific app, such as your music player or voice chat, whatever window is focused. They work with the Mute key too.
- The volume and mute keys on their own still control the main Windows volume.
- **Microphone mute:** set a shortcut to mute and unmute your default microphone, or all of them, with a distinct sound for each.
- **No volume keys?** Any shortcut can use other keys instead, for example Ctrl + Alt + F9 / F10 / F11 for down, up and mute.

A small Windows 11-style flyout shows the app, its icon and its new volume level, and appears over borderless and fullscreen games. Drag its slider with the mouse, or click the arrow to see and mix every app playing audio. KeyboardMixer runs quietly in the system tray, can start with Windows, and never connects to the internet.

<p align="center">
  <img src="docs/flyout.png" alt="The volume flyout above the taskbar, showing Firefox at 50% with the arrow to show all apps" width="640">
</p>

<p align="center">
  <img src="docs/settings.png" alt="The KeyboardMixer settings window: the focused-app shortcut and fallback, shortcuts for Discord and Firefox, volume flyout options and the microphone mute shortcut" width="600">
</p>

## Installing

1. [Download **KeyboardMixer-Setup.exe**](https://github.com/troyhayes/KeyboardMixer/releases/latest/download/KeyboardMixer-Setup.exe).
2. Run it. If Windows shows "Windows protected your PC", click **More info → Run anyway** (the installer isn't code-signed).
3. Pick whether KeyboardMixer starts with Windows, and you're done.

It installs just for you (no admin prompt) to `%LocalAppData%\KeyboardMixerpp` and adds a Start menu shortcut.

- **Updating:** download the latest setup and run it. It closes KeyboardMixer, replaces it in place, and keeps your settings and shortcuts.
- **Uninstalling:** use **Settings → Apps**. Your settings file (`%LocalAppData%\KeyboardMixer\settings.json`) is kept, so reinstalling brings your shortcuts back.

## Using it

Open settings from the tray icon (left-click, or right-click → **Open settings**). Everything is on one page:

- **Shortcuts**: the focused-app shortcut, plus your app shortcuts. Add one by picking from the apps currently playing audio, typing a program name, or browsing for an `.exe`. Each shortcut uses the volume keys by default; click a key in the shortcut dialog to record a different one.
  - **Fall back to the last app playing audio** (off by default): if the app you're using isn't playing anything (the desktop, File Explorer), the focused-app shortcut changes the last app you used that is, such as your browser.
- **Volume flyout**: volume step (1–25%), monitor, position, **always show all apps** (open the flyout already expanded), and an optional **tick sound** that follows the new volume level, with a preview button.
- **Microphone**: a mute shortcut (none by default) and whether it mutes the default microphone or all of them.
- **Startup**: start with Windows, start minimized.
- **About**: version, settings file location, and detailed logging.

Right-click the tray icon to **pause** all shortcuts or **exit**.

If a shortcut shows a ⚠ warning, another program already owns that key combination; choose different keys.

## How it works

- **Shortcuts use `RegisterHotKey`**, not a low-level keyboard hook. (A hook is installed only while the shortcut dialog is recording a key, so the key you press, like Mute, doesn't also act on Windows.) Windows only fires a hotkey on an exact modifier match and swallows the key, so there is no hook that Windows can silently remove, no key state to get "stuck", and Ctrl and Ctrl+Shift shortcuts never overlap. Each shortcut is modifiers (Ctrl, Alt, Shift, Win; left and right count the same) plus one key per action. Holding a non-modifier key (like CapsLock + Volume) isn't possible with `RegisterHotKey` and would need a keyboard hook, so it isn't supported. F13–F24 can be used without modifiers; other keys need at least one so they don't take over typing or the normal volume keys.
- **Volume** goes through the Windows Core Audio session API on a dedicated background thread. Sessions are collected from *every* active playback device and grouped by executable name, so multi-process apps (browsers, Discord, Spotify) change together. Apps that block other programs from inspecting them (some games with anti-cheat) are identified from their audio session instead. KeyboardMixer never controls its own audio.
- **Settings** are stored as JSON in `%LocalAppData%\KeyboardMixer\settings.json`. Diagnostics go to `log.txt` in the same folder.

## Building

Requirements: Windows 10 19041+ and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Visual Studio is optional.

```powershell
dotnet build                                   # whole solution (app builds as x64)
dotnet test tests/KeyboardMixer.Core.Tests     # unit tests
dotnet run --project src/KeyboardMixer         # launch the app
```

The app is a WinUI 3 app (Windows App SDK 1.8), **unpackaged and self-contained**: the build output folder runs as-is, with no MSIX. Release builds are also trimmed, and leave out the parts of the Windows App SDK the app doesn't use (its AI/ML runtime and Widgets), so the published app is about 80 MB instead of over 200 MB.

To build the installer (needs [Inno Setup 6](https://jrsoftware.org/isinfo.php): `winget install JRSoftware.InnoSetup`):

```powershell
./build-installer.ps1      # → artifacts\KeyboardMixer-Setup.exe (~21 MB)
```

For a new release, bump `<Version>` in `Directory.Build.props` first (the installer takes its version from the app), then attach `KeyboardMixer-Setup.exe` to the GitHub release. Keep that exact file name: the download links in this README point to it on the latest release.

Or just the app folder, to zip and share:

```powershell
dotnet publish src/KeyboardMixer -c Release -p:Platform=x64 -o publish
```

The installer talks to the app through command-line options: `--setup [--startup] [--minimized]` applies the install choices, `--exit` closes a running copy, `--uninstall` removes the startup entry, and `--show` opens the settings window.

### Layout

```
src/KeyboardMixer.Core/    Audio sessions, settings, shortcut model/validation, placement math (no UI, unit-tested)
src/KeyboardMixer/         WinUI 3 app: tray icon, hotkeys, flyout, settings window
installer/                 Inno Setup script
tests/                     xUnit tests for KeyboardMixer.Core
```
