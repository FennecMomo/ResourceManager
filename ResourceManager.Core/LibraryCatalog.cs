namespace ResourceManager.Core;

public sealed record LibraryFolder(string Id, string ParentId, string Name, string Owner, string[]? ProjectMembers = null);
public sealed record LibraryFolderEdit(string Name, string ParentId = "");
public sealed record LibraryReference(string FolderId, string ItemId, string Creator);
public sealed record LibraryCatalog(LibraryItem[] Items, LibraryFolder[] Folders, LibraryReference[] References, bool Collaboration = false)
{
    public const string Feature = "library-folders-v1";
    public const int MaxDepth = 12;
    public const string GlobalName = "全局资源";

    public static string[] NormalizeTags(IEnumerable<string> values)
    {
        var tags = values.SelectMany(v => (v ?? "").Split([' ', '\t', '\r', '\n', ',', '，', '、', ';', '；'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(t => t.TrimStart('#', '＃')).Where(t => t.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (tags.Length > 24 || tags.Any(t => t.Length > 32 || t.Any(char.IsControl)))
            throw new ArgumentException("每个资源最多 24 个标签，每个标签最多 32 个字符。");
        return tags;
    }

    public static string NormalizeFolderName(string name)
    {
        var value = name?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 64 || value is "." or ".." or GlobalName or "全部资源" or "我的资源" ||
            value.IndexOfAny(['/', '\\']) >= 0 || value.Any(char.IsControl))
            throw new ArgumentException("请填写有效的项目或目录名，最多 64 个字符，不能包含斜杠或使用系统目录名。");
        return value;
    }
}

// Both the desktop gallery and MCP resolve membership from the same snapshot. null = all, "" = global.
public sealed class LibraryIndex
{
    public LibraryCatalog Catalog { get; }
    public IReadOnlyDictionary<string, LibraryFolder> Folders { get; }
    private readonly Dictionary<string, string> paths = new() { [""] = LibraryCatalog.GlobalName };
    private readonly ILookup<string, LibraryReference> references;
    public LibraryIndex(LibraryCatalog catalog)
    {
        Catalog = catalog;
        Folders = catalog.Folders.ToDictionary(f => f.Id);
        references = catalog.References.ToLookup(r => r.ItemId);
        foreach (var folder in catalog.Folders)
        {
            var parts = new Stack<string>();
            var id = folder.Id;
            while (id != "")
            {
                if (parts.Count >= LibraryCatalog.MaxDepth || !Folders.TryGetValue(id, out var current))
                    throw new InvalidDataException("资源库目录层级无效。");
                parts.Push(current.Name);
                id = current.ParentId;
            }
            paths[folder.Id] = string.Join("/", parts);
        }
    }

    public string PathOf(string id) => paths.GetValueOrDefault(id, "未知目录");
    public IEnumerable<LibraryReference> References(string itemId) => references[itemId];
    public string? ResolveScope(string? value)
    {
        var path = value?.Trim().Trim('/');
        if (string.IsNullOrEmpty(path)) return null;
        if (Folders.ContainsKey(path)) return path;
        return paths.FirstOrDefault(p => p.Value.Equals(path, StringComparison.OrdinalIgnoreCase)).Key
            ?? throw new ArgumentException("找不到指定的资源库项目或子目录。");
    }

    public bool CanManage(string folderId, string device)
    {
        while (Folders.TryGetValue(folderId, out var folder))
        {
            if (folder.Owner == device) return true;
            folderId = folder.ParentId;
        }
        return false;
    }

    public LibraryFolder? Project(string folderId)
    {
        while (Folders.TryGetValue(folderId, out var folder))
        {
            if (folder.ParentId.Length == 0) return folder;
            folderId = folder.ParentId;
        }
        return null;
    }

    // Only original placement matters. A project reference never changes the source's rights.
    public bool CanWork(string folderId, string device) => Catalog.Collaboration && Project(folderId) is { } project &&
        (project.Owner == device || project.ProjectMembers?.Contains(device) == true);
    public bool CanAdd(string folderId, string device) => folderId.Length == 0 ||
        Project(folderId) is { } project && (project.ProjectMembers == null || CanWork(folderId, device));
    public bool CanEdit(LibraryItem item, string device) => item.VisibleTo(device) && (item.CanEdit(device) || CanWork(item.FolderId, device));
    public bool CanTrash(LibraryItem item, string device) => item.VisibleTo(device) &&
        (item.Owner == device || CanWork(item.FolderId, device)) && !References(item.Id).Any();

    public bool Includes(string? scope, string folderId)
    {
        if (scope == null || folderId == scope) return true;
        if (scope == "" || !paths.TryGetValue(scope, out var path)) return false;
        var candidate = PathOf(folderId);
        return candidate.Length > path.Length && candidate[path.Length] == '/' && candidate.StartsWith(path, StringComparison.Ordinal);
    }

    public bool Matches(LibraryItem item, string? scope, string query, string? tag, string? category = null,
        Func<string, bool>? alternate = null)
    {
        if (!string.IsNullOrEmpty(category) && !item.Category.Equals(category, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(tag) && !(item.Tags ?? []).Contains(tag.Trim().TrimStart('#', '＃'), StringComparer.OrdinalIgnoreCase))
            return false;
        if (!Includes(scope, item.FolderId))
        {
            var included = false;
            foreach (var link in References(item.Id))
                if (Includes(scope, link.FolderId)) { included = true; break; }
            if (!included) return false;
        }
        if (item.Matches(query)) return true;
        var text = query.AsSpan().Trim();
        if (PathOf(item.FolderId).AsSpan().Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var link in References(item.Id))
            if (PathOf(link.FolderId).AsSpan().Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (alternate == null) return false;
        if (alternate(item.Name) || alternate(item.Category) || alternate(PathOf(item.FolderId))) return true;
        foreach (var name in item.Tags ?? []) if (alternate(name)) return true;
        foreach (var link in References(item.Id)) if (alternate(PathOf(link.FolderId))) return true;
        if (alternate(item.Description)) return true;
        foreach (var version in item.Versions)
            if (alternate(version.FileName) || alternate(version.Note)) return true;
        return false;
    }
}

public sealed partial class WorkspaceClient
{
    public Task<LibraryCatalog> LibraryCatalogAsync(ServerBinding b, WorkspaceSession s, CancellationToken t) =>
        SendJsonAsync<LibraryCatalog>(b, s, HttpMethod.Get, "library/catalog", null, t);
    public Task<LibraryFolder> CreateLibraryFolderAsync(ServerBinding b, WorkspaceSession s, LibraryFolderEdit edit, CancellationToken t) =>
        SendJsonAsync<LibraryFolder>(b, s, HttpMethod.Post, "library/folders", edit, t);
    public Task<LibraryFolder> RenameLibraryFolderAsync(ServerBinding b, WorkspaceSession s, string folder, string name, CancellationToken t) =>
        SendJsonAsync<LibraryFolder>(b, s, HttpMethod.Patch, $"library/folders/{Uri.EscapeDataString(folder)}", new LibraryFolderEdit(name), t);
    public Task<bool> DeleteLibraryFolderAsync(ServerBinding b, WorkspaceSession s, string folder, CancellationToken t) =>
        SendJsonAsync<bool>(b, s, HttpMethod.Delete, $"library/folders/{Uri.EscapeDataString(folder)}", null, t);
    public Task<bool> SetLibraryReferenceAsync(ServerBinding b, WorkspaceSession s, string folder, string item, bool add, CancellationToken t) =>
        SendJsonAsync<bool>(b, s, add ? HttpMethod.Put : HttpMethod.Delete,
            $"library/folders/{Uri.EscapeDataString(folder)}/references/{Uri.EscapeDataString(item)}", null, t);
}
