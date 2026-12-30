using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using ResourceManager.Core;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    private static readonly IPAddress TestServer = IPAddress.Parse("192.168.201.10");
    private static readonly IPAddress TestPeer = IPAddress.Parse("192.168.201.24");

    [Fact]
    public async Task ReachabilityRequestsAreBoundToServerPeerAndFreshChallenge()
    {
        using var space = new Space();
        var store = new NodeStore(space.Path("peer"));
        var key = WorkspaceProtocol.CreateKey();
        var binding = new ServerBinding("local", "test", $"http://{TestServer}:54123", Guid.NewGuid().ToString("N"),
            WorkspaceProtocol.PublicKey(key), "offline", null, null);
        store.SaveServerBinding(binding);
        var now = DateTimeOffset.UtcNow;
        var check = LanChallenge.Create(binding.ServerId, store.DeviceId, key, now);
        var observer = new LanObserver(store);
        var calls = 0;
        Task<string> Probe(ServerBinding target, CancellationToken _)
        {
            Assert.Equal(binding.Address, target.Address);
            calls++;
            return Task.FromResult(LanAnswer.Unreachable);
        }
        Task<LanAnswer?> Answer(LanChallenge input, IPAddress? ip = null) =>
            observer.AnswerAsync(input, ip ?? TestServer, TestPeer, now, default, Probe);
        Assert.Null(await Answer(check, IPAddress.Parse("192.168.201.11")));
        Assert.Null(await Answer(check, IPAddress.Loopback));
        Assert.Null(await Answer(check, TestPeer));
        Assert.Null(await Answer(check with { Signature = "invalid" }));
        Assert.Null(await Answer(LanChallenge.Create(binding.ServerId, store.DeviceId, key, now.AddMinutes(-3))));
        Assert.Null(await Answer(LanChallenge.Create(binding.ServerId, Guid.NewGuid().ToString("N"), key, now)));
        var answer = await Answer(check);
        Assert.NotNull(answer);
        Assert.Equal(LanAnswer.Unreachable, answer.Verified(check, PeerProof.PublicKey(store)));
        Assert.Equal(LanAnswer.Unknown, (answer with { Result = LanAnswer.Ready }).Verified(check, PeerProof.PublicKey(store)));
        Assert.Equal(LanAnswer.Unknown, answer.Verified(LanChallenge.Create(binding.ServerId, store.DeviceId, key, now),
            PeerProof.PublicKey(store)));
        Assert.Null(await Answer(check));
        Assert.Null(await Answer(LanChallenge.Create(binding.ServerId, store.DeviceId, key, now)));
        now = now.AddSeconds(25);
        Assert.Null(await Answer(check));
        store.SaveSettings("test", null, 37642, true, false, false);
        Assert.Null(await Answer(LanChallenge.Create(binding.ServerId, store.DeviceId, key, now)));
        store.RemoveServerBinding(binding.Id);
        Assert.Null(await Answer(LanChallenge.Create(binding.ServerId, store.DeviceId, key, now)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReachabilityObserversRequireARegisteredSessionAndAreDurableButRevocable()
    {
        using var space = new Space();
        var store = new NodeStore(space.Path("peer"));
        var directory = space.Path("server");
        using var client = new WorkspaceClient(store, "1.19.3");
        await using (var first = await Host.Start(directory))
        {
            var binding = await Bind(client, first.Address);
            var session = await client.JoinAsync(binding);
            var hub = first.Hub;
            hub.LanChecks = true;
            Task Register(string token, IPAddress remote, int port) =>
                hub.WatchAsync(token, store.DeviceId, "", default, remote, TestServer, port);
            await Assert.ThrowsAsync<WorkspaceException>(() => Register("wrong-session", TestPeer, 37642));
            await Register(session.Token, TestServer, 37642);
            await Register(session.Token, IPAddress.Loopback, 37642);
            await Register(session.Token, TestPeer, 0);
            Assert.Empty(hub.Observers());
            await Register(session.Token, TestPeer, 41234);
            var record = Assert.Single(hub.Observers());
            Assert.Equal(TestPeer.ToString(), record.Client);
            Assert.Equal(41234, record.Port);
            Assert.True(hub.RecentRemoteWatch);

            // Keep both identities real, substitute only the network in this isolated test.
            store.SaveServerBinding(binding with { Address = $"http://{TestServer}:54123" });
            var observer = new LanObserver(store);
            using var callback = new HttpClient(new TestCallback(observer, TestServer, TestPeer));
            Assert.Equal(LanAnswer.Unreachable, await hub.AskAsync(record, callback, default));
            Assert.Equal(LanAnswer.Unknown, await hub.AskAsync(record, callback, default)); // rate limited
        }
        await using var second = await Host.Start(directory);
        second.Hub.LanChecks = true;
        Assert.Single(second.Hub.Observers());
        Assert.False(second.Hub.RecentRemoteWatch);
        second.Hub.SetBlocked(store.DeviceId, true);
        Assert.Empty(second.Hub.Observers());
        second.Hub.LanChecks = false;
        Assert.DoesNotContain(WorkspaceProtocol.Reachability, second.Hub.Capabilities.Features!);
    }

    [Fact]
    public async Task ReachabilityPerformsFreshRealHttpAndRejectsAnUnexpectedIdentity()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var id = Guid.NewGuid().ToString("N");
        var key = WorkspaceProtocol.PublicKey(WorkspaceProtocol.CreateKey());
        var ready = 0;
        app.MapGet("/api/v1/workspace/capabilities", () => new WorkspaceCapabilities(
            WorkspaceProtocol.Protocol, id, "test", "0.14.0", key));
        app.MapGet("/health/ready", () => { ready++; return new { status = "ready", serverId = id }; });
        await app.StartAsync();
        var binding = new ServerBinding("test", "test", app.Urls.Single(), id, key, "offline", null, null);
        Assert.Equal(LanAnswer.Ready, await LanObserver.ProbeAsync(binding, default));
        Assert.Equal(LanAnswer.WrongIdentity, await LanObserver.ProbeAsync(binding with { PublicKey = "changed" }, default));
        Assert.Equal(1, ready);
        await app.StopAsync();
        Assert.Equal(LanAnswer.Unreachable, await LanObserver.ProbeAsync(binding, default));
    }

    [Fact]
    public async Task ReachabilityRestoresAnUnavailableLanPathWhenServerLocalHealthStaysGreen()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var space = new Space();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var directory = space.Path("host");
        var store = new NodeStore(space.Path("other-computer"));
        using var client = new WorkspaceClient(store, "1.19.3");
        await using var host = await Host.Start(directory);
        var binding = await Bind(client, host.Address);
        await client.JoinAsync(binding, ct);
        host.Hub.LanChecks = true;
        store.SaveServerBinding(binding with { Address = $"http://{TestServer}:54123" });
        var record = new LanPeer(store.DeviceId, TestPeer.ToString(), TestServer.ToString(), 41234, PeerProof.PublicKey(store));
        var config = space.Path("server.json");
        var root = Directory.CreateDirectory(space.Path("install")).FullName;
        var uri = new Uri(host.Address);
        File.WriteAllText(config, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> {
            ["data-dir"] = directory, ["api-address"] = "127.0.0.1", ["api-port"] = uri.Port,
            ["admin-port"] = uri.Port == 43334 ? 43335 : 43334, ["discovery-enabled"] = false
        }));
        File.WriteAllText(Path.Combine(root, "managed-v1"), config);
        var options = ServerConfiguration.Load(["--config", config], "0.14.0", root);
        var install = new ManagedInstallation(root, config, options);
        Directory.CreateDirectory(install.Folder);
        var recovery = new ServerRecovery(install, binding.ServerId, options, null);

        // Both URLs remain on loopback. Reserve a closed port to model a failed external TCP connection.
        using var closed = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var broken = "http://" + closed.LocalEndPoint;
        using var account = System.Security.Principal.WindowsIdentity.GetCurrent();
        var target = new RepairTarget(binding.ServerId, Environment.ProcessPath!, account.User!.Value, uri.Port, 0, 0);
        int repairs = 0;
        using var service = new FirewallRepair.RepairService(target, _ => { Interlocked.Increment(ref repairs); return true; });
        var background = service.ServeAsync(ct);
        try
        {
            var step = 0;
            var start = DateTimeOffset.UtcNow;
            var observer = new LanObserver(store);
            using var exchange = new HttpClient(new TestCallback(observer, TestServer, TestPeer,
                (saved, cancellation) => LanObserver.ProbeAsync(saved with { Address = repairs == 0 ? broken : host.Address }, cancellation),
                () => start.AddSeconds(step * 15)));
            using var http = ServerWatchdog.LocalClient();
            for (; step < 4; ++step)
            {
                Assert.Equal(ServerWatchdog.Check.Ready, await ServerWatchdog.ProbeAsync(http,
                    ServerWatchdog.ReadyUri(options), binding.ServerId, ct));
                var actual = await host.Hub.AskAsync(record, exchange, ct);
                Assert.Equal(step == 3 ? LanAnswer.Ready : LanAnswer.Unreachable, actual);
                var sample = new LanEvidence(1, actual == LanAnswer.Ready ? 1 : 0, actual == LanAnswer.Unreachable ? 1 : 0, 0, false);
                Assert.False(await recovery.ApplyLanSampleAsync(host.Hub, http, sample, start.AddSeconds(step * 31), ct));
                Assert.Equal(step < 2 ? 0 : 1, repairs);
                if (step == 2)
                {
                    Assert.Equal("rechecking", recovery.Lan.State);
                    Assert.Equal("refreshed", recovery.Lan.Result);
                    Assert.Null(recovery.Lan.LastReachable);
                }
            }
            Assert.Equal("online", recovery.Lan.State);
            Assert.NotNull(recovery.Lan.LastReachable);
            Assert.False(recovery.Lan.RestartAttempted);
        }
        finally
        {
            deadline.Cancel();
            try { await background; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private sealed class TestCallback(LanObserver observer, IPAddress server, IPAddress client,
        Func<ServerBinding, CancellationToken, Task<string>>? probe = null, Func<DateTimeOffset>? clock = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal($"http://{client}:41234{LanChallenge.Route}", request.RequestUri!.AbsoluteUri);
            Assert.InRange(request.Content!.Headers.ContentLength!.Value, 1, 2048);
            var check = await request.Content.ReadFromJsonAsync<LanChallenge>(ct);
            var response = await observer.AnswerAsync(check!, server, client, clock?.Invoke() ?? DateTimeOffset.UtcNow, ct,
                probe ?? ((_, _) => Task.FromResult(LanAnswer.Unreachable)));
            return response == null ? new(HttpStatusCode.Forbidden) :
                new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }
}
