using System.IO;
using System.Net;
using System.Net.Http;
using Microsoft.AspNetCore.Http;
using ResourceManager.App;
using ResourceManager.Core;
using ResourceManager.Server;

internal static partial class Program
{
    private static async Task CheckLibraryCollaboration(string root, WorkspaceHub hub, WorkspaceClient client, MainWindow.ServerTabRow row,
        string file, WorkspaceClient other, ServerBinding b, WorkspaceSession user, NodeStore otherStore)
    {
        var owner = row.Session!;
        var a = row.Binding;
        var peer = otherStore.GetSettings().Profile.DeviceId;
        const HttpStatusCode forbidden = HttpStatusCode.Forbidden, conflict = HttpStatusCode.Conflict, missing = HttpStatusCode.NotFound;
        async Task Reject(Func<Task> action, HttpStatusCode code, string message)
        {
            try { await action(); throw new Exception(message); }
            catch (WorkspaceException e) when (e.Code == code) { Require(true, message); }
        }
        Task<LibraryCatalog> Public() => other.LibraryCatalogAsync(b, user, default);
        async Task<LibraryItem> ReadItem(string id) => (await client.LibraryAsync(a, owner, default)).Single(i => i.Id == id);
        var project = await client.CreateLibraryFolderAsync(a, owner, new("设计资料"), default);
        var sub = await client.CreateLibraryFolderAsync(a, owner, new("机械", project.Id), default);
        var cover = LibraryArtwork.Encode("ResourceManager.App/Assets/ResourceManager.png");
        var global = await client.PublishLibraryAsync(a, () => owner, null, "公用模型", "模型", "初版", file, null, default,
            new("公用模型", "模型", "说明", 0, cover));
        var local = await client.PublishLibraryAsync(a, () => owner, null, "项目原件", "模型", "", file, null, default,
            new("项目原件", "模型", "", 0, FolderId: sub.Id));
        var id = global.Id;
        var v = global.Versions[0];
        await client.SetLibraryReferenceAsync(a, owner, sub.Id, id, true, default);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        Require((await http.GetAsync(a.Address.TrimEnd('/') + "/admin/api/library")).StatusCode == forbidden, "admin list blocked on member port");
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 3;
        ctx.Connection.LocalIpAddress = IPAddress.Parse("192.168.0.9");
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.168.0.8");
        ctx.Request.Host = new HostString("192.168.0.9", 3);
        Require(hub.CanAdministerLibrary(ctx), "LAN admin uses the same access as other admin pages");
        ctx.Request.Headers.Origin = "http://192.168.0.8:3";
        Require(!hub.CanAdministerLibrary(ctx), "cross-origin library admin denied");
        ctx.Request.Headers.Remove("Origin");
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        Require(!hub.CanAdministerLibrary(ctx), "external library admin denied");
        Require(global.Downloads == 0 && (await Public()).Collaboration, "new catalog advertises counts and project grants");
        await other.FetchLibraryAsync(b, () => user, v, root, default);
        Require((await Public()).Items.First() is { Downloads: 1 } most && most.Id == id, "a completed download changes default ordering");
        var receipt = new LibraryReceipt(Guid.NewGuid().ToString("N"), v.Storage);
        foreach (var _ in new[] { 1, 2 }) Require(await other.ReportLibraryDownloadAsync(b, user, id, receipt, default) == 2, "one count per job");
        await Reject(() => other.ReportLibraryDownloadAsync(b, user, local.Id, receipt, default), HttpStatusCode.BadRequest, "mismatched version rejected");
        Require((await ReadItem(id)).Revision == global.Revision, "counts do not invalidate edits");
        var req = await other.ProposeLibraryChangeAsync(b, user, id, new(true, "补充说明"), default);
        var suggestion = await other.ProposeLibraryChangeAsync(b, user, local.Id, new(false, "请补充材质"), default);
        await Reject(() => other.ProposeLibraryChangeAsync(b, user, id, new(true, ""), default), conflict, "duplicate application rejected");
        await Reject(() => other.ReviewLibraryRequestsAsync(b, user, new([req.Id], true), default), forbidden, "no self approval");
        await Reject(() => client.ReviewLibraryRequestsAsync(a, owner, new([req.Id, "missing"], true), default), conflict, "stale batch rejected");
        Require(!(await ReadItem(id)).CanEdit(peer), "invalid batch rolled back");
        Require(await client.ReviewLibraryRequestsAsync(a, owner, new([req.Id, suggestion.Id], true), default) == 2 &&
            (await other.GetLibraryRequestsAsync(b, user, default)).All(r => r.Approved == true) &&
            (await ReadItem(id)).CanEdit(peer) && !(await ReadItem(local.Id)).CanEdit(peer), "only permission approvals grant access");
        var peerProject = await other.CreateLibraryFolderAsync(b, user, new("非上传者的项目"), default);
        await Reject(() => other.EditLibraryAsync(b, user, id,
            new("编辑者移动", "模型", "", global.Revision, FolderId: peerProject.Id), default), forbidden,
            "an editor cannot gain deletion rights by moving another owner's resource into their project");
        await client.SetEditorAsync(a, owner, id, new(peer, false), default);
        await Reject(() => other.SetLibraryProjectMemberAsync(b, user, project.Id, new(peer, true), default), forbidden, "project owner controls roles");
        await client.SetLibraryProjectMemberAsync(a, owner, project.Id, new(peer, true), default);
        var index = new LibraryIndex(await Public());
        Require(index.CanEdit(local, peer) && !index.CanEdit(global, peer), "rights inherited only by project originals");
        await Reject(() => other.EditLibraryAsync(b, user, id, new("改名", "模型", "", global.Revision), default), forbidden, "global reference protected");
        await Reject(() => other.DeleteLibraryAsync(b, user, id, LibraryDelete.For(global), default), forbidden, "referenced original cannot be trashed");
        await Reject(() => other.EditLibraryAsync(b, user, local.Id, new("移动", "模型", "", local.Revision, FolderId: ""), default), forbidden, "cannot move another owner's item outside the project");
        var changed = await other.EditLibraryAsync(b, user, local.Id, new(local.Name, local.Category, "修订", local.Revision), default);
        changed = await other.PublishLibraryAsync(b, () => user, changed, changed.Name, changed.Category, "", file, null, default);
        var extra = await other.PublishLibraryAsync(b, () => user, null, "新增", "其他", "", file, null, default, new("新增", "其他", "", 0, FolderId: sub.Id));
        Require(extra.FolderId == sub.Id && changed.Versions.Length == 2, "member creates and contributes versions");
        var deleted = await other.DeleteLibraryAsync(b, user, local.Id, LibraryDelete.For(changed), default);
        Require((await other.LibraryTrashAsync(b, user, default)).Length == 0 &&
            (await client.LibraryTrashAsync(a, owner, default)).Single().Item.Id == local.Id, "project deletion goes to uploader trash");
        changed = await client.RestoreLibraryAsync(a, owner, local.Id, LibraryDelete.For(deleted.Item), default);
        await client.SetLibraryProjectMemberAsync(a, owner, project.Id, new(peer, false), default);
        await Reject(() => other.EditLibraryAsync(b, user, local.Id, new("修改", "模型", "", changed.Revision), default), forbidden, "revocation applies immediately");
        await Reject(() => other.CreateLibraryFolderAsync(b, user, new("禁止", sub.Id), default), forbidden, "managed project rejects unauthorized addition");
        await Reject(() => other.SetLibraryVisibilityAsync(b, user, id, new(global.Revision, true), default), forbidden, "non-owner cannot hide");
        var cursor = hub.Snapshot().LibraryAccessCursor;
        var hidden = await client.SetLibraryVisibilityAsync(a, owner, id, new(global.Revision, true), default);
        Require(cursor != hub.Snapshot().LibraryAccessCursor, "closure invalidates cached access");
        var gallery = await Public();
        Require(!gallery.Items.Any(i => i.Id == id) && !gallery.References.Any(r => r.ItemId == id) &&
            !(await other.LibraryAsync(b, user, default)).Any(i => i.Id == id) &&
            (await other.LibraryCoverAsync(b, user, id, default)).Bytes == null &&
            (await ReadItem(id)).Hidden, "hidden item, cover, references and legacy views scoped to owner");
        await Reject(() => other.StoredResourceAsync(b, user, other.SignResourceRequest(b, v.Author, v.Storage, "tree"), default),
            missing, "hidden version cannot be downloaded by storage id");
        var reopened = await client.SetLibraryVisibilityAsync(a, owner, id, new(hidden.Revision, false), default);
        Require((await Public()).References.Single().ItemId == id && (await ReadItem(id)).Downloads == 2, "reopen restores links and count");
        var locked = hub.AdminVisibility(id, new(reopened.Revision, true));
        await Reject(() => client.SetLibraryVisibilityAsync(a, owner, id, new(locked.Revision, false), default), forbidden, "admin closure cannot be overridden");
        var basis = new AdminLibraryDelete(locked.Revision, locked.Versions.Length, locked.Name, 1);
        await Reject(() => hub.AdminDelete(id, basis with { References = 0 }, default), conflict, "admin deletion checks references");
        Require(await hub.AdminDelete(id, basis, default) && !(await Public()).References.Any() &&
            !(await client.LibraryAsync(a, owner, default)).Any(i => i.Id == id) &&
            !Directory.Exists(Path.Combine(root, "one", "uploads", "ready", v.Storage)), "admin deletion cleans actual storage, links and originals");
        await other.ProposeLibraryChangeAsync(b, user, local.Id, new(false, "补充使用说明"), default);
        var inbox = await client.GetLibraryRequestsAsync(a, owner, default);
        await client.ReviewLibraryRequestsAsync(a, owner, new([inbox.First(r => r.Approved == null).Id], false), default);
        Require((await other.GetLibraryRequestsAsync(b, user, default)).Any(r => r.Approved == false), "decline visible to sender");
    }
}
