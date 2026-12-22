using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace ResourceManager.Server;

// A copy of the running single-file executable lives outside current so Windows can
// release the executable and working directory before either program tree is renamed.
internal static class ServerUpdateWorker
{
    private static readonly string[] DatabaseFiles =
        (from db in new[] { "server.db", "workspace.db" }
         from suffix in new[] { "", "-wal", "-shm", "-journal" }
         select db + suffix).ToArray();

    public static async Task StartAsync(string directory, UpdateJob job)
    {
        var worker = Path.Combine(directory, "worker.exe");
        var ready = Path.Combine(directory, "waiting");
        File.Delete(ready);
        File.Copy(Environment.ProcessPath!, worker, true);
        File.WriteAllText(Path.Combine(directory, "job.json"), JsonSerializer.Serialize(job));
        using var helper = Start(worker, ["apply-update"]);
        for (var i = 0; i < 150 && !helper.HasExited; i++)
        {
            if (File.Exists(ready)) return;
            await Task.Delay(100);
        }
        if (!helper.HasExited) helper.Kill();
        throw new IOException("更新进程未就绪，已保持当前服务运行。");
    }

    private static Process Start(string executable, string[] args, string? gate = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (gate != null) start.Environment["RM_UPDATE_GATE"] = gate;
        return Process.Start(start) ?? throw new IOException("无法启动服务端进程。");
    }

    private static async Task CheckAsync(UpdateJob job, Process child, string expected)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(2) };
        var address = job.ApiAddress switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", _ => job.ApiAddress };
        var ready = new UriBuilder("http", address, job.ApiPort, "/health/ready").Uri;
        var admin = $"http://127.0.0.1:{job.AdminPort}/admin/api/state";
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (child.HasExited) throw new IOException("服务端启动失败，退出代码 " + child.ExitCode);
            try
            {
                var api = await http.GetFromJsonAsync<JsonElement>(ready);
                var state = (await http.GetFromJsonAsync<JsonElement>(admin)).GetProperty("server");
                if (api.GetProperty("status").GetString() == "ready" && api.GetProperty("serverId").GetString() == job.ServerId &&
                    state.GetProperty("serverId").GetString() == job.ServerId && state.GetProperty("version").GetString() == expected &&
                    state.GetProperty("apiPort").GetInt32() == job.ApiPort && !child.HasExited) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            await Task.Delay(250);
        }
        throw new IOException("服务端身份、版本或端口检查未通过。");
    }

    private static async Task MoveAsync(string from, string to)
    {
        for (var i = 0; ; i++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && i < 15) { await Task.Delay(200); }
        }
    }

    internal static async Task<int> RunAsync()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (!OperatingSystem.IsWindows() || dir.Parent?.Name != "updates" || !Guid.TryParseExact(dir.Name, "N", out _)) return 2;
        var work = dir.FullName;
        var folder = dir.Parent.FullName;
        var current = Path.Combine(dir.Parent.Parent!.FullName, "current");
        var exe = Path.Combine(current, ResourceManager.Core.ServerUpdateArchive.ProgramName);
        var original = Path.Combine(work, "previous");
        var staged = Path.Combine(work, "staged");
        var backup = Path.Combine(work, "snapshot");
        var gate = Path.Combine(work, "checking");
        var job = JsonSerializer.Deserialize<UpdateJob>(File.ReadAllText(Path.Combine(work, "job.json")))!;
        string[] command = ["--config", job.Config];
        void Status(string state, string message)
        {
            var file = Path.Combine(folder, "status.json");
            var value = new UpdateStatus(state, job.Version, job.NextVersion, DateTimeOffset.UtcNow, message);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(value));
            File.Move(file + ".tmp", file, true);
        }

        using var parent = Process.GetProcessById(job.ProcessId);
        if (!exe.Equals(parent.MainModule?.FileName, StringComparison.OrdinalIgnoreCase) ||
            !File.ReadAllText(Path.Combine(dir.Parent.Parent.FullName, "managed-v1")).Equals(job.Config, StringComparison.OrdinalIgnoreCase) ||
            ServerPackage.VerifyDirectory(staged, true).Version != job.NextVersion ||
            Version.Parse(job.NextVersion) <= Version.Parse(job.Version)) return 2;
        Status("restarting", "正在切换版本并检查服务。");
        File.WriteAllText(Path.Combine(work, "waiting"), "");
        if (!parent.WaitForExit(90000))
        {
            Status("error", "旧服务未退出，未切换版本。");
            return 3;
        }

        Process? child = null;
        var replaced = false;
        var switched = false;
        try
        {
            // The original process has flushed SQLite and stopped accepting requests.
            Directory.CreateDirectory(backup);
            foreach (var name in DatabaseFiles)
            {
                var path = Path.Combine(job.Data, name);
                if (File.Exists(path)) File.Copy(path, Path.Combine(backup, name));
            }
            File.Copy(job.Config, Path.Combine(backup, "server.json"));
            if (ServerPackage.VerifyDirectory(staged, true).Version != job.NextVersion)
                throw new InvalidDataException("更新文件已变更。");
            File.WriteAllText(gate, "");
            await MoveAsync(current, original);
            switched = true;
            await MoveAsync(staged, current);
            replaced = true;
            child = Start(exe, command, gate);
            await CheckAsync(job, child, job.NextVersion);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(job.Config)!, "server.pid"), child.Id.ToString());
            Status("success", "服务端已更新，业务接口和管理接口检查通过。");
            File.Delete(gate);
        }
        catch (Exception ex)
        {
            try
            {
                if (child is { HasExited: false })
                {
                    child.Kill();
                    if (!child.WaitForExit(15000)) throw new IOException("新版服务仍在运行，已停止回退。");
                }
                if (replaced) await MoveAsync(current, Path.Combine(work, "failed"));
                if (switched) await MoveAsync(original, current);
                if (child != null)
                {
                    var failed = Directory.CreateDirectory(Path.Combine(work, "failed-data"));
                    foreach (var name in DatabaseFiles)
                    {
                        var file = Path.Combine(job.Data, name);
                        if (File.Exists(file)) File.Move(file, Path.Combine(failed.FullName, name));
                        if (File.Exists(Path.Combine(backup, name))) File.Copy(Path.Combine(backup, name), file);
                    }
                }
                using var restored = Start(exe, command);
                await CheckAsync(job, restored, job.Version);
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(job.Config)!, "server.pid"), restored.Id.ToString());
                Status("rollback", $"更新失败，已恢复 {job.Version}。{ex.Message}");
                File.WriteAllText(Path.Combine(work, "completed"), "");
            }
            catch (Exception rollback)
            {
                Status("error", $"更新失败。{ex.Message} 恢复失败。{rollback.Message}");
            }
            return 4;
        }
        finally { child?.Dispose(); }

        // Only retire a completed older rollback point after the replacement is healthy.
        File.WriteAllText(Path.Combine(work, "completed"), "");
        foreach (var previous in Directory.EnumerateDirectories(folder))
            if (!Path.GetFileName(previous).Equals(dir.Name, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(previous, "completed")))
                ServerUpdates.DeleteWork(previous);
        return 0;
    }
}
