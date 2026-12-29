using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using ResourceManager.Core;

namespace ResourceManager.App;

// Only the connecting process may register its own executable. Never take a PID or an
// installer command from the request, the remote item, or a downloaded ZIP.
internal sealed class SoftwarePipe : IAsyncDisposable
{
    internal static string Name(int pid) => $"FennecMomo.ResourceManager.Software.v1.{pid}";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource stop = new();
    private readonly Task listeners;
    private readonly Func<SoftwareRequest, string, CancellationToken, Task<object>> handle;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    internal SoftwarePipe(Func<SoftwareRequest, string, CancellationToken, Task<object>> handle)
    {
        this.handle = handle;
        listeners = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ListenAsync(stop.Token)));
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name(Environment.ProcessId), PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var token = timeout.Token;
                object reply;
                try
                {
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
                        throw new InvalidOperationException("unknown_process");
                    using var process = Process.GetProcessById(checked((int)pid));
                    var path = process.MainModule?.FileName ?? throw new InvalidOperationException("unknown_process");
                    var buffer = new byte[32768];
                    var size = 0;
                    while (true)
                    {
                        if (size == buffer.Length) throw new InvalidDataException("request_too_large");
                        var count = await pipe.ReadAsync(buffer.AsMemory(size), token).ConfigureAwait(false);
                        if (count == 0) throw new IOException("incomplete_request");
                        var end = Array.IndexOf(buffer, (byte)'\n', size, count);
                        if (end >= 0) { size = end; break; }
                        size += count;
                    }
                    var request = JsonSerializer.Deserialize<SoftwareRequest>(buffer.AsSpan(0, size), Json)
                        ?? throw new InvalidDataException("invalid_request");
                    if (process.HasExited) throw new InvalidOperationException("caller_exited");
                    var data = await handle(request, path, token).ConfigureAwait(false);
                    reply = new { success = true, data };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var expected = ex is InvalidOperationException or ArgumentException or InvalidDataException;
                    if (!expected) AppLog.Write("软件更新接口请求失败", ex);
                    reply = new { success = false, error = expected ? ex.Message : "invalid_request" };
                }
                var encoded = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, Json) + "\n");
                await pipe.WriteAsync(encoded, token).ConfigureAwait(false);
                await pipe.FlushAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await listeners.ConfigureAwait(false);
        stop.Dispose();
    }
}
