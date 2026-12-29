using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    internal object StorageReport(string root)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT count(*),sum(complete=1),
                (SELECT coalesce(sum(json_extract(json,'$.size')),0) FROM stored_entries)
            FROM stored_resources
            """);
        using var rows = cmd.ExecuteReader();
        rows.Read();
        return new
        {
            gitRuntime = GitTools.Runtime,
            installRoot = root, dataDirectory = store.DataDirectory, uploadDirectory = UploadRoot,
            destination = Path.Combine(root, "uploads"),
            availableBytes = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace,
            resources = rows.GetInt64(0), published = rows.IsDBNull(1) ? 0 : rows.GetInt64(1),
            declaredBytes = rows.GetInt64(2)
        };
    }

    internal sealed record TransferResult(string Directory, int Files, long Bytes, int Retained, string Backup);

    // Called under the managed update mutex. Take every stripe in order, without taking
    // the session lock. Downloads, uploads and recycle-bin purges use the same stripes.
    internal async Task<TransferResult> MigrateUploadsAsync(string root, string config, CancellationToken ct)
    {
        await siteChanges.WaitAsync(ct);
        try
        {
            await projectCreation.WaitAsync(ct);
            try { return await MigrateWithoutWebsitesAsync(root, config, ct); }
            finally { projectCreation.Release(); }
        }
        finally { siteChanges.Release(); }
    }

    private async Task<TransferResult> MigrateWithoutWebsitesAsync(string root, string config, CancellationToken ct)
    {
        var source = UploadRoot;
        var projects = StoredPaths.Resolve(source, "git");
        if (Directory.Exists(projects) && Directory.EnumerateFileSystemEntries(projects).Any())
            throw new IOException("当前目录含 Git 项目。请停服后连同仓库和 LFS 对象一起迁移完整上传目录。");
        var sites = StoredPaths.Resolve(source, "websites");
        if (SiteRows().Any(r => r.Release != null) || Directory.Exists(sites) && Directory.EnumerateFileSystemEntries(sites).Any())
            throw new IOException("当前目录含托管网站。请停服后连同网站数据一起迁移完整上传目录。");
        var target = Path.Combine(root, "uploads");
        if (!source.Equals(Path.Combine(store.DataDirectory, "uploads"), StringComparison.OrdinalIgnoreCase)
            || source.Equals(target, StringComparison.OrdinalIgnoreCase) || Path.Exists(target))
            throw new IOException("仅支持从默认上传目录迁入空闲的安装目录。请核对现有目录。");
        var before = File.ReadAllBytes(config);
        var settings = JsonNode.Parse(before)!.AsObject();
        if (settings.ContainsKey("upload-dir")) throw new IOException("已有自定义上传位置，请先核对配置。");
        settings["upload-dir"] = "./uploads";
        var acquired = 0;
        try
        {
            for (; acquired < storageLocks.Length; acquired++) await storageLocks[acquired].WaitAsync(ct);
            return await CopyUploadsAsync(source, target, config, before, settings, ct);
        }
        finally
        {
            while (acquired > 0) storageLocks[--acquired].Release();
        }
    }

    private async Task<TransferResult> CopyUploadsAsync(string source, string target, string config,
        byte[] before, JsonObject settings, CancellationToken ct)
    {
        var files = new List<(string Relative, string? Expected, long Size, DateTime Stamp)>();
        var folders = new HashSet<string>();
        using (var db = Open())
        using (var cmd = Command(db, "SELECT id,complete FROM stored_resources"))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                var id = rows.GetString(0);
                ValidId(id);
                var state = rows.GetInt32(1);
                if (state < 0) throw new IOException("请完成资源删除后再迁移。");
                var prefix = (state == 1 ? "ready/" : "pending/") + id;
                if (!Directory.Exists(StoredPaths.Resolve(source, prefix)))
                    throw new IOException($"找不到资源目录 {prefix}，已停止迁移。");
                folders.Add(prefix);
                foreach (var entry in Entries(id))
                {
                    var relative = prefix + "/" + entry.Path;
                    var original = StoredPaths.Resolve(source, relative);
                    if (entry.Directory)
                    {
                        if (!Directory.Exists(original)) throw new IOException($"缺少文件夹 {relative}");
                        folders.Add(relative);
                        continue;
                    }
                    var info = new FileInfo(original);
                    if (info.Length > entry.Size || state == 1 && info.Length != entry.Size)
                        throw new IOException($"文件大小不符 {relative}");
                    files.Add((relative, state == 1 ? entry.Sha256 : null, info.Length, info.LastWriteTimeUtc));
                }
            }
        }
        var total = files.Sum(x => x.Size);
        if (new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < total + 64L * 1024 * 1024)
            throw new IOException("安装盘空间不足，原文件和配置未改变。");

        // Never copy or delete unregistered files, including files left by an interrupted upload.
        var staging = target + ".migrating-" + Guid.NewGuid().ToString("N");
        var temp = config + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = config + ".before-storage-" + Guid.NewGuid().ToString("N") + ".bak";
        var promoted = false;
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var folder in folders) Directory.CreateDirectory(StoredPaths.Resolve(staging, folder));
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var from = StoredPaths.Resolve(source, file.Relative);
                var to = StoredPaths.Resolve(staging, file.Relative);
                await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
                await using var output = new FileStream(to, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072, true);
                await input.CopyToAsync(output, ct);
                output.Flush(true);
                input.Position = output.Position = 0;
                var expected = await SHA256.HashDataAsync(input, ct);
                var actual = await SHA256.HashDataAsync(output, ct);
                if (input.Length != file.Size || !expected.SequenceEqual(actual)
                    || file.Expected != null && !file.Expected.Equals(Convert.ToHexString(expected), StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"资源校验失败 {file.Relative}，原文件已保留。");
            }
            await File.WriteAllTextAsync(temp, settings.ToJsonString(), ct);
            if (!before.SequenceEqual(File.ReadAllBytes(config))) throw new IOException("迁移期间配置已变化。");
            Directory.Move(staging, target);
            promoted = true;
            File.Replace(temp, config, backup);
            migratedRoot = target;
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (promoted && File.Exists(config) && before.SequenceEqual(File.ReadAllBytes(config)))
                Directory.Move(target, staging);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }

        // The config and live hub now agree. A sharing violation only leaves an old copy.
        var retained = 0;
        foreach (var file in files)
        {
            try
            {
                var old = new FileInfo(StoredPaths.Resolve(source, file.Relative));
                if (old.Length == file.Size && old.LastWriteTimeUtc == file.Stamp) old.Delete();
                else retained++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { retained++; }
        }
        foreach (var folder in folders.OrderByDescending(p => p.Length))
        {
            try { Directory.Delete(StoredPaths.Resolve(source, folder), false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new(target, files.Count, total, retained, backup);
    }
}
