using MineLauncher.Core.Auth;

namespace MineLauncher.Core.Tests;

/// <summary>
/// The account file is the only place a working session survives a restart. These tests pin down the
/// persistence contract: tokens are encrypted at rest, identity keeps deduplicating, and the active
/// account never points at a missing entry.
/// </summary>
public sealed class AccountStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ml-accounts-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public AccountStoreTests()
    {
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "accounts.json");
    }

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

    private static StoredAccount Account(
        string id,
        string uuid = "uuid-1",
        string username = "Steve",
        string? accessToken = null,
        string? refreshToken = null,
        string? tokenPayload = null)
        => new(id, "ely", username, uuid, accessToken, refreshToken, DateTimeOffset.UtcNow.AddHours(1), null, tokenPayload);

    [Fact]
    public async Task AddAsync_WritesTokensEncrypted_AndReloadsThem()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", accessToken: "access-plain", refreshToken: "refresh-plain", tokenPayload: "{\"scope\":\"x\"}"));

        var raw = await File.ReadAllTextAsync(_path);
        Assert.DoesNotContain("access-plain", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-plain", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"scope\"", raw, StringComparison.Ordinal);
        Assert.Contains("dpapi:", raw, StringComparison.Ordinal);

        var reloaded = new AccountStore(_path);
        await reloaded.LoadAsync();
        var account = Assert.Single(reloaded.GetAll());
        Assert.Equal("access-plain", account.AccessToken);
        Assert.Equal("refresh-plain", account.RefreshToken);
        Assert.Equal("{\"scope\":\"x\"}", account.TokenPayload);
    }

    [Fact]
    public async Task AddAsync_RepeatedLogin_DeduplicatesByProviderAndUuid()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("first", uuid: "same-uuid", username: "Steve"));
        await store.AddAsync(Account("second", uuid: "same-uuid", username: "Steve"));

        var only = Assert.Single(store.GetAll());
        Assert.Equal("second", only.Id);
        Assert.Equal("second", store.GetActive()?.Id);
    }

    [Fact]
    public async Task AddAsync_SameProviderDifferentUuid_KeepsBoth()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", uuid: "uuid-a", username: "A"));
        await store.AddAsync(Account("a2", uuid: "uuid-b", username: "B"));

        Assert.Equal(2, store.GetAll().Count);
    }

    [Fact]
    public async Task RemoveActive_SelectsTheFirstRemaining()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", uuid: "u1"));
        await store.AddAsync(Account("a2", uuid: "u2"));

        await store.RemoveAsync("a2");

        Assert.Equal("a1", store.GetActive()?.Id);
    }

    [Fact]
    public async Task SetActive_PersistsAcrossReload()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", uuid: "u1"));
        await store.AddAsync(Account("a2", uuid: "u2"));
        await store.SetActiveAsync("a1");

        var reloaded = new AccountStore(_path);
        await reloaded.LoadAsync();

        Assert.Equal("a1", reloaded.GetActive()?.Id);
    }

    [Fact]
    public async Task UpdateAsync_ChangesFields_AndKeepsActiveSelection()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", uuid: "u1", username: "Old"));
        await store.AddAsync(Account("a2", uuid: "u2", username: "Other"));
        await store.SetActiveAsync("a1");

        await store.UpdateAsync(Account("a1", uuid: "u1", username: "New"));

        Assert.Equal("New", store.Find("a1")?.Username);
        Assert.Equal("a1", store.GetActive()?.Id);
    }

    [Fact]
    public async Task Load_UnknownActiveId_FallsBackToFirstAccount()
    {
        var store = new AccountStore(_path);
        await store.AddAsync(Account("a1", uuid: "u1"));
        await store.AddAsync(Account("a2", uuid: "u2"));

        var text = await File.ReadAllTextAsync(_path);
        await File.WriteAllTextAsync(_path, text.Replace("\"ActiveAccountId\": \"a2\"", "\"ActiveAccountId\": \"missing\""));

        var reloaded = new AccountStore(_path);
        await reloaded.LoadAsync();

        Assert.Equal("a1", reloaded.GetActive()?.Id);
    }

    [Fact]
    public async Task MissingFile_LoadsEmptyWithoutCreatingOne()
    {
        var store = new AccountStore(_path);
        await store.LoadAsync();

        Assert.Empty(store.GetAll());
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task FailedSubscriber_DoesNotFailTheSave()
    {
        var store = new AccountStore(_path);
        store.Changed += (_, _) => throw new InvalidOperationException("subscriber");

        await store.AddAsync(Account("a1"));

        Assert.True(File.Exists(_path));
        Assert.Single(store.GetAll());
    }
}