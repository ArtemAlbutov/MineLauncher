namespace MineLauncher.Core.Auth;

public interface IAuthProvider
{
    /// <summary>Stable provider key, also persisted as <see cref="StoredAccount.ProviderId"/>.</summary>
    string Id { get; }

    string DisplayName { get; }

    bool CanRefresh { get; }

    /// <summary>Interactive login. Providers without an interactive flow may return an error result.</summary>
    Task<AuthResult> LoginAsync(CancellationToken cancellationToken);

    /// <summary>Renews the stored session silently.</summary>
    Task<AuthResult> RefreshAsync(StoredAccount account, CancellationToken cancellationToken);
}
