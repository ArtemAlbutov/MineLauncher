using CmlLib.Core.Installers;

namespace MineLauncher.Core.Services;

/// <summary>One visible step of the install pipeline (a version, a loader, a modpack, Java).</summary>
/// <param name="Current">Work units done so far.</param>
/// <param name="Total">Work units expected; 0 means "not known yet".</param>
/// <param name="Detail">What is being downloaded right now (file name), empty when unknown.</param>
public sealed record InstallProgressEntry(
    string Stage,
    string Title,
    string Detail,
    int Current,
    int Total)
{
    /// <summary>0–100 for a progress bar; 0 while the total is still unknown.</summary>
    public double Percent => Total > 0 ? Math.Clamp(Current * 100.0 / Total, 0, 100) : 0;

    /// <summary>"12/340" style counter, empty while the total is unknown.</summary>
    public string Counter => Total > 0 ? $"{Current}/{Total}" : string.Empty;
}

/// <summary>Snapshot of everything CmlLib is doing, for the status bar and the logs screen.</summary>
public sealed record InstallProgressSnapshot(
    IReadOnlyList<InstallProgressEntry> Entries,
    string Summary,
    bool IsActive,
    string Eta = "")
{
    public static InstallProgressSnapshot Idle { get; } =
        new(Array.Empty<InstallProgressEntry>(), string.Empty, false);

    /// <summary>Percent of the whole list: the average of every stage.</summary>
    public double OverallPercent => Entries.Count == 0 ? 0 : Entries.Average(e => e.Percent);
}

/// <summary>
/// The single place where a download shows up in the UI. Every CmlLib install (a vanilla version, Forge, Fabric)
/// reports through here, so the user always sees which version is being downloaded and how far it got,
/// whoever started it — the launch screen, the "create build" dialog or a modpack import.
/// </summary>
public sealed class InstallProgressHub
{
    private readonly object _sync = new();
    private readonly Dictionary<string, InstallProgressEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    /// <summary>When the current install started; null while nothing is running. Used for the ETA.</summary>
    private DateTimeOffset? _startedAt;

    /// <summary>Raised on whatever thread produced the change; subscribers marshal to the UI themselves.</summary>
    public event EventHandler<InstallProgressSnapshot>? Changed;

    public InstallProgressSnapshot Current
    {
        get
        {
            lock (_sync)
            {
                return new InstallProgressSnapshot(
                    _order.Select(key => _entries[key]).ToList(),
                    BuildSummary(),
                    _entries.Count > 0,
                    BuildEtaLocked());
            }
        }
    }

    /// <summary>
    /// Registers a stage before its install starts, so the version is named in the UI before the first byte
    /// arrives. Returns a disposable that removes the stage when the install ends.
    /// </summary>
    public IDisposable Begin(string key, string stage, string title)
    {
        Update(key, stage, title, detail: string.Empty, current: 0, total: 0);
        return new Scope(this, key);
    }

    /// <summary>Publishes the counters of an install; the title is set from the request at the start.</summary>
    public void Report(string key, string stage, InstallerProgressChangedEventArgs e)
    {
        var current = e.ProgressedTasks;
        var total = e.TotalTasks;
        var fileName = ShortFileName(e.Name);
        var detail = e.EventType switch
        {
            InstallerEventType.Queued => fileName.Length > 0 ? fileName : "в очереди",
            InstallerEventType.Done => "готово",
            _ => fileName
        };

        Update(key, stage, title: null, detail, current, total);
    }

    /// <summary>A free-text update for a stage that is not a CmlLib file list (modpack, Java).</summary>
    public void Report(string key, string stage, string title, string detail, int current, int total)
        => Update(key, stage, title, detail, current, total);

    /// <summary>Marks a stage as finished: it disappears from the list when it was the last one.</summary>
    public void Complete(string key) => Remove(key);

