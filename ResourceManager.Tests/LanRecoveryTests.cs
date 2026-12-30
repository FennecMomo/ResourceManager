using Microsoft.AspNetCore.Http;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public class LanRecoveryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly LanEvidence Offline = new(3, 0, 0, 0, false);
    private static readonly LanEvidence Failed = new(2, 0, 2, 0, false);
    private static readonly LanEvidence Good = new(1, 1, 0, 0, false);

    [Theory]
    [InlineData(0, 0, 0, false, "unconfirmed")]
    [InlineData(0, 0, 1, false, "identity-mismatch")]
    [InlineData(1, 1, 0, false, "partial")]
    [InlineData(0, 2, 0, true, "partial")]
    [InlineData(0, 0, 0, true, "online")]
    public void SilenceIdentityChangesAndHealthyPeersVetoRecovery(int ready, int missing, int mismatch,
        bool live, string state)
    {
        var policy = new LanRecoveryPolicy();
        var sample = new LanEvidence(3, ready, missing, mismatch, live);
        for (var i = 0; i < 10; i++)
            Assert.Equal(LanAction.None, policy.Evaluate(sample, Now.AddSeconds(i * 30), true));
        Assert.Equal(state, policy.Status.State);
        Assert.Equal(0, policy.Status.Failures);
    }

    [Fact]
    public void TransientAndInterruptedEvidenceCannotRequestRepair()
    {
        var policy = new LanRecoveryPolicy();
        foreach (var sample in new[] { Failed, Failed, Offline, Failed, Failed, Good })
            Assert.Equal(LanAction.None, policy.Evaluate(sample, Now.AddSeconds(30 * policy.Status.Failures), true));
        Assert.Equal(LanAction.None, policy.Evaluate(Failed, Now.AddMinutes(15), true));
        Assert.Equal(LanAction.None, policy.Evaluate(Failed, Now.AddMinutes(20), true));
        Assert.Equal(1, policy.Status.Failures);
    }

    [Fact]
    public void SinglePeerCanOnlyReapplyExistingRulesAndMustProveRecovery()
    {
        var policy = new LanRecoveryPolicy();
        var single = new LanEvidence(1, 0, 1, 0, false);
        Assert.Equal(LanAction.None, policy.Evaluate(single, Now, true));
        Assert.Equal(LanAction.None, policy.Evaluate(single, Now.AddSeconds(30), true));
        Assert.Equal(LanAction.RefreshRules, policy.Evaluate(single, Now.AddMinutes(1), true));
        policy.Acted(LanAction.RefreshRules, "refreshed", Now.AddMinutes(1));
        Assert.Null(policy.Status.LastReachable);
        Assert.Equal("rechecking", policy.Status.State);
        for (var i = 3; i < 16; i++)
            Assert.Equal(LanAction.None, policy.Evaluate(single, Now.AddSeconds(i * 30), true));
        Assert.Equal("needs-review", policy.Status.State);
        Assert.Equal(LanAction.None, policy.Evaluate(Good, Now.AddMinutes(8), true));
        Assert.Equal(Now.AddMinutes(8), policy.Status.LastReachable);
    }

    [Fact]
    public void MultiplePeersWithNoOtherTrafficCanRestartOnlyOncePerOutage()
    {
        var policy = new LanRecoveryPolicy();
        for (var i = 0; i < 3; i++)
            Assert.Equal(LanAction.None, policy.Evaluate(Failed, Now.AddSeconds(i * 30), false));
        Assert.Equal("deferred", policy.Status.State);
        Assert.Equal(LanAction.RefreshRules, policy.Evaluate(Failed, Now.AddSeconds(90), true));
        policy.Acted(LanAction.RefreshRules, "not-installed", Now.AddSeconds(90));
        Assert.Equal(LanAction.None, policy.Evaluate(Failed, Now.AddSeconds(120), true));
        Assert.Equal(LanAction.None, policy.Evaluate(Failed, Now.AddSeconds(150), false));
        Assert.Equal(LanAction.Restart, policy.Evaluate(Failed, Now.AddSeconds(180), true));
        policy.Acted(LanAction.Restart, "requested", Now.AddSeconds(180));
        var restarted = new LanRecoveryPolicy();
        restarted.Resume(policy.Status);
        for (var i = 4; i <= 24; i++)
            Assert.Equal(LanAction.None, restarted.Evaluate(Failed, Now.AddMinutes(i), true));
        Assert.True(restarted.Status.RestartAttempted);
        restarted.Evaluate(Good, Now.AddMinutes(25), true);
        Assert.False(restarted.Status.RestartAttempted);
    }

    [Fact]
    public void BootstrapIsOptInAndCannotRestartWithoutAnExternalResponse()
    {
        var none = new LanEvidence(0, 0, 0, 0, false);
        var policy = new LanRecoveryPolicy();
        Assert.Equal(LanAction.None, policy.Evaluate(none, Now, true, true));
        Assert.Equal(LanAction.None, policy.Evaluate(none, Now.AddMinutes(1), true, false));
        Assert.Equal(LanAction.RefreshRules, policy.Evaluate(none, Now.AddMinutes(2), true, true));
        policy.Acted(LanAction.RefreshRules, "refreshed", Now.AddMinutes(2));
        Assert.Equal(LanAction.None, policy.Evaluate(none, Now.AddMinutes(3), true, true));
        Assert.Equal("unconfirmed", policy.Status.State);
        Assert.Null(policy.Status.LastReachable);
        Assert.Equal(LanAction.None, policy.Evaluate(none, Now.AddHours(2), true, true));
        var healthy = new LanRecoveryPolicy();
        healthy.Evaluate(Good, Now, true, true);
        Assert.Equal(LanAction.None, healthy.Evaluate(none, Now.AddHours(2), true, true));
    }

    [Fact]
    public async Task ActiveSiteOrTransferIsProtectedAndGetsAQuietPeriod()
    {
        var monitor = new ServerRecovery(null, "fixture", new ServerRuntimeOptions("", "test", 1, 2, 3, "1"), null);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(monitor.Busy);
        var request = monitor.ProtectAsync(new DefaultHttpContext(), _ => done.Task);
        Assert.True(monitor.Busy);
        done.SetResult();
        await request;
        Assert.True(monitor.Busy);
    }

    [Fact]
    public async Task LocalRepairChannelChecksCallerAndLimitsReplaysWithoutAccessingMachinePolicy()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var id = Guid.NewGuid().ToString("N");
        var target = new RepairTarget(id, Environment.ProcessPath!, identity.User!.Value, 37644, 37645, 37646);
        var calls = 0;
        foreach (var actual in new[] { target with { Program = "another.exe" }, target })
        {
            using var service = new FirewallRepair.RepairService(actual, _ => { calls++; return true; });
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var worker = service.ServeAsync(stop.Token);
            try
            {
                if (actual != target)
                {
                    Assert.Equal("not-authorized", await FirewallRepair.RequestAsync(id, stop.Token));
                    Assert.Equal(0, calls);
                    continue;
                }
                Assert.Equal("available", await FirewallRepair.RequestAsync(id, stop.Token, true));
                Assert.Equal(0, calls);
                Assert.Equal("refreshed", await FirewallRepair.RequestAsync(id, stop.Token));
                Assert.Equal("rate-limited", await FirewallRepair.RequestAsync(id, stop.Token));
                Assert.Equal(1, calls);
            }
            finally
            {
                stop.Cancel();
                try { await worker; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    [Fact]
    public void RepairDoesNotSelectOtherProgramsDisabledRulesBlocksOrOtherPorts()
    {
        var target = new RepairTarget("demo", @"D:\RM\current\ResourceManager.Server.exe", "demo", 37644, 37645, 37646);
        Assert.True(target.Matches(target.Program.ToLowerInvariant(), true, 1, 1, 6, "37644"));
        Assert.True(target.Matches(target.Program, true, 1, 1, 17, "37645"));
        Assert.True(target.Matches(target.Program, true, 1, 1, 6, "37646"));
        Assert.False((target with { AdminPort = 0 }).Matches(target.Program, true, 1, 1, 6, "37646"));
        Assert.False(target.Matches("another.exe", true, 1, 1, 6, "37644"));
        Assert.False(target.Matches(target.Program, false, 1, 1, 6, "37644"));
        Assert.False(target.Matches(target.Program, true, 2, 1, 6, "37644"));
        Assert.False(target.Matches(target.Program, true, 1, 0, 6, "37644"));
        Assert.False(target.Matches(target.Program, true, 1, 1, 17, "37644"));
        Assert.False(target.Matches(target.Program, true, 1, 1, 6, "37644-37646"));
        Assert.False(target.Matches(target.Program, true, 1, 1, 6, "37800"));
        Assert.False(target.Matches(target.Program, true, 1, 1, 6, "*"));
    }
}
