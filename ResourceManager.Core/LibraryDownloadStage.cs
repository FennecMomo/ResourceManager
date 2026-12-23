using System.Security.Cryptography;

namespace ResourceManager.Core;

// Library folders become visible in one move. A paused job keeps its verified entries and partial file on the destination volume.
internal static class LibraryDownloadStage
{
    public static DownloadJob Work(DownloadJob job)
    {
        if (!Guid.TryParseExact(job.Id, "N", out _) || !StoredPaths.Valid(job.ResourceName) || job.ResourceName.Contains('/'))
            throw new InvalidDataException("资源库任务信息无效。");
        var root = StoredPaths.Resolve(Path.GetDirectoryName(job.TargetPath)!, ".rm-library-" + job.Id);
        return job with { TargetPath = StoredPaths.Resolve(root, job.ResourceName) };
    }

    public static void Prepare(DownloadJob work)
    {
        var root = Directory.CreateDirectory(Path.GetDirectoryName(work.TargetPath)!);
        if (OperatingSystem.IsWindows()) root.Attributes |= FileAttributes.Hidden;
    }

    public static string Publish(NodeStore store, DownloadJob job, DownloadJob work, HashSet<string> targets, CancellationToken token)
    {
        var root = Path.GetDirectoryName(work.TargetPath)!;
        if (work.Kind == ResourceKind.Folder)
        {
            // Do not silently include a stale sidecar, a link or an unrelated file in the published tree.
            var expected = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
                for (var parent = Path.GetDirectoryName(target); parent != null && parent != work.TargetPath; parent = Path.GetDirectoryName(parent))
                    if (!expected.Add(parent)) break;
            CheckDirectory(work.TargetPath);
            if (expected.Count != 0) throw new IOException("资源库临时目录中有文件缺失，请重试。");

            void CheckDirectory(string directory)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(entry);
                    if (!expected.Remove(entry) || attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("资源库临时目录中存在额外文件，已保留，请检查后继续。");
                    if (attributes.HasFlag(FileAttributes.Directory)) CheckDirectory(entry);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        var result = store.CommitLibraryDownload(work.TargetPath, Path.GetDirectoryName(job.TargetPath)!, job.Kind, job);
        TryRemoveEmpty(root);
        return result;
    }

    public static void Discard(NodeStore store, DownloadJob job)
    {
        var work = Work(job);
        var root = Path.GetDirectoryName(work.TargetPath)!;
        if (!Directory.Exists(root)) return;
        // Remove only material corresponding to a recorded digest. Leave any outside edits intact.
        foreach (var (relative, state) in store.DownloadFiles(job.Id))
        {
            var path = job.Kind == ResourceKind.Folder ? StoredPaths.Resolve(work.TargetPath, relative) : work.TargetPath;
            RemoveMatching(path, state.Sha256);
            RemoveMatching(path + ".rm-part", state.PartialHash);
        }
        RemoveEmptyTree(root);
    }

    private static void RemoveMatching(string path, string? digest)
    {
        if (digest == null || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
        using (var stream = File.OpenRead(path))
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(digest, StringComparison.OrdinalIgnoreCase)) return;
        File.Delete(path);
    }

    private static void RemoveEmptyTree(string path)
    {
        foreach (var child in Directory.EnumerateDirectories(path))
            if (!File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) RemoveEmptyTree(child);
        TryRemoveEmpty(path);
    }

    private static void TryRemoveEmpty(string path)
    {
        try { Directory.Delete(path, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Keep foreign contents. */ }
    }
}
