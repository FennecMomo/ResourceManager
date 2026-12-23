namespace ResourceManager.Core;

public sealed record LibraryDelete(int Revision, int BaseVersion)
{
    public static LibraryDelete For(LibraryItem item) => new(item.Revision, item.Versions.Length);
}

public sealed record LibraryTrashEntry(LibraryItem Item, DateTimeOffset DeletedUtc, bool Purging)
{
    public const string Feature = "library-trash-v1";
}

public sealed partial class WorkspaceClient
{
    public Task<LibraryTrashEntry[]> LibraryTrashAsync(ServerBinding b, WorkspaceSession s, CancellationToken t) =>
        SendJsonAsync<LibraryTrashEntry[]>(b, s, HttpMethod.Get, "library/trash", null, t);
    public Task<LibraryTrashEntry> DeleteLibraryAsync(ServerBinding b, WorkspaceSession s, string id, LibraryDelete basis, CancellationToken t) =>
        SendJsonAsync<LibraryTrashEntry>(b, s, HttpMethod.Post, $"library/{Uri.EscapeDataString(id)}/trash", basis, t);
    public Task<LibraryItem> RestoreLibraryAsync(ServerBinding b, WorkspaceSession s, string id, LibraryDelete basis, CancellationToken t) =>
        SendJsonAsync<LibraryItem>(b, s, HttpMethod.Post, $"library/{Uri.EscapeDataString(id)}/restore", basis, t);
    public Task<bool> PurgeLibraryAsync(ServerBinding b, WorkspaceSession s, string id, LibraryDelete basis, CancellationToken t) =>
        SendJsonAsync<bool>(b, s, HttpMethod.Post, $"library/{Uri.EscapeDataString(id)}/purge", basis, t);
}
