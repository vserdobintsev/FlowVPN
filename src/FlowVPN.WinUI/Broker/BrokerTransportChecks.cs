using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal static class BrokerTransportChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        await CheckUplink(check);
        var checkInfo = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false) };
        foreach (string arg in new[] { "check", "-c", "stdin" })
            checkInfo.ArgumentList.Add(arg);
        using (var checkedCore = CoreIntegrity.Start(checkInfo))
        using (var job = new CoreJob(checkedCore.Process))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
        {
            await BrokerHost.WriteConfiguration(checkedCore.Process, """{"outbounds":[{"type":"direct","tag":"прямой"}]}"""u8.ToArray(), deadline.Token);
            await checkedCore.Process.WaitForExitAsync(deadline.Token);
            check(checkedCore.Process.ExitCode == 0, "The pinned core accepts the UTF-8 configuration and EOF from the broker pipe");
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await CheckPortHandoff(check, token);
        string nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using (var frame = new MemoryStream())
        {
            var request = new BrokerRequest { Command = "close", ConnectionId = Guid.NewGuid().ToString() };
            await BrokerWire.WriteAsync(frame, request, token);
            using var fragmented = new FragmentedStream(frame.ToArray());
            var result = await BrokerWire.ReadAsync<BrokerRequest>(fragmented, token);
            check(result.Command == request.Command && result.ConnectionId == request.ConnectionId,
                "Broker frames round-trip across fragmented pipe reads");
        }
        using (var large = new MemoryStream())
        {
            var plan = new BrokerPlan { Domains = Enumerable.Range(0, 16_384).Select(i => $"domain-{i}.example").ToArray() };
            var request = new BrokerRequest { Command = "start", Plan = plan };
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(request);
            check(await Rejected(() => BrokerWire.WriteAsync(large, request, token, expected.Length - 1)) && large.Length == 0,
                "An oversized segmented plan leaves no partial header");
            await BrokerWire.WriteAsync(large, request, token, expected.Length);
            check(large.Length == expected.Length + 4 && large.GetBuffer().AsSpan(4, expected.Length).SequenceEqual(expected),
                "Segmented plans preserve exact UTF-8 bytes at the frame limit");
            large.Position = 0;
            check((await BrokerWire.ReadAsync<BrokerRequest>(large, token)).Plan!.Domains.SequenceEqual(plan.Domains),
                "A plan spanning several chunks round trips in order");
        }
        foreach (int length in new[] { -1, 0, BrokerWire.MaxFrameBytes + 1, int.MaxValue })
        {
            using var frame = Frame("", length);
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerRequest>(frame, token)),
                "Broker rejects invalid advertised frame length " + length);
        }
        foreach (var example in new[]
        {
            ("{\"Command\":\"status\",\"Command\":\"stop\"}", "duplicate command"),
            ("""{"Command":"status","\u0043ommand":"stop"}""", "escaped duplicate command"),
            ("""{"Command":"start","Plan":null,"Plan":null}""", "duplicate null plan"),
            ("""{"Command":"start","Plan":{"Domains":[],"Domains":["test.invalid"]}}""", "duplicate plan array"),
            ("{\"Command\":\"start\",\"Plan\":{\"Kind\":\"Outline\",\"Kind\":\"OpenVPN\"}}", "nested duplicate field"),
            ("{\"Command\":\"status\",\"FileName\":\"cmd.exe\"}", "unknown command field"),
            ("{\"Command\":\"start\",\"Plan\":{\"Executable\":\"cmd.exe\"}}", "unknown plan field"),
            ("{\"Command\":\"status\"} {}", "trailing JSON"),
            ("null", "null request")
        })
        {
            using var frame = Frame(example.Item1);
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerRequest>(frame, token)), "Broker rejects " + example.Item2);
        }
        using (var frame = Frame("""{"Nonce":"a","Nonce":"b"}"""))
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerHandshake>(frame, token)), "Broker rejects duplicate handshake fields");
        foreach (var json in new[]
        {
            """{"Success":true,"Success":false}""",
            """{"State":{"Snapshot":{"Uploaded":0,"Uploaded":1}}}""",
            """{"State":{"AppliedUplink":{"Dns":"192.0.2.1","Dns":"192.0.2.2"}}}""",
            """{"Traffic":{"SessionId":"test","Frames":[{"Sequence":0,"Sequence":1}]}}"""
        })
        {
            using var frame = Frame(json);
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerReply>(frame, token)), "Broker rejects duplicate reply fields " + json);
        }
        using (var frame = Frame("{", 100))
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerRequest>(frame, token)), "Broker rejects a truncated payload");
        using (var frame = Frame(new string('[', 33) + "0" + new string(']', 33)))
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerRequest>(frame, token)), "Broker rejects excessive JSON nesting");
        using (var frame = Frame("{\"Command\":\"status\"}"))
            check(await Rejected(() => BrokerWire.ReadAsync<BrokerRequest>(frame, token, 4)), "Broker enforces the smaller control-frame limit");
        using (var frame = new MemoryStream())
            check(await Rejected(() => BrokerWire.WriteAsync(frame, new BrokerHandshake { Nonce = nonce }, token, 4)) && frame.Length == 0,
                "Broker rejects oversized writes before sending a partial frame");
        BrokerWire.ValidateHandshake(new BrokerHandshake { Nonce = nonce.ToLowerInvariant() }, nonce);
        check(Rejected(() => BrokerWire.ValidateHandshake(new BrokerHandshake { Version = 2, Nonce = nonce }, nonce)) &&
            Rejected(() => BrokerWire.ValidateHandshake(new BrokerHandshake { Nonce = (nonce[0] == '0' ? "1" : "0") + nonce[1..] }, nonce)) &&
            Rejected(() => BrokerWire.ValidateHandshake(new BrokerHandshake { Nonce = "bad" }, nonce)),
            "Broker handshake checks protocol version and the complete nonce");

        string pipeName = BrokerPeer.CreateName();
        var launch = BrokerHost.ParseArguments(["--broker", pipeName, nonce, int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        check(launch.Name == pipeName && launch.Nonce == nonce && launch.ParentId == int.MaxValue &&
            Rejected(() => BrokerHost.ParseArguments(["--broker", pipeName, nonce, "1", "--root", @"C:\attacker"])) &&
            Rejected(() => BrokerHost.ParseArguments(["--broker", @"remote\pipe", nonce, "1"])) &&
            Rejected(() => BrokerHost.ParseArguments(["--broker", pipeName, nonce, "-1"])) &&
            Rejected(() => BrokerHost.ParseArguments(["--broker", pipeName, nonce, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)])),
            "Broker launch accepts only the four fixed arguments and an external parent PID");
        check(Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "execute" }, false)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "start", Plan = new() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "status", Plan = new() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "heartbeat", ConnectionId = Guid.NewGuid().ToString() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "close", ConnectionId = "../../configs" }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "stop", ConnectionId = Guid.NewGuid().ToString() }, true)),
            "An active broker rejects a second start, unexpected payloads and invalid connection IDs");
        check(Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "prepare-restart" }, false)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "prepare-restart", Plan = new() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "prepare-restart", ConnectionId = Guid.NewGuid().ToString() }, true)),
            "Restart preparation requires an active tunnel and carries no plan or connection identifier");

        BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals" }, true);
        check(Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals" }, false)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals", Plan = new() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals", ConnectionId = Guid.NewGuid().ToString() }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals", AfterSequence = 0 }, true)) &&
            Rejected(() => BrokerHost.ValidateRequest(new BrokerRequest { Command = "totals", TrafficSession = Guid.NewGuid().ToString("N") }, true)),
            "A totals poll requires a running session and cannot carry a plan, connection ID or traffic cursor");

        var logs = new BrokerHost.LogBuffer();
        using (var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 65536)))))
            await logs.Capture(reader);
        string[] longLine = logs.Drain();
        check(longLine.Length == 1 && longLine[0].Length == 2001, "Broker bounds unterminated engine log lines");
        using (var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 1000))))))
            await logs.Capture(reader);
        string[] burst = logs.Drain();
        check(burst.Length == 129 && burst[0].Contains("872", StringComparison.Ordinal) && burst[^1] == "999" && logs.Drain().Length == 0,
            "Broker log bursts retain a bounded tail and report dropped lines");

        // This is a local, unelevated duplex test. No UAC prompt, engine process or TUN is created.
        if (Native.IsAdmin)
            check(Rejected(() => { using var forbidden = BrokerPeer.CreateServer(pipeName); }), "An elevated UI cannot create a production broker channel");
        else
        {
            using var ordinary = BrokerPeer.CreateServer(BrokerPeer.CreateName());
            check(ordinary != null, "An ordinary UI can create its production broker channel");
        }
        using var server = BrokerPeer.CreateServerCore(pipeName);
        check(Rejected(() => { using var duplicate = BrokerPeer.CreateServerCore(pipeName); }), "Broker refuses a second pipe instance");
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token));
        using var self = Process.GetCurrentProcess();
        check(Rejected(() => BrokerPeer.ValidateClient(server, self)) && Rejected(() => BrokerPeer.ValidateServer(client, self)),
            "Broker peer authentication rejects equal-elevation processes despite a matching SID and PID");
        Task session = BrokerHost.RunSessionAsync(client, token);
        await BrokerWire.WriteAsync(server, new BrokerRequest { Command = "status" }, token);
        var status = await BrokerWire.ReadAsync<BrokerReply>(server, token);
        check(status.Success && status.State is { Running: false, ProcessId: 0, ProxyPassword: "", Snapshot: null },
            "An idle broker returns bounded state without process handles or control secrets");
        await BrokerWire.WriteAsync(server, new BrokerRequest { Command = "heartbeat" }, token);
        var heartbeat = await BrokerWire.ReadAsync<BrokerReply>(server, token);
        check(heartbeat.Success && heartbeat.State is { Running: false, ProxyPassword: "", Snapshot: null },
            "The tray heartbeat reports process state without collecting connection details");
        await BrokerWire.WriteAsync(server, new BrokerRequest { Command = "stop" }, token);
        var stopped = await BrokerWire.ReadAsync<BrokerReply>(server, token);
        await session.WaitAsync(token);
        check(stopped.Success && stopped.State is { Running: false }, "Broker stop acknowledges and terminates its single session");

        string disconnectName = BrokerPeer.CreateName();
        using var disconnectServer = BrokerPeer.CreateServerCore(disconnectName);
        using var disconnectClient = new NamedPipeClientStream(".", disconnectName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await Task.WhenAll(disconnectServer.WaitForConnectionAsync(token), disconnectClient.ConnectAsync(token));
        Task disconnected = BrokerHost.RunSessionAsync(disconnectClient, token);
        disconnectServer.Dispose();
        check(await Rejected(() => disconnected.WaitAsync(token)), "Closing the UI channel terminates an idle broker session");
        await BrokerRestartChecks.Run(check);
    }

    static async Task CheckUplink(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var applied = new Uplink("Wi-Fi", "192.0.2.53") { AdapterId = "adapter-a" };
        using var frame = new MemoryStream();
        await BrokerWire.WriteAsync(frame, new BrokerReply { Success = true, State = new() { AppliedUplink = applied } }, token);
        frame.Position = 0;
        var received = (await BrokerWire.ReadAsync<BrokerReply>(frame, token)).State?.AppliedUplink;
        check(received is { IsValid: true } && received == applied, "Startup preserves the applied adapter and DNS across IPC");
        check(applied != (applied with
        {
            AdapterId = "adapter-b"
        }) && applied != (applied with
        {
            Name = "Ethernet"
        }),
            "Adapter replacement and renaming invalidate a pinned network");
        int attempts = 0;
        var changed = applied with
        {
            Dns = "198.51.100.53"
        };
        var samples = await Task.WhenAll(
            VpnEngine.ObserveUplink(applied, () => changed, token),
            VpnEngine.ObserveUplink(applied, () => ++attempts == 1 ? changed : applied, token),
            VpnEngine.ObserveUplink(applied, () => throw new NetworkInformationException(), token));
        check(samples[0] == changed && VpnConnectivity.Assess(true, samples[0] == applied, true) == VpnHealth.NetworkChanged,
            "A persistent DNS change on the same adapter requests reconnection even if a probe would succeed");
        check(attempts == 2 && samples[1] == applied && samples[2] == null,
            "A second observation distinguishes a transient DNS change from a missing uplink");
    }

    static async Task CheckPortHandoff(Action<bool, string> check, CancellationToken token)
    {
        // Only our two ordinary loopback reservations are opened. Startup outcomes are injected.
        var ports = new HashSet<int>();
        var sequence = new List<string>();
        Task Stop()
        {
            sequence.Add("stop");
            return Task.CompletedTask;
        }
        await BrokerPortHandoff.Start((proxy, control) =>
        {
            sequence.Add("start");
            ports.Add(((IPEndPoint)proxy.LocalEndpoint).Port);
            ports.Add(((IPEndPoint)control.LocalEndpoint).Port);
            return sequence.Count switch
            {
                1 => throw new CorePortConflictException(),
                3 => throw new CoreExitedBeforeReadyException(),
                _ => Task.CompletedTask
            };
        }, Stop, token);
        check(ports.Count == 6 && sequence.SequenceEqual(["start", "stop", "start", "stop", "start"]),
            "A listener conflict or early exit closes the previous attempt before allocating two entirely fresh ports");

        sequence.Clear();
        var conflict = new CorePortConflictException();
        try
        {
            await BrokerPortHandoff.Start((_, _) => { sequence.Add("start"); throw conflict; }, Stop, token);
        }
        catch (CorePortConflictException error) when (ReferenceEquals(error, conflict)) { sequence.Add("failed"); }
        check(sequence.SequenceEqual(["start", "stop", "start", "stop", "start", "stop", "failed"]),
            "Three unsuccessful handoffs close all attempts and report the last startup error");

        foreach (Exception failure in new Exception[] { new InvalidDataException(), new UnauthorizedAccessException(), new IOException(), new TimeoutException() })
        {
            sequence.Clear();
            try
            {
                await BrokerPortHandoff.Start((_, _) => { sequence.Add("start"); throw failure; }, Stop, token);
            }
            catch (Exception error) when (ReferenceEquals(error, failure)) { sequence.Add("failed"); }
            check(sequence.SequenceEqual(["start", "failed"]), "The handoff preserves " + failure.GetType().Name + " without a retry");
        }
        sequence.Clear();
        var cleanupError = new IOException();
        try
        {
            await BrokerPortHandoff.Start((_, _) => { sequence.Add("start"); throw conflict; },
                () => { sequence.Add("stop"); throw cleanupError; }, token);
        }
        catch (IOException error) when (ReferenceEquals(error, cleanupError)) { sequence.Add("failed"); }
        check(sequence.SequenceEqual(["start", "stop", "failed"]), "Cleanup failure prevents another child from starting");
        sequence.Clear();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await BrokerPortHandoff.Start((_, _) => { sequence.Add("start"); throw conflict; },
                () => { cancel.Cancel(); return Stop(); }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { sequence.Add("cancelled"); }
        check(sequence.SequenceEqual(["start", "stop", "cancelled"]), "Cancellation during cleanup prevents the next attempt");

        var logs = new BrokerHost.LogBuffer();
        async Task Append(string line)
        {
            using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(line)));
            await logs.Capture(reader);
        }
        await Append("FATAL[0000] start service: TUN adapter unavailable");
        check(logs.ReportsOtherStartupFailure(0, 54321, 54322), "A specific fatal engine startup error stays terminal");
        long boundary = logs.LineCount;
        await Append("FATAL[0000] start service: listen tcp 127.0.0.1:54322: bind: fixture");
        check(!logs.ReportsOtherStartupFailure(boundary, 54321, 54322) && logs.ReportsOtherStartupFailure(boundary, 54323, 54324),
            "An early exit on a selected endpoint is recognized independently of the OS language and earlier attempts");
        check(BrokerPortHandoff.IsClosedPipe(new IOException("fixture", unchecked((int)0x8007006D))) &&
            BrokerPortHandoff.IsClosedPipe(new IOException("fixture", unchecked((int)0x800700E8))) &&
            BrokerPortHandoff.IsClosedPipe(new IOException("fixture", unchecked((int)0x800700E9))) &&
            !BrokerPortHandoff.IsClosedPipe(new IOException("fixture", unchecked((int)0x80070005))),
            "Broken configuration pipes are recognized by Win32 code while access denial remains distinct");
    }

    static MemoryStream Frame(string value, int? advertised = null)
    {
        byte[] payload = Encoding.UTF8.GetBytes(value), data = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data, advertised ?? payload.Length);
        payload.CopyTo(data, 4);
        return new MemoryStream(data);
    }
    static bool Rejected(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or InvalidOperationException or Win32Exception) { return true; }
    }
    static async Task<bool> Rejected(Func<Task> action)
    {
        try
        {
            await action();
            return false;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or ArgumentException) { return true; }
    }
    sealed class FragmentedStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
    }
}
