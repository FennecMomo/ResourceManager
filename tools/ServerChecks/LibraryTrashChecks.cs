using System.IO;
using System.Net;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckLibraryTrash(string root, WorkspaceClient client, MainWindow.ServerTabRow row, string source,
        WorkspaceClient other, ServerBinding second, WorkspaceSession session, string editor)
    {
        async Task Rejected(Func<Task> act, HttpStatusCode status, string message)
        {
            try { await act(); throw new Exception("Expected denial: " + message); }
            catch (WorkspaceException ex) when (ex.Code == status) { Require(true, message); }
        }
        var server = row.Binding;
        var owner = row.Session!;
        var notFound = HttpStatusCode.NotFound;
        var conflict = HttpStatusCode.Conflict;
        Require((await client.InspectAsync(server.Address)).Features!.Contains(LibraryTrashEntry.Feature), "library trash advertised");
        var folder = await other.CreateLibraryFolderAsync(second, session, new("共享项目"), default);
        var cover = LibraryArtwork.Encode("ResourceManager.App/Assets/ResourceManager.png");
        var v1 = await client.PublishLibraryAsync(server, () => owner, null, "资源", "其他", "第一版", source, null, default,
            new("资源", "其他", "保留说明", 0, cover, ["共享"]));
        var id = v1.Id;
        var grant = await client.SetEditorAsync(server, owner, id, new(editor, true), default);
        var v2 = await other.PublishLibraryAsync(second, () => session, grant, grant.Name, grant.Category, "编辑者版本", source, null, default);
        Task<LibraryTrashEntry> Delete(LibraryItem i) => client.DeleteLibraryAsync(server, owner, id, LibraryDelete.For(i), default);
        await Rejected(() => other.DeleteLibraryAsync(second, session, id, LibraryDelete.For(v2), default), HttpStatusCode.Forbidden, "editor cannot delete a publisher's resource");
        await Rejected(() => Delete(v1), conflict, "new versions block stale delete");
        await other.SetLibraryReferenceAsync(second, session, folder.Id, id, true, default);
        await Rejected(() => Delete(v2), conflict, "publisher cannot break another project's reference");
        await other.SetLibraryReferenceAsync(second, session, folder.Id, id, false, default);
        var current = await client.EditLibraryAsync(server, owner, id, new(v2.Name, v2.Category, v2.Description, v2.Revision, FolderId: folder.Id), default);
        await Rejected(() => Delete(v2), conflict, "new metadata blocks stale delete");
        var deleted = await Delete(current);
        var trash = LibraryDelete.For(deleted.Item);
        Require((await client.LibraryTrashAsync(server, owner, default)).Single().Item.Id == id &&
            (await other.LibraryTrashAsync(second, session, default)).Length == 0 &&
            (await other.LibraryCatalogAsync(second, session, default)).Items.Length == 0 &&
            (await client.LibraryAsync(server, owner, default)).Length == 0, "only owner sees trashed metadata and old catalogs omit the item");
        Require((await other.LibraryCoverAsync(second, session, id, default)).Bytes == null, "archived cover is not public");
        await Rejected(() => other.RestoreLibraryAsync(second, session, id, trash, default), notFound, "editor cannot restore");
        await Rejected(() => other.PurgeLibraryAsync(second, session, id, trash, default), notFound, "editor cannot purge");
        foreach (var v in v2.Versions)
            await Rejected(() => other.StoredResourceAsync(second, session, other.SignResourceRequest(second, v.Author, v.Storage, "tree"), default),
                notFound, "old storage id denied even to the contributor");
        await Rejected(() => client.DeleteStoredAsync(server, owner, v1.Versions[0].Storage, default), conflict, "trash retains version pins");
        var firstRestore = await client.RestoreLibraryAsync(server, owner, id, trash, default);
        var restoredCover = await other.LibraryCoverAsync(second, session, id, default);
        Require(firstRestore.FolderId == folder.Id && firstRestore.Editors.Contains(editor) && firstRestore.Tags!.Single() == "共享" &&
            firstRestore.Versions.SequenceEqual(v2.Versions) && cover.SequenceEqual(restoredCover.Bytes!),
            "restoration preserves the folder, editors, cover, tags, identity and every version");
        await Rejected(() => Delete(current), conflict, "pre-restore delete cannot be replayed");
        var secondDelete = await Delete(firstRestore);
        await Rejected(() => client.PurgeLibraryAsync(server, owner, id, trash, default), conflict, "old trash generation cannot purge a later deletion");
        await other.DeleteLibraryFolderAsync(second, session, folder.Id, default);
        var restored = await client.RestoreLibraryAsync(server, owner, id, LibraryDelete.For(secondDelete.Item), default);
        Require(restored.FolderId == "" && File.ReadAllText(await other.FetchLibraryAsync(second, () => session, v1.Versions[0], root, default))
            == File.ReadAllText(source), "missing directory falls back to global and the original file is readable");
        await Rejected(() => client.PurgeLibraryAsync(server, owner, id, LibraryDelete.For(restored), default), notFound, "active item cannot be purged");
        var last = await Delete(restored);
        var basis = LibraryDelete.For(last.Item);
        var locations = v2.Versions.Select(v => Path.Combine(root, "one", "uploads", "ready", v.Storage)).ToArray();
        Require(locations.All(Directory.Exists), "all archived bytes retained until purge");
        using (var locked = File.Open(Path.Combine(locations[1], Path.GetFileName(source)), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { await client.PurgeLibraryAsync(server, owner, id, basis, default); throw new Exception("expected lock"); }
            catch (WorkspaceException ex) when ((int)ex.Code >= 500) { Require(true, "file in use reports an incomplete purge"); }
        }
        Require((await client.LibraryTrashAsync(server, owner, default)).Single().Purging, "interrupted purge recorded durably");
        await Rejected(() => client.RestoreLibraryAsync(server, owner, id, basis, default), conflict, "a partial purge cannot be restored");
        Require(await client.PurgeLibraryAsync(server, owner, id, basis, default) && locations.All(p => !Directory.Exists(p)) &&
            (await client.LibraryTrashAsync(server, owner, default)).Length == 0 && File.Exists(source), "retry reclaims server storage and preserves source");
    }
}
