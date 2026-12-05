using MineLauncher.Core.Configuration;

namespace MineLauncher.Core.Tests;

/// <summary>
/// launcher.json is the only place an owner can tune Ely.by and the update feed. The opt-in PKCE flag must be
/// read strictly: a typo or a non-boolean value keeps the safe default instead of silently enabling a flow
/// the server may reject.
/// </summary>
public sealed class LauncherConfigProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ml-config-" + Guid.NewGuid().ToString("N"));

    public LauncherConfigProviderTests() => Directory.CreateDirectory(_root);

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

    private LauncherConfigProvider Load(string json)
    {
        var path = Path.Combine(_root, "launcher.json");
        File.WriteAllText(path, json);
        return new LauncherConfigProvider(path);
    }

    [Fact]
    public void ElyPkce_IsReadWhenTrue()
    {
        var provider = Load("""
            { "ely": { "clientId": "id", "clientSecret": "secret", "redirectPort": 6001, "pkce": true } }
            """);

        Assert.True(provider.Config.Ely.UsePkce);
        Assert.Equal("id", provider.Config.Ely.ClientId);
        Assert.Equal(6001, provider.Config.Ely.RedirectPort);
    }

    [Fact]
    public void ElyPkce_DefaultsToFalseWhenAbsent()
    {
        var provider = Load("""
            { "ely": { "clientId": "id", "clientSecret": "secret" } }
            """);

        Assert.False(provider.Config.Ely.UsePkce);
    }

    [Fact]
    public void ElyPkce_NonBooleanValue_FallsBack()
    {
        var fallback = new LauncherConfig(
            new LauncherConfig.ElySection("fid", "fsecret", 6002, UsePkce: true),
            new LauncherConfig.ModrinthSection("agent"));

        var path = Path.Combine(_root, "launcher.json");
        File.WriteAllText(path, """
            { "ely": { "clientId": "id", "clientSecret": "secret", "pkce": "yes" } }
            """);

        var provider = new LauncherConfigProvider(path, fallback);

        Assert.True(provider.Config.Ely.UsePkce);
        Assert.Equal("id", provider.Config.Ely.ClientId);
    }

    [Fact]
    public void MissingFile_UsesFallback()
    {
        var fallback = new LauncherConfig(
            new LauncherConfig.ElySection("fid", "fsecret", 6003, UsePkce: true),
            new LauncherConfig.ModrinthSection("agent"));

        var provider = new LauncherConfigProvider(Path.Combine(_root, "missing.json"), fallback);

        Assert.True(provider.Config.Ely.UsePkce);
    }
}