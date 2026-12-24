using System.Net;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private bool Pinned(string id, string? reader = null)
    {
        using var db = Open();
        using var find = Command(db, """
            SELECT EXISTS(SELECT 1 FROM library l WHERE l.id=v.item AND
                (json_extract(l.json,'$.owner')=$reader OR
                 (NOT ifnull(json_extract(l.json,'$.hidden'),0) AND NOT ifnull(json_extract(l.json,'$.adminHidden'),0))))
            FROM library_versions v WHERE storage=$id
            """, "$id", id, "$reader", reader ?? "");
        var active = find.ExecuteScalar();
        if (reader != null && active is 0L) throw new WorkspaceException("此资源已关闭或已移入回收站。", HttpStatusCode.NotFound);
        return active != null;
    }

    private void RequireUnpinned(string id)
    {
        if (Pinned(id)) throw new WorkspaceException("资源库历史版本不可修改或删除。", HttpStatusCode.Conflict);
    }

    private LibraryItem? FindLibrary(string id)
    {
        using var db = Open();
        using var find = Command(db, "SELECT json FROM library WHERE id=$id", "$id", id);
        return find.ExecuteScalar() is string json ? ParseLibraryItem(json) : null;
    }

    private static LibraryItem ParseLibraryItem(string json)
    {
        var item = JsonSerializer.Deserialize<LibraryItem>(json, WorkspaceProtocol.Json)!;
        return item.Downloads == null ? item with { Downloads = 0 } : item;
    }

    public LibraryItem[] Library(string token, string device)
    {
        lock (gate) Authenticate(token, device, false);
        using var db = Open();
        return ReadLibrary(db).Where(i => i.VisibleTo(device)).ToArray();
    }

    private static LibraryItem[] ReadLibrary(Microsoft.Data.Sqlite.SqliteConnection db)
    {
        using var cmd = Command(db, "SELECT json FROM library ORDER BY rowid DESC");
        using var reader = cmd.ExecuteReader();
        var items = new List<LibraryItem>();
        while (reader.Read()) items.Add(ParseLibraryItem(reader.GetString(0)));
        return items.OrderByDescending(item => item.Downloads).ToArray();
    }

    public Task<LibraryItem> CommitLibrary(string token, string device, LibraryCommit request, CancellationToken ct) =>
        StorageAction(request.Storage, () =>
        {
            lock (gate)
            {
                Authenticate(token, device, false);
                RequireUnpinned(request.Storage);
                var stored = ReadStored(request.Storage);
                if (stored.Owner != device || !stored.Complete || stored.Spec.Access != GroupAccess.Private || stored.Spec.Update != null)
                    throw new WorkspaceException("请使用自己上传完成的私有资源。", HttpStatusCode.Forbidden);
                if (request.Note is null || request.Note.Length > 500 || string.IsNullOrWhiteSpace(request.Name) ||
                    request.Name.Length > 100 || !LibraryItem.Categories.Contains(request.Category))
                    throw new WorkspaceException("资源名称、分类或说明无效。", HttpStatusCode.BadRequest);

                var item = request.Id == "" ? new LibraryItem(Guid.NewGuid().ToString("N"), request.Name.Trim(),
                    request.Category, device, [], [], Downloads: 0) : VisibleLibraryItem(request.Id, device);
                using var db = Open();
                RequireLibraryEdit(db, item, device, request.Details?.FolderId);
                if (request.BaseVersion != item.Versions.Length)
                    throw new WorkspaceException("已有更新，请刷新并核对最新版本后重新提交。", HttpStatusCode.Conflict);

                var entries = Entries(request.Storage);
                if ((request.Details?.Category ?? item.Category) == LibrarySkill.Category) RequireSkill(entries);
                var version = new LibraryVersion(item.Versions.Length + 1, request.Storage, stored.Spec.Name,
                    stored.Spec.Kind, entries.Sum(e => e.Size), device, DateTimeOffset.UtcNow, request.Note.Trim());
                item = item with { Versions = [version, .. item.Versions] };
                using var tx = db.BeginTransaction();
                if (request.Details is { } details) item = ApplyEdit(tx, item, details);
                using var save = Command(db, "INSERT INTO library VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json",
                    "$id", item.Id, "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json));
                save.Transaction = tx;
                save.ExecuteNonQuery();
                using var pin = Command(db, "INSERT INTO library_versions VALUES($storage,$id)", "$storage", request.Storage, "$id", item.Id);
                pin.Transaction = tx;
                pin.ExecuteNonQuery();
                tx.Commit();
                Audit("library.commit", device, request.Storage, "OK");
                Signal();
                return Task.FromResult(item);
            }
        }, ct);

    private static void RequireSkill(StoredEntry[] entries)
    {
        if (!entries.Any(e => !e.Directory && LibrarySkill.IsEntryPoint(e.Path, e.Size)))
            throw new WorkspaceException(LibrarySkill.InvalidSource, HttpStatusCode.BadRequest);
    }

    private static LibraryItem ApplyEdit(Microsoft.Data.Sqlite.SqliteTransaction tx, LibraryItem item, LibraryEdit edit)
    {
        if (item.Revision != edit.Revision)
            throw new WorkspaceException("资源信息已更新，请刷新。", HttpStatusCode.Conflict);
        var folder = edit.FolderId ?? item.FolderId;
        if (folder != "" && folder != item.FolderId)
        {
            using var find = Command(tx.Connection!, "SELECT 1 FROM library_folders WHERE id=$id", "$id", folder);
            find.Transaction = tx;
            if (find.ExecuteScalar() == null) throw new WorkspaceException("所选目录已不存在，请刷新。", HttpStatusCode.Conflict);
            using var links = Command(tx.Connection!, "SELECT 1 FROM library_references WHERE item=$id LIMIT 1", "$id", item.Id);
            links.Transaction = tx;
            if (links.ExecuteScalar() != null)
                throw new WorkspaceException("此全局资源仍被项目引用，请先移除引用再移动。", HttpStatusCode.Conflict);
        }
        var tags = edit.Tags == null ? item.Tags : ValidateLibraryValue(() => LibraryCatalog.NormalizeTags(edit.Tags));
        if (string.IsNullOrWhiteSpace(edit.Name) || edit.Name.Length > 100 || !LibraryItem.Categories.Contains(edit.Category)
            || edit.Description is null || edit.Description.Length > 1000 || edit.Cover?.Length > 524288)
            throw new WorkspaceException("名称、分类、简介或封面无效。", HttpStatusCode.BadRequest);
        if (edit.Cover is { } bytes)
        {
            if (bytes.Length != 0 && !(bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) ||
                bytes.AsSpan().StartsWith(new byte[]{255,216,255})))
                throw new WorkspaceException("封面必须是 PNG 或 JPEG。", HttpStatusCode.BadRequest);
            using var cover = Command(tx.Connection!, "INSERT OR REPLACE INTO library_covers VALUES($id,$bytes)",
                "$id", item.Id, "$bytes", bytes);
            cover.Transaction = tx;
            cover.ExecuteNonQuery();
        }
        return item with { Name = edit.Name.Trim(), Category = edit.Category, Description = edit.Description.Trim(), Tags = tags, FolderId = folder,
            Revision = item.Revision + 1, HasCover = edit.Cover == null ? item.HasCover : edit.Cover.Length != 0 };
    }

    public LibraryCover Cover(string token, string device, string id)
    {
        lock (gate) Authenticate(token, device, false);
        using var db = Open();
        using var read = Command(db, """
            SELECT bytes FROM library_covers JOIN library USING(id) WHERE id=$id AND
            (json_extract(json,'$.owner')=$device OR
             (NOT ifnull(json_extract(json,'$.hidden'),0) AND NOT ifnull(json_extract(json,'$.adminHidden'),0)))
            """, "$id", id, "$device", device);
        return new(read.ExecuteScalar() as byte[]);
    }

    public LibraryItem EditItem(string token, string device, string id, LibraryEdit edit)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = VisibleLibraryItem(id, device);
            using var db = Open();
            RequireLibraryEdit(db, item, device, edit.FolderId);
            if (edit.Category == LibrarySkill.Category && item.Category != LibrarySkill.Category)
                RequireSkill(Entries(item.Versions[0].Storage));
            using var tx = db.BeginTransaction();
            item = ApplyEdit(tx, item, edit);
            using var update = Command(db, "UPDATE library SET json=$json WHERE id=$id", "$id", id,
                "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json));
            update.Transaction = tx;
            update.ExecuteNonQuery();
            tx.Commit();
            Audit("library.edit", device, id, "OK");
            Signal();
            return item;
        }
    }

    public LibraryItem SetEditor(string token, string device, string id, LibraryGrant grant)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = FindLibrary(id) ?? throw new KeyNotFoundException();
            if (item.Owner != device) throw new WorkspaceException("只有发布者可以管理权限。", HttpStatusCode.Forbidden);
            if (grant.Device == device || !Guid.TryParse(grant.Device, out _))
                throw new WorkspaceException("请选择其他有效成员。", HttpStatusCode.BadRequest);
            var editors = item.Editors.ToHashSet();
            var contacts = item.Contacts ?? [];
            if (grant.Allow)
            {
                var member = Snapshot().Members.FirstOrDefault(m => m.Profile.DeviceId == grant.Device && m.Online);
                var contact = grant.LanPeer ?? (member?.Ip is string ip ? new LibraryContact(member.Profile.Nickname, ip) : null);
                if (contact == null || string.IsNullOrWhiteSpace(contact.Name) || contact.Name.Length > 100 ||
                    !IPAddress.TryParse(contact.Ip, out var address) || grant.LanPeer != null && IPAddress.IsLoopback(address))
                    throw new WorkspaceException("请选择在线人员。", HttpStatusCode.BadRequest);
                // The IP is an address-book snapshot. A different device reusing it never inherits the grant.
                editors.Add(grant.Device);
                contacts[grant.Device] = contact with { Ip = address.ToString() };
            }
            else
            {
                editors.Remove(grant.Device);
                contacts.Remove(grant.Device);
            }
            item = item with { Editors = editors.ToArray(), Contacts = contacts };
            using var db = Open();
            using var save = Command(db, "UPDATE library SET json=$json WHERE id=$id", "$id", id,
                "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json));
            save.ExecuteNonQuery();
            Audit(grant.Allow ? "library.grant" : "library.revoke", device, id, grant.Device);
            SignalLibraryAccess();
            return item;
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapLibrary(this WebApplication app)
    {
        const string route = "/api/v1/workspace/library";
        MapLibraryFolders(app, route);
        MapLibraryTrash(app, route);
        MapLibraryCollaboration(app, route);
        app.MapGet(route, (HttpContext c, WorkspaceHub h) => Execute(() => Results.Ok(h.Library(Token(c), Device(c)))));
        app.MapPost(route, (HttpContext c, WorkspaceHub h, LibraryCommit request, CancellationToken ct) =>
            StorageResult(h, c, request.Storage, async () => Results.Ok(await h.CommitLibrary(Token(c), Device(c), request, ct))));
        app.MapGet(route + "/{id}/cover", (HttpContext c, WorkspaceHub h, string id) =>
            Execute(() => Results.Ok(h.Cover(Token(c), Device(c), id))));
        app.MapPatch(route + "/{id}", (HttpContext c, WorkspaceHub h, string id, LibraryEdit edit) =>
            Execute(() => Results.Ok(h.EditItem(Token(c), Device(c), id, edit))));
        app.MapPatch(route + "/{id}/editors", (HttpContext c, WorkspaceHub h, string id, LibraryGrant grant) =>
            Execute(() => Results.Ok(h.SetEditor(Token(c), Device(c), id, grant))));
    }
}
