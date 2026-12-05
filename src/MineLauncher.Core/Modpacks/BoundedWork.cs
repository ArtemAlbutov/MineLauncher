namespace MineLauncher.Core.Modpacks;

/// <summary>
/// Runs one piece of work per item while never letting more than a fixed number of them run at the same time.
/// <para>
/// A download is the one place where the old «one file after another» loop costs whole minutes, but firing
/// fifty requests at once earns a rate-limit ban instead. Each worker therefore waits for a slot of the shared
/// gate; the caller decides how many slots there are (five for Modrinth, six for CDN files, eight for icons).
/// </para>
/// <para>
/// A failing item never tears the whole run down and never hides the temporary files the other workers already
/// created: every worker stores its own outcome at its own index, so the caller can clean up the finished ones
/// and report the first error in plan order. Cancellation is captured the same way; the caller checks its own
/// token after the run, deletes what was staged and rethrows.
/// </para>
/// </summary>
internal static class BoundedWork
{
    /// <summary>Runs <paramref name="action"/> for every item; <c>null</c> marks an item that did not finish.</summary>
    public static async Task<TResult?[]> RunAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        int maxConcurrency,
        Func<TItem, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        var results = new TResult?[items.Count];
        if (items.Count == 0)
            return results;

        var slots = Math.Max(1, maxConcurrency);
        using var gate = new SemaphoreSlim(slots, slots);

        var workers = new Task[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var index = i;
            workers[i] = RunOneAsync(index);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return results;

        async Task RunOneAsync(int index)
        {
            try
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                results[index] = await action(items[index], cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the user cancels: the caller deletes the staged files and rethrows.
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
