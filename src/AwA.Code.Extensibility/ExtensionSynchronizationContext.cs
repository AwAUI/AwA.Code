using System.Threading.Channels;

namespace AwA.Code.Extensibility;

/// <summary>
/// Single-threaded synchronization context that runs all extension code (activation, command handlers, provider
/// callbacks and their continuations) on one dedicated thread, mirroring the Node extension host event loop so
/// extension authors never deal with concurrent callbacks.
/// </summary>
internal sealed class ExtensionSynchronizationContext : SynchronizationContext
{
    private readonly Channel<(SendOrPostCallback Callback, object? State)> queue =
        Channel.CreateUnbounded<(SendOrPostCallback, object?)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Thread thread;

    public ExtensionSynchronizationContext()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "AwA extension main" };
        thread.Start();
    }

    public bool IsOnExtensionThread => Thread.CurrentThread == thread;

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (!queue.Writer.TryWrite((d, state)))
            HostConnection.Log("Dropped work item posted after the extension thread stopped.");
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsOnExtensionThread)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        }, null);
        done.Wait();
        if (failure is not null)
            throw new InvalidOperationException("Synchronous extension callback failed.", failure);
    }

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Runs <paramref name="work"/> on the extension thread and completes when it does.</summary>
    public Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(static async state =>
        {
            var (fn, completion) = ((Func<Task<T>>, TaskCompletionSource<T>))state!;
            try
            {
                completion.TrySetResult(await fn());
            }
            catch (OperationCanceledException oce)
            {
                completion.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }, (work, tcs));
        return tcs.Task;
    }

    public Task RunAsync(Func<Task> work) => RunAsync(async () =>
    {
        await work();
        return true;
    });

    public void Complete() => queue.Writer.TryComplete();

    private void Run()
    {
        SetSynchronizationContext(this);
        var reader = queue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var item))
            {
                try
                {
                    item.Callback(item.State);
                }
                catch (Exception ex)
                {
                    HostConnection.Log($"Unhandled exception on the extension thread: {ex}");
                }
            }
        }
    }
}
