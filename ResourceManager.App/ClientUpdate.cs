using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ResourceManager.Core;

namespace ResourceManager.App;

internal static class ClientUpdate
{
    internal static string LogPath => Path.Combine(Path.GetDirectoryName(StorageLocation.DefaultConfigurationPath)!,
        "logs", "client-update.log");

    internal static void Log(string message, Exception? error = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1024 * 1024)
                File.Move(LogPath, LogPath + ".1", true);
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] {Environment.ProcessId} {message} {error}{Environment.NewLine}");
        }
        catch (Exception) { /* Logging must not prevent a verified installation or launch. */ }
    }

    private static Process Start(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("Windows 未能启动程序。");
    }

    internal static async Task ValidatePackageAsync(Stream input, string hash)
    {
        var actual = await System.Security.Cryptography.SHA256.HashDataAsync(input);
        if (!Convert.ToHexString(actual).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包内容已更改，请重新检查更新。");
    }

    internal static async Task StartWorkerAsync(StagedUpdate update, string version, bool restart, bool background = false)
    {
        var target = Environment.ProcessPath ?? throw new IOException("找不到当前客户端路径。");
        var progress = restart && !background ? new UpdateWindow(version, update.Version) : null;
        try
        {
            if (progress != null)
            {
                progress.Show();
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            using var ready = new UpdateHandshake();
            // Keep the verified file open for reading, denying replacement until the updater takes over.
            await using var package = new FileStream(update.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            await ValidatePackageAsync(package, update.Sha256);
            Log($"交接 v{version} → v{update.Version}，目标 {target}，重启 {restart}");
            using var worker = Start(update.PackagePath, "--apply-update", target, update.Sha256,
                restart ? background ? "restart-background" : "restart" : "no-restart",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), ready.Id);
            await ready.WaitAsync(worker, TimeSpan.FromSeconds(30), "更新程序");
        }
        finally { progress?.Finish(); }
    }

    private static async Task WaitForParentAsync(int? parentId, string target)
    {
        if (parentId is null) return;
        Process parent;
        try { parent = Process.GetProcessById(parentId.Value); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            try
            {
                if (parent.HasExited || !string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) return;
                await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            }
            catch (InvalidOperationException) when (parent.HasExited) { }
            catch (System.ComponentModel.Win32Exception) when (parent.HasExited) { }
            catch (TimeoutException) { throw new TimeoutException($"旧客户端 (PID {parentId}) 仍在运行，请退出共享后重试。"); }
        }
    }

    // Versions through 1.8 pass three arguments plus an optional parent PID.
    internal static async Task<int> ApplyAsync(string[] args)
    {
        if (args.Length is < 3 or > 5 || args[2] is not ("restart" or "restart-background" or "no-restart")) return 2;
        int? parentId = null;
        if (args.Length >= 4)
        {
            if (!int.TryParse(args[3], out var id) || id <= 0) return 2;
            parentId = id;
        }
        var target = Path.GetFullPath(args[0]);
        var package = Environment.ProcessPath!;
        if (target.Equals(package, StringComparison.OrdinalIgnoreCase) || !Path.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || args[1].Length != 64 || !args[1].All(Uri.IsHexDigit)) return 3;
        var previous = FileVersionInfo.GetVersionInfo(target);
        if (previous.ProductName != "ResourceManager") throw new InvalidDataException("目标不是资源管理器客户端。");
        var version = typeof(ClientUpdate).Assembly.GetName().Version!.ToString(3);
        var restart = args[2] != "no-restart";
        var background = args[2] == "restart-background";
        Process Launch(string id) => background
            ? Start(target, "--update-start", id, "--background")
            : Start(target, "--update-start", id);
        Log($"开始更新 {target}，v{previous.FileVersion} → v{version}");
        using var gate = new ClientUpdateGuard(target);
        var files = new ClientUpdateFiles(package, target, args[1], TimeSpan.FromSeconds(12));
        var window = new UpdateWindow($"{previous.FileMajorPart}.{previous.FileMinorPart}.{previous.FileBuildPart}", version, restart);
        var step = 0;
        void Report(int index, string text)
        {
            step = index;
            Log(text);
            window.Display(index, text);
        }
        var reveal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        reveal.Tick += (_, _) =>
        {
            if (!gate.Requested) return;
            background = false;
            restart = true;
            window.Reveal();
        };
        Process? child = null;
        UpdateHandshake? startup = null;
        var restoring = false;
        try
        {
            reveal.Start();
            if (restart && !background)
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            if (args.Length == 5)
            {
                using var parent = UpdateHandshake.Open(args[4]);
                if (parent == null) { Log("旧客户端已取消交接，未修改安装文件。"); return 5; }
                parent.Set();
            }

            while (true)
            {
                try
                {
                    if (child is not { HasExited: false })
                    {
                        gate.Reserve();
                        if (!files.Installed && !restoring)
                        {
                            Report(0, "正在核对新版文件的 SHA-256 校验值。");
                            await files.StageAsync();
                        }
                        Report(1, "正在等待原客户端保存资料并退出。");
                        await WaitForParentAsync(parentId, target);
                        if (!await gate.WaitForExitAsync(TimeSpan.FromSeconds(4)))
                            throw new IOException("还有客户端在运行，请从托盘退出后重试。" + await Task.Run(() => ClientUpdateLocks.Describe(target)));
                        gate.Listen();
                        if (restoring)
                        {
                            Report(2, "正在恢复原版本，保留所有个人资料。");
                            await files.RestoreAsync();
                            Log("已保留原版本，准备重新打开。");
                            gate.ReleaseForLaunch();
                            using var oldReady = new UpdateHandshake();
                            using var old = Launch(oldReady.Id);
                            // Older clients don't send an acknowledgement. Detect immediate launch failures too.
                            using var probe = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
                            try { await old.WaitForExitAsync(probe.Token); }
                            catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
                            if (old.HasExited)
                                throw new IOException($"原版本启动后提前退出，退出代码 {old.ExitCode}。");
                            return 6;
                        }
                        Report(2, "正在替换程序文件，个人资料将保留。");
                        await files.ReplaceAsync(message => Report(2, message), message => Log(message));
                        Log("安装文件已替换，恢复文件 " + files.Backup);
                        try { if (AutoStartManager.IsEnabled()) AutoStartManager.SetEnabled(true, target); }
                        catch (Exception ex) { Log("更新开机启动路径失败，继续启动", ex); }
                        if (!restart) break;
                        Report(3, "正在启动新版，等待主窗口就绪。");
                        gate.ReleaseForLaunch();
                        child?.Dispose();
                        child = null;
                        startup?.Dispose();
                        startup = new UpdateHandshake();
                        child = Launch(startup.Id);
                    }
                    Report(3, $"正在确认客户端 v{version} 启动完成。");
                    await startup!.WaitAsync(child, TimeSpan.FromSeconds(35), "新版客户端");
                    break;
                }
                catch (Exception ex)
                {
                    Log("更新未完成", ex);
                    if (!restart)
                    {
                        // A failed ReplaceFile can leave the old EXE under its backup name.
                        // An unattended install has no dialog from which to request recovery.
                        if (files.HasBackup)
                        {
                            try
                            {
                                await files.RestoreAsync();
                                Log("退出安装失败，已恢复原版本。");
                            }
                            catch (Exception restoreError) { Log("无法自动恢复，保留备份 " + files.Backup, restoreError); }
                        }
                        return 4;
                    }
                    var running = child is { HasExited: false };
                    var canRestore = !running && (files.HasBackup || !files.Installed);
                    if (background)
                    {
                        if (restoring || !canRestore) return 4;
                        restoring = true;
                        continue;
                    }
                    var choice = await window.AskAsync(step, ex.Message + (running ? " 可点重试继续等待，不会重复启动。" :
                        files.HasBackup ? " 已保留原版本备份。" : " 原程序未被替换。"), files.HasBackup, canRestore);
                    if (choice == UpdateChoice.Close)
                    {
                        if (files.HasBackup && !running)
                        {
                            try
                            {
                                gate.Reserve();
                                if (await gate.WaitForExitAsync(TimeSpan.FromSeconds(2)))
                                {
                                    await files.RestoreAsync();
                                    Log("关闭失败提示后已恢复原程序。");
                                }
                            }
                            catch (Exception restoreError) { Log("无法自动恢复，保留备份 " + files.Backup, restoreError); }
                        }
                        return 4;
                    }
                    restoring = choice == UpdateChoice.Restore;
                }
            }
            Log(restart ? "新版主窗口已就绪。" : "已按退出选择完成安装，不重启。");
            try { files.Commit(); }
            catch (Exception ex) { Log("保留旧版本备份，自动清理失败", ex); }
            return 0;
        }
        finally
        {
            reveal.Stop();
            child?.Dispose();
            startup?.Dispose();
            try { files.DiscardCopy(); } catch (Exception ex) { Log("清理临时安装文件失败", ex); }
            window.Finish();
        }
    }
}
