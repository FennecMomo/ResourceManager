using ResourceManager.Core;

namespace ResourceManager.Server;

internal sealed record LanStatus(string State, DateTimeOffset? CheckedAt = null, LanEvidence? Evidence = null,
    int Failures = 0, DateTimeOffset? LastReachable = null, string? LastAction = null, DateTimeOffset? LastActionAt = null,
    string? Result = null, bool RestartAttempted = false, DateTimeOffset? FirstFailure = null);

internal enum LanAction { None, RefreshRules, Restart }

// Never infer a broken inbound path from silence, stale membership or a changed identity.
internal sealed class LanRecoveryPolicy
{
    private int multiple;
    private bool bootstrapDone;
    private DateTimeOffset? firstSample;
    internal bool BootstrapDue(LanEvidence sample, DateTimeOffset now) =>
        !bootstrapDone && firstSample.HasValue && now - firstSample >= TimeSpan.FromSeconds(60) &&
        sample.Asked == 0 && !sample.Connected && sample.Mismatch == 0 && !Status.RestartAttempted &&
        (Status.LastActionAt == null || now - Status.LastActionAt >= TimeSpan.FromMinutes(15));
    public LanStatus Status { get; private set; } = new("waiting");

    public void Resume(LanStatus? prior)
    {
        if (prior != null) Status = prior with { State = "waiting", Failures = 0, Evidence = null, FirstFailure = null };
    }

    public LanAction Evaluate(LanEvidence sample, DateTimeOffset now, bool canAct, bool authorizedBootstrap = false)
    {
        firstSample ??= now;
        if (sample.Connected || sample.Asked > 0) bootstrapDone = true;
        var old = Status;
        bool repeat = old.CheckedAt is { } last && now >= last && now - last < TimeSpan.FromMinutes(3);
        multiple = repeat && sample.Failed && sample.Unreachable >= 2 ? multiple + 1 :
            sample.Failed && sample.Unreachable >= 2 ? 1 : 0;
        var failures = sample.Failed ? (repeat ? old.Failures : 0) + 1 : 0;
        var state = sample.Mismatch > 0 ? "identity-mismatch" :
            sample.Connected ? sample.Unreachable == 0 ? "online" : "partial" :
            !sample.Failed ? "unconfirmed" : failures < 3 ? "checking" : "unreachable";
        Status = old with
        {
            State = state, Evidence = sample, CheckedAt = now, Failures = failures,
            FirstFailure = failures == 0 ? null : failures == 1 ? now : old.FirstFailure ?? now,
            LastReachable = sample.Connected ? now : old.LastReachable,
            RestartAttempted = !sample.Connected && old.RestartAttempted
        };
        if (canAct && authorizedBootstrap && BootstrapDue(sample, now))
        {
            // The very first enrollment may itself be blocked. Only refresh existing rules once.
            bootstrapDone = true;
            return LanAction.RefreshRules;
        }
        if (failures < 3 || now - Status.FirstFailure < TimeSpan.FromMinutes(1)) return LanAction.None;
        if (!canAct) { Status = Status with { State = "deferred" }; return LanAction.None; }
        if (old.RestartAttempted)
        {
            Status = Status with { State = "needs-review" };
            return LanAction.None;
        }
        var elapsed = old.LastActionAt == null ? TimeSpan.MaxValue : now - old.LastActionAt.Value;
        if (elapsed >= TimeSpan.FromMinutes(15)) return LanAction.RefreshRules;
        if (old.LastAction == "refresh" && (old.LastReachable == null || old.LastReachable < old.LastActionAt) &&
            elapsed >= TimeSpan.FromMinutes(1) && multiple >= 3 && failures >= 5)
            return LanAction.Restart;
        Status = Status with { State = elapsed < TimeSpan.FromMinutes(1) ? "rechecking" : "needs-review" };
        return LanAction.None;
    }

    public void Acted(LanAction action, string result, DateTimeOffset now) =>
        Status = Status with { LastAction = action == LanAction.Restart ? "restart" : "refresh",
            LastActionAt = now, Result = result, State = "rechecking", RestartAttempted = action == LanAction.Restart };
}

