using System.Security.Cryptography;

namespace ResourceManager.Core;

public sealed record LibraryVersion(int Number, string Storage, string FileName, ResourceKind Kind, long Bytes,
    string Author, DateTimeOffset Created, string Note)
{
    public string Label => $"v{Number}    ·    {Created.LocalDateTime:yyyy-MM-dd HH:mm}";
}
public sealed record LibraryItem(string Id, string Name, string Category, string Owner, string[] Editors, LibraryVersion[] Versions,
    string Description = "", int Revision = 0, bool HasCover = false, Dictionary<string, LibraryContact>? Contacts = null,
    string[]? Tags = null, string FolderId = "")
{
    public static readonly string[] Categories = ["模型", "音频", "图像", "代码模块", "其他"];
    public string Label => $"{Name}   ·   v{Versions.Length}";
    public bool CanEdit(string device) => Owner == device || Editors.Contains(device);
    public bool Matches(string query) => string.IsNullOrWhiteSpace(query) ||
        (Tags ?? []).Any(tag => tag.Contains(query.Trim().TrimStart('#'), StringComparison.OrdinalIgnoreCase)) ||
        new[] { Name, Category, Id, Description }.Concat(Versions.SelectMany(v => new[] { v.FileName, v.Note }))
            .Any(value => value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
}
public sealed record LibraryCommit(string Id, int BaseVersion, string Storage, string Name, string Category, string Note,
    LibraryEdit? Details = null);
public sealed record LibraryContact(string Name, string Ip);
public sealed record LibraryGrant(string Device, bool Allow, LibraryContact? LanPeer = null);
// Omitted fields preserve existing organization for clients predating library-folders-v1.
public sealed record LibraryEdit(string Name, string Category, string Description, int Revision, byte[]? Cover = null,
    string[]? Tags = null, string? FolderId = null);
public sealed record LibraryCover(byte[]? Bytes);

public sealed partial class WorkspaceClient
{
    public Task<LibraryItem[]> LibraryAsync(ServerBinding b, WorkspaceSession s, CancellationToken t) =>
        SendJsonAsync<LibraryItem[]>(b, s, HttpMethod.Get, "library", null, t);
    public Task<LibraryItem> CommitLibraryAsync(ServerBinding b, WorkspaceSession s, LibraryCommit commit, CancellationToken t) =>
        SendJsonAsync<LibraryItem>(b, s, HttpMethod.Post, "library", commit, t);
    public Task<LibraryItem> EditLibraryAsync(ServerBinding b, WorkspaceSession s, string id, LibraryEdit edit, CancellationToken t) =>
        SendJsonAsync<LibraryItem>(b, s, HttpMethod.Patch, $"library/{Uri.EscapeDataString(id)}", edit, t);
    public Task<LibraryCover> LibraryCoverAsync(ServerBinding b, WorkspaceSession s, string id, CancellationToken t) =>
        SendJsonAsync<LibraryCover>(b, s, HttpMethod.Get, $"library/{Uri.EscapeDataString(id)}/cover", null, t);
    public Task<LibraryItem> SetEditorAsync(ServerBinding b, WorkspaceSession s, string id, LibraryGrant grant, CancellationToken t) =>
        SendJsonAsync<LibraryItem>(b, s, HttpMethod.Patch, $"library/{Uri.EscapeDataString(id)}/editors", grant, t);

    public async Task<LibraryItem> PublishLibraryAsync(ServerBinding binding, Func<WorkspaceSession?> session, LibraryItem? previous,
        string name, string category, string note, string path, IProgress<UploadJob>? progress, CancellationToken ct, LibraryEdit? details = null)
    {
        WorkspaceSession Active() => session() ?? throw new IOException("请先连接服务器。");
        // Probe before sending bytes to older servers.
        await LibraryAsync(binding, Active(), ct).ConfigureAwait(false);
        var manager = new WorkspaceUploadManager(store, this);
        var job = manager.Create(binding, path, GroupAccess.Private, []);
        try
        {
            await manager.RunAsync(job.Id, binding, session, progress, ct).ConfigureAwait(false);
            var result = await CommitLibraryAsync(binding, Active(), new(previous?.Id ?? "", previous?.Versions.Length ?? 0,
                job.Id, name, category, note, details), ct).ConfigureAwait(false);
            store.RemoveUpload(job.Id);
            return result;
        }
        catch
        {
            // The server refuses deletion if a commit succeeded but its response was lost.
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                if (await DeleteStoredAsync(binding, Active(), job.Id, timeout.Token).ConfigureAwait(false)) store.RemoveUpload(job.Id);
            }
            catch { /* Keep the private upload in the existing task list for recovery. */ }
            throw;
        }
    }

    public async Task<string> FetchLibraryAsync(ServerBinding b, Func<WorkspaceSession?> session, LibraryVersion version,
        string destination, CancellationToken ct)
    {
        using var source = new WorkspaceResourceClient(store, this, b, session, version.Author, serverStored: true);
        var peer = new PeerInfo(version.Author, "", 0, "", null, null);
        var tree = await source.GetFilesAsync(peer, version.Storage, ct).ConfigureAwait(false);
        var folder = version.Kind == ResourceKind.Folder;
        if (!StoredPaths.Valid(version.FileName) || version.FileName.Contains('/') ||
            !folder && (tree.Count != 1 || tree[0].RelativePath != "" || tree[0].IsDirectory) ||
            tree.Sum(e => e.Size) != version.Bytes) throw new InvalidDataException("资源清单无效。");
        // Stage on the destination volume. Only expose the verified file or folder, never a version wrapper.
        destination = Path.GetFullPath(destination);
        var root = Path.Combine(destination, ".rm-library-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var committed = false;
        try
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(root, File.GetAttributes(root) | FileAttributes.Hidden);
            var target = StoredPaths.Resolve(root, version.FileName);
            if (folder) Directory.CreateDirectory(target);
            foreach (var entry in tree)
            {
                ct.ThrowIfCancellationRequested();
                var path = folder ? StoredPaths.Resolve(target, entry.RelativePath) : target;
                if (entry.IsDirectory) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var meta = await source.GetFileMetadataAsync(peer, version.Storage, entry.RelativePath, ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("缺少文件校验信息。");
                using var response = await source.OpenFileAsync(peer, version.Storage, entry.RelativePath, 0, meta.Etag, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
                await response.Content.CopyToAsync(output, ct).ConfigureAwait(false);
                output.Position = 0;
                var digest = Convert.ToHexString(await SHA256.HashDataAsync(output, ct).ConfigureAwait(false));
                if (output.Length != entry.Size || !digest.Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("文件校验失败。");
            }
            ct.ThrowIfCancellationRequested();
            var saved = store.CommitLibraryDownload(target, destination, version.Kind);
            committed = true;
            return saved;
        }
        finally
        {
            // After the move the staging directory must be empty. Never descend into the final path.
            Directory.Delete(root, recursive: !committed);
        }
    }
}
