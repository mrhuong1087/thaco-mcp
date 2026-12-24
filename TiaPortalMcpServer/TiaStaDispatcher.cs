using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace TiaPortalMcpServer;

/// <summary>
/// Dedicated Single-Threaded Apartment (STA) dispatcher required by TIA Portal Openness COM/WPF objects.
/// </summary>
public sealed class TiaStaDispatcher : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private int _disposed;

    public TiaStaDispatcher(string threadName = "TiaOpennessSTA")
    {
        _thread = new Thread(RunLoop)
        {
            Name = threadName,
            IsBackground = true,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public int ManagedThreadId => _thread.ManagedThreadId;

    private void RunLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch
            {
                // Individual TaskCompletionSource instances capture exceptions.
            }
        }
    }

    public async Task<T> InvokeAsync<T>(Func<T> func, int timeoutMs, CancellationToken ct = default)
    {
        if (func is null) throw new ArgumentNullException(nameof(func));
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(TiaStaDispatcher));
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        Action action = () =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                var result = func();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        };

        try
        {
            _queue.Add(action, ct);
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(TiaStaDispatcher));
        }

        if (timeoutMs <= 0)
        {
            return await tcs.Task.ConfigureAwait(false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
        var completed = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);

        if (completed == tcs.Task)
        {
            timeoutCts.Cancel();
            return await tcs.Task.ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        throw new TimeoutException($"TIA Portal Openness operation timed out after {timeoutMs} ms.");
    }

    public Task InvokeAsync(Action action, int timeoutMs, CancellationToken ct = default)
    {
        return InvokeAsync(() =>
        {
            action();
            return true;
        }, timeoutMs, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _queue.CompleteAdding();
            if (!_thread.Join(TimeSpan.FromSeconds(5)))
            {
                Console.Error.WriteLine("[tia-portal-mcp] STA dispatcher thread did not exit within 5s.");
            }
        }
        catch
        {
            // Ignore shutdown errors.
        }
        finally
        {
            _queue.Dispose();
        }
    }
}
