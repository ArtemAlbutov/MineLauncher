using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MineLauncher.App.Collections;
using MineLauncher.Core.Services;

namespace MineLauncher.App.ViewModels;

/// <summary>
/// Live Minecraft stdout/stderr with follow, clear and save-to-file actions.
/// <para>
/// The game can print hundreds of lines per second. Every line used to be posted to the UI thread one by one,
/// which kept the launcher busy exactly while the game needed the CPU. Lines are now queued and flushed in
/// batches (at most ~8 times per second), and while the window is hidden nothing is flushed at all: the
/// bounded queue keeps the history, the UI thread stays idle.
/// </para>
/// </summary>
public partial class LogsViewModel : ObservableObject
{
    /// <summary>Keeps memory bounded during very long sessions.</summary>
    private const int MaxLines = 20_000;

    /// <summary>Lines buffered while the window is hidden; older ones are dropped first.</summary>
    private const int MaxPending = 25_000;

    /// <summary>Minimum gap between two UI flushes: a game log must not drive layout at 1000 Hz.</summary>
    private const int FlushIntervalMs = 120;

    private readonly ConcurrentQueue<LogLine> _pending = new();
    private long _lastFlushTicks;
    private int _flushScheduled;
    private volatile bool _uiActive = true;

    public LogsViewModel(LogDirectoryProvider directoryProvider)
    {
        LogDirectory = directoryProvider.LogDirectory;
    }

    /// <summary>Bulk collection: one Reset per flush instead of one notification per line.</summary>
    public RangeObservableCollection<LogLine> Lines { get; } = new();

    /// <summary>Launcher-side messages: settings, downloads, launch steps.</summary>
    public RangeObservableCollection<LogLine> LauncherLines { get; } = new();

    /// <summary>Minecraft process output: stdout and stderr.</summary>
    public RangeObservableCollection<LogLine> GameLines { get; } = new();

    public string LogDirectory { get; }

    [ObservableProperty]
    private bool _follow = true;

    [ObservableProperty]
    private string _status = "Логов пока нет. Запустите игру.";

    /// <summary>Raised after a batch was added, so the view can scroll to the end once per flush.</summary>
    public event EventHandler? LinesChanged;

    /// <summary>Called from the capture thread; only enqueues, the UI thread is touched by <see cref="Flush"/>.</summary>
    public void Append(LogLine line)
    {
        _pending.Enqueue(line);

        // A game that outruns the UI must not grow the queue without a bound.
        while (_pending.Count > MaxPending && _pending.TryDequeue(out _))
        {
        }

        if (_uiActive)
            ScheduleFlush();
    }

    /// <summary>Adds a launcher-side message (no Minecraft process required).</summary>
    public void AppendLauncher(string text) => Append(LogLine.Launcher(text));

    /// <summary>
    /// The window is hidden while the game runs: keep collecting into the bounded queue and stop touching the
    /// UI thread. The queue is flushed when the launcher is shown again.
    /// </summary>
    public void SetUiActive(bool active)
    {
        _uiActive = active;
        if (active)
            ScheduleFlush();
    }

    [RelayCommand]
    private void Clear()
    {
        while (_pending.TryDequeue(out _))
        {
        }

        Lines.ClearFast();
        LauncherLines.ClearFast();
        GameLines.ClearFast();
        Status = "Лог очищен";
        LinesChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        // Unsaved lines are still in the queue: a saved log must be the whole log.
        Flush();

        var text = string.Join(Environment.NewLine, Snapshot().Select(Format));
        Directory.CreateDirectory(LogDirectory);

        var path = Path.Combine(LogDirectory, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        try
        {
            await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(true);
            Status = $"Сохранено: {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Не удалось сохранить лог: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            Process.Start(new ProcessStartInfo(LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Status = $"Не удалось открыть папку логов: {ex.Message}";
        }
    }

    /// <summary>At most one queued flush at a time; the next one waits for the interval.</summary>
    private void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 1)
            return;

        var due = _lastFlushTicks + FlushIntervalMs;
        var delay = (int)Math.Max(0, due - Environment.TickCount64);
        if (delay == 0)
        {
            Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
            return;
        }

        _ = Task.Delay(delay).ContinueWith(
            _ => Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Runs on the UI thread: drains the queue into the bound collection in one batch.</summary>
    private void Flush()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        _lastFlushTicks = Environment.TickCount64;

        if (!_uiActive)
            return;

        var batch = new List<LogLine>(256);
        while (_pending.TryDequeue(out var line))
            batch.Add(line);

        if (batch.Count == 0)
            return;

        Lines.AddRange(batch);

        var launcher = batch.Where(l => l.IsLauncher).ToList();
        var game = batch.Where(l => !l.IsLauncher).ToList();
        if (launcher.Count > 0)
            LauncherLines.AddRange(launcher);
        if (game.Count > 0)
            GameLines.AddRange(game);

        var overflow = Lines.Count - MaxLines;
        if (overflow > 0)
        {
            Lines.TrimStart(overflow);
            if (LauncherLines.Count > MaxLines)
                LauncherLines.TrimStart(LauncherLines.Count - MaxLines);
            if (GameLines.Count > MaxLines)
                GameLines.TrimStart(GameLines.Count - MaxLines);
        }

        Status = $"Строк: {Lines.Count}";
        LinesChanged?.Invoke(this, EventArgs.Empty);
    }

    private List<LogLine> Snapshot() => Lines.ToList();

    private static string Format(LogLine line)
        => $"[{line.Timestamp:HH:mm:ss}] [{line.Source}] {line.Text}";
}

/// <summary>Where launcher and game logs are saved (<c>%APPDATA%\MineLauncher\logs</c>).</summary>
public sealed class LogDirectoryProvider
{
    public LogDirectoryProvider()
    {
        LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MineLauncher",
            "logs");
    }

    public string LogDirectory { get; }
}
