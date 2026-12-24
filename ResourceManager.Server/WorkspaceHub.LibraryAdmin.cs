using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed record AdminLibraryDelete(int Revision, int BaseVersion, string Name, int References);

public sealed partial class WorkspaceHub
{
    // The regular admin port may be reachable from every workstation. Its network
    // boundary alone must not grant permanent deletion to every library reader.
    internal string LibraryAdminKey()
    {
        lock (gate)
        {
            if (store.GetSetting("library_admin_key") is { Length: > 0 } saved) return saved;
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            store.SetSetting("library_admin_key", key);
            return key;
        }
    }

    internal bool CanAdministerLibrary(HttpContext c)
    {
        if (!AdminAccess.Allows(c, options)) return false;
        if (LocalAdmin(c)) return true;
        return c.Request.Headers.TryGetValue("X-Library-Admin", out var key) && key.Count == 1 &&
            store.GetSetting("library_admin_key") is { Length: > 0 } configured && configured == key[0];
    }

    internal static bool LocalAdmin(HttpContext c) => c.Connection.RemoteIpAddress is { } ip &&
        IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);

    internal object AdminLibrary(bool local)
    {
        lock (gate)
        {
            using var db = Open();
            var index = FolderIndex(db);
            var names = Snapshot().Members.ToDictionary(m => m.Profile.DeviceId, m => m.Profile.Nickname);
            var counts = new Dictionary<string, int>();
            using (var cmd = Command(db, "SELECT item,count(*) FROM library_references GROUP BY item"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) counts[reader.GetString(0)] = reader.GetInt32(1);
            object Row(LibraryItem item, bool purging) => new
            {
                item.Id, item.Name, item.Category, item.Revision, item.Downloads, item.Hidden, item.AdminHidden, purging,
                owner = names.GetValueOrDefault(item.Owner, item.Owner), ownerId = item.Owner, project = index.PathOf(item.FolderId),
                versions = item.Versions.Length, bytes = item.Versions.Sum(v => v.Bytes), references = counts.GetValueOrDefault(item.Id)
            };
            var rows = ReadLibrary(db).Select(i => Row(i, false)).ToList();
            using var cmd2 = Command(db, "SELECT json FROM library_trash WHERE purging=1");
            using var pending = cmd2.ExecuteReader();
            while (pending.Read()) rows.Add(Row(ParseLibraryItem(pending.GetString(0)), true));
            return new { store.ServerId, store.ServerName, options.Version, local, items = rows };
        }
    }

    internal LibraryItem AdminVisibility(string id, LibraryVisibility change)
    {
        lock (gate) return SaveVisibility(FindLibrary(id) ?? throw new KeyNotFoundException(), "admin", change, true);
    }

    internal Task<bool> AdminDelete(string id, AdminLibraryDelete request, CancellationToken ct)
    {
        lock (gate)
        {
            using var db = Open();
            var item = FindLibrary(id);
            bool resume = item == null;
            if (resume)
            {
                using var find = Command(db, "SELECT json FROM library_trash WHERE id=$id AND purging=1", "$id", id);
                item = find.ExecuteScalar() is string json ? ParseLibraryItem(json) : throw new KeyNotFoundException();
            }
            var basis = new LibraryDelete(request.Revision, request.BaseVersion);
            CheckLibraryOwner(item!, item!.Owner, basis);
            using var count = Command(db, "SELECT count(*) FROM library_references WHERE item=$id", "$id", id);
            if (request.Name != item.Name || Convert.ToInt32(count.ExecuteScalar()) != request.References)
                throw new WorkspaceException("名称或引用数量已改变，请刷新并重新确认。", HttpStatusCode.Conflict);
            if (!resume)
            {
                // Make all links and bytes inaccessible together. Keep the version pins
                // and a non-restorable cleanup record until disk removal succeeds.
                using var tx = db.BeginTransaction();
                ExecuteTrashCommand(tx, "INSERT INTO library_trash(id,owner,json,deleted,purging) VALUES($id,$owner,$json,$time,1)",
                    "$id", id, "$owner", item.Owner, "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json),
                    "$time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                ExecuteTrashCommand(tx, "DELETE FROM library_references WHERE item=$id", "$id", id);
                ExecuteTrashCommand(tx, "DELETE FROM library WHERE id=$id", "$id", id);
                tx.Commit();
                Audit("library.admin.delete", "admin", id, "OK");
                SignalLibraryAccess();
            }
            return PurgeLibraryVersions(item.Owner, "admin", id, basis, ct);
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapLibraryAdmin(WebApplication app)
    {
        const string path = "/admin/api/library";
        static bool Confirmed(HttpContext c, WorkspaceHub h) =>
            h.CanAdministerLibrary(c) && c.Request.Headers["X-ResourceManager-Server"] == h.Capabilities.ServerId;
        app.MapGet(path, (HttpContext c, WorkspaceHub h) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            return h.CanAdministerLibrary(c) ? Results.Ok(h.AdminLibrary(WorkspaceHub.LocalAdmin(c))) : Results.StatusCode(403);
        });
        app.MapPost(path + "/key", (HttpContext c, WorkspaceHub h) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            return WorkspaceHub.LocalAdmin(c) && Confirmed(c, h)
                ? Results.Ok(new { key = h.LibraryAdminKey() }) : Results.StatusCode(403);
        });
        app.MapPatch(path + "/{id}/visibility", (HttpContext c, WorkspaceHub h, string id, LibraryVisibility data) =>
            !Confirmed(c, h) ? Results.StatusCode(403) : Execute(() => Results.Ok(h.AdminVisibility(id, data).Revision)));
        app.MapPost(path + "/{id}/delete", (HttpContext c, WorkspaceHub h, string id, AdminLibraryDelete data, CancellationToken ct) =>
            !Confirmed(c, h) ? Task.FromResult(Results.StatusCode(403)) :
            StorageResult(h, c, id, async () =>
            {
                try { return Results.Ok(await h.AdminDelete(id, data, ct)); }
                catch (KeyNotFoundException) { return Results.NotFound(); }
            }));
    }
}
