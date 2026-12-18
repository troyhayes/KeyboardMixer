using KeyboardMixer.Core.Processes;

namespace KeyboardMixer.Core.Tests;

public sealed class ExeLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "KeyboardMixerTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string CreateExe(string folder, DateTime writtenUtc)
    {
        string dir = Path.Combine(_root, "Discord", folder);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "Discord.exe");
        File.WriteAllText(path, "");
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    [Fact]
    public void FindsTheNewestVersionFolder_WhenTheSavedOneIsGone()
    {
        CreateExe("app-1.0.9274", new DateTime(2026, 12, 1));
        string newest = CreateExe("app-1.0.9275", new DateTime(2026, 12, 10));
        string saved = Path.Combine(_root, "Discord", "app-1.0.9273", "Discord.exe");

        Assert.Equal(newest, ExeLocator.FromSiblingFolder(saved));
    }

    [Fact]
    public void KeepsASavedPathThatStillExists()
    {
        string saved = CreateExe("app-1.0.9274", new DateTime(2026, 12, 1));
        Assert.Null(ExeLocator.FindMoved("discord.exe", saved));
    }

    [Fact]
    public void ReturnsNull_WhenNothingMatches()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Discord", "packages"));
        string saved = Path.Combine(_root, "Discord", "app-1.0.9273", "Discord.exe");
        Assert.Null(ExeLocator.FromSiblingFolder(saved));
        Assert.Null(ExeLocator.FromSiblingFolder(null));
    }
}
