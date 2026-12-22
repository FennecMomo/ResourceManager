using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal sealed record LanServerRelease(DiscoveredPeer Peer, SharedServerUpdate Package, Version Version)
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3)
    });
    private static Uri Endpoint(DiscoveredPeer peer)
    {
        if (!IPAddress.TryParse(peer.Ip, out var ip) || !WorkspaceProtocol.IsLanOrLoopback(ip) ||
            peer.Port is < 1 or > 65535) throw new InvalidDataException("更新来源不在局域网。");
        // Use the UDP reply address and advertised port, never a URL supplied in a file listing.
        return new UriBuilder("http", ip.ToString(), peer.Port, ServerUpdatePublisher.Endpoint).Uri;
    }

    internal static async Task<LanServerRelease?> ProbeAsync(DiscoveredPeer peer, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var response = await Client.GetAsync(Endpoint(peer), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(128 * 1024, timeout.Token);
        var package = await response.Content.ReadFromJsonAsync<SharedServerUpdate>(timeout.Token);
        if (package is not { Size: > 0 and <= ServerUpdateArchive.Limit, Proof: not null } ||
            package.DeviceId != peer.DeviceId || !Guid.TryParseExact(package.ResourceId, "N", out _))
            throw new InvalidDataException("发布设备或安装包信息不一致。");
        var manifest = ServerUpdateArchive.Confirm(package.Proof.Data, package.Proof.Signature);
        return new(peer, package, Version.Parse(manifest.Version));
    }

    internal static async Task<LanServerRelease?> FindAsync(string serverId, ServerRuntimeOptions options,
        List<string> warnings, CancellationToken token)
    {
        var peers = await LanDiscoveryService.DiscoverUpdatePublishersAsync(serverId, options.ServerName, options.ApiPort, token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var results = new LanServerRelease?[peers.Count];
        var failures = 0;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, peers.Count),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = deadline.Token },
                async (i, ct) =>
                {
                    try { results[i] = await ProbeAsync(peers[i], ct); }
                    catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or
                                               JsonException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
                    { Interlocked.Increment(ref failures); }
                });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { warnings.Add("部分局域网设备检查超时。"); }
        if (failures > 0 && !deadline.IsCancellationRequested) warnings.Add($"有 {failures} 个局域网地址不可用或更新信息无效。");
        return results.OfType<LanServerRelease>().Where(r => r.Version > Version.Parse(options.Version))
            .OrderByDescending(r => r.Version).FirstOrDefault();
    }

    internal async Task DownloadAsync(string file, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var url = new Uri(Endpoint(Peer), "?id=" + Package.ResourceId);
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength != Package.Size)
            throw new InvalidDataException("局域网更新包已撤销或发生变化，请重新检查更新。");
        await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        await response.Content.CopyToAsync(output, timeout.Token);
        if (output.Length != Package.Size) throw new InvalidDataException("局域网安装包下载不完整。");
    }
}
