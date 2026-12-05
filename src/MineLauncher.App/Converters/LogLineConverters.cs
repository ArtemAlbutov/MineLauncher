using Avalonia.Data.Converters;

namespace MineLauncher.App.Converters;

/// <summary>
/// Presentation-only classification of a log line. The core model keeps stdout/stderr; the console
/// additionally tints Minecraft's WARN messages and marks launcher-authored lines.
/// </summary>
public static class LogLineConverters
{
    public static readonly IValueConverter IsWarning = new FuncValueConverter<string?, bool>(
        text => text is not null && text.Contains("WARN", StringComparison.OrdinalIgnoreCase));

    public static readonly IValueConverter IsLauncher = new FuncValueConverter<string?, bool>(
        source => string.Equals(source, "launcher", StringComparison.OrdinalIgnoreCase));
}
