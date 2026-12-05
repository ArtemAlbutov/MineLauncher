namespace MineLauncher.Core.Auth;

/// <param name="Id">Internal launcher key (GUID).</param>
/// <param name="ProviderId">Id of the <see cref="IAuthProvider"/> that created this account.</param>
/// <param name="AccessToken">Minecraft access token. Encrypted on disk.</param>
/// <param name="RefreshToken">OAuth refresh token. Encrypted on disk.</param>
/// <param name="TokenPayload">Provider-specific serialized session data. Encrypted on disk.</param>
public sealed record StoredAccount(
    string Id,
    string ProviderId,
    string Username,
    string Uuid,
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiresAt,
    string? SkinUrl,
    string? TokenPayload = null);
