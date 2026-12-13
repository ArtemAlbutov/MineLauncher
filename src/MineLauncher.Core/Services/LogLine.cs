namespace MineLauncher.Core.Services;

/// <summary>One line of Minecraft output captured from the game process.</summary>
/// <param name="Source"><c>stdout</c>, <c>stderr</c> or <c>launcher</c> for messages produced by the launcher itself.</param>
public sealed record LogLine(DateTimeOffset Timestamp, string Source, string Text)
{
    public bool IsError => string.Equals(Source, "stderr", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for lines the launcher writes itself; false for the game process output.</summary>
    public bool IsLauncher => string.Equals(Source, "launcher", StringComparison.OrdinalIgnoreCase);

    public static LogLine Launcher(string text) => new(DateTimeOffset.Now, "launcher", text);
}
