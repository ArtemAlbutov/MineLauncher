using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using MineLauncher.Core.Services;

namespace MineLauncher.Core.Auth;

/// <summary>
/// Persists the account list to <c>%APPDATA%\MineLauncher\accounts.json</c>.
/// Tokens are stored encrypted (DPAPI, CurrentUser) and never leave this class in protected form.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _filePath;
    private List<StoredAccount> _accounts = new();
    private string? _activeAccountId;
    private bool _loaded;

    public AccountStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? GetDefaultFilePath() : filePath;
    }

    public string FilePath => _filePath;

    public static string GetDefaultFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MineLauncher",
            "accounts.json");

    /// <summary>Fired after any mutation (add/remove/activate). Raised on the calling thread.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// A faulty subscriber must not make a successful save look failed: the data is already on disk when the
    /// event is raised, and the caller's catch would otherwise report the wrong thing.
    /// </summary>
    private void SafeRaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Must be called while <see cref="_lock"/> is held.</summary>
    private async Task LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
            return;

        _accounts = new List<StoredAccount>();
        _activeAccountId = null;

        if (File.Exists(_filePath))
        {
            try
            {
                await using var stream = File.OpenRead(_filePath);
                var file = await JsonSerializer
                    .DeserializeAsync<AccountFile>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);

                if (file?.Accounts is { } stored)
                {
                    foreach (var entry in stored)
                    {
                        var account = FromFileAccount(entry);
                        if (account is not null)
                            _accounts.Add(account);
                    }

                    _activeAccountId = _accounts.Any(a => a.Id == file.ActiveAccountId)
                        ? file.ActiveAccountId
                        : _accounts.FirstOrDefault()?.Id;
                }
            }
            catch (JsonException)
            {
                // Corrupted file: preserve the bytes before the next save replaces them with an empty list.
                FileQuarantine.TryPreserve(_filePath);
                _accounts = new List<StoredAccount>();
                _activeAccountId = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable file: keep running with an empty list instead of crashing. Nothing is overwritten
                // here; a later save reports its own error if the file stays locked.
                _accounts = new List<StoredAccount>();
                _activeAccountId = null;
            }
        }

        _loaded = true;
    }

    public IReadOnlyList<StoredAccount> GetAll()
    {
        _lock.Wait();
        try
        {
            return _accounts.ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public StoredAccount? GetActive()
    {
        _lock.Wait();
        try
        {
            return _activeAccountId is null ? null : _accounts.FirstOrDefault(a => a.Id == _activeAccountId);
        }
        finally
        {
            _lock.Release();
        }
    }

    public StoredAccount? Find(string id)
    {
        _lock.Wait();
        try
        {
            return _accounts.FirstOrDefault(a => a.Id == id);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Adds the account (replacing an entry with the same Id) and makes it active.</summary>
    public async Task AddAsync(StoredAccount account, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadIfNeededAsync(cancellationToken).ConfigureAwait(false);

            // A repeated login creates a new local Id; the provider identity is what must stay unique.
            _accounts.RemoveAll(a =>
                !string.Equals(a.Id, account.Id, StringComparison.Ordinal) &&
                string.Equals(a.ProviderId, account.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                ((!string.IsNullOrWhiteSpace(account.Uuid) &&
                  !string.IsNullOrWhiteSpace(a.Uuid) &&
                  string.Equals(a.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase)) ||
                 (string.IsNullOrWhiteSpace(account.Uuid) &&
                  string.IsNullOrWhiteSpace(a.Uuid) &&
                  string.Equals(a.Username, account.Username, StringComparison.OrdinalIgnoreCase))));

            _accounts.RemoveAll(a => a.Id == account.Id);
            _accounts.Add(account);
            _activeAccountId = account.Id;

            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        SafeRaiseChanged();
    }

    /// <summary>Updates an existing account in place without changing the active selection.</summary>
    public async Task UpdateAsync(StoredAccount account, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadIfNeededAsync(cancellationToken).ConfigureAwait(false);

            var index = _accounts.FindIndex(a => a.Id == account.Id);
            if (index < 0)
                return;

            _accounts[index] = account;
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        SafeRaiseChanged();
    }

    /// <summary>Removes the account; if it was active, the first remaining account becomes active.</summary>
    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadIfNeededAsync(cancellationToken).ConfigureAwait(false);

            if (_accounts.RemoveAll(a => a.Id == id) == 0)
                return;

            if (_activeAccountId == id)
                _activeAccountId = _accounts.FirstOrDefault()?.Id;

            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        SafeRaiseChanged();
    }

    public async Task SetActiveAsync(string id, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadIfNeededAsync(cancellationToken).ConfigureAwait(false);

            if (_accounts.All(a => a.Id != id) || _activeAccountId == id)
                return;

            _activeAccountId = id;
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }

        SafeRaiseChanged();
    }

    /// <summary>Must be called while <see cref="_lock"/> is held.</summary>
    private Task LoadIfNeededAsync(CancellationToken cancellationToken) => LoadCoreAsync(cancellationToken);

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var file = new AccountFile
        {
            ActiveAccountId = _activeAccountId,
            Accounts = _accounts.Select(ToFileAccount).ToList()
        };

        var tempPath = _filePath + ".tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, file, JsonOptions, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            // A failed serialization must not leave accounts.json.tmp next to the real file forever.
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static FileAccount ToFileAccount(StoredAccount account) => new()
    {
        Id = account.Id,
        ProviderId = account.ProviderId,
        Username = account.Username,
        Uuid = account.Uuid,
        AccessToken = ProtectOrNull(account.AccessToken),
        RefreshToken = ProtectOrNull(account.RefreshToken),
        ExpiresAt = account.ExpiresAt,
        SkinUrl = account.SkinUrl,
        TokenPayload = ProtectOrNull(account.TokenPayload)
    };

    private static StoredAccount? FromFileAccount(FileAccount entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.ProviderId))
            return null;

        return new StoredAccount(
            Id: entry.Id,
            ProviderId: entry.ProviderId,
            Username: entry.Username ?? string.Empty,
            Uuid: entry.Uuid ?? string.Empty,
            AccessToken: TokenProtector.Unprotect(entry.AccessToken),
            RefreshToken: TokenProtector.Unprotect(entry.RefreshToken),
            ExpiresAt: entry.ExpiresAt,
            SkinUrl: entry.SkinUrl,
            TokenPayload: TokenProtector.Unprotect(entry.TokenPayload));
    }

    private static string? ProtectOrNull(string? value)
        => string.IsNullOrEmpty(value) ? null : TokenProtector.Protect(value);

    private sealed class AccountFile
    {
        public string? ActiveAccountId { get; set; }

        public List<FileAccount> Accounts { get; set; } = new();
    }

    private sealed class FileAccount
    {
        public string Id { get; set; } = string.Empty;

        public string ProviderId { get; set; } = string.Empty;

        public string? Username { get; set; }

        public string? Uuid { get; set; }

        public string? AccessToken { get; set; }

        public string? RefreshToken { get; set; }

        public DateTimeOffset? ExpiresAt { get; set; }

        public string? SkinUrl { get; set; }

        public string? TokenPayload { get; set; }
    }
}
