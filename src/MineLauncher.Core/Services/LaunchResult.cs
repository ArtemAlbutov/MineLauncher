namespace MineLauncher.Core.Services;

public sealed record LaunchResult(bool Started, int ProcessId, string Version, string Username, string? ErrorMessage = null);

/// <summary>Raised once when a launched game process exits, so the launcher can come back to the screen.</summary>
/// <param name="ExitCode">Process exit code, or -1 when it cannot be read.</param>
public sealed record GameExitedEventArgs(int ProcessId, int ExitCode);
