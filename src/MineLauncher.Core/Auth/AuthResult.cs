namespace MineLauncher.Core.Auth;

/// <summary><see cref="Account"/> is null when the login failed.</summary>
public sealed record AuthResult(StoredAccount? Account, bool Success, string? Error)
{
    public static AuthResult Ok(StoredAccount account) => new(account, true, null);

    public static AuthResult Fail(string error) => new(null, false, error);
}
