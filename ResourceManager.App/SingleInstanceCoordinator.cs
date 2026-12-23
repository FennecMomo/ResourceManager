using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace ResourceManager.App;

/// <summary>
/// Prevents two interactive ResourceManager processes from opening in the same Windows session
/// and provides a small local channel for bringing the primary window to the foreground.
/// </summary>
internal sealed class SingleInstanceCoordinator : IDisposable
{
    internal const string InstanceName = @"Local\FennecMomo.ResourceManager.SingleInstance.v1";
    private const string PipeName = "FennecMomo.ResourceManager.SingleInstance.v1";
    private const string ExplorerPrefix = "explorer ";
    private readonly Mutex mutex;
    private readonly CancellationTokenSource cancellation = new();
    private readonly bool ownsMutex;
    private Task? listener;
    private bool disposed;

    public SingleInstanceCoordinator()
    {
        mutex = new Mutex(true, InstanceName, out ownsMutex);
    }

    public bool IsPrimary => ownsMutex;

    public static async Task<bool> WaitForPrimaryExitAsync(TimeSpan timeout, string name = InstanceName)
    {
        return await Task.Run(() =>
        {
            Mutex? existing = null;
            var acquired = false;
            try
            {
                existing = Mutex.OpenExisting(name);
                try { acquired = existing.WaitOne(timeout); }
                catch (AbandonedMutexException) { acquired = true; }
                return acquired;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return true;
            }
            finally
            {
                if (acquired) existing?.ReleaseMutex();
                existing?.Dispose();
            }
        }).ConfigureAwait(false);
    }

    // A pre-1.9 client only knows the normal single-instance pipe. It can also surface the updater.
    internal static Task ListenDuringUpdateAsync(Action activate, CancellationToken token) =>
        ListenAsync(activate, null, token);

    public void StartListening(Action activate, Action<ExplorerFileAction> openExplorerAction)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ownsMutex) throw new InvalidOperationException("只有主实例可以监听唤醒请求。");
        if (listener is not null) throw new InvalidOperationException("唤醒监听已经启动。");

        listener = ListenAsync(activate, openExplorerAction, cancellation.Token);
    }

    public static async Task<bool> ActivatePrimaryAsync(CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var pipe = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(350, cancellationToken).ConfigureAwait(false);
                await using var writer = new StreamWriter(pipe) { AutoFlush = true };
                await writer.WriteLineAsync("activate".AsMemory(), cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    public static async Task<bool> ForwardExplorerActionAsync(ExplorerFileAction action)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var request = ExplorerPrefix + JsonSerializer.Serialize(action);
            await writer.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) == "ok";
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(Action activate, Action<ExplorerFileAction>? openExplorerAction,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                using var reader = new StreamReader(pipe, leaveOpen: true);
                var command = await reader.ReadLineAsync(requestTimeout.Token).ConfigureAwait(false);
                if (string.Equals(command, "activate", StringComparison.Ordinal)) activate();
                else if (openExplorerAction != null && command is not null && command.StartsWith(ExplorerPrefix, StringComparison.Ordinal) &&
                    JsonSerializer.Deserialize<ExplorerFileAction>(command.AsSpan(ExplorerPrefix.Length)) is { } action &&
                    ExplorerFileAction.IsValid(action.Command, action.Path))
                {
                    openExplorerAction(action);
                    using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                    await writer.WriteLineAsync("ok".AsMemory(), requestTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) { }
            catch (JsonException) { }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancellation.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        cancellation.Dispose();
        if (ownsMutex) mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
