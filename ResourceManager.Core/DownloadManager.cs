using System.Net;
using System.Security.Cryptography;

namespace ResourceManager.Core;

public sealed class DownloadManager(NodeStore store, IResourceClient client, Func<DownloadJob, PeerInfo?>? resolvePeer = null)
{
    public DownloadJob CreateJob(PeerInfo peer, RemoteResource resource, string destinationDirectory, string? localName = null) =>
        store.CreateDownload(peer, resource, destinationDirectory, localName);

    public async Task<DownloadJob> RunAsync(string jobId, IProgress<DownloadJob>? progress = null, CancellationToken cancellationToken = default)
    {
        var job = store.GetDownload(jobId) ?? throw new ArgumentException("下载任务不存在。", nameof(jobId));
        if (job.Library != null && job.Status == "已完成") return job;
        try
        {
            var peer = resolvePeer?.Invoke(job) ?? store.GetPeer(job.PeerId) ?? throw new InvalidOperationException("发布者已从设备列表删除。");
            if (job.Library == null)
            {
                var resource = await client.GetResourceAsync(peer, job.ResourceId, cancellationToken).ConfigureAwait(false)
                    ?? throw new FileNotFoundException("发布者已撤销资源。");
                if (!resource.Available || resource.Kind != job.Kind) throw new IOException("资源已不可用或类型已变化。");
            }
            var entries = await client.GetFilesAsync(peer, job.ResourceId, cancellationToken).ConfigureAwait(false);
            if (job.Kind == ResourceKind.File && (entries.Count != 1 || entries[0].IsDirectory))
                throw new InvalidDataException("文件目录信息无效。");
            // A library version is immutable. Keep the reserved user path untouched until the whole tree is verified.
            var work = job.Library == null ? job : LibraryDownloadStage.Work(job);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry.Size < 0 || !targets.Add(TargetFor(work, entry))) throw new InvalidDataException("远端目录包含无效大小或重复路径。");
            }
            if (entries.Where(e => !e.IsDirectory).Any(e => targets.Contains(TargetFor(work, e) + ".rm-part") ||
                    targets.Contains(TargetFor(work, e) + ".rm-etag")))
                throw new InvalidDataException("远端文件名与下载临时文件冲突。");
            var total = entries.Where(e => !e.IsDirectory).Sum(e => e.Size);
            if (job.Library != null)
            {
                if (total != job.TotalBytes) throw new InvalidDataException("资源版本与文件清单大小不一致。");
                LibraryDownloadStage.Prepare(work);
            }
            job = job with { Status = "下载中", TotalBytes = total, Error = null };
            SaveAndReport(job, progress);
            if (job.Kind == ResourceKind.Folder) Directory.CreateDirectory(work.TargetPath);
            var saved = store.DownloadFiles(job.Id);
            var completed = 0L;
            var lastReport = Environment.TickCount64;
            var reportedBytes = false;
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = TargetFor(work, entry);
                if (entry.IsDirectory) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var baseCompleted = completed;
                await DownloadFileAsync(peer, job, entry, target, saved.GetValueOrDefault(entry.RelativePath), bytes =>
                {
                    job = job with { DownloadedBytes = Math.Min(total, baseCompleted + bytes) };
                    if (reportedBytes && Environment.TickCount64 - lastReport < 150) return;
                    reportedBytes = true;
                    lastReport = Environment.TickCount64;
                    SaveAndReport(job, progress);
                }, cancellationToken).ConfigureAwait(false);
                completed += entry.Size;
            }
            if (job.Library != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                job = job with { TargetPath = LibraryDownloadStage.Publish(store, job, work, targets, cancellationToken) };
            }
            job = job with { Status = "已完成", DownloadedBytes = total, Error = null };
            SaveAndReport(job, progress);
            return job;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            job = job with { Status = "已暂停", Error = null };
            SaveAndReport(job, progress);
            throw;
        }
        catch (Exception exception)
        {
            job = job with { Status = "已中断", Error = exception.Message };
            SaveAndReport(job, progress);
            throw;
        }
    }

    public void RemoveJob(string jobId, bool deleteLocalData)
    {
        var job = store.GetDownload(jobId);
        if (job is null) return;
        if (deleteLocalData && job.Library != null) LibraryDownloadStage.Discard(store, job);
        else if (deleteLocalData) DeleteLocalData(job);
        store.RemoveDownload(jobId);
    }

    private void DeleteLocalData(DownloadJob job)
    {
        // The destination is user-owned, including any finished files and subdirectories.
        foreach (var (relative, state) in store.DownloadFiles(job.Id))
        {
            if (state.PartialHash is null) continue;
            var target = TargetFor(job, new RemoteFile(relative, 0, default));
            var part = target + ".rm-part";
            if (!File.Exists(part) || IsLink(part)) continue;
            using (var stream = File.OpenRead(part))
                if (Convert.ToHexString(SHA256.HashData(stream)) != state.PartialHash) continue;
            File.Delete(part);
            DeleteMatchingTag(target + ".rm-etag", state.Tag);
        }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static void DeleteMatchingTag(string path, string? tag)
    {
        if (tag is not null && File.Exists(path) && !IsLink(path) && new FileInfo(path).Length <= 4096 &&
            File.ReadAllText(path) == tag) File.Delete(path);
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
    }

    private static string TargetFor(DownloadJob job, RemoteFile entry)
    {
        if (job.Kind == ResourceKind.File)
        {
            if (entry.RelativePath != "") throw new InvalidDataException("文件路径无效。");
            return job.TargetPath;
        }
        var relative = entry.RelativePath.Replace('\\', '/');
        if (!StoredPaths.Valid(relative)) throw new InvalidDataException("远端目录包含无效路径。");
        return StoredPaths.Resolve(job.TargetPath, relative);
    }

    private async Task DownloadFileAsync(PeerInfo peer, DownloadJob job, RemoteFile file, string target,
        NodeStore.DownloadFileState? saved, Action<long> report, CancellationToken cancellationToken)
    {
        var partial = target + ".rm-part";
        var tagPath = target + ".rm-etag";
        IOException Conflict(string path) => new($"本地文件已存在或已更改，已保留原文件。请移走冲突文件后继续下载：{path}");
        if (IsLink(target) || IsLink(partial) || IsLink(tagPath)) throw Conflict(target);
        var existing = File.Exists(target) ? await HashAsync(target, cancellationToken).ConfigureAwait(false) : null;
        var hasPart = File.Exists(partial);
        // Fresh LAN transfers hash bytes locally. Only resumed entries need a second read at the publisher.
        var metadata = client is PeerClient && existing is null && !hasPart ? null :
            await client.GetFileMetadataAsync(peer, job.ResourceId, file.RelativePath, cancellationToken).ConfigureAwait(false);
        if (job.Library != null && metadata == null) throw new InvalidDataException("缺少资源库校验信息。");
        if (metadata is not null && metadata.Size != file.Size) throw new IOException("文件已变化，请重新下载。");
        if (existing is not null && metadata is not null && existing.Equals(metadata.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            report(file.Size);
            return;
        }
        if (existing is not null && existing != saved?.Sha256 && metadata is not null) throw Conflict(target);

        var offset = hasPart ? new FileInfo(partial).Length : 0;
        var tag = saved?.Tag;
        if (hasPart)
        {
            if (saved?.PartialHash is { } expected)
            {
                if (await HashAsync(partial, cancellationToken).ConfigureAwait(false) != expected) throw Conflict(partial);
            }
            else
            {
                // Pre-1.2 breakpoints have a paired HTTP entity tag but no database record.
                if (!File.Exists(tagPath) || new FileInfo(tagPath).Length > 4096) throw Conflict(partial);
                tag = await File.ReadAllTextAsync(tagPath, cancellationToken).ConfigureAwait(false);
                if (!System.Net.Http.Headers.EntityTagHeaderValue.TryParse(tag, out _)) throw Conflict(partial);
            }
        }
        if (offset > file.Size || string.IsNullOrEmpty(tag) || metadata is not null && tag != metadata.Etag)
            offset = 0;

        async Task CommitAsync(string? receivedHash = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = receivedHash ?? await HashAsync(partial, cancellationToken).ConfigureAwait(false);
            if (metadata is not null && !hash.Equals(metadata.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                DeleteMatchingTag(tagPath, tag);
                throw new IOException("文件 SHA-256 校验失败，未保存损坏文件，可继续重传。");
            }
            if (existing is not null)
            {
                if (!File.Exists(target) || IsLink(target) ||
                    await HashAsync(target, cancellationToken).ConfigureAwait(false) != existing) throw Conflict(target);
                if (existing == hash)
                {
                    File.Delete(partial);
                    DeleteMatchingTag(tagPath, tag);
                    report(file.Size);
                    return;
                }
                if (existing != saved?.Sha256) throw Conflict(target);
                // Only replace a previous result of this job. Preserve a concurrent writer's version.
                var backup = target + "." + Guid.NewGuid().ToString("N") + ".bak";
                File.Replace(partial, target, backup);
                if (await HashAsync(backup, CancellationToken.None).ConfigureAwait(false) != existing)
                    throw new IOException($"保存时本地文件发生变化，原文件已保存在：{backup}");
                File.Delete(backup);
            }
            else File.Move(partial, target, overwrite: false);
            if (job.Kind == ResourceKind.Folder || job.Library != null) store.SaveDownloadFile(job.Id, file.RelativePath, new(hash));
            File.SetLastWriteTimeUtc(target, file.ModifiedUtc.UtcDateTime);
            DeleteMatchingTag(tagPath, tag);
            report(file.Size);
        }

        if (offset == file.Size && offset > 0 && metadata is not null)
        {
            await CommitAsync().ConfigureAwait(false);
            return;
        }
        if (offset == file.Size) offset = 0;
        using var first = await client.OpenFileAsync(peer, job.ResourceId, file.RelativePath, offset, tag, cancellationToken).ConfigureAwait(false);
        using var retry = first.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0
            ? await client.OpenFileAsync(peer, job.ResourceId, file.RelativePath, 0, null, cancellationToken).ConfigureAwait(false) : null;
        if (retry is not null) offset = 0;
        var response = retry ?? first;
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent &&
            (response.Content.Headers.ContentRange?.From != offset || response.Content.Headers.ContentRange?.Length != file.Size ||
             response.Content.Headers.ContentRange?.To != file.Size - 1))
            throw new InvalidDataException("远端返回的续传范围无效。");
        var append = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append) offset = 0;
        var responseTag = response.Headers.ETag?.ToString();
        if (append && responseTag != tag) throw new InvalidDataException("续传期间远端文件版本已变化。");
        if (response.Content.Headers.ContentLength is long length && length != file.Size - offset)
            throw new IOException("下载响应大小与远端目录不一致。");
        StorageLocation.EnsureSpace(Path.GetDirectoryName(target)!, Math.Max(0, file.Size - offset));
        var started = false;
        // Keep the digest of the bytes written so pausing a large transfer doesn't reread the whole file.
        using var digest = !append ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, append ? FileMode.Append : hasPart ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 64, true))
            {
                started = true;
                DeleteMatchingTag(tagPath, tag);
                tag = responseTag;
                var buffer = new byte[1024 * 64];
                var copied = offset;
                var lastReport = DateTime.UtcNow;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (count > file.Size - copied) throw new IOException("下载内容超过远端声明的大小。");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    digest?.AppendData(buffer, 0, count);
                    copied += count;
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 250)
                    { report(copied); lastReport = DateTime.UtcNow; }
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (copied != file.Size) throw new IOException("下载大小与远端目录不一致，可重试。");
            }
            await CommitAsync(metadata is null && digest is not null
                ? Convert.ToHexString(digest.GetCurrentHash()) : null).ConfigureAwait(false);
        }
        catch
        {
            if (started && File.Exists(partial) && !IsLink(partial))
            {
                if (job.Library != null) report(new FileInfo(partial).Length);
                var partialHash = digest is null ? await HashAsync(partial, CancellationToken.None).ConfigureAwait(false)
                    : Convert.ToHexString(digest.GetCurrentHash());
                store.SaveDownloadFile(job.Id, file.RelativePath, new(saved?.Sha256, partialHash, tag));
            }
            throw;
        }
    }

    private void SaveAndReport(DownloadJob job, IProgress<DownloadJob>? progress)
    {
        store.SaveDownload(job);
        progress?.Report(job);
    }
}
