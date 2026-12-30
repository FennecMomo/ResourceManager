namespace ResourceManager.Core;

public static class LibrarySkill
{
    public const string Category = "Skill";
    public const string Feature = "library-skills-v1";
    public const string EntryPoint = "SKILL.md";
    public const string InvalidSource = "请选择独立 Skill 文件夹（根目录包含非空的 SKILL.md）或单独的 SKILL.md 文件。";

    public static bool IsEntryPoint(string path, long size) =>
        size > 0 && path.Equals(EntryPoint, StringComparison.OrdinalIgnoreCase);

    public static bool IsSource(string path)
    {
        var file = new FileInfo(Directory.Exists(path) ? Path.Combine(path, EntryPoint) : path);
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsEntryPoint(file.Name, file.Length);
    }
}

public sealed record LibraryVersion(int Number, string Storage, string FileName, ResourceKind Kind, long Bytes,
    string Author, DateTimeOffset Created, string Note)
{
    public string Label => $"v{Number}    ·    {Created.LocalDateTime:yyyy-MM-dd HH:mm}";
}
public sealed record LibraryItem(string Id, string Name, string Category, string Owner, string[] Editors, LibraryVersion[] Versions,
    string Description = "", int Revision = 0, bool HasCover = false, Dictionary<string, LibraryContact>? Contacts = null,
    string[]? Tags = null, string FolderId = "", long? Downloads = null, bool Hidden = false, bool AdminHidden = false)
{
    public bool VisibleTo(string device) => Owner == device || !(Hidden || AdminHidden);
    public const string Software = "软件";
    public const string Plugin = "插件";
    public const string SoftwareCategoriesFeature = "library-software-categories-v1";
    public static readonly string[] Categories = ["模型", "音频", "图像", "代码模块", Software, Plugin, LibrarySkill.Category, "其他"];
    public static bool IsSoftwareCategory(string? value) => value is Software or Plugin;
    public string Label => $"{Name}   ·   v{Versions.Length}";
    public bool CanEdit(string device) => Owner == device || Editors.Contains(device);
    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var text = query.AsSpan().Trim();
        const StringComparison mode = StringComparison.OrdinalIgnoreCase;
        if (Name.AsSpan().Contains(text, mode) || Category.AsSpan().Contains(text, mode) ||
            Id.AsSpan().Contains(text, mode) || Description.AsSpan().Contains(text, mode)) return true;
        var tagText = text.TrimStart('#');
        foreach (var tag in Tags ?? [])
            if (tag.AsSpan().Contains(tagText, mode)) return true;
        foreach (var version in Versions)
            if (version.FileName.AsSpan().Contains(text, mode) || version.Note.AsSpan().Contains(text, mode)) return true;
        return false;
    }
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
        if ((details?.Category ?? previous?.Category ?? category) == LibrarySkill.Category && !LibrarySkill.IsSource(path))
            throw new ArgumentException(LibrarySkill.InvalidSource);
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

    public async Task<DownloadJob> RunLibraryDownloadAsync(ServerBinding binding, Func<WorkspaceSession?> session,
        string jobId, IProgress<DownloadJob>? progress, CancellationToken token)
    {
        var job = store.GetDownload(jobId) ?? throw new ArgumentException("下载任务不存在。");
        if (job.Library == null || binding.ServerId != job.Library.ServerIdentity)
            throw new InvalidOperationException("资源库任务与服务器身份不匹配。");
        using var source = new WorkspaceResourceClient(store, this, binding, session, job.PeerId, serverStored: true);
        var manager = new DownloadManager(store, source, _ => new PeerInfo(job.PeerId, "", 0, binding.Name, null, null));
        var completed = await manager.RunAsync(job.Id, progress, token).ConfigureAwait(false);
        if (completed.Status == "已完成" && job.Library.CountDownloads && session() is { } active)
        {
            // Count the installed result, not a file, a range request or a resume.
            // A failed acknowledgement must never undo a verified local download.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await ReportLibraryDownloadAsync(binding, active, job.Library.ItemId,
                    new(job.Id, job.ResourceId), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or HttpRequestException or WorkspaceException or
                OperationCanceledException or System.Text.Json.JsonException)
            { System.Diagnostics.Trace.WriteLine($"资源下载计数未同步 {e.Message}"); }
        }
        return completed;
    }

    // One-shot callers share validation and collision handling, but do not own a persistent desktop queue.
    public async Task<string> FetchLibraryAsync(ServerBinding b, Func<WorkspaceSession?> session, LibraryVersion version,
        string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = await LibraryAsync(b, session() ?? throw new IOException("请先连接服务器。"), ct).ConfigureAwait(false);
        var item = items.SingleOrDefault(i => i.Versions.Contains(version)) ?? throw new InvalidDataException("资源版本无效。");
        var job = store.CreateLibraryDownload(b, item, version, destination);
        try
        {
            return (await RunLibraryDownloadAsync(b, session, job.Id, null, ct).ConfigureAwait(false)).TargetPath;
        }
        finally
        {
            try { LibraryDownloadStage.Discard(store, job); }
            finally { store.RemoveDownload(job.Id); }
        }
    }
}
