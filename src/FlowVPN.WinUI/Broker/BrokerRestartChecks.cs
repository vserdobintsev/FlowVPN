using System.IO.Pipes;
using System.Security.Principal;

namespace FlowVPN;

internal static class BrokerRestartChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        using (var engine = new VpnEngine())
        {
            bool connected = await engine.Connect(new Settings(), new VpnProfile(), reconnect: true);
            check(!connected && !engine.Running && !engine.Busy && engine.SessionToken.IsCancellationRequested,
                "Reconnect on a stopped engine cannot launch a broker or request Windows elevation");
        }
        await CheckClientOrdering(check);
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            using var client = new BrokerClient(pipe);
            var hidden = await client.State(token, includeConnections: false, totalsOnly: true);
            var totals = await client.State(token, includeConnections: true, totalsOnly: true);
            var full = await client.State(token, includeConnections: true);
            check(hidden is { Running: true, Snapshot: null, Logs.Length: 0 } &&
                totals is { Running: true, Snapshot: null, ProxyPassword: "", Logs: ["totals fixture"] } &&
                full is { Running: true, Snapshot: not null, ProxyPassword: "" },
                "Tray heartbeat, totals and full status remain distinct over a single broker session");
            await client.Stop(token);
            await worker.WaitAsync(token);
        });
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            // A real domain-base update can be much larger than an ordinary control frame.
            var domains = Enumerable.Range(0, 6000).Select(i => $"example-{i}.test").ToArray();
            for (int generation = 2; generation <= 3; generation++)
            {
                var prepared = await Exchange(pipe, new()
                {
                    Command = "prepare-restart"
                }, token);
                check(prepared.Success && prepared.State is { Running: false, ProxyPassword: "" } &&
                    !session.Running && !worker.IsCompleted, "Preparing a restart stops the old tunnel and keeps the same broker channel");
                var started = await Exchange(pipe, new()
                {
                    Command = "start",
                    Plan = new()
                    {
                        Domains = domains
                    }
                }, token);
                check(started.Success && started.State is { Running: true } state && state.ProcessId == generation &&
                    state.ProxyPassword == $"credential-{generation}" && session.LastPlan!.Domains.SequenceEqual(domains),
                    "The same broker starts exactly one replacement with the complete edited plan and fresh credentials");
                var heartbeat = await Exchange(pipe, new()
                {
                    Command = "heartbeat"
                }, token);
                check(heartbeat.Success && heartbeat.State is { Running: true, ProxyPassword: "" },
                    "The replacement tunnel reports liveness without resending its proxy credentials");
            }
            await Stop(pipe, worker, token);
            check(session.Disposed && !session.Running && session.Starts == 3 && session.Stops == 3,
                "Disconnect after repeated restarts terminates the broker and the last tunnel");
        });

        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            await Prepare(pipe, token);
            await Stop(pipe, worker, token);
            check(session.Disposed && !session.Running && session.Starts == 1,
                "An explicit disconnect during restart preparation never starts a replacement");
        });
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            await Prepare(pipe, token);
            pipe.Dispose();
            try
            {
                await worker.WaitAsync(token);
            }
            catch (IOException) { }
            check(session.Disposed && !session.Running && session.Starts == 1,
                "Losing the UI in the restart gap releases the broker without starting another tunnel");
        });
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            await Prepare(pipe, token);
            session.FailStart = true;
            var rejected = await Exchange(pipe, new()
            {
                Command = "start",
                Plan = new()
            }, token);
            await worker.WaitAsync(token);
            check(!rejected.Success && rejected.State is { ProxyPassword: "" } && session.Disposed && !session.Running && session.Starts == 2,
                "A replacement start failure releases partial resources and terminates the broker");
        });
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            session.FailStop = true;
            var rejected = await Exchange(pipe, new()
            {
                Command = "prepare-restart"
            }, token);
            await worker.WaitAsync(token);
            check(!rejected.Success && session.Disposed && !session.Running && session.Starts == 1,
                "A failed stop aborts the restart and closes the broker before another plan can run");
        });
        await WithActiveSession(async (pipe, session, worker, token) =>
        {
            await Prepare(pipe, token);
            await BrokerWire.WriteAsync(pipe, new BrokerRequest { Command = "heartbeat" }, token);
            bool rejected = false;
            try
            {
                await worker.WaitAsync(token);
            }
            catch (InvalidDataException) { rejected = true; }
            check(rejected && session.Disposed && session.Starts == 1, "Unrelated control traffic cannot keep a prepared broker alive");
        });
    }

    static async Task CheckClientOrdering(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var oldSession = CancellationTokenSource.CreateLinkedTokenSource(token);
        string name = BrokerPeer.CreateName();
        using var ui = BrokerPeer.CreateServerCore(name);
        using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await Task.WhenAll(ui.WaitForConnectionAsync(token), peer.ConnectAsync(token));
        using var client = new BrokerClient(ui);

        async Task<BrokerRequest> Read(string command)
        {
            var request = await BrokerWire.ReadAsync<BrokerRequest>(peer, token);
            if (request.Command != command)
                throw new InvalidDataException($"Expected {command}, got {request.Command}");
            return request;
        }
        Task Reply(BrokerReply reply) => BrokerWire.WriteAsync(peer, reply, token, BrokerWire.MaxReplyBytes);
        var traffic = client.Traffic(oldSession.Token);
        await Read("traffic"); // Hold the reply so an old-generation observer owns the client semaphore.
        using (var dialog = new CancellationTokenSource())
        {
            var queued = client.CloseConnection(Guid.NewGuid().ToString("D"), oldSession.Token, dialog.Token);
            dialog.Cancel();
            bool canceled = false;
            try
            {
                await queued;
            }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && !client.IsClosed, "Closing the dialog cancels a queued close without sending a frame");
        }
        using (var abandoned = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var waiting = client.Restart(new(), abandoned.Token, () => throw new InvalidOperationException("Canceled restart ran"), _ => { });
            abandoned.Cancel();
            bool canceled = false;
            try
            {
                await waiting;
            }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && !client.IsClosed, "Canceling a queued restart preserves the active channel and pending telemetry reply");
        }
        string[]? previousLogs = null;
        Task<BrokerState> restarting = client.Restart(new()
        {
            Domains = ["edited.test"]
        }, oldSession.Token,
            () => { oldSession.Cancel(); return token; }, lines => previousLogs = lines);
        check(!restarting.IsCompleted && !oldSession.IsCancellationRequested,
            "Restart waits for in-flight telemetry before retiring the active session");
        await Reply(new()
        {
            Success = true,
            Traffic = new CoreTrafficState().Snapshot()
        });
        await traffic;
        await Read("prepare-restart");
        var nextHeartbeat = client.State(token, includeConnections: false);
        await Reply(new()
        {
            Success = true,
            State = new()
            {
                Logs = ["old session log"]
            }
        });
        var replacement = await Read("start");
        await Reply(new()
        {
            Success = true,
            State = new()
            {
                Running = true,
                ProcessId = 2
            }
        });
        var state = await restarting;
        await Read("heartbeat");
        await Reply(new()
        {
            Success = true,
            State = new()
            {
                Running = true,
                ProcessId = 2
            }
        });
        var current = await nextHeartbeat;
        check(oldSession.IsCancellationRequested && !client.IsClosed && replacement.Plan!.Domains.SequenceEqual(["edited.test"]) &&
            previousLogs is ["old session log"] && state.ProcessId == 2 && current.ProcessId == 2,
            "Restart sends prepare and updated start consecutively, preserves old logs and releases the pipe to new observers");
        using (var dialog = new CancellationTokenSource())
        {
            string id = Guid.NewGuid().ToString("D");
            var close = client.CloseConnection(id, token, dialog.Token);
            var request = await Read("close");
            dialog.Cancel();
            var heartbeat = client.State(token, includeConnections: false);
            check(request.ConnectionId == id && !close.IsCompleted && !heartbeat.IsCompleted,
                "Dismissing a dialog in flight leaves the close reply ahead of queued observers");
            await Reply(new()
            {
                Success = true,
                State = new()
                {
                    Running = true,
                    ProcessId = 2,
                    Logs = ["closed"]
                }
            });
            var closed = await close;
            await Read("heartbeat");
            await Reply(new()
            {
                Success = true,
                State = new()
                {
                    Running = true,
                    ProcessId = 2
                }
            });
            var alive = await heartbeat;
            check(!client.IsClosed && closed.Logs is ["closed"] && alive.Running && alive.Logs.Length == 0,
                "Closing the dialog during a request preserves framing and the next heartbeat");
        }
        Task stopping = client.Stop(token);
        await Read("stop");
        await Reply(new()
        {
            Success = true,
            State = new()
        });
        await stopping;
        check(client.IsClosed, "Explicit stop after reconnect closes the client channel");
    }

    static async Task WithActiveSession(Func<NamedPipeServerStream, RecordingSession, Task, CancellationToken, Task> test)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        string name = BrokerPeer.CreateName();
        using var ui = BrokerPeer.CreateServerCore(name);
        using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await Task.WhenAll(ui.WaitForConnectionAsync(token), peer.ConnectAsync(token));
        var session = new RecordingSession();
        Task worker = BrokerHost.RunSessionAsync(peer, token, session);
        try
        {
            var initial = await Exchange(ui, new()
            {
                Command = "start",
                Plan = new()
            }, token);
            if (!initial.Success || initial.State is not { Running: true, ProcessId: 1, ProxyPassword: "credential-1" })
                throw new InvalidOperationException("Initial broker start did not activate the fixture");
            await test(ui, session, worker, token);
        }
        finally
        {
            await deadline.CancelAsync();
            ui.Dispose();
            try
            {
                await worker.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException) { }
        }
    }

    static async Task<BrokerReply> Exchange(Stream pipe, BrokerRequest request, CancellationToken token)
    {
        await BrokerWire.WriteAsync(pipe, request, token);
        return await BrokerWire.ReadAsync<BrokerReply>(pipe, token, BrokerWire.MaxReplyBytes);
    }

    static async Task Prepare(Stream pipe, CancellationToken token)
    {
        var reply = await Exchange(pipe, new()
        {
            Command = "prepare-restart"
        }, token);
        if (!reply.Success || reply.State is not { Running: false })
            throw new InvalidOperationException("Could not prepare restart");
    }

    static async Task Stop(Stream pipe, Task worker, CancellationToken token)
    {
        var reply = await Exchange(pipe, new()
        {
            Command = "stop"
        }, token);
        if (!reply.Success || reply.State is not { Running: false })
            throw new InvalidOperationException("Missing final stop acknowledgement");
        await worker.WaitAsync(token);
    }

    sealed class RecordingSession : BrokerHost.IBrokerSession
    {
        public int Starts
        {
            get; private set;
        }
        public int Stops
        {
            get; private set;
        }
        public bool Running
        {
            get; private set;
        }
        public bool Disposed
        {
            get; private set;
        }
        public bool FailStop
        {
            get; set;
        }
        public bool FailStart
        {
            get; set;
        }
        public BrokerPlan? LastPlan
        {
            get; private set;
        }
        public Task Start(BrokerPlan plan, CancellationToken token)
        {
            if (Running || Disposed)
                throw new InvalidOperationException("Overlapping start");
            Starts++;
            Running = true;
            LastPlan = plan;
            if (FailStart)
                throw new InvalidDataException("Failed after acquiring a resource");
            return Task.CompletedTask;
        }
        public Task Stop()
        {
            if (FailStop)
                throw new IOException("Unconfirmed stop");
            if (Running)
                Stops++;
            Running = false;
            return Task.CompletedTask;
        }
        public BrokerState LocalState(bool includeCredentials = false) => new()
        {
            Running = Running,
            ProcessId = Running ? Starts : 0,
            ProxyPassword = Running && includeCredentials ? $"credential-{Starts}" : ""
        };
        public Task<BrokerState> State(CancellationToken token, bool includeCredentials = false, bool totalsOnly = false)
        {
            var state = LocalState(includeCredentials);
            if (Running && totalsOnly)
                state.Logs = ["totals fixture"];
            else if (Running)
                state.Snapshot = new("fixture", 100, 200, [], DateTimeOffset.UtcNow);
            return Task.FromResult(state);
        }
        public Task CloseConnection(string id, CancellationToken token) => throw new NotSupportedException();
        public CoreTrafficSnapshot? Traffic(string? previousSession, long? afterSequence) => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            Running = false;
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