internal sealed partial class ServerRecovery
{
    private WorkspaceHub? workspace;
    private readonly LanRecoveryPolicy lanPolicy = new();
    private volatile LanStatus lan = new("disabled");
    private volatile string lanHelper = "not-checked";
    private string LanFile => Path.Combine(installation!.Folder, "lan.json");

    private async Task MonitorLanAsync(WorkspaceHub hub, CancellationToken token)
    {
        try { lanPolicy.Resume(ManagedInstallation.Read<LanStatus>(LanFile)); }
        catch (Exception ex) { Console.Error.WriteLine($"LAN_MONITOR_RECORD_ERROR {ex.GetType().Name}"); }
        using var http = ServerWatchdog.LocalClient();
        var checkHelper = DateTimeOffset.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!lifetime!.ApplicationStarted.IsCancellationRequested || WaitingForUpdate ||
                    installation!.Paused || installation.Switching() || Maintenance())
                {
                    lan = lanPolicy.Status with { State = "paused" };
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    continue;
                }
                if (DateTimeOffset.UtcNow >= checkHelper)
                {
                    lanHelper = await FirewallRepair.RequestAsync(serverId, token, checkOnly: true);
                    checkHelper = DateTimeOffset.UtcNow.AddMinutes(3);
                }
                var outcome = await hub.CheckLanAsync(token);
                if (await ApplyLanSampleAsync(hub, http, outcome, DateTimeOffset.UtcNow, token)) return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                lan = lanPolicy.Status with { State = "monitor-error" };
                Console.Error.WriteLine($"LAN_MONITOR_ERROR {ex.GetType().Name}");
            }
            await Task.Delay(TimeSpan.FromSeconds(lan.Failures == 0 ? 60 : 30), token);
        }
    }

    internal LanStatus Lan => lan;
    internal async Task<bool> ApplyLanSampleAsync(WorkspaceHub hub, HttpClient http, LanEvidence outcome,
        DateTimeOffset now, CancellationToken token)
    {
        if (installation == null || !Enabled) return false;
        var local = ServerWatchdog.ReadyUri(options);
        var canAct = false;
        if (outcome.Failed || lanHelper == "available" && lanPolicy.BootstrapDue(outcome, now))
        {
            var ready = await ServerWatchdog.ProbeAsync(http, local, serverId, token);
            lock (gate) canAct = ready == ServerWatchdog.Check.Ready && !Busy && !restarting;
            canAct = canAct && !Maintenance() && !installation.Paused && !WaitingForUpdate &&
                !installation.Switching() && installation.SameConfiguration();
        }
        if (hub.RecentRemoteWatch) outcome = outcome with { OtherTraffic = true };
        var action = lanPolicy.Evaluate(outcome, now, canAct, lanHelper == "available");
        if (action == LanAction.RefreshRules)
        {
            var applied = await FirewallRepair.RequestAsync(serverId, token);
            lanHelper = applied is "refreshed" or "rate-limited" or "no-matching-rule" ? "available" : applied;
            lanPolicy.Acted(action, applied, now);
            Console.WriteLine($"LAN_RULE_REFRESH {applied}");
        }
        if (action == LanAction.Restart && !hub.RecentRemoteWatch)
        {
            var prior = lanPolicy.Status;
            lanPolicy.Acted(action, "requested", now);
            ManagedInstallation.Write(LanFile, lanPolicy.Status);
            if (TryRestart()) return true;
            lanPolicy.Resume(prior with { State = "deferred" });
        }
        var previous = lan;
        lan = lanPolicy.Status;
        if (previous.State != lan.State || previous.LastActionAt != lan.LastActionAt)
        {
            ManagedInstallation.Write(LanFile, lan);
            Console.WriteLine($"LAN_STATE {lan.State} ready={outcome.Ready} unreachable={outcome.Unreachable} unknown={outcome.Unknown}");
        }
        return false;
    }
}
