using System.Net;
using Microsoft.AspNetCore.Http;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public class AdminAccessTests
{
    private static readonly ServerRuntimeOptions Options = new(".", "Office", 37644, 37645, 37646, "0.7.1");

    private static DefaultHttpContext Request(string remote, string local, string host)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = Options.AdminPort;
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(host, Options.AdminPort);
        context.Request.Headers.Origin = "http://" + context.Request.Host;
        return context;
    }

    [Theory]
    [InlineData("192.168.3.55", "192.168.3.120", "192.168.3.120")]
    [InlineData("::ffff:192.168.3.55", "::ffff:192.168.3.120", "192.168.3.120")]
    [InlineData("172.16.0.2", "10.0.0.1", "10.0.0.1")]
    [InlineData("fd00::2", "fd00::1", "fd00::1")]
    public void LanUsesOnlyTheManagementPort(string remote, string local, string host)
    {
        var context = Request(remote, local, host);
        Assert.True(AdminAccess.Allows(context, Options));
        Assert.False(AdminAccess.Allows(context, Options with { AdminLan = false }));
        context.Connection.LocalPort = Options.ApiPort;
        Assert.False(AdminAccess.Allows(context, Options));
    }

    [Theory]
    [InlineData("127.0.0.1", "localhost")]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1")]
    [InlineData("::1", "::1")]
    public void LocalUpdateAndHealthRequestsStillWork(string ip, string host)
    {
        var context = Request(ip, ip, host);
        context.Request.Headers.Remove("Origin");
        Assert.True(AdminAccess.Allows(context, Options with { AdminLan = false }));
    }

    [Theory]
    [InlineData("203.0.113.1", "192.168.3.120", "192.168.3.120")]
    [InlineData("::ffff:203.0.113.1", "10.0.0.2", "10.0.0.2")]
    [InlineData("2001:db8::2", "fd00::1", "fd00::1")]
    [InlineData("192.168.3.55", "203.0.113.2", "203.0.113.2")]
    [InlineData("192.168.3.55", "192.168.3.120", "example.com")]
    [InlineData("192.168.3.55", "192.168.3.120", "localhost")]
    public void PublicEndpointsAndUnrelatedHostsAreRejected(string remote, string local, string host)
    {
        var context = Request(remote, local, host);
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.False(AdminAccess.Allows(context, Options));
    }

    [Fact]
    public void OtherOriginsAndUnknownPeersAreDenied()
    {
        var context = Request("192.168.3.55", "192.168.3.120", "192.168.3.120");
        context.Request.Headers.Origin = "http://192.168.3.120:37644";
        Assert.False(AdminAccess.Allows(context, Options));
        context.Request.Headers.Remove("Origin");
        context.Connection.RemoteIpAddress = null;
        Assert.False(AdminAccess.Allows(context, Options));
    }

    [Fact]
    public void ExistingLanInstallationsOpenWithoutChangingTheirConfiguration()
    {
        Assert.True(AdminAccess.DefaultFor(IPAddress.Any));
        Assert.True(AdminAccess.DefaultFor(IPAddress.Parse("192.168.3.120")));
        Assert.False(AdminAccess.DefaultFor(IPAddress.Loopback));
        Assert.False(AdminAccess.DefaultFor(IPAddress.Parse("203.0.113.2")));
        Assert.False(ServerConfiguration.Load(["--api-address", "0.0.0.0", "--admin-lan", "false"], "0.7.1").AdminLan);
        Assert.True(ServerConfiguration.Load(["--api-address", "127.0.0.1", "--admin-lan", "true"], "0.7.1").AdminLan);
        Assert.Throws<ArgumentException>(() => ServerConfiguration.Load(["--admin-lan", "maybe"], "0.7.1"));
    }
}
