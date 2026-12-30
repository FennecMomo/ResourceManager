using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace ResourceManager.Server;

internal sealed record GuardState(string ServerId, int ServerPid, int WatchdogPid, string State,
    DateTimeOffset CheckedAt, DateTimeOffset? LastRestart, int RecentRestarts, string? Detail = null);

internal sealed class RestartBudget
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public List<DateTimeOffset> Attempts { get; init; } = [];
    internal int Count(DateTimeOffset now) => Attempts.Count(t => t > now - Window);
    internal bool Reserve(DateTimeOffset now)
    {
        Attempts.RemoveAll(t => t <= now - Window);
        if (Attempts.Count >= 3) return false;
        Attempts.Add(now);
        return true;
    }
}

internal sealed class GuardSignals : IDisposable
{
    public EventWaitHandle Stop { get; }
    public EventWaitHandle RequestRestart { get; }
    public EventWaitHandle Restarting { get; }

    public GuardSignals(string id, int pid, long started)
    {
        var name = $@"Local\ResourceManager.Server.{id}.{pid}.{started}";
        Stop = new(false, EventResetMode.ManualReset, name + ".stop");
        RequestRestart = new(false, EventResetMode.AutoReset, name + ".request");
        Restarting = new(false, EventResetMode.ManualReset, name + ".restarting");
    }

    public void Dispose()
    {
        Stop.Dispose();
        RequestRestart.Dispose();
        Restarting.Dispose();
    }
}

