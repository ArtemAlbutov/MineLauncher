using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace MineLauncher.Core.Auth;

/// <summary>DPAPI (CurrentUser) wrapper used to encrypt tokens before they hit the disk.</summary>
[SupportedOSPlatform("windows")]
public static class TokenProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MineLauncher.Tokens.v1");

    public static string Protect(string value)
    {
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(encrypted);
    }

    /// <summary>Returns null when the value is not protected or cannot be decrypted (e.g. another Windows user).</summary>
    public static string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
            return null;

        try
        {
            var encrypted = Convert.FromBase64String(value[Prefix.Length..]);
            var decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }
}
