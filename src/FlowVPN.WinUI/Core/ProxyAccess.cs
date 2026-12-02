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
    internal const string AgentUser = "flowvpn-agent";
    internal static NetworkCredential AgentCredential(string managerPassword) =>
        new(AgentUser, Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(managerPassword), "FlowVPN/agent-proxy/v1"u8)));
    public JsonArray Users() =>
    [
        new JsonObject { ["username"] = credential.UserName, ["password"] = credential.Password },
        new JsonObject { ["username"] = AgentUser, ["password"] = AgentCredential(Password).Password }
    ];
}

// Both callers authenticate the server end of each TCP connection before SOCKS sends credentials.
internal sealed class CoreProxy(int port, NetworkCredential credentials, CoreTcpPeer peer)
{
    internal SocketsHttpHandler CreateHandler() => CreateHandler(credentials);
    internal SocketsHttpHandler CreateAgentHandler() => CreateHandler(ProxyAccess.AgentCredential(credentials.Password));

    SocketsHttpHandler CreateHandler(NetworkCredential user) => new()
    {
        AllowAutoRedirect = false,
        Proxy = new TunnelProxy(port, user),
        ConnectCallback = (context, token) => peer.Connect(context.DnsEndPoint, port, token)
    };

    // A profile-constrained request uses the tunnel even for a local destination.
    sealed class TunnelProxy(int port, NetworkCredential user) : IWebProxy
    {
        readonly Uri address = new($"socks5://127.0.0.1:{port}");
        public ICredentials? Credentials { get; set; } = user;
        public Uri GetProxy(Uri destination) => address;
        public bool IsBypassed(Uri destination) => false;
    }
}
