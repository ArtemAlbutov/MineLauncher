using Avalonia.Threading;

namespace MineLauncher.App.ViewModels;

internal static class TaskExtensions
{
    /// <summary>Fire-and-forget that never throws (constructor / void handlers).</summary>
    public static async void SafeFireAndForget(this Task task, Action<Exception> onError)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The call sites update bound properties; doing that from a worker thread is not allowed.
            if (Dispatcher.UIThread.CheckAccess())
                onError(ex);
            else
                Dispatcher.UIThread.Post(() => onError(ex), DispatcherPriority.Background);
        }
    }
}
