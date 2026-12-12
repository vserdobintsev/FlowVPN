using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlowVPN;

// Supplied by the broker over its authenticated pipe, renewed for each core launch.
internal sealed record CoreTcpPeer(int ProcessId, long CreatedAt)
{
    public static CoreTcpPeer FromProcess(Process process) =>
        new(process.Id, CreationTime(process.SafeHandle));

    static long CreationTime(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out long created, out _, out _, out _) ? created :
            throw new IOException("Не удалось проверить процесс движка.", new Win32Exception(Marshal.GetLastWin32Error()));

    public async ValueTask<Stream> Connect(DnsEndPoint endpoint, int port, CancellationToken token)
    {
        if (endpoint.Host != "127.0.0.1" || endpoint.Port != port)
            throw new IOException("Адрес локального подключения движка изменился.");
        using var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, ProcessId);
        if (process.IsInvalid || CreationTime(process) != CreatedAt ||
            !GetExitCodeProcess(process, out uint exitCode) || exitCode != 259 /* STILL_ACTIVE */)
            throw new IOException("Сеанс движка уже завершён.");

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
            int clientPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            // Verify the server half of THIS established connection before returning the
            // stream to HTTP or SOCKS. A previous LISTEN snapshot cannot authenticate it.
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                int? owner = TcpOwners.LookupConnection(port, clientPort);
                if (owner == ProcessId)
                    return new NetworkStream(socket, ownsSocket: true);
                if (owner is > 0 || attempt == 5)
                    throw new IOException("Не удалось подтвердить владельца локального соединения VPN.");
                // Windows may publish the accepted connection shortly after the handshake.
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
        catch { socket.Dispose(); throw; }
    }

    public async Task WaitForListeners(Process process, int controlPort, int proxyPort, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var listeners = TcpOwners.InspectListeners(ProcessId, controlPort, proxyPort);
            if (listeners == TcpOwners.Listeners.Conflict)
                throw new CorePortConflictException();
            if (process.HasExited)
                throw new CoreExitedBeforeReadyException();
            if (listeners == TcpOwners.Listeners.Ready)
                return;
            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(12))
                throw new IOException("Движок не открыл локальные порты вовремя.");
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);
}

internal sealed class CorePortConflictException() : IOException("Один из локальных портов VPN уже занят.")
{
}
internal sealed class CoreExitedBeforeReadyException(Exception? inner = null) : IOException("Движок завершился до открытия локальных портов.", inner)
{
}

internal static class TcpOwners
{
    // MIB_TCPROW_OWNER_PID, IPv4. Ports occupy the first two bytes in network order.
    [StructLayout(LayoutKind.Sequential)]
    readonly struct Row
    {
        public readonly uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort;
        public readonly int Pid;
    }

    const uint Loopback = 0x0100007f;
    static uint WirePort(int port) => (ushort)IPAddress.HostToNetworkOrder((short)port);
    public static int? LookupConnection(int serverPort, int clientPort)
    {
        uint local = WirePort(serverPort), remote = WirePort(clientPort);
        return ReadTable<int?>(4 /* TCP_TABLE_OWNER_PID_CONNECTIONS */, rows =>
        {
            foreach (var row in rows)
                if (row.State == 5 && row.LocalAddress == Loopback && (ushort)row.LocalPort == local &&
                    row.RemoteAddress == Loopback && (ushort)row.RemotePort == remote)
                    return row.Pid;
            return null;
        });
    }

    internal enum Listeners
    {
        Pending, Ready, Conflict
    }

    public static Listeners InspectListeners(int pid, int controlPort, int proxyPort)
    {
        uint control = WirePort(controlPort), proxy = WirePort(proxyPort);
        return ReadTable(3 /* TCP_TABLE_OWNER_PID_LISTENER */, rows =>
        {
            bool hasControl = false, hasProxy = false;
            foreach (var row in rows)
            {
                if (row.State != 2 || (row.LocalAddress != Loopback && row.LocalAddress != 0))
                    continue;
                uint port = (ushort)row.LocalPort;
                if (port != control && port != proxy)
                    continue;
                if (row.Pid != pid)
                    return Listeners.Conflict;
                if (row.LocalAddress != Loopback)
                    continue;
                hasControl |= port == control;
                hasProxy |= port == proxy;
            }
            return hasControl && hasProxy ? Listeners.Ready : Listeners.Pending;
        });
    }

    delegate T Inspect<T>(ReadOnlySpan<Row> rows);
    static T ReadTable<T>(int tableClass, Inspect<T> inspect)
    {
        int capacity = 16 * 1024;
        for (int attempt = 0; attempt < 8 && capacity <= 16 * 1024 * 1024; attempt++)
        {
            byte[] bytes = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                int size = bytes.Length;
                uint error = GetExtendedTcpTable(bytes, ref size, false, (uint)AddressFamily.InterNetwork, tableClass, 0);
                if (error == 122 /* ERROR_INSUFFICIENT_BUFFER */ && size > bytes.Length)
                {
                    capacity = size;
                    continue;
                }
                if (error != 0)
                    throw new IOException("Не удалось проверить локальные TCP-соединения.", new Win32Exception((int)error));
                if (size < sizeof(int) || size > bytes.Length)
                    throw new InvalidDataException("Некорректная таблица TCP-соединений.");
                int count = BitConverter.ToInt32(bytes);
                var rows = MemoryMarshal.Cast<byte, Row>(bytes.AsSpan(sizeof(int), size - sizeof(int)));
                if ((uint)count > (uint)rows.Length)
                    throw new InvalidDataException("Некорректное число TCP-соединений.");
                return inspect(rows[..count]);
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }
        throw new IOException("Не удалось получить таблицу TCP-соединений.");
    }

    [DllImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort,
        uint family, int tableClass, uint reserved);
}
