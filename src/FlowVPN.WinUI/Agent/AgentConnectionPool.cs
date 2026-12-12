namespace FlowVPN;

// One idle connection pool per window. Each client still owns its headers, deadline and
// cancellation. Never lend an in-use handler to a concurrent title or catalog request.
internal sealed class AgentConnectionPool
{
    readonly Lock gate = new();
    Entry? idle;
    int generation;

    sealed record Entry(AgentAccount Account, CancellationToken Route, SocketsHttpHandler Handler);

    internal HttpClient Rent(AgentAccount account, CancellationToken route, Func<SocketsHttpHandler> create)
    {
        route.ThrowIfCancellationRequested();
        // The system route can change outside FlowVPN, with no session token to invalidate sockets.
        if (!route.CanBeCanceled || string.IsNullOrEmpty(account.VpnProfileId))
            return new HttpClient(create()) { Timeout = TimeSpan.FromMinutes(5) };
        lock (gate)
        {
            var entry = idle;
            idle = null;
            if (entry == null || !entry.Account.SameDestination(account) || entry.Route != route)
            {
                entry?.Handler.Dispose();
                var handler = create();
                handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
                handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30);
                entry = new(account, route, handler);
            }
            return new Lease(this, entry, generation) { Timeout = TimeSpan.FromMinutes(5) };
        }
    }

    sealed class Lease(AgentConnectionPool pool, Entry entry, int version)
        : HttpClient(entry.Handler, disposeHandler: false)
    {
        int returned;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref returned, 1) == 0)
                pool.Return(entry, version);
        }
    }

    void Return(Entry entry, int version)
    {
        lock (gate)
        {
            if (generation == version && !entry.Route.IsCancellationRequested && idle == null)
                idle = entry;
            else
                entry.Handler.Dispose();
        }
    }

    internal void Clear(bool stoppedRouteOnly = false)
    {
        lock (gate)
        {
            if (stoppedRouteOnly && idle?.Route.IsCancellationRequested != true)
                return;
            generation++;
            idle?.Handler.Dispose();
            idle = null;
        }
    }
}
