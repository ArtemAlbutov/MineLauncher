using System.Security.Cryptography;
using System.Text;

namespace MineLauncher.Core.Auth;

public sealed class OfflineAuthProvider : IAuthProvider
{
    public string Id => "offline";

    public string DisplayName => "Offline";

    public bool CanRefresh => false;

    /// <summary>Offline accounts have no interactive login; the username is required up front.</summary>
    public Task<AuthResult> LoginAsync(CancellationToken cancellationToken)
        => Task.FromResult(AuthResult.Fail("Для офлайн-аккаунта нужно указать ник"));

    public Task<AuthResult> LoginWithUsernameAsync(string username)
    {
        var name = username?.Trim() ?? string.Empty;
        if (!IsValidUsername(name, out var error))
            return Task.FromResult(AuthResult.Fail(error!));

        var account = new StoredAccount(
            Id: Guid.NewGuid().ToString("N"),
            ProviderId: Id,
            Username: name,
            Uuid: CreateOfflineUuid(name),
            AccessToken: null,
            RefreshToken: null,
            ExpiresAt: null,
            SkinUrl: null);

        return Task.FromResult(AuthResult.Ok(account));
    }

    /// <summary>
    /// Offline names follow the launcher's own hint: 1–16 characters, ASCII letters, digits and underscore.
    /// The same check disables the "Создать" button and guards the provider, so an invalid name never reaches
    /// the account file.
    /// </summary>
    public static bool IsValidUsername(string? username, out string? error)
    {
        var name = username?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 16)
        {
            error = "Ник должен содержать от 1 до 16 символов";
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                error = "Ник может содержать только латиницу, цифры и _";
                return false;
            }
        }

        error = null;
        return true;
    }

    public Task<AuthResult> RefreshAsync(StoredAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException("Offline accounts cannot be refreshed");

    /// <summary>Same algorithm as the vanilla client: MD5("OfflinePlayer:" + name), UUID v3 bits.</summary>
    public static string CreateOfflineUuid(string username)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));

        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // version 3
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant

        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }
}
