namespace FlowVPN;

// A wake belongs to one broker session. Only its existing reader advances the replay cursor.
// A request arriving during a read gets the next sample, even if the first reply was already in flight.
internal sealed class TrafficPollSignal
{
    readonly Lock gate = new();
    readonly SemaphoreSlim wake = new(0, 1);
    TaskCompletionSource? pending;
    bool stopped;

    public Task Request()
    {
        lock (gate)
        {
            if (stopped)
                return Task.CompletedTask;
            if (pending == null)
            {
                pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wake.Release();
            }
            return pending.Task;
        }
    }

    public TaskCompletionSource? BeginRead()
    {
        lock (gate)
        {
            if (pending == null)
                return null;
            wake.Wait(0); // The request may have raced a timer expiry.
            var request = pending;
            pending = null;
            return request;
        }
    }

    public Task WaitAsync(bool hidden, CancellationToken token) =>
        wake.WaitAsync(TimeSpan.FromSeconds(hidden ? 2 : 1), token);

    public void Stop()
    {
        lock (gate)
        {
            stopped = true;
            pending?.TrySetResult();
            pending = null;
        }
    }
}
