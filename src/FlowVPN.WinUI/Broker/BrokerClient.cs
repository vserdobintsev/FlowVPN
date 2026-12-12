using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

namespace FlowVPN;

internal sealed class BrokerRejectedException(string message, BrokerState? state) : InvalidOperationException(message)
{
    public BrokerState? State { get; } = state;
}

// The unelevated UI owns this pipe. Closing it is the broker's fail-closed stop signal.
internal sealed class BrokerClient : IDisposable
{
    readonly string name = BrokerPeer.CreateName();
    readonly string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    readonly NamedPipeServerStream pipe;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim requests = new(1, 1);
    readonly object processLock = new();
    Process? brokerProcess;
    Task brokerExit = Task.CompletedTask;
    int disposed, started;
    public bool IsClosed => Volatile.Read(ref disposed) != 0;
    public bool ExitConfirmed
    {
        get
        {
            lock (processLock)
                return brokerExit.IsCompletedSuccessfully;
        }
    }

    public BrokerClient()
    {
        EnsureSupported();
        pipe = BrokerPeer.CreateServer(name);
    }

    // Local transport checks exercise request ordering on an already connected test pipe.
    internal BrokerClient(NamedPipeServerStream connectedPipe)
    {
        if (!connectedPipe.IsConnected)
            throw new ArgumentException("A connected pipe is required.", nameof(connectedPipe));
        pipe = connectedPipe;
        started = 1;
    }

    internal static void EnsureSupported()
    {
#if FLOWVPN_PACKAGE && !FLOWVPN_PACKAGE_PREVIEW
        if (BrokerPeer.HasPackageIdentity() && !Native.IsAdmin && !Entry.Preview && !Entry.VisualTest && !Entry.ReleaseUiTest)
            return;
#endif
        throw new InvalidOperationException("Подключение доступно в установленной рабочей версии FlowVPN. Откройте её без прав администратора: Windows запросит разрешение только для VPN.");
    }

    internal static ProcessStartInfo CreateStartInfo(string pipeName, string sessionNonce, int parentId)
    {
        BrokerPeer.ValidateName(pipeName);
        if (!BrokerWire.IsNonce(sessionNonce) || parentId <= 0)
            throw new ArgumentException("Некорректные параметры сеанса VPN.");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "FlowVPN.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (string value in new[] { "--broker", pipeName, sessionNonce, parentId.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(value);
        return start;
    }

    public async Task<BrokerState> Start(BrokerPlan plan, CancellationToken token)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Сеанс VPN уже был запущен.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            // ShellExecute can wait for UAC. Cancellation closes the pipe immediately;
            // a late approval cannot start a tunnel without the authenticated UI.
            var launch = Task.Run(() => Process.Start(CreateStartInfo(name, nonce, Environment.ProcessId)));
            Process? child;
            try
            {
                child = await launch.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch
            {
                _ = launch.ContinueWith(completed =>
                {
                    if (completed.Status == TaskStatus.RanToCompletion)
                        completed.Result?.Dispose();
                    else
                        _ = completed.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            if (child == null)
                throw new InvalidOperationException("Windows не запустила процесс VPN.");
            lock (processLock)
            {
                if (IsClosed)
                {
                    child.Dispose();
                    throw new ObjectDisposedException(nameof(BrokerClient));
                }
                brokerProcess = child;
                brokerExit = ObserveExit(child);
            }
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            BrokerPeer.ValidateClient(pipe, child);
            var hello = await BrokerWire.ReadAsync<BrokerHandshake>(pipe, deadline.Token, BrokerWire.MaxHandshakeBytes).ConfigureAwait(false);
            BrokerWire.ValidateHandshake(hello, nonce);
            await BrokerWire.WriteAsync(pipe, hello, deadline.Token, BrokerWire.MaxHandshakeBytes).ConfigureAwait(false);
            return await Exchange(new()
            {
                Command = "start",
                Plan = plan
            }, deadline.Token).ConfigureAwait(false);
        }
        catch { Dispose(); throw; }
    }

    // Retire the old observers only after their last request has finished. Canceling
    // a partially read frame would close this authenticated pipe and its broker.
    public async Task<BrokerState> Restart(BrokerPlan plan, CancellationToken active, Func<CancellationToken> beginReplacement,
        Action<string[]> capturePreviousLogs)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(active, lifetime.Token);
        waiting.CancelAfter(TimeSpan.FromSeconds(30));
        // beginReplacement updates the engine on the caller's synchronization context.
        try
        {
            await requests.WaitAsync(waiting.Token);
        }
        catch (OperationCanceledException error) when (!active.IsCancellationRequested && !IsClosed)
        {
            throw new TimeoutException("Процесс VPN занят. Повторите переподключение.", error);
        }
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            var token = beginReplacement();
            try
            {
                BrokerState stopped;
                try
                {
                    stopped = (await ExchangeFrame(new()
                    {
                        Command = "prepare-restart"
                    }, token).ConfigureAwait(false)).State!;
                }
                catch (BrokerRejectedException error)
                {
                    // Even if the replacement targets another profile, these logs belong to the old one.
                    if (error.State != null)
                        capturePreviousLogs(error.State.Logs);
                    throw new InvalidOperationException(error.Message, error);
                }
                capturePreviousLogs(stopped.Logs);
                if (stopped.Running)
                    throw new InvalidDataException("Предыдущее подключение VPN не остановлено.");
                return (await ExchangeFrame(new()
                {
                    Command = "start",
                    Plan = plan
                }, token).ConfigureAwait(false)).State!;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Процесс VPN не ответил во время переподключения. Подключитесь заново.", error);
            }
        }
        finally { requests.Release(); }
    }

