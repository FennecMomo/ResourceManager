using System.Net;
using System.Text.Json;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public sealed class ServerRecoveryTests
{
    [Fact]
    public void RestartBudgetSurvivesWorkerReplacement()
    {
        var now = DateTimeOffset.UtcNow;
        var budget = new RestartBudget();
        Assert.True(budget.Reserve(now));
        Assert.True(budget.Reserve(now.AddSeconds(4)));
        Assert.True(budget.Reserve(now.AddSeconds(8)));
        var saved = JsonSerializer.Deserialize<RestartBudget>(JsonSerializer.Serialize(budget))!;
        Assert.False(saved.Reserve(now.AddMinutes(14)));
        Assert.True(saved.Reserve(now.AddMinutes(15)));
        Assert.False(saved.Reserve(now.AddMinutes(15).AddSeconds(1)));
    }

    [Theory]
    [InlineData("/api/v1/workspace/storage/uploads/id/chunk", true)]
    [InlineData("/api/v1/workspace/library/commit", true)]
    [InlineData("/api/v1/workspace/websites/package", true)]
    [InlineData("/admin/api/updates/apply/test", true)]
    [InlineData("/admin/api/updates/storage/migrate", true)]
    [InlineData("/api/v1/workspace/relay/poll", false)]
    [InlineData("/health/ready", false)]
    [InlineData("/admin/api/monitor", false)]
    public void ActiveTransferAndMaintenanceRoutesAreProtected(string route, bool protectedRoute)
        => Assert.Equal(protectedRoute, ServerRecovery.IsTransfer(route, "POST"));

    [Theory]
    [InlineData("/admin/api/updates", false)]
    [InlineData("/admin/api/notices", false)]
    [InlineData("/admin/api/workspace/resources", false)]
    [InlineData("/api/v1/workspace/library/catalog", false)]
    [InlineData("/api/v1/workspace/projects", false)]
    [InlineData("/api/v1/workspace/websites", false)]
    [InlineData("/api/v1/workspace/projects/sample.git/info/refs", true)]
    [InlineData("/api/v1/workspace/projects/sample.git/info/lfs/objects/id", true)]
    [InlineData("/admin/api/attachments/sample", true)]
    public void ReadOnlyPollingDoesNotPreventRecovery(string route, bool protectedRoute)
        => Assert.Equal(protectedRoute, ServerRecovery.IsTransfer(route, "GET"));

    [Fact]
    public void MonitorCountersIncludeUnansweredProbesOnTheWire()
    {
        var data = JsonSerializer.SerializeToElement(new LanEvidence(3, 1, 0, 1, false), ResourceManager.Core.WorkspaceProtocol.Json);
        Assert.Equal(1, data.GetProperty("unknown").GetInt32());
    }

    [Theory]
    [InlineData(200, "{\"status\":\"ready\",\"serverId\":\"abc\"}", "Ready")]
    [InlineData(200, "{\"status\":\"ready\",\"serverId\":\"different\"}", "WrongIdentity")]
    [InlineData(200, "<html>", "WrongIdentity")]
    [InlineData(200, "{\"status\":\"starting\",\"serverId\":\"abc\"}", "Failed")]
    [InlineData(503, "{}", "Failed")]
    public async Task HealthRequiresExpectedIdentity(int code, string content, string expected)
    {
        using var http = new HttpClient(new Reply(code, content));
        var result = await ServerWatchdog.ProbeAsync(http, new Uri("http://127.0.0.1/health/ready"), "abc", default);
        Assert.Equal(expected, result.ToString());
    }

    private sealed class Reply(int code, string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(content) });
    }
}
