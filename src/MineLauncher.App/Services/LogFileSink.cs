using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MineLauncher.App.Services;

/// <summary>
/// Appends the launcher log to <c>%APPDATA%\MineLauncher\logs\launcher.log</c> (the folder the "Логи" tab shows).
/// <para>
/// The window is hidden while the game runs and the app is not a console program, so nothing written to
/// <see cref="Console"/> can be seen in a normal build. A file sink keeps every diagnostic (a dropped registry
/// entry, a refused install, the path that was checked) readable after the fact.
/// </para>
/// </summary>
public sealed class LogFileSink : ILoggerProvider
{
    private const long MaxFileSize = 4 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly string _path;

    public LogFileSink(string? path = null)
    {
        _path = path ?? DefaultPath;
        TryRotate();
    }

    /// <summary>Full path of the log file, so the settings screen can open it.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MineLauncher",
        "logs",
        "launcher.log");

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
    }

    private void Write(string line)
    {
        // Logging must never take the app down: a locked or full disk is silently ignored.
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
        }
    }

    private void TryRotate()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length < MaxFileSize)
                return;

            File.Move(_path, _path + ".1", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(ex);
        }
    }

    private sealed class FileLogger(LogFileSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);
            var line = new StringBuilder(160)
                .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(logLevel.ToString().ToUpperInvariant()[..4]).Append("] ")
                .Append(category)
                .Append(": ").Append(message);
            if (exception is not null)
                line.Append(Environment.NewLine).Append(exception);

            sink.Write(line.ToString());
        }
    }
}