internal static class ServerWatchdog
{
    internal enum Check { Ready, Failed, WrongIdentity }
    internal static async Task<Check> ProbeAsync(HttpClient http, Uri endpoint, string expected, CancellationToken ct)
    {
        try
        {
            var ready = await http.GetFromJsonAsync<JsonElement>(endpoint, ct);
            if (ready.ValueKind != JsonValueKind.Object || !ready.TryGetProperty("serverId", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != expected) return Check.WrongIdentity;
            return ready.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String &&
                state.GetString() == "ready" ? Check.Ready : Check.Failed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Check.Failed; }
        catch (HttpRequestException) { return Check.Failed; }
        catch (JsonException) { return Check.WrongIdentity; }
    }

    internal static async Task<int> RunAsync(string[] args, string version)
    {
        if (!OperatingSystem.IsWindows() || args is not ["watch-server", var pid, var stamp, var id, var hash] ||
            !int.TryParse(pid, out var parentId) || !long.TryParse(stamp, out var start) ||
            !Guid.TryParseExact(id, "N", out _)) return 2;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (dir.Name != "recovery" || dir.Parent is not { } root) return 2;
        try
        {
            var config = File.ReadAllText(Path.Combine(root.FullName, "managed-v1"));
            if (!Path.IsPathFullyQualified(config)) return 2;
            var options = ServerConfiguration.Load(["--config", config], version, root.FullName);
            var install = new ManagedInstallation(root.FullName, config, options);
            if (!options.WatchdogEnabled || install.Stamp != hash || !string.Equals(install.Guardian,
                    Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 2;
            using var lease = install.AcquireGuard();
            if (lease == null) return 0;
            using var parent = Process.GetProcessById(parentId);
            if (!ManagedInstallation.MatchesProcess(parent, install.Program, start)) return 2;
            return await WatchAsync(install, parent, id);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GUARD_FAILED {ex.GetType().Name}");
            return 3;
        }
    }

    internal static HttpClient LocalClient() => new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 16384 };

    internal static Uri ReadyUri(ServerRuntimeOptions options) => new UriBuilder("http",
        options.ApiAddress switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", _ => options.ApiAddress },
        options.ApiPort, "/health/ready").Uri;

    private static async Task<int> WatchAsync(ManagedInstallation install, Process initial, string id)
    {
        var ready = ReadyUri(install.Options);
        using var http = LocalClient();
        var budget = ManagedInstallation.Read<RestartBudget>(install.RestartFile) ?? new();
        var process = initial;
        string? previous = null;
        var nextWrite = DateTimeOffset.MinValue;
        void Report(string state, string? detail = null)
        {
            var now = DateTimeOffset.UtcNow;
            if (previous == state && now < nextWrite) return;
            var record = new GuardState(id, process.Id, Environment.ProcessId, state, now,
                budget.Attempts.Count == 0 ? null : budget.Attempts[^1], budget.Count(now), detail);
            ManagedInstallation.Write(install.StateFile, record);
            if (previous != state)
            {
                var log = Path.Combine(install.Folder, "events.log");
                if (File.Exists(log) && new FileInfo(log).Length >= 131072)
                    File.Move(log, log + ".1", true);
                File.AppendAllText(log, JsonSerializer.Serialize(record) + Environment.NewLine);
            }
            nextWrite = now.AddSeconds(45);
            previous = state;
        }

        try
        {
            while (true)
            {
                using var signals = new GuardSignals(id, process.Id, process.StartTime.ToUniversalTime().Ticks);
                var failures = 0;
                var grace = Stopwatch.StartNew();
                var seenReady = false;
                var exited = process.WaitForExitAsync();
                while (!exited.IsCompleted)
                {
                    if (signals.Stop.WaitOne(0)) { Report("stopped"); return 0; }
                    if (install.Paused || install.Switching())
                    {
                        failures = 0;
                        Report("paused");
                    }
                    else
                    {
                        var outcome = await ProbeAsync(http, ready, id, CancellationToken.None);
                        if (outcome == Check.Ready)
                        {
                            seenReady = true;
                            failures = 0;
                            Report("healthy");
                        }
                        else if (outcome == Check.WrongIdentity)
                        {
                            failures = 0;
                            Report("identity-mismatch");
                        }
                        else if (!seenReady && grace.Elapsed < TimeSpan.FromSeconds(90)) Report("starting");
                        else if (++failures >= 3)
                        {
                            // A live process must agree to drain. Never kill a busy or unknown process.
                            if (budget.Count(DateTimeOffset.UtcNow) >= 3) Report("restart-limit");
                            else
                            {
                                signals.RequestRestart.Set();
                                Report("restart-requested");
                            }
                        }
                        else Report("probe-failed");
                    }
                    await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(15)));
                }
                await exited;
                if (signals.Stop.WaitOne(0) || install.Paused || install.Switching())
                {
                    Report("stopped");
                    return 0;
                }
                Report(signals.Restarting.WaitOne(0) ? "recovering" : "unexpected-exit",
                    $"exit={process.ExitCode}");
                for (var retry = 0; ; retry++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(retry switch { 0 => 4, 1 => 15, _ => 45 }));
                    if (install.Paused || install.Switching()) { Report("stopped"); return 0; }
                    if (budget.Count(DateTimeOffset.UtcNow) >= 3) { Report("restart-limit"); return 4; }
                    try
                    {
                        if (install.BlockedReason(id) is { } problem)
                        {
                            Report(problem);
                            if (problem == "storage-unavailable" && retry < 3) continue;
                            return 5;
                        }
                        if (!budget.Reserve(DateTimeOffset.UtcNow)) { Report("restart-limit"); return 4; }
                        ManagedInstallation.Write(install.RestartFile, budget);
                        var start = new ProcessStartInfo(install.Program)
                        {
                            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = install.Current,
                            ArgumentList = { "--config", install.Config }
                        };
                        start.Environment.Remove("RM_UPDATE_GATE");
                        if (install.Paused || install.Switching()) { Report("stopped"); return 0; }
                        var child = Process.Start(start) ?? throw new IOException("服务端启动失败。");
                        if (process != initial) process.Dispose();
                        process = child;
                        Report("starting");
                        break;
                    }
                    catch (Exception ex)
                    {
                        Report("restart-error", ex.GetType().Name);
                        if (retry >= 2) return 6;
                    }
                }
            }
        }
        finally { if (process != initial) process.Dispose(); }
    }
}
