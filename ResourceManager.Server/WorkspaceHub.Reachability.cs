using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal sealed record LanPeer(string Device, string Client, string Server, int Port, string Key);

internal sealed record LanEvidence(int Asked, int Ready, int Unreachable, int Mismatch, bool OtherTraffic)
{
    internal int Unknown => Asked - Ready - Unreachable - Mismatch;
    internal bool Connected => Ready > 0 || OtherTraffic;
    internal bool Failed => !Connected && Mismatch == 0 && Unreachable > 0;
}

public sealed partial class WorkspaceHub
{
    internal bool LanChecks { get; set; }
    private readonly Dictionary<string, (string Client, string Server, int Port, long Time)> observed = [];
    private long lastRemoteWatch;

    private static IPAddress? NormalizeAddress(IPAddress? ip) => ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip;

    // Only invoked after authentication, using real socket addresses. No IP/URL from the client.
    internal void Observe(string device, IPAddress? remote, IPAddress? local, int port)
    {
        if (!LanChecks || NormalizeAddress(remote) is not { } client || NormalizeAddress(local) is not { } server ||
            !WorkspaceProtocol.IsPrivateIPv4(client) || !WorkspaceProtocol.IsPrivateIPv4(server) || client.Equals(server)) return;
        lock (gate)
        {
            lastRemoteWatch = Environment.TickCount64;
            if (port is < 1024 or > 65535) return;
            var ip = client.ToString();
            var host = server.ToString();
            if (observed.TryGetValue(device, out var record) && record.Client == ip && record.Server == host &&
                record.Port == port && Environment.TickCount64 - record.Time < 3600000) return;
            using var db = Open();
            using var save = Command(db, """
                INSERT INTO lan_observers(device,client,server,port,seen) VALUES($device,$ip,$host,$port,$now)
                ON CONFLICT(device) DO UPDATE SET client=excluded.client,server=excluded.server,port=excluded.port,seen=excluded.seen
                """, "$device", device, "$ip", ip, "$host", host, "$port", port, "$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            save.ExecuteNonQuery();
            observed[device] = (ip, host, port, Environment.TickCount64);
        }
    }

    internal LanPeer[] Observers()
    {
        if (!LanChecks) return [];
        using var db = Open();
        using var cmd = Command(db, """
            SELECT o.device,o.client,o.server,o.port,m.public_key FROM lan_observers o JOIN members m ON m.id=o.device
            WHERE m.blocked=0 AND o.seen >= $after ORDER BY m.online DESC, m.seen DESC, o.seen DESC LIMIT 16
            """, "$after", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds());
        using var reader = cmd.ExecuteReader();
        var result = new List<LanPeer>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetInt32(3), reader.GetString(4)));
        return [.. result];
    }

    internal bool RecentRemoteWatch
    {
        get { lock (gate) return lastRemoteWatch != 0 && Environment.TickCount64 - lastRemoteWatch < 55000; }
    }

    private static bool Direct(LanPeer observer)
    {
        if (!IPAddress.TryParse(observer.Client, out var client) || !IPAddress.TryParse(observer.Server, out var server) ||
            !WorkspaceProtocol.IsPrivateIPv4(client) || !WorkspaceProtocol.IsPrivateIPv4(server) ||
            server.Equals(client) || observer.Port is < 1024 or > 65535) return false;
        return server.Equals(WorkspaceNetwork.PreferredSource(new UriBuilder("http", client.ToString(), observer.Port).Uri));
    }

    internal async Task<string> AskAsync(LanPeer observer, HttpClient http, CancellationToken ct)
    {
        var check = LanChallenge.Create(store.ServerId, observer.Device, signingKey, DateTimeOffset.UtcNow);
        var address = new UriBuilder("http", observer.Client, observer.Port, LanChallenge.Route).Uri;
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(check, WorkspaceProtocol.Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await http.PostAsync(address, content, ct);
            if (!response.IsSuccessStatusCode) return LanAnswer.Unknown;
            var proof = await response.Content.ReadFromJsonAsync<LanAnswer>(WorkspaceProtocol.Json, ct);
            return proof?.Verified(check, observer.Key) ?? LanAnswer.Unknown;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return LanAnswer.Unknown; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { return LanAnswer.Unknown; }
    }

    private int observerOffset;
    internal async Task<LanEvidence> CheckLanAsync(CancellationToken ct)
    {
        var peers = Observers().Where(Direct).DistinctBy(p => p.Client).ToArray();
        if (peers.Length == 0) return new(0, 0, 0, 0, RecentRemoteWatch);
        // Rotate through known peers without broadcasting or discovering new addresses.
        var offset = observerOffset % peers.Length;
        observerOffset = (offset + 3) % peers.Length;
        using var http = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(9), 4096, discovery: true);
        var result = await Task.WhenAll(peers.Skip(offset).Concat(peers.Take(offset)).Take(3).Select(p => AskAsync(p, http, ct)));
        return new(result.Length, result.Count(r => r == LanAnswer.Ready), result.Count(r => r == LanAnswer.Unreachable),
            result.Count(r => r == LanAnswer.WrongIdentity), RecentRemoteWatch);
    }
}
