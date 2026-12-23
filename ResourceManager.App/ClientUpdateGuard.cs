using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ResourceManager.App;

// The parent's existing mutex must stay *open*, even after the original process has exited.
// Both old and new clients become primary only when they create that named object themselves.
internal sealed class ClientUpdateGuard : IDisposable
{
    private const string Name = @"Local\FennecMomo.ResourceManager.Install.v1";
    private readonly string instance;
    private readonly EventWaitHandle activate;
    private readonly EventWaitHandle stopBridge;
    private Mutex? reservation;
    private CancellationTokenSource? listenerCancellation;
    private Task? listener;

    internal ClientUpdateGuard(string target, string suffix = "")
    {
        instance = SingleInstanceCoordinator.InstanceName + suffix;
        activate = new(false, EventResetMode.AutoReset, Name + suffix, out var created);
        if (!created)
        {
            activate.Set();
            activate.Dispose();
            throw new InvalidOperationException("已有更新正在安装。");
        }
        try
        {
            Reserve();
            stopBridge = BridgeSignal(target);
        }
        catch { reservation?.Dispose(); activate.Dispose(); throw; }
    }

    internal static bool Redirect(bool interactive, string suffix = "")
    {
        if (!EventWaitHandle.TryOpenExisting(Name + suffix, out var existing)) return false;
        using (existing) { if (interactive) existing.Set(); }
        return true;
    }

    internal bool Requested => activate.WaitOne(0);
    internal void Reserve() => reservation ??= new Mutex(false, instance);
    internal Task<bool> WaitForExitAsync(TimeSpan timeout) =>
        SingleInstanceCoordinator.WaitForPrimaryExitAsync(timeout, instance);

    internal void Listen()
    {
        stopBridge.Set();
        if (listener != null || instance != SingleInstanceCoordinator.InstanceName) return;
        listenerCancellation = new();
        listener = SingleInstanceCoordinator.ListenDuringUpdateAsync(() => activate.Set(), listenerCancellation.Token);
    }

    internal void ReleaseForLaunch()
    {
        listenerCancellation?.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        listenerCancellation?.Dispose();
        listenerCancellation = null;
        listener = null;
        reservation?.Dispose();
        reservation = null;
    }

    public void Dispose()
    {
        ReleaseForLaunch();
        stopBridge.Reset();
        stopBridge.Dispose();
        activate.Dispose();
    }

    internal static EventWaitHandle BridgeSignal(string path) => new(false, EventResetMode.ManualReset, Name + ".mcp." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))));
}

// One-use rendezvous: the old client waits for the updater, then the updater waits for the new client.
internal sealed class UpdateHandshake : IDisposable
{
    private const string Prefix = @"Local\FennecMomo.ResourceManager.Handoff.";
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly EventWaitHandle signal;
    internal UpdateHandshake() => signal = new(false, EventResetMode.ManualReset, Prefix + Id);
    internal static EventWaitHandle? Open(string id) =>
        Guid.TryParseExact(id, "N", out _) && EventWaitHandle.TryOpenExisting(Prefix + id, out var value) ? value : null;

    internal async Task WaitAsync(Process process, TimeSpan timeout, string stage)
    {
        var timer = Stopwatch.StartNew();
        while (!signal.WaitOne(0))
        {
            if (process.HasExited) throw new IOException($"{stage}提前退出，退出代码 {process.ExitCode}。");
            if (timer.Elapsed >= timeout) throw new TimeoutException($"{stage}尚未就绪，进程 {process.Id}。");
            await Task.Delay(80);
        }
    }

    public void Dispose() => signal.Dispose();
}
