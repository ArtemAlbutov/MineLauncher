using MineLauncher.Core.Services;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>The launcher forces Russian in the game's <c>options.txt</c> before every start.</summary>
public sealed class GameLanguageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minelauncher-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void MissingFile_IsCreatedWithRussianLanguage()
    {
        Assert.True(MinecraftLaunchService.EnsureRussianLanguage(_root));

        var path = Path.Combine(_root, "options.txt");
        Assert.True(File.Exists(path));
        Assert.Equal(new[] { "lang:ru_ru" }, File.ReadAllLines(path));
    }

    [Fact]
    public void ExistingLanguage_IsReplacedAndOtherOptionsKept()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "options.txt");
        File.WriteAllLines(path, new[] { "fov:0.0", "lang:en_us", "guiScale:2", "lang:ru_RU" });

        Assert.True(MinecraftLaunchService.EnsureRussianLanguage(_root));

        var lines = File.ReadAllLines(path);
        Assert.Equal(new[] { "fov:0.0", "lang:ru_ru", "guiScale:2", "lang:ru_ru" }, lines);
    }

    [Fact]
    public void LanguageInTheMiddle_DoesNotOverwriteTheLastOption()
    {
        // Regression: the old code always wrote "lang:ru_ru" into updated[^1], so a lang line that was
        // not the last one replaced the final option (renderDistance here) on every launch.
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "options.txt");
        File.WriteAllLines(path, new[] { "fov:0.0", "lang:en_us", "guiScale:2", "renderDistance:12" });

        Assert.True(MinecraftLaunchService.EnsureRussianLanguage(_root));

        Assert.Equal(
            new[] { "fov:0.0", "lang:ru_ru", "guiScale:2", "renderDistance:12" },
            File.ReadAllLines(path));
    }

    [Fact]
    public void FileWithoutLanguage_GetsTheLineAppended()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "options.txt");
        File.WriteAllLines(path, new[] { "fov:0.0", "guiScale:2" });

        Assert.True(MinecraftLaunchService.EnsureRussianLanguage(_root));

        var lines = File.ReadAllLines(path);
        Assert.Equal("fov:0.0", lines[0]);
        Assert.Equal("guiScale:2", lines[1]);
        Assert.Equal("lang:ru_ru", lines[2]);
    }

    [Fact]
    public void AlreadyRussian_IsLeftByteForByteIntact()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "options.txt");
        var original = new[] { "fov:0.0", "lang:ru_ru" };
        File.WriteAllLines(path, original);
        var before = File.ReadAllBytes(path);

        Assert.True(MinecraftLaunchService.EnsureRussianLanguage(_root));

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void EmptyDirectoryArgument_ReturnsFalse()
    {
        Assert.False(MinecraftLaunchService.EnsureRussianLanguage(string.Empty));
    }
}
