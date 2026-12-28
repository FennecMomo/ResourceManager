using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ResourceManager.Core;

public sealed record WebsiteDraft(string Name, string Description, string? Address = null, string? Id = null, int Revision = 0)
{
    public WebsiteDraft Normalize()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl) || Description is null ||
            Description.Length > 500 || Address?.Length > 2048 ||
            (Id == null ? Revision != 0 : !Guid.TryParseExact(Id, "N", out _) || Revision <= 0))
            throw new ArgumentException("请核对网站名称、说明和版本。");
        return this with { Name = Name.Trim(), Description = Description.Trim(), Address = Address?.Trim() };
    }
}

public sealed record Website(string Id, string Name, string Description, string Owner, string Publisher,
    int Revision, DateTimeOffset Updated, string? Address, int Port, bool Backend, bool Running = true)
{
    public const string Feature = "websites-v1";
    public const long PackageLimit = 256L * 1024 * 1024;
    public const int FirstPort = 37800, LastPort = 37899;
    // Older servers stamped the registering device's nickname on links, even for third-party sites.
    // Only a hosted package establishes a publisher. Owner still identifies who can manage the entry.
    public string Publisher { get; } = Address == null ? Publisher ?? "" : "";
    public string Kind => Address != null ? "已有网站" : Backend ? "后端托管" : "静态托管";

    public static Uri Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Port <= 0 || uri.UserInfo.Length != 0 || uri.IsLoopback ||
            uri.Host is "0.0.0.0" or "[::]" || uri.Host.StartsWith("169.254.", StringComparison.Ordinal))
            throw new ArgumentException("请填写其他设备能访问的 HTTP 或 HTTPS 地址。本机网站请用局域网 IP，不要用 localhost。");
        return uri;
    }

    public Uri Link(string serverAddress)
    {
        if (Address != null) return Parse(Address);
        if (Port is < FirstPort or > LastPort) throw new InvalidDataException("网站端口无效。");
        var server = new Uri(serverAddress);
        return new UriBuilder(Uri.UriSchemeHttp, server.Host, Port, "/").Uri;
    }

    private static readonly HttpClient ProbeClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = async (context, token) => new NetworkStream(await WorkspaceNetwork.ConnectAsync(
            WorkspaceNetwork.PreferredSource(context.InitialRequestMessage.RequestUri!), context.DnsEndPoint, token).ConfigureAwait(false), ownsSocket: true)
    }) { Timeout = TimeSpan.FromSeconds(4) };

    // Check the published address as seen by this client. Never forward a workspace credential.
    public async Task<string> ProbeAsync(string serverAddress, CancellationToken token)
    {
        if (Address == null && !Running) return "未运行";
        var url = Link(serverAddress);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await ProbeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                using var fallback = await ProbeClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                return Status(fallback.StatusCode);
            }
            return Status(response.StatusCode);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "超时"; }
        catch (HttpRequestException) { return "无法连接"; }
        static string Status(HttpStatusCode code) => (int)code switch
        {
            >= 200 and < 400 => "在线", 401 or 403 => "需授权", _ => $"HTTP {(int)code}"
        };
    }
}

public sealed partial class WorkspaceClient
{
    public Task<Website[]> WebsitesAsync(ServerBinding b, WorkspaceSession s, CancellationToken t) =>
        SendJsonAsync<Website[]>(b, s, HttpMethod.Get, "websites", null, t);

    public Task<Website> SaveWebsiteAsync(ServerBinding b, WorkspaceSession s, WebsiteDraft draft, CancellationToken t) =>
        SendJsonAsync<Website>(b, s, HttpMethod.Post, "websites", draft.Normalize(), t);

    public Task<bool> RemoveWebsiteAsync(ServerBinding b, WorkspaceSession s, Website site, CancellationToken t) =>
        SendJsonAsync<bool>(b, s, HttpMethod.Delete, $"websites/{Uri.EscapeDataString(site.Id)}?revision={site.Revision}", null, t);

    public async Task<Website> DeployWebsiteAsync(ServerBinding b, WorkspaceSession s, WebsiteDraft draft, string zip, CancellationToken t)
    {
        using var request = Authorized(b, s, HttpMethod.Post, "websites/package");
        request.Headers.Add("X-RM-Website", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            draft.Normalize() with { Address = null }, WorkspaceProtocol.Json)));
        await using var stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (stream.Length is <= 0 or > Website.PackageLimit || !zip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择不超过 256 MiB 的网站 ZIP。");
        request.Headers.ExpectContinue = true;
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = new("application/zip");
        using var response = await resourceHttp.SendAsync(request, t).ConfigureAwait(false);
        return await ReadWorkspaceJsonAsync<Website>(response, "websites/package", t).ConfigureAwait(false);
    }
}
