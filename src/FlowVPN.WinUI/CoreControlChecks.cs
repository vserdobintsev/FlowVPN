using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlowVPN;

internal static class CoreControlChecks
{
    public static async Task Run()
    {
        var passed = new List<string>();
        void Check(bool condition, string label)
        {
            if (!condition)
                throw new InvalidOperationException(label);
            passed.Add(label);
        }
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int proxyPort = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        using var api = new CoreControl(proxyPort);
        var proxyAccess = new ProxyAccess();
        string file = Path.Combine(Store.Run, "clash-api-check-" + Guid.NewGuid().ToString("N") + ".json");
        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["disabled"] = true },
            ["inbounds"] = new JsonArray { new JsonObject { ["type"] = "mixed", ["listen"] = "127.0.0.1", ["listen_port"] = proxyPort, ["users"] = proxyAccess.Users() } },
            ["outbounds"] = new JsonArray { new JsonObject { ["type"] = "direct", ["tag"] = "direct" } },
            ["route"] = new JsonObject { ["final"] = "direct" },
            ["experimental"] = api.Configuration()
        };
        Process? process = null;
        CoreIntegrity? verifiedCore = null;
        CoreJob? job = null;
        CoreTrafficMonitor? monitor = null;
        CoreTcpPeer? sessionPeer = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            Store.WriteJson(file, config);
            await CoreCli.Run("check", "-c", file);
            Check(api.Port != proxyPort && api.Secret.Length == 64 && config["experimental"]!["clash_api"]!["external_controller"]!.ToString().StartsWith("127.0.0.1:"), "Control API is loopback-only with a fresh 256-bit secret and a separate port");
            var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string arg in new[] { "--disable-color", "run", "-c", file })
                start.ArgumentList.Add(arg);
            verifiedCore = await Task.Run(() => CoreIntegrity.Start(start));
            process = verifiedCore.Process;
            job = new CoreJob(process);
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var peer = CoreTcpPeer.FromProcess(process);
            sessionPeer = peer;
            await peer.WaitForListeners(process, api.Port, proxyPort, timeout.Token);
            bool unboundRefused = false;
            try
            {
                await api.Snapshot(timeout.Token);
            }
            catch (HttpRequestException ex) when (ex.InnerException is IOException) { unboundRefused = true; }
            Check(unboundRefused, "Management requests require an explicitly bound child");
            var mismatchedGeneration = peer with
            {
                CreatedAt = peer.CreatedAt - 1
            };
            bool staleRefused = false;
            try
            {
                using var unused = await mismatchedGeneration.Connect(new DnsEndPoint("127.0.0.1", proxyPort), proxyPort, timeout.Token);
            }
            catch (IOException) { staleRefused = true; }
            Check(staleRefused, "A matching PID with a different process creation time is rejected");
            api.Bind(peer);
            Check(true, "Both loopback listeners belong to the verified child before any secret is sent");
            CoreSnapshot? snapshot = null;
            while (snapshot == null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException("API test core failed: " + await stderr);
                try
                {
                    snapshot = await api.Snapshot(timeout.Token);
                }
                catch (HttpRequestException) { await Task.Delay(100, timeout.Token); }
            }
            Check(snapshot.Version.Contains(UpdateProtocol.ExpectedCoreVersion()) && snapshot.Connections.Count == 0, "Bundled sing-box answers version and initial connection snapshot over authenticated API");
            using var anonymous = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var response = await anonymous.GetAsync($"http://127.0.0.1:{api.Port}/version", timeout.Token);
            Check(response.StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated API requests are rejected");
            using var anonymousTraffic = await anonymous.GetAsync($"http://127.0.0.1:{api.Port}/traffic", timeout.Token);
            Check(anonymousTraffic.StatusCode == HttpStatusCode.Unauthorized, "Traffic streams require the same secret as other management endpoints");
            monitor = new CoreTrafficMonitor(api);
            while (!monitor.State.Snapshot().HasSample)
                await Task.Delay(50, timeout.Token);
            Check(monitor.State.Snapshot().Sequence > 0, "Bundled sing-box supplies a bounded one-second traffic stream without connection polling");
            using var unauthenticatedProxy = new TcpClient();
            await unauthenticatedProxy.ConnectAsync(IPAddress.Loopback, proxyPort, timeout.Token);
            await unauthenticatedProxy.GetStream().WriteAsync(new byte[] { 5, 1, 0 }, timeout.Token);
            byte[] negotiation = new byte[2];
            await unauthenticatedProxy.GetStream().ReadExactlyAsync(negotiation, timeout.Token);
            Check(negotiation.SequenceEqual(new byte[] { 5, 255 }), "Loopback SOCKS5 proxy rejects anonymous authentication before accepting a destination");
            var proxy = new CoreProxy(proxyPort, new NetworkCredential(proxyAccess.Username, proxyAccess.Password), peer);
            using var traffic = BoundedHttp.Client(TimeSpan.FromSeconds(10), proxy);
            int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
            await CheckAgentProxy(proxy, proxyAccess, peer, targetPort, proxyPort, target, timeout.Token, Check);
            var transfer = traffic.GetStringAsync($"http://127.0.0.1:{targetPort}/test", timeout.Token);
            using var accepted = await target.AcceptTcpClientAsync(timeout.Token);
            var requestBuffer = new byte[1];
            await accepted.GetStream().ReadExactlyAsync(requestBuffer, timeout.Token);
            await accepted.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\n\r\nx"), timeout.Token);
            do
            {
                snapshot = await api.Snapshot(timeout.Token);
                if (snapshot.Connections.Count == 0)
                    await Task.Delay(100, timeout.Token);
            } while (snapshot.Connections.Count == 0);
            Check(snapshot.Connections.Count == 1, "API reports a real loopback-only proxied connection");
            var withoutRows = await BrokerHost.RefreshSnapshot(api, monitor.State, totalsOnly: true, timeout.Token);
            var counters = monitor.State.Snapshot();
            Check(withoutRows == null && counters.HasTotals && counters.UploadedTotal >= snapshot.Uploaded && counters.DownloadedTotal >= snapshot.Downloaded,
                "A totals-only poll records authoritative counters without returning the active connection");
            var withRows = await BrokerHost.RefreshSnapshot(api, monitor.State, totalsOnly: false, timeout.Token);
            Check(withRows?.Connections.Single().Id == snapshot.Connections[0].Id,
                "A new detail consumer can immediately retrieve the existing connection after a totals-only poll");
            while (monitor.State.Snapshot() is not { HasSample: true, UploadedPerSecond: > 0, DownloadedPerSecond: > 0 })
                await Task.Delay(50, timeout.Token);
            Check(true, "Traffic stream counts both directions of a real direct-outbound loopback connection");
            await api.CloseConnection(snapshot.Connections[0].Id, timeout.Token);
            do
            {
                snapshot = await api.Snapshot(timeout.Token);
                if (snapshot.Connections.Count > 0)
                    await Task.Delay(100, timeout.Token);
            } while (snapshot.Connections.Count > 0);
            bool interrupted = false;
            try
            {
                await transfer;
            }
            catch (HttpRequestException) { interrupted = true; }
            catch (OperationCanceledException) { interrupted = true; }
            Check(interrupted && snapshot.Connections.Count == 0, "DELETE closes the selected real connection and updates the snapshot");
            await BrokerHost.RefreshSnapshot(api, monitor.State, totalsOnly: true, timeout.Token);
            var closedTotals = monitor.State.Snapshot();
            Check(closedTotals.UploadedTotal == snapshot.Uploaded && closedTotals.DownloadedTotal == snapshot.Downloaded,
                "A totals-only refresh retains exact API counters after the connection has closed");
            Check(monitor.State.Snapshot() is { HasTotals: true, UploadedTotal: > 0, DownloadedTotal: > 0 }, "Authoritative session totals retain transferred bytes after the connection closes");
            bool rejected = false;
            try
            {
                await api.CloseConnection("../../configs", timeout.Token);
            }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "Connection commands reject arbitrary paths instead of issuing unrelated API requests");
        }
        finally
        {
            target.Stop();
            if (monitor != null)
                await monitor.DisposeAsync();
            job?.Dispose();
            if (process != null)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                    await process.WaitForExitAsync();
                }
                finally { verifiedCore?.Dispose(); }
            }
            File.Delete(file);
        }
        bool exitedRefused = false;
        try
        {
            using var unused = await sessionPeer!.Connect(new DnsEndPoint("127.0.0.1", proxyPort), proxyPort, timeout.Token);
        }
        catch (IOException) { exitedRefused = true; }
        Check(exitedRefused, "The completed session cannot create a new authenticated connection");
        Store.Atomic(Path.Combine(Store.Data, "core-api-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            Passed = passed.Count,
            Tests = passed,
            UsesTun = false,
            ExternalTraffic = false
        }, Store.JsonOptions));
    }

    static async Task CheckAgentProxy(CoreProxy proxy, ProxyAccess access, CoreTcpPeer peer, int targetPort,
        int proxyPort, TcpListener target, CancellationToken token, Action<bool, string> check)
    {
        var uri = new Uri($"http://127.0.0.1:{targetPort}/agent");
        using var handler = proxy.CreateAgentHandler();
        var route = handler.Proxy!;
        var user = (NetworkCredential)route.Credentials!;
        check(!route.IsBypassed(uri) && route.GetProxy(uri)?.Port == proxyPort &&
            user.UserName == ProxyAccess.AgentUser && user.Password != access.Password,
            "Agent requests use a dedicated SOCKS identity and never bypass the tunnel for loopback");

        using var client = new HttpClient(handler, disposeHandler: false);
        var pending = client.GetStringAsync(uri, token);
        using (var accepted = await target.AcceptTcpClientAsync(token))
        {
            var stream = accepted.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            check(await reader.ReadLineAsync(token) == "GET /agent HTTP/1.1", "The pinned agent SOCKS route reaches the loopback fixture");
            while (await reader.ReadLineAsync(token) is { Length: > 0 })
            {
            }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), token);
        }
        check(await pending == "ok", "The local agent route accepts the provider response");

        var stale = new CoreProxy(proxyPort, new NetworkCredential(access.Username, access.Password), peer with
        {
            CreatedAt = peer.CreatedAt - 1
        });
        using var retired = new HttpClient(stale.CreateAgentHandler());
        bool rejected = false;
        try
        {
            using var response = await retired.GetAsync(uri, token);
        }
        catch (HttpRequestException error) when (error.InnerException is IOException) { rejected = true; }
        check(rejected, "An agent client bound to another core generation fails before the SOCKS handshake");
    }
}