    public Task<BrokerState> State(CancellationToken token, bool includeConnections, bool totalsOnly = false) =>
        Exchange(new()
        {
            Command = !includeConnections ? "heartbeat" : totalsOnly ? "totals" : "status"
        }, token);
    public async Task<CoreTrafficSnapshot> Traffic(CancellationToken token, string? previousSession = null, long afterSequence = 0) =>
        (await ExchangeReply(new()
        {
            Command = "traffic",
            TrafficSession = previousSession,
            AfterSequence = afterSequence
        }, token).ConfigureAwait(false)).Traffic!;
    public async Task<BrokerState> CloseConnection(string id, CancellationToken session, CancellationToken dialog)
    {
        if (!Guid.TryParseExact(id, "D", out _))
            throw new ArgumentException("Некорректный идентификатор соединения.");
        return (await ExchangeReply(new()
        {
            Command = "close",
            ConnectionId = id
        }, session, dialog).ConfigureAwait(false)).State!;
    }
    public async Task Stop(CancellationToken token)
    {
        try
        {
            if (!IsClosed)
                await Exchange(new()
                {
                    Command = "stop"
                }, token).ConfigureAwait(false);
        }
        finally
        {
            Dispose();
            Task exit;
            lock (processLock)
            {
                // A failed wait is not an exit. Keep the original process handle and
                // allow an explicit later stop to retry observing that same process.
                if (brokerExit.IsFaulted && brokerProcess != null)
                {
                    _ = brokerExit.Exception;
                    brokerExit = ObserveExit(brokerProcess);
                }
                exit = brokerExit;
            }
            await exit.WaitAsync(token).ConfigureAwait(false);
        }
    }

    async Task ObserveExit(Process child)
    {
        await child.WaitForExitAsync().ConfigureAwait(false);
        lock (processLock)
        {
            child.Dispose();
            if (ReferenceEquals(brokerProcess, child))
                brokerProcess = null;
        }
    }

    async Task<BrokerState> Exchange(BrokerRequest request, CancellationToken token) =>
        (await ExchangeReply(request, token).ConfigureAwait(false)).State!;

    async Task<BrokerReply> ExchangeReply(BrokerRequest request, CancellationToken token, CancellationToken cancelWhileQueued = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        waiting.CancelAfter(TimeSpan.FromSeconds(30));
        using var queued = cancelWhileQueued.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(waiting.Token, cancelWhileQueued)
            : null;
        var turn = queued?.Token ?? waiting.Token;
        await requests.WaitAsync(turn).ConfigureAwait(false);
        try
        {
            // Once committed, drain the reply even if the dialog goes away. A partial frame
            // would retire the shared pipe and stop the tunnel. Session and deadline still apply.
            turn.ThrowIfCancellationRequested();
            return await ExchangeFrame(request, waiting.Token).ConfigureAwait(false);
        }
        finally { requests.Release(); }
    }

    // The caller owns requests across the whole exchange (both frames during restart).
    async Task<BrokerReply> ExchangeFrame(BrokerRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            await BrokerWire.WriteAsync(pipe, request, deadline.Token,
                request.Command == "start" ? BrokerWire.MaxFrameBytes : BrokerWire.MaxControlBytes).ConfigureAwait(false);
            var reply = await BrokerWire.ReadAsync<BrokerReply>(pipe, deadline.Token, BrokerWire.MaxReplyBytes).ConfigureAwait(false);
            if (!reply.Success)
                throw new BrokerRejectedException(reply.Error ?? "Процесс VPN отклонил запрос.", reply.State);
            if (request.Command == "traffic" ? reply.Traffic is null : reply.State is null)
                throw new InvalidDataException("Процесс VPN не сообщил состояние.");
            return reply;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
            // A partial frame must never be reused by the next request.
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            lifetime.Cancel();
        }
        finally { pipe.Dispose(); }
        // ObserveExit retains the original process handle until the broker has stopped.
        // Pending asynchronous operations still own the CTS/semaphore registrations.
        // Their managed containers are collected with this session after completion.
    }
}
