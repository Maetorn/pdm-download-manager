using System.Collections.Concurrent;

namespace PDM.Core.Ipc;

/// <summary>
/// Downloads the browser hands over: exactly one side may go on. PDM says "I have it" (it is in the list on the disk, not
/// running), the extension stops the browser's own download, looks whether that worked and tells PDM; only then PDM begins.
/// </summary>
public sealed class HandOvers
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _open = new(StringComparer.Ordinal);

    /// <summary>How long the extension may take to stop the browser's download.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The extension says how it ended.</summary>
    /// <returns>False: nobody waits for that any more.</returns>
    public bool Confirm(string id, bool taken) => _open.TryGetValue(id, out var waiting) && waiting.TrySetResult(taken);

    /// <param name="id">The extension's name for this hand-over; null: an older extension, or nothing to stop in the browser. Then
    /// it counts that the answer got there.</param>
    /// <param name="answer">Does the work; the answer, and whether PDM takes the download.</param>
    /// <param name="settled">True: PDM's. False: the browser goes on with it. Null: PDM's answer got there, but nothing came back
    /// (the browser was closed or has crashed): either may be the case.</param>
    public Task RunAsync(Stream client, string? id, Func<Task<(byte[] Answer, bool Takes)>> answer, Func<bool?, Task> settled, CancellationToken ct)
    {
        // Before the answer goes out: the confirmation comes over another connection and may be faster than we are.
        var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (id != null) _open[id] = confirmed;
        var takes = false;
        return Run();

        async Task Run()
        {
            try
            {
                await PipeServer.HandOverAsync(client, async () =>
                {
                    (var bytes, takes) = await answer().ConfigureAwait(false);
                    return bytes;
                }, async delivered =>
                {
                    if (!takes) return;
                    bool? result = delivered;
                    if (delivered && id != null)
                    {
                        try { result = await confirmed.Task.WaitAsync(Patience, ct).ConfigureAwait(false); }
                        catch (TimeoutException) { result = null; }
                    }
                    await settled(result).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // PDM ends: the download is in the list, not running
            finally
            {
                if (id != null) _open.TryRemove(new(id, confirmed));
            }
        }
    }
}
