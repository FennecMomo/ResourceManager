using System.Net;
using System.Net.Sockets;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed class WorkspaceNetworkTests
{
    [Fact]
    public void ChoosesOnlyAnUnambiguousOnLinkAddress()
    {
        var lan = IPAddress.Parse("192.168.3.55");
        var other = IPAddress.Parse("192.168.3.53");
        var office = IPAddress.Parse("192.168.3.120");
        var foreign = IPAddress.Parse("10.2.0.4");
        Assert.Equal(lan, WorkspaceNetwork.ChooseSource(office, [(foreign, 16), (other, 16), (lan, 24), (lan, 24)]));
        Assert.Null(WorkspaceNetwork.ChooseSource(office, [(other, 24), (lan, 24)]));
        Assert.Null(WorkspaceNetwork.ChooseSource(office, [(foreign, 16), (other, 32)]));
        Assert.Null(WorkspaceNetwork.ChooseSource(office, [(office, 24)]));
        Assert.Null(WorkspaceNetwork.ChooseSource(IPAddress.Parse("203.0.113.1"), [(IPAddress.Parse("203.0.113.2"), 24)]));
        Assert.Null(WorkspaceNetwork.PreferredSource(new Uri("https://192.168.3.120")));
    }

    [Fact]
    public async Task RemovedAdapterFallsBackBeforeSendingAnything()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var remote = new DnsEndPoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var socket = await WorkspaceNetwork.ConnectAsync(IPAddress.Parse("192.0.2.187"), remote, timeout.Token);
        using var accepted = await listener.AcceptSocketAsync(timeout.Token);
        Assert.True(socket.Connected);
        Assert.Equal(0, accepted.Available);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task CleartextPublicRequestsAreRejectedAndCancellationStopsLocalRetry()
    {
        using var http = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ArgumentException>(() => http.GetAsync("http://192.0.2.20:37644/"));
        await Assert.ThrowsAsync<ArgumentException>(() => WorkspaceNetwork.ConnectLanAsync(new Uri("https://example.invalid"), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkspaceNetwork.ConnectAsync(
            IPAddress.Loopback, new DnsEndPoint("127.0.0.1", 37644), new CancellationToken(true)));
    }
}
