using MineLauncher.Core.Auth;
using MineLauncher.Core.Modpacks;
using MineLauncher.Core.Settings;

namespace MineLauncher.Core.Tests;

/// <summary>
/// A damaged JSON file is still the user's data. The owner may start with empty defaults, but it has to keep
/// a copy of the broken file before the next write replaces it.
/// </summary>
public sealed class DataRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ml-recovery-" + Guid.NewGuid().ToString("N"));

    public DataRecoveryTests() => Directory.CreateDirectory(_root);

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
    public async Task DamagedAccountsFile_IsQuarantined()
    {
        var path = Path.Combine(_root, "accounts.json");
        await File.WriteAllTextAsync(path, "{ \"Accounts\": [");

        var store = new AccountStore(path);
        await store.LoadAsync();

        Assert.Empty(store.GetAll());
        var preserved = Assert.Single(Directory.GetFiles(_root, "accounts.json.corrupt-*"));
        Assert.Equal("{ \"Accounts\": [", await File.ReadAllTextAsync(preserved));
    }

    [Fact]
    public async Task DamagedModRegistry_IsQuarantined()
    {
        var folder = Path.Combine(_root, "build");
        Directory.CreateDirectory(folder);
        var path = ModInstaller.GetRegistryPath(folder);
        await File.WriteAllTextAsync(path, "[ { \"ProjectId\": ");

        var registry = await ModInstaller.ReadRegistryAsync(folder);

        Assert.Empty(registry);
        Assert.Single(Directory.GetFiles(folder, "*.corrupt-*"));
    }

    [Fact]
    public async Task AccountChangeSubscriberFailure_DoesNotFailTheSave()
    {
        var path = Path.Combine(_root, "accounts.json");
        var store = new AccountStore(path);
        store.Changed += (_, _) => throw new InvalidOperationException("subscriber");

        var account = new StoredAccount("id-1", "offline", "User", "uuid", null, null, null, null);
        await store.AddAsync(account);

        Assert.Equal("id-1", Assert.Single(store.GetAll()).Id);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void DamagedSettingsFile_IsQuarantined()
    {
        var path = Path.Combine(_root, "launcher.json");
        File.WriteAllText(path, "{ this is not json");

        var store = new SettingsStore(path);

        Assert.Equal(4096, store.Current.DefaultMaxRamMb);
        Assert.Single(Directory.GetFiles(_root, "launcher.json.corrupt-*"));
    }
}
