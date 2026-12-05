using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MineLauncher.Core.Configuration;
using Velopack;
using Velopack.Sources;

namespace MineLauncher.App.Services;

/// <summary>
/// Velopack updates from a static feed. The feed URL is read from <c>launcher.json</c>
/// (<c>updateFeedUrl</c>) or <c>appsettings.json</c> (<c>Update:FeedUrl</c>); an empty value disables updates.
/// <para>
/// A static feed needs no GitHub account: any web host that serves the files from <c>releases/</c>
/// (<c>RELEASES</c>, <c>releases.win.json</c>, <c>*.nupkg</c>) works with <see cref="SimpleWebSource"/>.
/// </para>
/// <para>
/// Checking never downloads or restarts anything. The launcher applies an update only from the "Обновления"
/// button, and the view model refuses to do that while a game process is alive.
/// </para>
/// </summary>
public sealed class UpdateService
{
    private readonly ILogger<UpdateService> _logger;
    private readonly string? _feedUrl;
    private readonly UpdateManager? _manager;

    public UpdateService(LauncherConfigProvider configProvider, ILogger<UpdateService>? logger = null)
    {
        _logger = logger ?? NullLogger<UpdateService>.Instance;
        var configuredFeed = configProvider.Config.UpdateFeedUrl?.Trim();

        if (string.IsNullOrWhiteSpace(configuredFeed))
        {
            _logger.LogInformation("Update feed is not configured, update checks are disabled");
            return;
        }

        // An unsigned update must not travel over plain http: anyone on the path could replace the package.
        // Velopack rejects http for its own downloads, but the feed URL itself is validated here as well.
        if (!Uri.TryCreate(configuredFeed, UriKind.Absolute, out var feedUri) ||
            !string.Equals(feedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Update feed {Feed} is not an absolute https URL; updates are disabled", configuredFeed);
            return;
        }

        _feedUrl = configuredFeed;

        try
        {
            _manager = new UpdateManager(new SimpleWebSource(_feedUrl));
            _logger.LogInformation("Update feed: {Feed}", _feedUrl);
        }
        catch (Exception ex)
        {
            // Any Velopack construction problem must not break startup: updates become unavailable.
            _logger.LogWarning(ex, "Update manager is unavailable for {Feed}", _feedUrl);
            _manager = null;
        }
    }

    /// <summary>False when no feed is configured (or the configured feed is not https).</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_feedUrl);

    /// <summary>Why the last check failed, or null when it succeeded or was never run.</summary>
    public string? LastError { get; private set; }

    /// <summary>True when the launcher was installed by Velopack and a feed exists.</summary>
    public bool IsSupported => _manager is { IsInstalled: true };

    /// <summary>Human readable reason shown in the UI when updates cannot run.</summary>
    public string UnavailableReason =>
        !IsConfigured ? "Обновления не настроены"
        : _manager is not { IsInstalled: true } ? "Обновления: только для установленной версии"
        : string.Empty;

    /// <summary>Text for the UI when <see cref="CheckAsync"/> found nothing.</summary>
    public string UnsupportedOrDefault() =>
        UnavailableReason is { Length: > 0 } reason ? reason : "Обновлений нет";

    /// <summary>Returns the pending update, or null when the launcher is up to date / not installed.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        LastError = null;

        if (_manager is not { IsInstalled: true })
            return null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var checkTask = _manager.CheckForUpdatesAsync();
            return await checkTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed");
            LastError = ex.Message;
            return null;
        }
    }

    /// <summary>Downloads the update into the local package cache; null on success.</summary>
    public async Task<string?> DownloadUpdatesAsync(UpdateInfo update, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (_manager is not { IsInstalled: true })
            return "Обновление доступно только для установленной версии лаунчера";

        try
        {
            // The delegate parameter is non-nullable in Velopack; passing null is allowed at runtime.
            Action<int>? report = progress is null ? null : progress.Report;
            // Velopack 1.2 ignores CancellationToken
            await _manager.DownloadUpdatesAsync(update, report!, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update download failed");
            return $"Не удалось скачать обновление: {ex.Message}";
        }
    }

    /// <summary>Downloads the update and restarts the launcher into it.</summary>
    public async Task<string?> DownloadAndApplyAsync(UpdateInfo update, IProgress<int>? progress, CancellationToken cancellationToken = default)
    {
        if (_manager is not { IsInstalled: true })
            return "Обновление доступно только для установленной версии лаунчера";

        try
        {
            // The delegate parameter is non-nullable in Velopack; passing null is allowed at runtime.
            Action<int>? report = progress is null ? null : progress.Report;
            // Velopack 1.2 ignores CancellationToken
            await _manager.DownloadUpdatesAsync(update, report!, cancellationToken).ConfigureAwait(false);
            _manager.ApplyUpdatesAndRestart(update.TargetFullRelease);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update download failed");
            return $"Не удалось скачать обновление: {ex.Message}";
        }
    }
}
