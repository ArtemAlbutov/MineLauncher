using MineLauncher.Core.Auth;

namespace MineLauncher.Core.Tests;

public sealed class OfflineAuthTests
{
    [Theory]
    [InlineData("Steve")]
    [InlineData("Alex_123")]
    [InlineData("A")]
    [InlineData("1234567890123456")]
    [InlineData("  Steve  ")]
    public void IsValidUsername_AcceptsPlainNames(string name)
        => Assert.True(OfflineAuthProvider.IsValidUsername(name, out _));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Steve-")]
    [InlineData("Steve Miner")]
    [InlineData("Стив")]
    [InlineData("12345678901234567")]
    public void IsValidUsername_RejectsBadNames(string name)
        => Assert.False(OfflineAuthProvider.IsValidUsername(name, out _));

    [Fact]
    public async Task LoginWithUsername_RejectsInvalidName()
    {
        var result = await new OfflineAuthProvider().LoginWithUsernameAsync("bad name");

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task LoginWithUsername_CreatesAccountAndUuid()
    {
        var result = await new OfflineAuthProvider().LoginWithUsernameAsync("  Steve_1  ");

        Assert.True(result.Success);
        Assert.NotNull(result.Account);
        Assert.Equal("Steve_1", result.Account!.Username);
        Assert.Equal(OfflineAuthProvider.CreateOfflineUuid("Steve_1"), result.Account.Uuid);
    }
}
