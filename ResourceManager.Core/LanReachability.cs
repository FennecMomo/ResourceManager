using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ResourceManager.Core;

// Outbound challenge to a registered peer, followed by a fresh connection back to
// its *saved* server. No URLs, credentials, commands or files cross the probe route.
internal sealed record LanChallenge(string Server, string Device, string Nonce, long Sent, string Signature)
{
    internal const string Route = "/api/v1/workspace/reachability";
    internal const string PortHeader = "X-RM-Observer-Port";
    internal byte[] Payload(string answer = "") => PeerProof.Payload(WorkspaceProtocol.Reachability,
        Server, Device, Nonce, Sent.ToString(CultureInfo.InvariantCulture), answer);

    internal static LanChallenge Create(string server, string device, byte[] serverKey, DateTimeOffset now)
    {
        var check = new LanChallenge(server, device, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
            now.ToUnixTimeSeconds(), "");
        return check with { Signature = WorkspaceProtocol.Sign(serverKey, check.Payload()) };
    }

    internal bool Valid(string serverKey, string device, DateTimeOffset now) =>
        Guid.TryParseExact(Server, "N", out _) && Device == device && Nonce is { Length: 48 } &&
        Signature is { Length: > 0 and <= 256 } && Sent >= now.ToUnixTimeSeconds() - 90 &&
        Sent <= now.ToUnixTimeSeconds() + 90 && WorkspaceProtocol.Verify(serverKey, Signature, Payload());
}

internal sealed record LanAnswer(string Result, string Signature)
{
    internal const string Ready = "ready";
    internal const string Unreachable = "unreachable";
    internal const string WrongIdentity = "wrong-identity";
    internal const string Unknown = "unknown";

    internal string Verified(LanChallenge check, string deviceKey) =>
        Result is Ready or Unreachable or WrongIdentity && Signature is { Length: > 0 and <= 256 } &&
        WorkspaceProtocol.Verify(deviceKey, Signature, check.Payload(Result)) ? Result : Unknown;
}

internal sealed class LanObserver(NodeStore store)
{
    private readonly Dictionary<string, long> seen = [];
    private readonly Dictionary<string, long> lastRequest = [];
    private readonly SemaphoreSlim capacity = new(2, 2);

    private bool Reserve(LanChallenge check, DateTimeOffset now)
    {
        lock (seen)
        {
            var t = now.ToUnixTimeSeconds();
            foreach (var key in seen.Where(e => e.Value < t).Select(e => e.Key).ToArray()) seen.Remove(key);
            foreach (var key in lastRequest.Where(e => e.Value < t - 10).Select(e => e.Key).ToArray()) lastRequest.Remove(key);
            if (seen.Count >= 256 || lastRequest.ContainsKey(check.Server) ||
                !seen.TryAdd(check.Nonce, check.Sent + 91)) return false;
            lastRequest[check.Server] = t;
            return true;
        }
    }

    internal async Task<LanAnswer?> AnswerAsync(LanChallenge request, IPAddress source, IPAddress local,
        DateTimeOffset now, CancellationToken ct, Func<ServerBinding, CancellationToken, Task<string>>? probe = null)
    {
        if (!WorkspaceProtocol.IsPrivateIPv4(source) || !WorkspaceProtocol.IsPrivateIPv4(local) || source.Equals(local) ||
            !Guid.TryParseExact(request.Server, "N", out _) || !await capacity.WaitAsync(0, ct)) return null;
        try
        {
            var binding = store.GetServerBindings().FirstOrDefault(b => b.ServerId == request.Server);
            if (binding == null || string.IsNullOrWhiteSpace(binding.PublicKey) ||
                !Uri.TryCreate(binding.Address, UriKind.Absolute, out var uri) || !WorkspaceProtocol.CanUseHttp(uri) ||
                !IPAddress.TryParse(uri.Host, out var ip) || !source.Equals(ip) ||
                !request.Valid(binding.PublicKey, store.DeviceId, now) || !Reserve(request, now) ||
                !store.GetSettings().AutoConnectServer) return null;

            var result = await (probe ?? ProbeAsync)(binding, ct).ConfigureAwait(false);
            return new(result, PeerProof.Sign(store, request.Payload(result)));
        }
        finally { capacity.Release(); }
    }

    internal static async Task<string> ProbeAsync(ServerBinding binding, CancellationToken ct)
    {
        using var connection = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(4), 16384, discovery: true);
        try
        {
            var info = await WorkspaceClient.ReadCapabilitiesAsync(connection, binding.Address, ct).ConfigureAwait(false);
            if (info.ServerId != binding.ServerId || info.PublicKey != binding.PublicKey) return LanAnswer.WrongIdentity;
            var health = await connection.GetFromJsonAsync<JsonElement>(binding.Address + "/health/ready", ct).ConfigureAwait(false);
            if (health.ValueKind != JsonValueKind.Object || !health.TryGetProperty("serverId", out var server) ||
                server.ValueKind != JsonValueKind.String || server.GetString() != binding.ServerId) return LanAnswer.WrongIdentity;
            return health.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String &&
                state.GetString() == "ready" ? LanAnswer.Ready : LanAnswer.Unknown;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return LanAnswer.Unreachable; }
        catch (HttpRequestException ex) when (ex.GetBaseException() is SocketException
            { SocketErrorCode: SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.ConnectionReset })
        { return LanAnswer.Unreachable; }
        catch (Exception ex) when (ex is HttpRequestException or WorkspaceException or IOException or JsonException)
        { return LanAnswer.Unknown; }
    }
}
