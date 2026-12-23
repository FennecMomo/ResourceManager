using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ResourceManager.Core;

// Use the same route for discovery, diagnostics, enrollment, long polling and resource transfers.
// Only literal LAN HTTP endpoints get a local source address. HTTPS keeps its own proxy and TLS policy.
public static class WorkspaceNetwork
{
    internal static IPAddress? ChooseSource(IPAddress target, IEnumerable<(IPAddress Address, int Prefix)> addresses)
    {
        if (!WorkspaceProtocol.IsPrivateIPv4(target)) return null;
        var matches = addresses.Where(a => a.Prefix is >= 8 and <= 30 && WorkspaceProtocol.IsPrivateIPv4(a.Address) &&
            new System.Net.IPNetwork(a.Address, a.Prefix).Contains(target)).ToArray();
        if (matches.Length == 0 || matches.Any(a => a.Address.Equals(target))) return null;
        var longest = matches.Max(a => a.Prefix);
        var unique = matches.Where(a => a.Prefix == longest).Select(a => a.Address).Distinct().Take(2).ToArray();
        return unique.Length == 1 ? unique[0] : null;
    }

    public static IPAddress? PreferredSource(Uri endpoint)
    {
        if (!WorkspaceProtocol.CanUseHttp(endpoint) || endpoint.IsLoopback || !IPAddress.TryParse(endpoint.Host, out var target)) return null;
        try
        {
            var connected = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT);
            return ChooseSource(target, connected.SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => (a.Address, a.PrefixLength)));
        }
        catch (Exception ex) when (ex is NetworkInformationException or NotSupportedException) { return null; }
    }

    public static Task<Socket> ConnectLanAsync(Uri endpoint, CancellationToken token)
    {
        if (!WorkspaceProtocol.CanUseHttp(endpoint)) throw new ArgumentException("需要局域网 HTTP 地址。");
        var remote = new DnsEndPoint(endpoint.IdnHost, endpoint.Port);
        return ConnectAsync(PreferredSource(endpoint), remote, token);
    }

    internal static async Task<Socket> ConnectAsync(IPAddress? preferred, DnsEndPoint remote, CancellationToken token)
    {
        if (preferred != null)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(850));
            try { return await DialAsync(preferred, remote, attempt.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported
                or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.TimedOut) { }
        }
        // If an adapter was unplugged, let Windows choose the route. No HTTP request has been sent.
        return await DialAsync(null, remote, token).ConfigureAwait(false);
    }

    private static async Task<Socket> DialAsync(IPAddress? source, DnsEndPoint remote, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var socket = source == null ? new Socket(SocketType.Stream, ProtocolType.Tcp) :
            new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            if (source != null) socket.Bind(new IPEndPoint(source, 0));
            if (IPAddress.TryParse(remote.Host, out var literal))
                await socket.ConnectAsync(literal, remote.Port, token).ConfigureAwait(false);
            else await socket.ConnectAsync(remote, token).ConfigureAwait(false);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    public static HttpClient CreateClient(TimeSpan timeout, int bufferLimit = 65536, bool discovery = false) =>
        new(new Routes(discovery)) { Timeout = timeout, MaxResponseContentBufferSize = bufferLimit };

    private sealed class Routes(bool discovery) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker secure = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = !discovery });
        private readonly HttpMessageInvoker lan = new(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            ConnectCallback = async (context, token) => new NetworkStream(
                await ConnectLanAsync(context.InitialRequestMessage.RequestUri!, token).ConfigureAwait(false), ownsSocket: true)
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var endpoint = request.RequestUri!;
            if (endpoint.Scheme == Uri.UriSchemeHttps) return secure.SendAsync(request, cancellationToken);
            if (WorkspaceProtocol.CanUseHttp(endpoint)) return lan.SendAsync(request, cancellationToken);
            throw new ArgumentException("公网服务器必须使用 HTTPS。");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { secure.Dispose(); lan.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
