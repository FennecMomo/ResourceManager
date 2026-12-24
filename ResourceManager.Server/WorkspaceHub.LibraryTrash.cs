using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private readonly HashSet<string> purgingLibrary = [];

    private static LibraryTrashEntry[] TrashEntries(SqliteConnection db, string device, string? id = null)
    {
        using var cmd = Command(db, """
            SELECT json,deleted,purging FROM library_trash
            WHERE owner=$owner AND ($id='' OR id=$id) ORDER BY deleted DESC
            """, "$owner", device, "$id", id ?? "");
        using var reader = cmd.ExecuteReader();
        List<LibraryTrashEntry> items = [];
        while (reader.Read()) items.Add(new(ParseLibraryItem(reader.GetString(0)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)), reader.GetBoolean(2)));
        return items.ToArray();
    }

    public LibraryTrashEntry[] Trash(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            return TrashEntries(db, device);
        }
    }

    private static void CheckLibraryOwner(LibraryItem item, string device, LibraryDelete basis)
    {
        if (item.Owner != device) throw new WorkspaceException("只有发布者可以删除或恢复原资源。", HttpStatusCode.Forbidden);
        if (basis.Revision != item.Revision || basis.BaseVersion != item.Versions.Length)
            throw new WorkspaceException("资源资料或版本已更改，请刷新后重新核对。", HttpStatusCode.Conflict);
    }

    private static LibraryTrashEntry RequireTrash(SqliteConnection db, string device, string id, LibraryDelete basis)
    {
        var entry = TrashEntries(db, device, id).SingleOrDefault() ??
            throw new WorkspaceException("本人的回收站中没有此资源。", HttpStatusCode.NotFound);
        CheckLibraryOwner(entry.Item, device, basis);
        return entry;
    }

    private static void ExecuteTrashCommand(SqliteTransaction tx, string sql, params object[] args)
    {
        using var cmd = Command(tx.Connection!, sql, args);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    public LibraryTrashEntry MoveToTrash(string token, string device, string id, LibraryDelete basis)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = VisibleLibraryItem(id, device);
            using var db = Open();
            if (item.Owner != device && !FolderIndex(db).CanWork(item.FolderId, device))
                throw new WorkspaceException("只有发布者或有项目权限的成员可以删除原件。", HttpStatusCode.Forbidden);
            CheckLibraryOwner(item, item.Owner, basis);
            using var links = Command(db, "SELECT 1 FROM library_references WHERE item=$id LIMIT 1", "$id", id);
            if (links.ExecuteScalar() != null)
                throw new WorkspaceException("仍有项目引用此资源，请先核对各项目并移除引用。", HttpStatusCode.Conflict);
            item = item with { Revision = checked(item.Revision + 1) };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var tx = db.BeginTransaction();
            ExecuteTrashCommand(tx, "INSERT INTO library_trash(id,owner,json,deleted) VALUES($id,$owner,$json,$time)",
                "$id", id, "$owner", item.Owner, "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json), "$time", now);
            ExecuteTrashCommand(tx, "DELETE FROM library WHERE id=$id", "$id", id);
            tx.Commit();
            Audit("library.trash", device, id, "OK");
            SignalLibraryAccess();
            return new(item, DateTimeOffset.FromUnixTimeMilliseconds(now), false);
        }
    }

    public LibraryItem RestoreTrash(string token, string device, string id, LibraryDelete basis)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var deleted = RequireTrash(db, device, id, basis);
            if (deleted.Purging) throw new WorkspaceException("此资源已开始彻底删除，只能继续清理。", HttpStatusCode.Conflict);
            var item = deleted.Item;
            using var folder = Command(db, "SELECT 1 FROM library_folders WHERE id=$id", "$id", item.FolderId);
            item = item with { Revision = checked(item.Revision + 1), FolderId = folder.ExecuteScalar() == null ? "" : item.FolderId };
            using var tx = db.BeginTransaction();
            ExecuteTrashCommand(tx, "INSERT INTO library(id,json) VALUES($id,$json)",
                "$id", id, "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json));
            ExecuteTrashCommand(tx, "DELETE FROM library_trash WHERE id=$id", "$id", id);
            tx.Commit();
            Audit("library.restore", device, id, "OK");
            SignalLibraryAccess();
            return item;
        }
    }

    public Task<bool> PurgeTrash(string token, string device, string id, LibraryDelete basis, CancellationToken ct)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            return PurgeLibraryVersions(device, device, id, basis, ct);
        }
    }

    private async Task<bool> PurgeLibraryVersions(string owner, string actor, string id, LibraryDelete basis, CancellationToken ct)
    {
        LibraryItem item;
        lock (gate)
        {
            using var db = Open();
            item = RequireTrash(db, owner, id, basis).Item;
            if (purgingLibrary.Contains(id)) throw new WorkspaceException("此资源正在清理。", HttpStatusCode.Conflict);
            using var check = Command(db, "SELECT storage FROM library_versions WHERE item=$id", "$id", id);
            HashSet<string> pins = [];
            using (var reader = check.ExecuteReader()) while (reader.Read()) pins.Add(reader.GetString(0));
            if (pins.Count != item.Versions.Length || !pins.SetEquals(item.Versions.Select(v => v.Storage)))
                throw new WorkspaceException("版本索引不一致，未删除文件。", HttpStatusCode.Conflict);
            foreach (var version in item.Versions) ValidId(version.Storage);
            using var mark = Command(db, "UPDATE library_trash SET purging=1 WHERE id=$id", "$id", id);
            mark.ExecuteNonQuery();
            purgingLibrary.Add(id);
        }
        try
        {
            // Leave pins intact while removing bytes. On interruption the owner can retry, never restore incomplete versions.
            foreach (var version in item.Versions)
                await StorageAction(version.Storage, () =>
                {
                    var path = StoragePath(version.Storage, true);
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    return Task.FromResult(true);
                }, ct);

            lock (gate)
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                ExecuteTrashCommand(tx, "DELETE FROM stored_entries WHERE resource IN (SELECT storage FROM library_versions WHERE item=$id)", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM stored_resources WHERE id IN (SELECT storage FROM library_versions WHERE item=$id)", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library_versions WHERE item=$id", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library_requests WHERE item=$id", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library_receipts WHERE item=$id", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library_covers WHERE id=$id", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library_trash WHERE id=$id", "$id", id);
                tx.Commit();
                Audit("library.purge", actor, id, "OK");
                SignalLibraryAccess();
                return true;
            }
        }
        finally { lock (gate) purgingLibrary.Remove(id); }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapLibraryTrash(WebApplication app, string route)
    {
        app.MapGet(route + "/trash", (HttpContext c, WorkspaceHub h) =>
            Execute(() => Results.Ok(h.Trash(Token(c), Device(c)))));
        app.MapPost(route + "/{id}/trash", (HttpContext c, WorkspaceHub h, string id, LibraryDelete basis) =>
            Execute(() => Results.Ok(h.MoveToTrash(Token(c), Device(c), id, basis))));
        app.MapPost(route + "/{id}/restore", (HttpContext c, WorkspaceHub h, string id, LibraryDelete basis) =>
            Execute(() => Results.Ok(h.RestoreTrash(Token(c), Device(c), id, basis))));
        app.MapPost(route + "/{id}/purge", (HttpContext c, WorkspaceHub h, string id, LibraryDelete basis, CancellationToken ct) =>
            StorageResult(h, c, id, async () => Results.Ok(await h.PurgeTrash(Token(c), Device(c), id, basis, ct))));
    }
}
