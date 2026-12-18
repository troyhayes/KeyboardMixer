using KeyboardMixer.Core.Hotkeys;
using KeyboardMixer.Core.Settings;

namespace KeyboardMixer.Core.Tests;

public class MicrophoneShortcutTests
{
    [Fact]
    public void Default_HasNoKeyAndIsOff()
    {
        var mic = AppSettings.CreateDefault().Microphone.Shortcut;
        Assert.Equal(BindingTarget.Microphone, mic.Target);
        Assert.False(mic.Enabled);
        Assert.Empty(mic.GetKeys());
        Assert.NotNull(BindingValidator.ValidateKeys(mic));
        Assert.Equal("Not set", mic.DescribeKeys());
    }

    [Fact]
    public void WithKey_RegistersOnlyTheMuteKey()
    {
        var mic = Binding.CreateMicrophone();
        mic.Modifiers = HotkeyModifiers.Ctrl | HotkeyModifiers.Alt;
        mic.MuteKey = 'M';
        var key = Assert.Single(mic.GetKeys());
        Assert.Equal((BindingAction.ToggleMute, (int)'M'), key);
        Assert.Null(BindingValidator.ValidateKeys(mic));
        Assert.Equal("Ctrl + Alt + M", mic.DescribeKeys());
    }

    [Fact]
    public void ConflictsWithAppShortcutsAreReported()
    {
        var settings = AppSettings.CreateDefault(); // Ctrl + Volume keys for the focused app
        var mic = Binding.CreateMicrophone();
        mic.Modifiers = HotkeyModifiers.Ctrl;
        mic.MuteKey = VirtualKeys.VolumeMute;
        Assert.False(BindingValidator.Validate(mic, settings.AllShortcuts).IsValid);
    }

    [Fact]
    public void Normalize_KeepsMicOutOfBindingsAndRepairsIt()
    {
        var settings = new AppSettings
        {
            Bindings = [new Binding { Target = BindingTarget.Microphone, MuteKey = 'M' }],
            Microphone = new MicrophoneSettings { Shortcut = new Binding { UpKey = 'U', DownKey = 'D', MuteKey = 'M' }, Scope = (MicrophoneScope)9 },
        };
        settings.Normalize();

        Assert.DoesNotContain(settings.Bindings, b => b.Target == BindingTarget.Microphone);
        var mic = settings.Microphone.Shortcut;
        Assert.Equal(BindingTarget.Microphone, mic.Target);
        Assert.Equal(0, mic.UpKey);
        Assert.Equal(0, mic.DownKey);
        Assert.Equal('M', mic.MuteKey);
        Assert.Equal(MicrophoneScope.DefaultMicrophone, settings.Microphone.Scope);
        Assert.Equal(2, settings.AllShortcuts.Count());
    }

    [Theory]
    [InlineData("KeyboardMixer.exe")]
    [InlineData("keyboardmixer")]
    public void AppShortcut_CannotTargetKeyboardMixerItself(string exe)
    {
        var binding = new Binding { Target = BindingTarget.Application, ExeName = exe, Modifiers = HotkeyModifiers.Ctrl | HotkeyModifiers.Shift };
        Assert.False(BindingValidator.Validate(binding, []).IsValid);
    }
}
