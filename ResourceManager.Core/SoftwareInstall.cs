using System.Diagnostics;
using System.Text.Json;

namespace ResourceManager.Core;

// The application owns signature verification, unsaved work, last-process locking and rollback.
// The manager never loads, extracts or runs the contents of a downloaded ZIP.
public sealed class SoftwareInstall(NodeStore store)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed record Reply(int Protocol, string UpdateId, string State, string? InstalledVersion, string? Message);

    public string WorkDirectory(SoftwareUpdate row)
    {
        if (!Guid.TryParseExact(row.UpdateId, "N", out var guid) ||
            row.InstanceId != SoftwareUpdate.IdFor(row.AppId, row.ExePath)) throw new InvalidDataException("软件更新任务编号无效。");
        var root = Path.Combine(store.DataDirectory, "software-updates");
        var path = Path.Combine(root, row.InstanceId, guid.ToString("N"));
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("软件更新目录不能是链接。");
        return path;
    }

    private string AttemptDirectory(SoftwareUpdate row)
    {
        if (!Guid.TryParseExact(row.AttemptId, "N", out var attempt))
            throw new InvalidDataException("无效的安装交接编号。");
        return Path.Combine(WorkDirectory(row), attempt.ToString("N"));
    }

    public string Package(SoftwareUpdate row)
    {
        if (row.LatestVersion == null || row.PackageName == null ||
            !row.PackageName.Equals($"{row.AppId}-{row.LatestVersion}-win-x64.zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("软件包名称与目标版本不匹配。");
        return Path.Combine(WorkDirectory(row), row.PackageName);
    }

    public static bool Running(SoftwareUpdate row)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(row.ExePath)))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } file &&
                        file.Equals(row.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException) { /* Process exited during enumeration. */ }
                catch (System.ComponentModel.Win32Exception) { /* Application's own lock remains authoritative. */ }
            }
        }
        return false;
    }

    public async Task VerifyAsync(SoftwareUpdate row, CancellationToken ct)
    {
        var zip = Package(row);
        if (SoftwareUpdate.ReadVersion(row.ExePath) != row.InstalledVersion ||
            !Version.TryParse(row.LatestVersion, out var target) || target <= Version.Parse(row.InstalledVersion))
            throw new InvalidOperationException("已安装版本发生变化，请重新检查。");
        if (await SoftwareUpdate.FileDigestAsync(row.ExePath, ct) != row.ExeHash)
            throw new InvalidOperationException("登记的更新入口已变化，请在原软件中重新登记。");
        if (new FileInfo(zip).Length != row.TotalBytes || await SoftwareUpdate.FileDigestAsync(zip, ct) != row.PackageHash)
            throw new InvalidDataException("下载文件已改变，请重试下载。");
    }

    public void Start(SoftwareUpdate row)
    {
        var folder = AttemptDirectory(row);
        if (Path.Exists(folder)) throw new InvalidOperationException("此安装任务已经交接。");
        Directory.CreateDirectory(folder);
        var request = Path.Combine(folder, "request.json");
        using (var output = new FileStream(request, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(output, new
            {
                protocol = 1, action = "install", row.AppId, row.InstanceId, row.UpdateId, row.ExePath, row.InstallRoot,
                packagePath = Package(row), targetVersion = row.LatestVersion, row.RestartAfterInstall,
                resultPath = Path.Combine(folder, "result.json")
            }, Json);
        var start = new ProcessStartInfo(row.ExePath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = row.InstallRoot,
            ArgumentList = { "--rm-update", request }
        };
        start.Environment["RESOURCEMANAGER_CLIENT_PID"] = Environment.ProcessId.ToString();
        using var child = Process.Start(start) ?? throw new IOException("无法启动已登记的软件更新入口。");
    }

    public Reply? ReadResult(SoftwareUpdate row)
    {
        var path = Path.Combine(AttemptDirectory(row), "result.json");
        if (!File.Exists(path)) return null;
        SoftwareUpdate.RequirePhysicalFile(path);
        using var input = File.OpenRead(path);
        if (input.Length is 0 or > 32768) throw new InvalidDataException("安装结果大小异常。");
        var result = JsonSerializer.Deserialize<Reply>(input, Json);
        if (result is not { Protocol: 1, State: "installed" or "failed" or "rolledBack" or "busy" } ||
            result.UpdateId != row.UpdateId || result.Message?.Length > 1024)
            throw new InvalidDataException("安装结果与当前交接任务不一致。");
        return result;
    }

    public void Cleanup(SoftwareUpdate row)
    {
        if (row.JobId != null && store.GetDownload(row.JobId) is { Library.Software: true } job &&
            job.Library.ItemId == row.ItemId && job.Library.ServerIdentity == row.ServerIdentity &&
            job.ResourceId == row.Storage && string.Equals(job.TargetPath, Package(row), StringComparison.OrdinalIgnoreCase))
        {
            LibraryDownloadStage.Discard(store, job);
            store.RemoveDownload(job.Id);
        }
        if (row.UpdateId == null || row.PackageName == null) return;
        var root = WorkDirectory(row);
        if (!Directory.Exists(root)) return;
        File.Delete(Package(row));
        foreach (var directory in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(directory.Name, "N", out _) || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var name in new[] { "request.json", "result.json" }) File.Delete(Path.Combine(directory.FullName, name));
            if (!directory.EnumerateFileSystemInfos().Any()) directory.Delete();
        }
        if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
    }
}
