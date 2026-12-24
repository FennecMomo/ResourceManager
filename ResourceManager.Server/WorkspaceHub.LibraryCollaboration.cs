using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private string libraryAccessCursor = Guid.NewGuid().ToString("N");
    private void SignalLibraryAccess()
    {
        libraryAccessCursor = Guid.NewGuid().ToString("N");
        Signal();
    }

    private static LibraryIndex FolderIndex(SqliteConnection db) => new(new([], ReadLibraryFolders(db), [], true));

    private LibraryItem VisibleLibraryItem(string id, string device) =>
        FindLibrary(id) is { } item && item.VisibleTo(device) ? item :
        throw new WorkspaceException("资源不存在或已关闭。", HttpStatusCode.NotFound);

    private static void RequireProjectAdd(LibraryIndex index, string folder, string device)
    {
        if (!index.CanAdd(folder, device))
            throw new WorkspaceException("请先向项目创建者申请项目权限。", HttpStatusCode.Forbidden);
    }

    private static void RequireLibraryEdit(SqliteConnection db, LibraryItem item, string device, string? target)
    {
        var index = FolderIndex(db);
        if (!index.CanEdit(item, device)) throw new WorkspaceException("没有修改权限。", HttpStatusCode.Forbidden);
        if (target == null || target == item.FolderId) return;
        if (item.Owner != device && (!item.CanEdit(device) || index.Project(target)?.Id != index.Project(item.FolderId)?.Id))
            throw new WorkspaceException("只有发布者可以将原件移入其他项目。", HttpStatusCode.Forbidden);
        if (target != "")
        {
            RequireLibraryFolder(index, target);
            RequireProjectAdd(index, target, device);
        }
    }

    private static void SaveLibraryItem(SqliteTransaction tx, LibraryItem item) =>
        ExecuteTrashCommand(tx, "UPDATE library SET json=$json WHERE id=$id", "$id", item.Id,
            "$json", JsonSerializer.Serialize(item, WorkspaceProtocol.Json));

    public long LibraryDownloaded(string token, string device, string id, LibraryReceipt receipt)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = VisibleLibraryItem(id, device);
            if (!Guid.TryParseExact(receipt.JobId, "N", out var job) || !item.Versions.Any(v => v.Storage == receipt.Storage))
                throw new WorkspaceException("任务或版本无效。", HttpStatusCode.BadRequest);
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = Command(db, "INSERT OR IGNORE INTO library_receipts VALUES($item,$device,$job)",
                "$item", id, "$device", device, "$job", job.ToString("N"));
            cmd.Transaction = tx;
            long count = item.Downloads ?? 0;
            if (cmd.ExecuteNonQuery() == 1) SaveLibraryItem(tx, item with { Downloads = ++count });
            tx.Commit();
            return count;
        }
    }

    public LibraryFolder SetProjectMember(string token, string device, string id, LibraryProjectGrant grant)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var index = FolderIndex(db);
            RequireLibraryFolder(index, id);
            var project = index.Folders[id];
            if (project.ParentId != "" || project.Owner != device)
                throw new WorkspaceException("只有项目创建者可以分配项目权限。", HttpStatusCode.Forbidden);
            if (grant.Device == device || !Guid.TryParse(grant.Device, out _) ||
                grant.Allow && !Snapshot().Members.Any(m => m.Profile.DeviceId == grant.Device))
                throw new WorkspaceException("请选择服务器成员。", HttpStatusCode.BadRequest);
            var members = (project.ProjectMembers ?? []).ToHashSet();
            if (grant.Allow) members.Add(grant.Device);
            else if (!members.Remove(grant.Device)) return project;
            using var save = Command(db, "INSERT OR REPLACE INTO library_projects(id,members) VALUES($id,$members)",
                "$id", id, "$members", JsonSerializer.Serialize(members));
            save.ExecuteNonQuery();
            Audit(grant.Allow ? "library.project.grant" : "library.project.revoke", device, id, grant.Device);
            SignalLibraryAccess();
            return project with { ProjectMembers = members.ToArray() };
        }
    }

    public LibraryItem SetVisibility(string token, string device, string id, LibraryVisibility change)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = VisibleLibraryItem(id, device);
            if (item.Owner != device) throw new WorkspaceException("只有上传者可以开关资源。", HttpStatusCode.Forbidden);
            if (item.AdminHidden && !change.Hidden) throw new WorkspaceException("请联系服务端管理员重新开放。", HttpStatusCode.Forbidden);
            return SaveVisibility(item, device, change, false);
        }
    }

    private LibraryItem SaveVisibility(LibraryItem item, string actor, LibraryVisibility change, bool admin)
    {
        if (item.Revision != change.Revision) throw new WorkspaceException("资源已更改，请刷新。", HttpStatusCode.Conflict);
        using var db = Open();
        using var tx = db.BeginTransaction();
        item = item with { Revision = checked(item.Revision + 1),
            Hidden = admin ? item.Hidden : change.Hidden, AdminHidden = admin ? change.Hidden : item.AdminHidden };
        SaveLibraryItem(tx, item);
        tx.Commit();
        Audit(change.Hidden ? "library.hide" : "library.show", actor, item.Id, "OK");
        SignalLibraryAccess();
        return item;
    }

    public LibraryRequest ProposeChange(string token, string device, string id, LibraryProposal change)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var item = VisibleLibraryItem(id, device);
            var message = change.Message?.Trim() ?? "";
            if (message.Length > 1000 || !change.RequestEdit && message.Length == 0)
                throw new WorkspaceException("请填写修改意见，最多 1000 字。", HttpStatusCode.BadRequest);
            using var db = Open();
            if (item.Owner == device || change.RequestEdit && FolderIndex(db).CanEdit(item, device))
                throw new WorkspaceException("你已拥有相应权限。", HttpStatusCode.Conflict);
            using var check = Command(db, """
                SELECT 1 FROM library_requests WHERE item=$item AND author=$author AND approved IS NULL
                    AND permission=$permission AND ($permission=1 OR message=$message)
                """, "$item", id, "$author", device, "$permission", change.RequestEdit, "$message", message);
            if (check.ExecuteScalar() != null) throw new WorkspaceException("已有相同的待处理请求。", HttpStatusCode.Conflict);
            var member = Snapshot().Members.Single(m => m.Profile.DeviceId == device);
            var request = new LibraryRequest(Guid.NewGuid().ToString("N"), id, item.Name, device, member.Profile.Nickname,
                change.RequestEdit, message, DateTimeOffset.UtcNow, null);
            using var save = Command(db, """
                INSERT INTO library_requests(id,item,author,name,ip,permission,message,created)
                VALUES($id,$item,$author,$name,$ip,$permission,$message,$created)
                """, "$id", request.Id, "$item", id, "$author", device, "$name", request.Name, "$ip", member.Ip ?? "",
                "$permission", change.RequestEdit, "$message", message, "$created", request.Created.ToUnixTimeMilliseconds());
            save.ExecuteNonQuery();
            Audit("library.request", device, id, request.Id);
            return request;
        }
    }

    public LibraryRequest[] Requests(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            using var cmd = Command(db, """
                SELECT r.id,item,l.json,author,name,permission,message,created,approved
                FROM library_requests r JOIN library l ON r.item=l.id
                WHERE author=$device OR json_extract(l.json,'$.owner')=$device
                ORDER BY approved IS NULL DESC,created DESC
                """, "$device", device);
            using var reader = cmd.ExecuteReader();
            List<LibraryRequest> requests = [];
            while (reader.Read())
            {
                var source = ParseLibraryItem(reader.GetString(2));
                if (source.VisibleTo(device))
                    requests.Add(new(reader.GetString(0), reader.GetString(1), source.Name, reader.GetString(3),
                        reader.GetString(4), reader.GetBoolean(5), reader.GetString(6),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)), reader.IsDBNull(8) ? null : reader.GetBoolean(8)));
            }
            return requests.ToArray();
        }
    }

    public int ReviewRequests(string token, string device, LibraryDecision decision)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            if (decision.Ids is not { Length: > 0 and <= 200 } || decision.Ids.Any(string.IsNullOrWhiteSpace))
                throw new WorkspaceException("请选择 1 到 200 条请求。", HttpStatusCode.BadRequest);
            using var db = Open();
            using var tx = db.BeginTransaction();
            var ids = decision.Ids.Distinct().ToArray();
            foreach (var id in ids)
            {
                using var cmd = Command(db, """
                    SELECT l.json,r.author,r.name,r.ip,r.permission FROM library_requests r
                    JOIN library l ON r.item=l.id WHERE r.id=$id AND r.approved IS NULL
                    """, "$id", id);
                cmd.Transaction = tx;
                using (var reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) throw new WorkspaceException("请求已处理或已失效，请刷新。", HttpStatusCode.Conflict);
                    var item = ParseLibraryItem(reader.GetString(0));
                    if (item.Owner != device) throw new WorkspaceException("仅上传者可以处理请求。", HttpStatusCode.Forbidden);
                    if (reader.GetBoolean(4) && decision.Approve)
                    {
                        var author = reader.GetString(1);
                        var contacts = item.Contacts ?? [];
                        contacts[author] = new(reader.GetString(2), reader.GetString(3));
                        reader.Close();
                        SaveLibraryItem(tx, item with { Editors = item.Editors.Append(author).Distinct().ToArray(), Contacts = contacts });
                    }
                }
                ExecuteTrashCommand(tx, "UPDATE library_requests SET approved=$ok WHERE id=$id", "$ok", decision.Approve, "$id", id);
            }
            tx.Commit();
            foreach (var id in ids) Audit(decision.Approve ? "library.approve" : "library.decline", device, id, "OK");
            SignalLibraryAccess();
            return ids.Length;
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapLibraryCollaboration(WebApplication app, string route)
    {
        app.MapPost(route + "/{id}/downloads", (HttpContext c, WorkspaceHub h, string id, LibraryReceipt data) =>
            Execute(() => Results.Ok(h.LibraryDownloaded(Token(c), Device(c), id, data))));
        app.MapPatch(route + "/folders/{id}/members", (HttpContext c, WorkspaceHub h, string id, LibraryProjectGrant grant) =>
            Execute(() => Results.Ok(h.SetProjectMember(Token(c), Device(c), id, grant))));
        app.MapPatch(route + "/{id}/visibility", (HttpContext c, WorkspaceHub h, string id, LibraryVisibility data) =>
            Execute(() => Results.Ok(h.SetVisibility(Token(c), Device(c), id, data))));
        app.MapPost(route + "/{id}/requests", (HttpContext c, WorkspaceHub h, string id, LibraryProposal data) =>
            Execute(() => Results.Ok(h.ProposeChange(Token(c), Device(c), id, data))));
        app.MapGet(route + "/requests", (HttpContext c, WorkspaceHub h) =>
            Execute(() => Results.Ok(h.Requests(Token(c), Device(c)))));
        app.MapPost(route + "/requests/review", (HttpContext c, WorkspaceHub h, LibraryDecision data) =>
            Execute(() => Results.Ok(h.ReviewRequests(Token(c), Device(c), data))));
    }
}
