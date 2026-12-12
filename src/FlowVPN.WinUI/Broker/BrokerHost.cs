using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace FlowVPN;

// The elevated entry point deliberately never initializes Store, WinUI, importers or updater code.
internal static class BrokerHost
{
    public static int Run(string[] args)
    {
        try
        {
#if FLOWVPN_PACKAGE && !FLOWVPN_PACKAGE_PREVIEW
            if (!BrokerPeer.HasPackageIdentity() || !Native.IsAdmin)
                return 1;
            var launch = ParseArguments(args);
            return RunAsync(launch.Name, launch.Nonce, launch.ParentId).GetAwaiter().GetResult();
#else
            return 1;
#endif
        }
        catch { return 1; }
    }

    internal static (string Name, string Nonce, int ParentId) ParseArguments(string[] args)
    {
        if (args.Length != 4 || args[0] != "--broker" || !BrokerWire.IsNonce(args[2]) ||
            !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) || parent <= 0 || parent == Environment.ProcessId)
            throw new ArgumentException("Некорректные параметры служебного процесса VPN.");
        BrokerPeer.ValidateName(args[1]);
        return (args[1], args[2], parent);
    }

    static async Task<int> RunAsync(string name, string nonce, int parentId)
    {
        using var parent = Process.GetProcessById(parentId);
        _ = parent.SafeHandle;
        using var lifetime = new CancellationTokenSource();
        Task parentWatch = WatchParent(parent, lifetime);
        // Identification prevents the unelevated pipe server from impersonating this elevated token.
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(20));
                await pipe.ConnectAsync(handshake.Token);
                BrokerPeer.ValidateServer(pipe, parent);
                await BrokerWire.WriteAsync(pipe, new BrokerHandshake { Nonce = nonce }, handshake.Token, BrokerWire.MaxHandshakeBytes);
                BrokerWire.ValidateHandshake(await BrokerWire.ReadAsync<BrokerHandshake>(pipe, handshake.Token, BrokerWire.MaxHandshakeBytes), nonce);
            }
            await RunSessionAsync(pipe, lifetime.Token);
            return 0;
        }
        finally
        {
            lifetime.Cancel();
            await parentWatch;
        }
    }

    static async Task WatchParent(Process parent, CancellationTokenSource lifetime)
    {
        try
        {
            await parent.WaitForExitAsync(lifetime.Token);
            lifetime.Cancel();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (InvalidOperationException) { lifetime.Cancel(); }
    }

    internal static void ValidateRequest(BrokerRequest request, bool alreadyStarted, bool restartPending = false)
    {
        bool valid = request.Command switch
        {
            "start" => !alreadyStarted && request.Plan != null && request.ConnectionId == null,
            "stop" => request.Plan == null && request.ConnectionId == null,
            "status" or "heartbeat" => !restartPending && request.Plan == null && request.ConnectionId == null,
            "totals" => alreadyStarted && !restartPending && request.Plan == null && request.ConnectionId == null,
            "prepare-restart" => alreadyStarted && request.Plan == null && request.ConnectionId == null,
            "traffic" => alreadyStarted && request.Plan == null && request.ConnectionId == null,
            "close" => alreadyStarted && request.Plan == null && Guid.TryParse(request.ConnectionId, out _),
            _ => false
        };
        bool validCursor = request.Command == "traffic"
            ? request.AfterSequence is not < 0 && (request.TrafficSession == null ||
                (request.AfterSequence.HasValue && Guid.TryParseExact(request.TrafficSession, "N", out _)))
            : request.AfterSequence == null && request.TrafficSession == null;
        if (!valid || !validCursor)
            throw new InvalidDataException("Недопустимая команда управления VPN.");
    }

    // Tests can exercise framing/lifecycle here without enabling the production elevated CLI.
    internal static async Task RunSessionAsync(Stream pipe, CancellationToken token, IBrokerSession? tunnel = null)
    {
        await using var session = tunnel ?? new Session();
        bool started = false, restartPending = false;
        while (!token.IsCancellationRequested)
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
            operation.CancelAfter(TimeSpan.FromSeconds(30));
            var request = await BrokerWire.ReadAsync<BrokerRequest>(pipe, operation.Token,
                started ? BrokerWire.MaxControlBytes : BrokerWire.MaxFrameBytes);
            ValidateRequest(request, started, restartPending);
            BrokerReply reply;
            bool end = request.Command == "stop";
            try
            {
                switch (request.Command)
                {
                    case "start":
                        await session.Start(request.Plan!, operation.Token);
                        started = true;
                        restartPending = false;
                        break;
                    case "prepare-restart":
                        if (!session.Running)
                            throw new InvalidOperationException("Туннель уже завершился.");
                        await session.Stop();
                        // Exactly one new start frame (or a final stop) may follow on this pipe.
                        // Idle waiting, partial frames and parent exit retain the original deadlines.
                        started = false;
                        restartPending = true;
                        break;
                    case "close":
                        await session.CloseConnection(request.ConnectionId!, operation.Token);
                        break;
                    case "stop":
                        await session.Stop();
                        break;
                }
                reply = request.Command switch
                {
                    "traffic" => new() { Success = true, Traffic = session.Traffic(request.TrafficSession, request.AfterSequence) },
                    "heartbeat" => new() { Success = true, State = session.LocalState() },
                    "totals" => new() { Success = true, State = await session.State(operation.Token, totalsOnly: true) },
                    _ => new() { Success = true, State = await session.State(operation.Token, request.Command == "start") }
                };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                end |= request.Command is "start" or "prepare-restart";
                reply = new()
                {
                    Success = false,
                    Error = request.Command switch
                    {
                        "start" when e is CorePortConflictException => "Не удалось занять локальные порты VPN после трёх попыток. Попробуйте подключиться ещё раз.",
                        "start" => "Не удалось запустить VPN. Проверьте параметры подключения и журнал.",
                        "prepare-restart" => "Не удалось перезапустить VPN. Подключитесь заново.",
                        _ => "Не удалось выполнить команду VPN."
                    },
                    State = session.LocalState()
                };
            }
            await BrokerWire.WriteAsync(pipe, reply, operation.Token, BrokerWire.MaxReplyBytes);
            if (end)
                return;
        }
    }

    static string Short(string value, int length) => value.Length <= length ? value : value[..length];

    // Own the reply container and enforce its limits independently of the HTTP parser.
    // A sealed, immutable row can be shared once every field is within the wire bounds.
    internal static CoreSnapshot BoundSnapshot(CoreSnapshot snapshot)
    {
        var source = snapshot.Connections;
        int count = Math.Min(source.Count, CoreControl.MaximumConnections);
        CoreConnection[] rows = count == 0 ? [] : new CoreConnection[count];
        Span<char> canonical = stackalloc char[36];
        for (int i = 0; i < rows.Length; i++)
        {
            var row = source[i];
            if (!Guid.TryParse(row.Id, out var id) || !id.TryFormat(canonical, out _, "D"))
                throw new InvalidDataException("Некорректный идентификатор соединения API.");
            bool sameId = canonical.SequenceEqual(row.Id);
            rows[i] = sameId && row.Host.Length <= 253 && row.ProcessPath.Length <= 512 &&
                row.Route.Length <= 256 && row.DestinationIp.Length <= 64 ? row : row with
                {
                    Id = sameId ? row.Id : new string(canonical),
                    Host = Short(row.Host, 253),
                    ProcessPath = Short(row.ProcessPath, 512),
                    Route = Short(row.Route, 256),
                    DestinationIp = Short(row.DestinationIp, 64)
                };
        }
        return snapshot with
        {
            Version = Short(snapshot.Version, 64),
            Connections = rows
        };
    }

    internal static async Task WriteConfiguration(Process process, ReadOnlyMemory<byte> configuration, CancellationToken token)
    {
        try
        {
            var stdin = process.StandardInput.BaseStream;
            await stdin.WriteAsync(configuration, token);
            await stdin.FlushAsync(token);
        }
        finally { process.StandardInput.Close(); }
    }

    internal interface IBrokerSession : IAsyncDisposable
    {
        bool Running
        {
            get;
        }
        Task Start(BrokerPlan plan, CancellationToken token);
        Task Stop();
        BrokerState LocalState(bool includeCredentials = false);
        Task<BrokerState> State(CancellationToken token, bool includeCredentials = false, bool totalsOnly = false);
        Task CloseConnection(string id, CancellationToken token);
        CoreTrafficSnapshot? Traffic(string? previousSession, long? afterSequence);
    }

    sealed class Session : IBrokerSession
    {
        readonly LogBuffer logs = new();
        CoreIntegrity? core;
        CoreJob? job;
        CoreControl? control;
        CoreTrafficMonitor? traffic;
        ProxyAccess? proxy;
        CoreTcpPeer? readyPeer;
        Task[] readers = [];
        int proxyPort;
        Uplink? appliedUplink;
        public bool Running => core != null && !core.Process.HasExited;

        public async Task Start(BrokerPlan plan, CancellationToken token)
        {
            ConfigBuilder.CheckForConflictingTunnel();
            var link = ConfigBuilder.Detect();
            await BrokerPortHandoff.Start((proxySocket, controlSocket) =>
                StartAttempt(plan, link, proxySocket, controlSocket, token), Stop, token);
        }

        async Task StartAttempt(BrokerPlan plan, Uplink link, TcpListener proxyReservation, TcpListener controlReservation, CancellationToken token)
        {
            appliedUplink = link;
            proxyPort = ((IPEndPoint)proxyReservation.LocalEndpoint).Port;
            proxy = new ProxyAccess();
            control = new CoreControl((IPEndPoint)controlReservation.LocalEndpoint);
            byte[] configuration = BrokerConfig.EncodeForCore(plan, link, proxyPort, control, proxy);
            long firstLine = logs.LineCount;
            CoreTcpPeer peer;
            try
            {
                try
                {
                    peer = await StartCore(configuration, proxyReservation, controlReservation, token);
                }
                finally { CryptographicOperations.ZeroMemory(configuration); }
                await peer.WaitForListeners(core!.Process, control.Port, proxyPort, token);
            }
            catch (CoreExitedBeforeReadyException error)
            {
                await Task.WhenAll(readers).WaitAsync(token);
                // A short-lived port owner can be gone before our first TCP table snapshot.
                // Preserve a specific fatal cause reported by this child, such as a TUN error.
                if (logs.ReportsOtherStartupFailure(firstLine, control.Port, proxyPort))
                    throw new IOException("Движок не запустился. Подробности находятся в журнале.", error);
                throw;
            }
            control.Bind(peer);
            readyPeer = peer;
            traffic = new CoreTrafficMonitor(control);
        }

        async Task<CoreTcpPeer> StartCore(ReadOnlyMemory<byte> configuration, TcpListener proxyReservation, TcpListener controlReservation, CancellationToken token)
        {
            if (configuration.Length > BrokerWire.MaxFrameBytes)
                throw new InvalidDataException("Конфигурация VPN превышает допустимый размер.");

            var verified = CoreIntegrity.Start(StartInfo("check", hiddenConsole: false));
            try
            {
                using (var checkedJob = new CoreJob(verified.Process))
                {
                    Task output = logs.Capture(verified.Process.StandardOutput), error = logs.Capture(verified.Process.StandardError);
                    await WriteConfiguration(verified.Process, configuration, token);
                    await verified.Process.WaitForExitAsync(token);
                    await Task.WhenAll(output, error).WaitAsync(token);
                    if (verified.Process.ExitCode != 0)
                        throw new InvalidDataException("Движок отклонил конфигурацию VPN. Подробности находятся в журнале.");
                }
                token.ThrowIfCancellationRequested();
                verified.StartNext(StartInfo("run", hiddenConsole: true));
                core = verified;
            }
            catch { verified.Dispose(); throw; }
            job = new CoreJob(core.Process);
            var peer = CoreTcpPeer.FromProcess(core.Process);
            readers = [logs.Capture(core.Process.StandardOutput), logs.Capture(core.Process.StandardError)];
            // sing-box binds only after it receives the configuration on stdin.
            proxyReservation.Stop();
            controlReservation.Stop();
            try
            {
                await WriteConfiguration(core.Process, configuration, token);
            }
            catch (IOException error) when (core.Process.HasExited || BrokerPortHandoff.IsClosedPipe(error))
            {
                // Pipe closure can be observable just before the process handle is signalled.
                try
                {
                    await core.Process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(1), token);
                }
                catch (TimeoutException) { }
                if (core.Process.HasExited)
                    throw new CoreExitedBeforeReadyException(error);
                throw;
            }
            return peer;
        }

        static ProcessStartInfo StartInfo(string command, bool hiddenConsole)
        {
            var start = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = !hiddenConsole,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            foreach (string arg in new[] { "--disable-color", command, "-c", "stdin" })
                start.ArgumentList.Add(arg);
            return start;
        }

        public BrokerState LocalState(bool includeCredentials = false)
        {
            bool ready = readyPeer != null && Running;
            return new()
            {
                Running = ready,
                ProcessId = ready ? readyPeer!.ProcessId : 0,
                ProcessCreatedAt = ready ? readyPeer!.CreatedAt : 0,
                Logs = logs.Drain(),
                ProxyPort = ready ? proxyPort : 0,
                ProxyUsername = includeCredentials && ready ? proxy!.Username : "",
                ProxyPassword = includeCredentials && ready ? proxy!.Password : "",
                AppliedUplink = includeCredentials && ready ? appliedUplink : null
            };
        }

        public async Task<BrokerState> State(CancellationToken token, bool includeCredentials = false, bool totalsOnly = false)
        {
            CoreSnapshot? boundedSnapshot = null;
            string controlError = "";
            if (readyPeer != null && Running && control != null)
            {
                try
                {
                    boundedSnapshot = await RefreshSnapshot(control, traffic?.State, totalsOnly, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException or InvalidOperationException or FormatException)
                {
                    if (includeCredentials)
                        throw new IOException("Не удалось подтвердить готовность API движка.", e);
                    controlError = "API движка временно недоступен.";
                }
            }
            if (includeCredentials && (boundedSnapshot == null || !Running))
                throw new IOException("Движок завершился при запуске.");
            var state = LocalState(includeCredentials);
            state.Snapshot = boundedSnapshot;
            state.ControlError = controlError;
            return state;
        }

        public Task CloseConnection(string id, CancellationToken token) =>
            (control ?? throw new InvalidOperationException("Движок не запущен.")).CloseConnection(id, token);

        public CoreTrafficSnapshot? Traffic(string? previousSession, long? afterSequence) => traffic?.State.Snapshot(previousSession, afterSequence);

        public async Task Stop()
        {
            readyPeer = null;
            try
            {
                if (traffic != null)
                {
                    await traffic.DisposeAsync();
                    traffic = null;
                }
                if (core != null && !core.Process.HasExited)
                {
                    Task stopping = Native.Stop(core.Process);
                    try
                    {
                        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    catch (TimeoutException)
                    {
                        // Closing our job terminates its child. Confirm exit before a replacement can start.
                        job?.Dispose();
                        job = null;
                        _ = stopping.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        await stopping.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                }
            }
            finally
            {
                job?.Dispose();
                job = null;
                core?.Dispose();
                core = null;
                control?.Dispose();
                control = null;
                proxy = null;
                proxyPort = 0;
                appliedUplink = null;
                if (readers.Length != 0)
                    await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(3));
                readers = [];
            }
        }

        public async ValueTask DisposeAsync() => await Stop();
    }

    // Totals remain authoritative even when no UI consumer needs individual connections.
    // A missing snapshot distinguishes an omitted collection from an observed empty list.
    internal static async Task<CoreSnapshot?> RefreshSnapshot(CoreControl control, CoreTrafficState? traffic, bool totalsOnly, CancellationToken token)
    {
        var snapshot = await control.Snapshot(token, totalsOnly);
        traffic?.RecordTotals(snapshot);
        return totalsOnly ? null : BoundSnapshot(snapshot);
    }

    // Both streams share a bounded ring; an unterminated line cannot grow without limit.
    internal sealed class LogBuffer
    {
        const int MaxLines = 128, MaxLineCharacters = 2000;
        readonly Queue<string> lines = new();
        readonly object gate = new();
        long lineCount;
        public long LineCount
        {
            get
            {
                lock (gate)
                    return lineCount;
            }
        }

        public bool ReportsOtherStartupFailure(long firstLine, int controlPort, int proxyPort)
        {
            string control = $"listen tcp 127.0.0.1:{controlPort}: bind: ";
            string proxy = $"listen tcp 127.0.0.1:{proxyPort}: bind: ";
            lock (gate)
            {
                int skip = (int)Math.Clamp(firstLine - (lineCount - lines.Count), 0, lines.Count);
                return lines.Skip(skip).Any(line =>
                    (line.StartsWith("FATAL", StringComparison.Ordinal) || line.StartsWith("panic:", StringComparison.Ordinal) ||
                     line.StartsWith("fatal error:", StringComparison.Ordinal)) &&
                    !line.Contains(control, StringComparison.Ordinal) && !line.Contains(proxy, StringComparison.Ordinal));
            }
        }
        int dropped;
        public async Task Capture(StreamReader reader)
        {
            char[] buffer = new char[1024];
            var line = new StringBuilder(MaxLineCharacters);
            bool truncated = false;
            try
            {
                int length;
                while ((length = await reader.ReadAsync(buffer)) != 0)
                    for (int i = 0; i < length; i++)
                    {
                        char character = buffer[i];
                        if (character == '\n')
                        {
                            Add(line.ToString() + (truncated ? "…" : ""));
                            line.Clear();
                            truncated = false;
                        }
                        else if (character != '\r')
                        {
                            if (line.Length < MaxLineCharacters)
                                line.Append(character);
                            else
                                truncated = true;
                        }
                    }
                if (line.Length != 0)
                    Add(line.ToString() + (truncated ? "…" : ""));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        void Add(string value)
        {
            lock (gate)
            {
                lineCount++;
                if (lines.Count == MaxLines)
                {
                    lines.Dequeue();
                    dropped++;
                }
                lines.Enqueue(value);
            }
        }
        public string[] Drain()
        {
            lock (gate)
            {
                string[] result = dropped == 0 ? [.. lines] : ["Пропущено старых строк журнала: " + dropped, .. lines];
                lines.Clear();
                dropped = 0;
                return result;
            }
        }
    }
}
