namespace ResourceManager.Core;

public sealed partial class NodeStore
{
    internal sealed record DownloadFileState(string? Sha256, string? PartialHash = null, string? Tag = null);

    internal Dictionary<string, DownloadFileState> DownloadFiles(string job)
    {
        lock (gate)
        {
            using var db = Open();
            using var cmd = Cmd(db, "SELECT relative,sha256,partial_hash,tag FROM download_files WHERE job=$job", "$job", job);
            using var reader = cmd.ExecuteReader();
            var files = new Dictionary<string, DownloadFileState>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                files[reader.GetString(0)] = new(reader[1] as string, reader[2] as string, reader[3] as string);
            return files;
        }
    }

    internal void SaveDownloadFile(string job, string relative, DownloadFileState file)
    {
        lock (gate)
        {
            using var db = Open();
            using var cmd = Cmd(db, """
                INSERT OR REPLACE INTO download_files(job,relative,sha256,partial_hash,tag)
                VALUES($job,$relative,$hash,$partial,$tag)
                """, "$job", job, "$relative", relative, "$hash", file.Sha256, "$partial", file.PartialHash, "$tag", file.Tag);
            cmd.ExecuteNonQuery();
        }
    }

    internal DownloadJob CreateDownload(PeerInfo peer, RemoteResource resource, string destinationDirectory, string? localName = null)
    {
        if (!resource.Available) throw new InvalidOperationException("资源当前不可下载。");
        var name = resource.Name;
        if (!StoredPaths.Valid(name) || name.Contains('/') || resource.Size < 0 || !Enum.IsDefined(resource.Kind))
            throw new InvalidDataException("资源名称、类型或大小无效。");
        var targetName = localName ?? name;
        if (!StoredPaths.Valid(targetName) || targetName.Contains('/') || targetName.Contains('\\'))
            throw new InvalidDataException("保存文件名无效。");
        destinationDirectory = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);
        lock (gate)
        {
            // Persist the reservation before any network request starts. All download
            // managers sharing this store must include queued/paused jobs and sidecars.
            var target = FreeDownloadPaths(destinationDirectory, targetName, resource.Kind).First();
            var job = new DownloadJob(Guid.NewGuid().ToString("N"), peer.DeviceId, resource.Id, name,
                resource.Kind, target, "等待下载", 0, resource.Size, null);
            SaveDownload(job);
            return job;
        }
    }

    // Called under gate so library downloads also respect paused and queued ordinary transfers.
    private IEnumerable<string> FreeDownloadPaths(string directory, string name, ResourceKind kind)
    {
        var reserved = GetDownloads().SelectMany(j => new[] { j.TargetPath, j.TargetPath + ".rm-part", j.TargetPath + ".rm-etag" })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stem = kind == ResourceKind.File ? Path.GetFileNameWithoutExtension(name) : name;
        var extension = kind == ResourceKind.File ? Path.GetExtension(name) : "";
        for (var index = 1; ; index++)
        {
            var leaf = index == 1 ? name : $"{stem} ({index}){extension}";
            if (leaf.Length > 255) throw new PathTooLongException("同名资源的文件名过长，请选择其他保存位置。");
            var path = Path.Combine(directory, leaf);
            if (!new[] { path, path + ".rm-part", path + ".rm-etag" }
                .Any(p => reserved.Contains(p) || File.Exists(p) || Directory.Exists(p))) yield return path;
        }
    }

    internal string CommitLibraryDownload(string verified, string directory, ResourceKind kind)
    {
        lock (gate)
        {
            foreach (var path in FreeDownloadPaths(directory, Path.GetFileName(verified), kind))
            {
                try
                {
                    if (kind == ResourceKind.Folder) Directory.Move(verified, path);
                    else File.Move(verified, path, overwrite: false);
                    return path;
                }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { /* another writer won */ }
            }
            throw new IOException("无法为资源选择空闲的保存位置。");
        }
    }
}
