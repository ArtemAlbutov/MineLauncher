namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Asks the user to confirm a destructive action. The UI supplies the implementation (a dialog);
/// Core only decides when a confirmation is required.
/// </summary>
public interface IConfirmationService
{
    Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken = default);
}

/// <summary>Confirmation that never asks — used by tests and non-interactive call sites.</summary>
public sealed class AlwaysConfirmService : IConfirmationService
{
    public static AlwaysConfirmService Instance { get; } = new();

    public Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken = default)
        => Task.FromResult(true);
}

/// <summary>Confirmation that always declines.</summary>
public sealed class NeverConfirmService : IConfirmationService
{
    public static NeverConfirmService Instance { get; } = new();

    public Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
