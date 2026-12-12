using System.Net;
using System.Net.Sockets;

namespace FlowVPN;

internal static class BrokerPortHandoff
{
    const int MaximumAttempts = 3;

    // HRESULT_FROM_WIN32(ERROR_BROKEN_PIPE / ERROR_NO_DATA / ERROR_PIPE_NOT_CONNECTED).
    internal static bool IsClosedPipe(IOException error) => (uint)error.HResult is 0x8007006D or 0x800700E8 or 0x800700E9;

    internal static async Task Start(Func<TcpListener, TcpListener, Task> launch, Func<Task> stop, CancellationToken token)
    {
        var usedPorts = new HashSet<int>();
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var proxy = Reserve(usedPorts);
            using var control = Reserve(usedPorts);
            try
            {
                await launch(proxy, control);
                return;
            }
            catch (IOException error) when (error is CorePortConflictException or CoreExitedBeforeReadyException)
            {
                // Stop waits for our child to exit and closes its job, pumps and control client.
                // If cleanup fails, the exception propagates before a replacement can start.
                await stop();
                token.ThrowIfCancellationRequested();
                if (attempt == MaximumAttempts)
                    throw;
            }
        }
    }

    static TcpListener Reserve(HashSet<int> usedPorts)
    {
        // Hold a previously used endpoint until the allocator has supplied a different one.
        // There are at most five excluded ports when reserving the final endpoint.
        var skipped = new List<TcpListener>();
        try
        {
            while (true)
            {
                var socket = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
                try
                {
                    socket.Start();
                }
                catch { socket.Dispose(); throw; }
                if (usedPorts.Add(((IPEndPoint)socket.LocalEndpoint).Port))
                    return socket;
                skipped.Add(socket);
            }
        }
        finally { foreach (var socket in skipped) socket.Dispose(); }
    }
}
