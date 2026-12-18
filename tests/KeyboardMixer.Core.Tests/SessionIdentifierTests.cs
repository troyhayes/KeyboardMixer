using KeyboardMixer.Core.Processes;

namespace KeyboardMixer.Core.Tests;

public class SessionIdentifierTests
{
    [Theory]
    [InlineData(
        @"{0.0.0.00000000}.{e3a4f1b2-0000-4000-8000-000000000000}|\Device\HarddiskVolume3\Games\Shooter\game.exe%b{00000000-0000-0000-0000-000000000000}",
        @"\Device\HarddiskVolume3\Games\Shooter\game.exe")]
    [InlineData(
        @"{0.0.0.00000000}.{e3a4f1b2-0000-4000-8000-000000000000}|\Device\HarddiskVolume3\Program Files\App\App.EXE",
        @"\Device\HarddiskVolume3\Program Files\App\App.EXE")]
    public void Parse_ExtractsExePath(string identifier, string expected) =>
        Assert.Equal(expected, ProcessInfo.ParseSessionIdentifierPath(identifier));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{0.0.0.00000000}.{guid}|#%b{A9EF3FD9-4240-455E-A4D5-F2B3301887B2}")] // system sounds
    [InlineData("no separator at all")]
    public void Parse_RejectsNonExeIdentifiers(string? identifier) =>
        Assert.Null(ProcessInfo.ParseSessionIdentifierPath(identifier));

    [Fact]
    public void FullPath_KeepsDriveLetterPaths()
    {
        // A path that doesn't start with \Device\ is returned unchanged.
        Assert.Equal(@"C:\x\y.exe", ProcessInfo.GetExePathFromSessionIdentifier(@"{a}|C:\x\y.exe%b{b}"));
    }
}
