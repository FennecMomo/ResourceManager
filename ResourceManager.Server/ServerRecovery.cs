using System.Diagnostics;
using System.Globalization;
using ResourceManager.Core;

namespace ResourceManager.Server;

// Shared by the active server and its local guardian. No remote restart endpoint.
internal sealed partial class ServerRecovery(ManagedInstallation? installation, string serverId,
    ServerRuntimeOptions options, string? updateGate) : BackgroundService
{
    private readonly object gate = new();
    private GuardSignals? signals;
    private IHostApplicationLifetime? lifetime;
    private int transfers;
    private bool restarting;
    private long lastTransfer;
    private string? lastError;
    private DateTimeOffset nextStart;
    internal Func<bool> Maintenance { get; set; } = () => false;
    internal bool Enabled => installation != null && options.WatchdogEnabled;

    internal void Attach(WebApplication app)
    {
        if (!Enabled) return;
        lifetime = app.Lifetime;
        var hub = workspace = app.Services.GetRequiredService<WorkspaceHub>();
        hub.LanChecks = options.ApiAddress is "0.0.0.0" or "::" || System.Net.IPAddress.TryParse(options.ApiAddress, out var address) &&
            WorkspaceProtocol.IsPrivateIPv4(address);
        hub.Recovery = this;
        using var process = Process.GetCurrentProcess();
        var started = process.StartTime.ToUniversalTime().Ticks;
        signals = new GuardSignals(serverId, process.Id, started);
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            lock (gate)
                if (!restarting) signals.Stop.Set();
        });
        app.Use((HttpContext context, RequestDelegate next) =>
            IsTransfer(context.Request.Path, context.Request.Method) ? ProtectAsync(context, next) : next(context));
    }

    internal async Task ProtectAsync(HttpContext context, RequestDelegate next)
    {
        lock (gate)
        {
            if (restarting) { context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
            transfers++;
        }
        try { await next(context); }
        finally
        {
            lock (gate)
            {
                transfers--;
                lastTransfer = Environment.TickCount64;
            }
        }
    }

    internal static bool IsTransfer(PathString path, string method)
    {
        // Polling lists, health and monitoring must not continuously renew the quiet period.
        // Stored file bytes use POST /storage/read. Git HTTP and attachments also use GET.
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            return path.StartsWithSegments("/admin/api/attachments") ||
                path.StartsWithSegments(GitProject.Route, out var tail) &&
                tail.Value?.Contains(".git/", StringComparison.OrdinalIgnoreCase) == true;
        return path.StartsWithSegments("/api/v1/workspace/storage") ||
            path.StartsWithSegments(GitProject.Route) ||
            path.StartsWithSegments("/api/v1/workspace/websites") ||
            path.StartsWithSegments("/api/v1/workspace/library") ||
            path.StartsWithSegments("/api/v1/workspace/relay") && path != "/api/v1/workspace/relay/poll" ||
            path.StartsWithSegments("/api/v1/issues") || path.StartsWithSegments("/admin/api/updates") ||
            path.StartsWithSegments("/admin/api/workspace") || path.StartsWithSegments("/admin/api/import") ||
            path.StartsWithSegments("/admin/api/library") || path.StartsWithSegments("/admin/api/notices");
    }

    private bool WaitingForUpdate => updateGate != null && File.Exists(updateGate);
    internal bool Busy => transfers != 0 || lastTransfer != 0 && Environment.TickCount64 - lastTransfer < 30000;

    internal object Status()
    {
        if (!Enabled) return new { enabled = false, state = installation == null ? "not-managed" : "disabled" };
        try
        {
            var status = ManagedInstallation.Read<GuardState>(installation!.StateFile);
            var current = status?.ServerId == serverId && status.ServerPid == Environment.ProcessId;
            var state = installation.Paused ? "paused" : WaitingForUpdate || Maintenance() ? "maintenance" :
                !current ? "starting" : DateTimeOffset.UtcNow - status!.CheckedAt > TimeSpan.FromSeconds(100) ? "stale" : status.State;
            lock (gate)
                return new
                {
                    enabled = true, state, serverId, serverPid = Environment.ProcessId,
                    guard = current ? status : null, lastError, transfers, busy = Busy, restarting, lan, lanHelper
                };
        }
        catch (Exception ex) { return new { enabled = true, state = "monitor-error", error = ex.GetType().Name }; }
    }

    private void EnsureWatchdog()
    {
        if (installation == null || installation.Paused || WaitingForUpdate || installation.Switching() ||
            DateTimeOffset.UtcNow < nextStart) return;
        using (var lease = installation.AcquireGuard())
        {
            if (lease == null) return;
            nextStart = DateTimeOffset.UtcNow.AddSeconds(30);
            installation.EnsureWorker();
        }
        using var parent = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(installation.Guardian)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = installation.Folder,
            ArgumentList = { "watch-server", parent.Id.ToString(CultureInfo.InvariantCulture),
                parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), serverId, installation.Stamp }
        };
        start.Environment.Remove("RM_UPDATE_GATE");
        using var worker = Process.Start(start) ?? throw new IOException("无法启动守护进程。");
        lastError = null;
    }

    internal bool TryRestart()
    {
        lock (gate)
        {
            if (!Enabled || signals == null || lifetime == null || restarting || lifetime.ApplicationStopping.IsCancellationRequested ||
                Busy || WaitingForUpdate || Maintenance() || installation!.Paused || installation.Switching() ||
                !installation.SameConfiguration() || !installation.StorageAvailable(serverId)) return false;
            if (ManagedInstallation.Read<RestartBudget>(installation.RestartFile)?.Count(DateTimeOffset.UtcNow) >= 3) return false;
            var guardian = ManagedInstallation.Read<GuardState>(installation.StateFile);
            if (guardian?.ServerPid != Environment.ProcessId || guardian.ServerId != serverId ||
                DateTimeOffset.UtcNow - guardian.CheckedAt > TimeSpan.FromSeconds(90)) return false;
            using var lease = installation.AcquireGuard();
            if (lease != null) return false;
            restarting = true;
            signals.Restarting.Set();
        }
        lifetime.StopApplication();
        return true;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        MonitorProcessAsync(stoppingToken), workspace is { LanChecks: true } ? MonitorLanAsync(workspace, stoppingToken) : Task.CompletedTask);

    private async Task MonitorProcessAsync(CancellationToken stoppingToken)
    {
        if (installation == null || signals == null || lifetime == null) return;
        var pidWritten = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (lifetime.ApplicationStarted.IsCancellationRequested && !WaitingForUpdate)
                {
                    if (!pidWritten)
                    {
                        var pidFile = Path.Combine(Path.GetDirectoryName(installation.Config)!, "server.pid");
                        File.WriteAllText(pidFile, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                        pidWritten = true;
                    }
                    EnsureWatchdog();
                    if (signals.RequestRestart.WaitOne(0))
                    {
                        // A queue or a busy transfer may have delayed the original request.
                        // Drop stale failures if the listener has recovered in the meantime.
                        using var http = ServerWatchdog.LocalClient();
                        var check = await ServerWatchdog.ProbeAsync(http, ServerWatchdog.ReadyUri(options), serverId, stoppingToken);
                        if (check == ServerWatchdog.Check.Failed && TryRestart()) return;
                    }
                }
            }
            catch (Exception ex)
            {
                lastError = ex.GetType().Name + ": " + ex.Message;
                Console.Error.WriteLine("SERVER_MONITOR_ERROR " + lastError);
            }
            await Task.Delay(TimeSpan.FromSeconds(pidWritten ? 8 : 1), stoppingToken);
        }
    }
}
