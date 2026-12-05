using System.Text;
using System.Net.Http;
using MineLauncher.Core.Auth;
using MineLauncher.Core.Configuration;
using MineLauncher.Core.Services;
using MineLauncher.Core.Settings;
using MineLauncher.Core.Skins;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace MineLauncher.Core.Tests;

/// <summary>Minimal factory for providers that are only inspected, never called.</summary>
internal sealed class TestHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

internal static class TestConfig
{
    /// <summary>A config file that does not exist: the fallback values are used, no I/O happens.</summary>
    public static LauncherConfigProvider Create()
        => new(Path.Combine(Path.GetTempPath(), "minelauncher-tests", "missing-launcher.json"));
}

public sealed class LauncherConfigTests
{
    [Fact]
    public void GameDirectory_IsNullWithoutMcPath()
    {
        var provider = TestConfig.Create();
        Assert.Null(LauncherConfig.GetGameDirectory(provider.Config, provider.FilePath));
    }

    [Fact]
    public async Task GameDirectory_ReadsMcPath_RelativeToConfigFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-config-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, """
                {
                  "mcPath": ".minecraft"
                }
                """);

            var provider = new LauncherConfigProvider(path);
            Assert.Equal(Path.Combine(folder, ".minecraft"),
                LauncherConfig.GetGameDirectory(provider.Config, provider.FilePath));

            // The service built without an explicit folder follows the same value.
            var service = new MinecraftLaunchService(config: provider.Config, configFilePath: provider.FilePath);
            Assert.Equal(Path.Combine(folder, ".minecraft"), service.GameDirectory);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task BrokenConfigRoot_FallsBackToTheHostConfiguration()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-config-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, "[]");

            var fallback = new LauncherConfig(
                new LauncherConfig.ElySection("fallback-id", "fallback-secret", LauncherConfig.DefaultRedirectPort),
                new LauncherConfig.ModrinthSection("Fallback/1.0"));

            var provider = new LauncherConfigProvider(path, fallback);

            // A launcher.json that is not an object must not disable Ely.by supplied by appsettings.json.
            Assert.Equal("fallback-id", provider.Config.Ely.ClientId);
            Assert.Equal("fallback-secret", provider.Config.Ely.ClientSecret);
            Assert.Equal("Fallback/1.0", provider.Config.Modrinth.UserAgent);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task RetiredNetlifyFeed_IsMigratedToGitHub()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-config-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, """
                {
                  "updateFeedUrl": "https://minelauncher-feed.netlify.app/"
                }
                """);

            var provider = new LauncherConfigProvider(path);

            Assert.Equal(LauncherConfigProvider.DefaultUpdateFeedUrl, provider.Config.UpdateFeedUrl);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task GameDirectory_AbsoluteMcPathIsKept()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ml-config-{Guid.NewGuid():N}");
        var path = Path.Combine(folder, "launcher.json");
        var game = Path.Combine(folder, "custom-mc");
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path, $$"""
                {
                  "mcPath": "{{game.Replace('\\', '/')}}"
                }
                """);

            var provider = new LauncherConfigProvider(path);
            Assert.Equal(game, LauncherConfig.GetGameDirectory(provider.Config, provider.FilePath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

public sealed class SkinAndSettingsTests
{
    private static byte[] Png(int width, int height)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(1, 2, 3, 255));
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }

    [Fact]
    public void Validator_AcceptsModernAndLegacySizes()
    {
        Assert.True(SkinImageValidator.IsValid(Png(64, 64), out var w1, out var h1, out _));
        Assert.Equal((64, 64), (w1, h1));

        Assert.True(SkinImageValidator.IsValid(Png(64, 32), out var w2, out var h2, out _));
        Assert.Equal((64, 32), (w2, h2));
    }

    [Fact]
    public void Validator_RejectsWrongSizeAndForeignData()
    {
        Assert.False(SkinImageValidator.IsValid(Png(32, 32), out _, out _, out var sizeError));
        Assert.Contains("32", sizeError);

        Assert.False(SkinImageValidator.IsValid(Encoding.UTF8.GetBytes("not a png at all"), out _, out _, out var pngError));
        Assert.Contains("PNG", pngError);

        Assert.False(SkinImageValidator.IsValid(new byte[30 * 1024], out _, out _, out var bigError));
        Assert.Contains("КБ", bigError);
    }

    [Fact]
    public void Renderer_ProducesHeadAndFullBody()
    {
        var skin = Png(64, 64);

        var head = SkinRenderer.RenderHead(skin, 32);
        var body = SkinRenderer.RenderFront(skin, 180);

        using var headImage = Image.Load<Rgba32>(head);
        Assert.Equal(32, headImage.Width);
        Assert.Equal(32, headImage.Height);

        using var bodyImage = Image.Load<Rgba32>(body);
        Assert.Equal(80, bodyImage.Width);
        Assert.Equal(180, bodyImage.Height);

        // The character itself must fill the canvas: the Blit coordinates used to be treated as pixels,
        // which painted a 16x32 pixel blob in the top-left corner.
        var paintedRows = 0;
        for (var y = 0; y < bodyImage.Height; y++)
        {
            for (var x = 0; x < bodyImage.Width; x++)
            {
                if (bodyImage[x, y].A == 0)
                    continue;

                paintedRows++;
                break;
            }
        }

        Assert.True(paintedRows > 100, $"the body was painted only {paintedRows}px tall");
        Assert.Equal(0, bodyImage[0, bodyImage.Height - 1].A);
    }

    [Fact]
    public void Renderer_UpgradesLegacySkinTo64x64()
    {
        var modern = SkinRenderer.UpgradeToModern(Png(64, 32));

        using var image = Image.Load<Rgba32>(modern);
        Assert.Equal(64, image.Width);
        Assert.Equal(64, image.Height);
    }

    [Fact]
    public void ElySkinProvider_OpensTheSkinPage()
    {
        var provider = new ElySkinProvider(
            new ElyAuthProvider(TestConfig.Create(), new TestHttpClientFactory()),
            new TestHttpClientFactory());

        // The launcher cannot upload Ely skins: the button must land on the skin page itself.
        Assert.Equal("https://ely.by/skins", provider.ProfilePageUrl);
        Assert.False(provider.CanUpload);
    }

    [Fact]
    public void SessionKind_FollowsProvider()
    {
        Assert.Equal("offline", MinecraftLaunchService.GetSessionKind(Account("offline")));
        Assert.Equal("microsoft", MinecraftLaunchService.GetSessionKind(Account("Microsoft")));
        Assert.Equal("ely", MinecraftLaunchService.GetSessionKind(Account("ELY")));
    }

    [Fact]
    public void Settings_DefaultHasG1GcArguments()
    {
        var settings = LauncherSettings.Default;

        Assert.Equal(4096, settings.DefaultMaxRamMb);
        Assert.Contains("-XX:+UseG1GC", LauncherSettings.DefaultExtraJvmArgs);

        // A fresh installation must launch with the tuned arguments, not with an empty list.
        Assert.Equal(LauncherSettings.DefaultExtraJvmArgs, settings.ExtraJvmArgs);
    }

    [Fact]
    public void Settings_NormalizeRepairsOutOfRangeValues()
    {
        var settings = new LauncherSettings
        {
            DefaultMaxRamMb = 100_000,
            ExtraJvmArgs = new[] { " -Xmx2G ", "  " },
            ModrinthUserAgent = "",
            JavaPath = " "
        }.Normalize();

        Assert.Equal(4096, settings.DefaultMaxRamMb);
        Assert.Equal(new[] { "-Xmx2G" }, settings.ExtraJvmArgs);
        Assert.Equal(LauncherSettings.DefaultModrinthUserAgent, settings.ModrinthUserAgent);
        Assert.Null(settings.JavaPath);
    }

    [Fact]
    public async Task Settings_RememberedVersionRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ml-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            Assert.Null(store.Current.LastSeenVersion);

            await store.SaveAsync(new LauncherSettings { LastSeenVersion = " 1.9.0 " });

            // The value is trimmed and survives a fresh read of the same file.
            Assert.Equal("1.9.0", new SettingsStore(path).Current.LastSeenVersion);

            // Blank means "never shown": it must not become an empty string in the file.
            Assert.Null(new LauncherSettings { LastSeenVersion = "   " }.Normalize().LastSeenVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Settings_BrokenFileFallsBackToDefaults_AndRoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ml-settings-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{ this is not json");

            var store = new SettingsStore(path);
            Assert.Equal(4096, store.Current.DefaultMaxRamMb);

            await store.SaveAsync(new LauncherSettings { DefaultMaxRamMb = 8192, ExtraJvmArgs = new[] { "-Xss1M" } });

            var reloaded = new SettingsStore(path);
            Assert.Equal(8192, reloaded.Current.DefaultMaxRamMb);
            Assert.Equal(new[] { "-Xss1M" }, reloaded.Current.ExtraJvmArgs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Settings_SaveKeepsForeignSections()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ml-settings-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, """
                {
                  "ely": { "clientId": "id-123", "clientSecret": "secret-123", "redirectPort": 50999 },
                  "modrinth": { "userAgent": "Custom/1.0" },
                  "defaultMaxRamMb": 2048
                }
                """);

            var store = new SettingsStore(path);
            await store.SaveAsync(new LauncherSettings { DefaultMaxRamMb = 6144, ScreenWidth = 1920 });

            using var document = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var root = document.RootElement;

            // Settings were updated.
            Assert.Equal(6144, root.GetProperty("defaultMaxRamMb").GetInt32());
            Assert.Equal(1920, root.GetProperty("screenWidth").GetInt32());

            // The other owners of launcher.json survived the save.
            Assert.Equal("id-123", root.GetProperty("ely").GetProperty("clientId").GetString());
            Assert.Equal("secret-123", root.GetProperty("ely").GetProperty("clientSecret").GetString());
            Assert.Equal(50999, root.GetProperty("ely").GetProperty("redirectPort").GetInt32());
            Assert.Equal("Custom/1.0", root.GetProperty("modrinth").GetProperty("userAgent").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Settings_SaveDoesNotLoseElyWrittenMeanwhile()
    {
        // The config provider and the settings screen save the same file. A save must merge into what is on disk
        // at that moment, so credentials written between the load and the save survive.
        var path = Path.Combine(Path.GetTempPath(), $"ml-settings-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, """
                { "defaultMaxRamMb": 2048, "keepLauncherOpenOnGameStart": false, "minimizeToTrayOnGameStart": true }
                """);

            var store = new SettingsStore(path);

            // Another owner writes the Ely section after the store was constructed (i.e. after it last read).
            await File.WriteAllTextAsync(path, """
                {
                  "defaultMaxRamMb": 2048,
                  "ely": { "clientId": "id-777", "clientSecret": "secret-777", "redirectPort": 50877 }
                }
                """);

            await store.SaveAsync(new LauncherSettings { DefaultMaxRamMb = 6144 });

            using var document = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var root = document.RootElement;

            Assert.Equal(6144, root.GetProperty("defaultMaxRamMb").GetInt32());
            Assert.Equal("id-777", root.GetProperty("ely").GetProperty("clientId").GetString());
            Assert.Equal("secret-777", root.GetProperty("ely").GetProperty("clientSecret").GetString());

            // Retired options are dropped instead of lingering in the file.
            Assert.False(root.TryGetProperty("keepLauncherOpenOnGameStart", out _));
            Assert.False(root.TryGetProperty("minimizeToTrayOnGameStart", out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Settings_ConcurrentSavesKeepEveryField()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ml-settings-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{ \"ely\": { \"clientSecret\": \"keep-me\" } }");

            // Two stores over one file: neither may write a document missing the other's change.
            var first = new SettingsStore(path);
            var second = new SettingsStore(path);

            await Task.WhenAll(
                first.SaveAsync(new LauncherSettings { DefaultMaxRamMb = 3072 }),
                second.SaveAsync(new LauncherSettings { DefaultMaxRamMb = 3072, ScreenWidth = 2560 }));

            using var document = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var root = document.RootElement;

            Assert.Equal(3072, root.GetProperty("defaultMaxRamMb").GetInt32());
            Assert.Equal(2560, root.GetProperty("screenWidth").GetInt32());
            Assert.Equal("keep-me", root.GetProperty("ely").GetProperty("clientSecret").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static StoredAccount Account(string provider)
        => new("id", provider, "User", "uuid", "token", "refresh", null, null);
}

public sealed class SkinRendererIsometricTests
{
    /// <summary>A skin whose every face has its own colour: red front, green right, blue left, yellow top.</summary>
    private static byte[] PaintedSkin()
    {
        using var image = new Image<Rgba32>(64, 64);

        // Head front (8,8 8x8) red; head right (0,8) green; head left (16,8) blue; head top (8,0) yellow.
        Fill(image, new Rectangle(8, 8, 8, 8), new Rgba32(255, 0, 0, 255));
        Fill(image, new Rectangle(0, 8, 8, 8), new Rgba32(0, 255, 0, 255));
        Fill(image, new Rectangle(16, 8, 8, 8), new Rgba32(0, 0, 255, 255));
        Fill(image, new Rectangle(8, 0, 8, 8), new Rgba32(255, 255, 0, 255));

        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }

    private static void Fill(Image<Rgba32> image, Rectangle area, Rgba32 color)
        => image.ProcessPixelRows(accessor =>
        {
            for (var y = area.Y; y < area.Bottom; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = area.X; x < area.Right; x++)
                    row[x] = color;
            }
        });

    [Fact]
    public void Isometric_RendersATallTransparentModel()
    {
        using var result = Image.Load<Rgba32>(SkinRenderer.RenderIsometric(PaintedSkin(), height: 600));

        // The character is 32 units tall plus the depth lean: the picture is taller than it is wide.
        Assert.True(result.Height > result.Width);
        Assert.InRange(result.Height, 590, 610);

        // The background stays transparent: the view draws the model on its own card.
        Assert.Equal(0, result[0, 0].A);
    }

    [Fact]
    public void Isometric_ShadesTheFacesDifferently()
    {
        using var result = Image.Load<Rgba32>(SkinRenderer.RenderIsometric(PaintedSkin(), height: 600));

        // Somewhere in the picture there is a full-red pixel (the front face) and a darkened green/blue one
        // (the side faces), which is what makes the flat texture read as a volume.
        var hasRed = false;
        var hasShaded = false;
        for (var y = 0; y < result.Height && !(hasRed && hasShaded); y++)
        {
            for (var x = 0; x < result.Width; x++)
            {
                var p = result[x, y];
                if (p.A == 0)
                    continue;

                if (p.R > 240 && p.G < 20 && p.B < 20)
                    hasRed = true;
                if (p.A > 0 && (p.R < 200 && p.G < 200 && p.B < 200))
                    hasShaded = true;
            }
        }

        Assert.True(hasRed, "the front face must keep its texture colour");
        Assert.True(hasShaded, "the side faces must be darker than the front");
    }

    [Fact]
    public void LegacySkin_CopiesWholeLeftLimbs()
    {
        // Legacy 64x32 has only right-limb blocks. The modern left leg/arm must receive the whole 16x16 block,
        // not just the 4x4 top face, or the left arm and leg render transparent.
        using var legacy = new Image<Rgba32>(64, 32);
        var leg = new Rgba32(255, 0, 0, 255);
        var arm = new Rgba32(0, 255, 0, 255);
        Fill(legacy, new Rectangle(4, 20, 4, 12), leg);   // right leg front
        Fill(legacy, new Rectangle(44, 20, 4, 12), arm);  // right arm front

        using var stream = new MemoryStream();
        legacy.SaveAsPng(stream);

        using var modern = Image.Load<Rgba32>(SkinRenderer.UpgradeToModern(stream.ToArray()));

        Assert.Equal(leg, modern[20, 52]); // modern left leg front
        Assert.Equal(arm, modern[36, 52]); // modern left arm front
    }

    [Fact]
    public void Isometric_AcceptsLegacySkins()
    {
        using var legacy = new Image<Rgba32>(64, 32, new Rgba32(120, 60, 30, 255));
        using var stream = new MemoryStream();
        legacy.SaveAsPng(stream);

        using var result = Image.Load<Rgba32>(SkinRenderer.RenderIsometric(stream.ToArray(), height: 300));

        // A legacy skin is one unit shallower: the model still fills the requested height.
        Assert.InRange(result.Height, 290, 310);
        Assert.True(result.Width > 0);
    }

    [Fact]
    public void HeadAvatarUrl_OnlyForValidNicknames()
    {
        Assert.Equal("https://mc-heads.net/avatar/Notch/64", SkinRenderer.HeadAvatarUrl("Notch"));
        Assert.Null(SkinRenderer.HeadAvatarUrl("bad name!"));
        Assert.Null(SkinRenderer.HeadAvatarUrl(""));
        Assert.Null(SkinRenderer.HeadAvatarUrl(new string('a', 17)));
    }

    [Fact]
    public void LegacyDetection_FollowsThePngHeader()
    {
        Assert.True(SkinRenderer.IsLegacy(LegacyPng()));
        Assert.False(SkinRenderer.IsLegacy(ModernPng()));
    }

    private static byte[] LegacyPng()
    {
        using var image = new Image<Rgba32>(64, 32);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }

    private static byte[] ModernPng()
    {
        using var image = new Image<Rgba32>(64, 64);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }
}
