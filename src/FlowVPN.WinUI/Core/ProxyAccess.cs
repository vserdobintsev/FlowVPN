using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace FlowVPN;

// Independent credentials for the loopback traffic probe/update proxy, renewed per VPN session.
public sealed class ProxyAccess
{
    readonly NetworkCredential credential = new("flowvpn", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    internal string Username => credential.UserName;
    internal string Password => credential.Password;
    public JsonArray Users() => [new JsonObject { ["username"] = credential.UserName, ["password"] = credential.Password }];
}

// Only expose a handler which authenticates the actual TCP peer before SOCKS sends its credentials.
internal sealed class CoreProxy(int port, NetworkCredential credentials, CoreTcpPeer peer)
{
    internal SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        Proxy = new WebProxy($"socks5://127.0.0.1:{port}") { Credentials = credentials },
        ConnectCallback = (context, token) => peer.Connect(context.DnsEndPoint, port, token)
    };
}
