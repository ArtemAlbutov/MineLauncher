using MineLauncher.Core.Auth;

namespace MineLauncher.Core.Skins;

/// <summary>Reads and (when the platform allows it) uploads the skin of an account.</summary>
public interface ISkinProvider
{
    /// <summary>Provider id this implementation serves ("microsoft", "ely", "offline").</summary>
    string ProviderId { get; }

    bool CanUpload { get; }

    /// <summary>Human readable reason shown as a tooltip when <see cref="CanUpload"/> is false.</summary>
    string? UploadHint { get; }

    /// <summary>
    /// Web page where the skin is managed, when the platform has no launcher-side upload.
    /// The launcher opens it in the browser; null means "no such page".
    /// </summary>
    string? ProfilePageUrl => null;

    /// <summary>Skin PNG bytes, or null when the platform has no skin / the request failed.</summary>
    Task<byte[]?> GetSkinPngAsync(StoredAccount account, CancellationToken cancellationToken = default);

    Task<SkinUploadResult> UploadSkinAsync(
        StoredAccount account,
        byte[] png,
        SkinVariant variant,
        CancellationToken cancellationToken = default);
}

/// <param name="RefreshedAccount">Account with an updated token, when the upload renewed it.</param>
public sealed record SkinUploadResult(bool Success, string? Error = null, StoredAccount? RefreshedAccount = null)
{
    public static SkinUploadResult Ok(StoredAccount? refreshed = null) => new(true, null, refreshed);

    public static SkinUploadResult Fail(string error) => new(false, error);
}