    /// <summary>The last segment of a download path: a full URL reads as noise in a one-line status bar.</summary>
    private static string ShortFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var trimmed = name.TrimEnd('/');
        var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
    }

    private void Update(string key, string? stage, string? title, string? detail, int current, int total)
    {
        InstallProgressSnapshot snapshot;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (stage is null || title is null)
                    return;

                _order.Add(key);
                _startedAt ??= DateTimeOffset.UtcNow;
                entry = new InstallProgressEntry(
                    Stage: stage,
                    Title: title,
                    Detail: detail ?? string.Empty,
                    Current: current,
                    Total: total);
            }
            else
            {
                // The counters never go backwards: CmlLib reports "done" with the last task number as well.
                var progressed = Math.Max(entry.Current, current);
                entry = entry with
                {
                    Stage = stage ?? entry.Stage,
                    Title = title ?? entry.Title,
                    Detail = detail ?? entry.Detail,
                    Current = progressed,
                    Total = total > 0 ? Math.Max(entry.Total, total) : entry.Total
                };
            }

            _entries[key] = entry;
            snapshot = SnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
    }

    private void Remove(string key)
    {
        InstallProgressSnapshot snapshot;
        lock (_sync)
        {
            if (!_entries.Remove(key))
                return;

            _order.Remove(key);

            // Nothing is downloading: the next install starts its own ETA window from zero.
            if (_order.Count == 0)
                _startedAt = null;

            snapshot = SnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
    }

    private InstallProgressSnapshot SnapshotLocked()
        => new(_order.Select(key => _entries[key]).ToList(), BuildSummary(), _entries.Count > 0, BuildEtaLocked());

    /// <summary>
    /// Грубая оценка остатка: средний процент по стадиям и время с начала установки. Точность не важна —
    /// важно, что вместо «висит» пользователь видит «~2 мин».
    /// </summary>
    private string BuildEtaLocked()
    {
        if (_startedAt is null || _entries.Count == 0)
            return string.Empty;

        var percent = _entries.Values.Average(e => e.Percent);
        if (percent < 5)
            return string.Empty;

        var elapsed = (DateTimeOffset.UtcNow - _startedAt.Value).TotalSeconds;
        if (elapsed < 5)
            return string.Empty;

        var left = elapsed * (100.0 - percent) / percent;
        if (left < 1 || left > 3600)
            return string.Empty;

        return left >= 60 ? $"~{left / 60:0} мин" : $"~{left:0} с";
    }

    private string BuildSummary()
    {
        if (_order.Count == 0)
            return string.Empty;

        // One line in the status bar: the first stage is the one the user just asked for.
        var first = _entries[_order[0]];
        var counter = first.Counter.Length > 0 ? $" · {first.Counter}" : string.Empty;
        var detail = string.IsNullOrWhiteSpace(first.Detail) ? string.Empty : $" · {first.Detail}";
        var more = _order.Count > 1 ? $" (+{_order.Count - 1})" : string.Empty;
        return $"{first.Title}: {first.Stage}{counter}{detail}{more}";
    }

    private sealed class Scope : IDisposable
    {
        private readonly InstallProgressHub _hub;
        private readonly string _key;
        private int _disposed;

        public Scope(InstallProgressHub hub, string key)
        {
            _hub = hub;
            _key = key;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _hub.Remove(_key);
        }
    }
}

/// <summary>Wraps an <see cref="IProgress{T}"/> so a CmlLib install shows up in the <see cref="InstallProgressHub"/>
/// and still reaches the caller's own progress object.
/// </summary>
public sealed class HubProgress : IProgress<InstallerProgressChangedEventArgs>
{
    private readonly InstallProgressHub _hub;
    private readonly string _key;
    private readonly string _stage;
    private readonly IProgress<InstallerProgressChangedEventArgs>? _inner;

    public HubProgress(InstallProgressHub hub, string key, string stage, IProgress<InstallerProgressChangedEventArgs>? inner = null)
    {
        _hub = hub;
        _key = key;
        _stage = stage;
        _inner = inner;
    }

    public void Report(InstallerProgressChangedEventArgs value)
    {
        _hub.Report(_key, _stage, value);
        _inner?.Report(value);
    }
}
