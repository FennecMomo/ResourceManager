using System.Net;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private static T ValidateLibraryValue<T>(Func<T> read)
    {
        try { return read(); }
        catch (ArgumentException ex) { throw new WorkspaceException(ex.Message, HttpStatusCode.BadRequest); }
    }

    private static LibraryFolder[] ReadLibraryFolders(SqliteConnection db)
    {
        using var cmd = Command(db, "SELECT id,parent,name,owner,members FROM library_folders LEFT JOIN library_projects USING(id) ORDER BY name COLLATE NOCASE");
        using var reader = cmd.ExecuteReader();
        var rows = new List<LibraryFolder>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.GetString(4))));
        return rows.ToArray();
    }

    public LibraryCatalog LibrarySnapshot(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var items = ReadLibrary(db).Where(i => i.VisibleTo(device)).ToArray();
            var visible = items.Select(i => i.Id).ToHashSet();
            var folders = ReadLibraryFolders(db);
            using var cmd = Command(db, "SELECT folder,item,creator FROM library_references ORDER BY rowid");
            using var reader = cmd.ExecuteReader();
            var links = new List<LibraryReference>();
            while (reader.Read())
                if (visible.Contains(reader.GetString(1))) links.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            return new(items, folders, links.ToArray(), true);
        }
    }

    private static void RequireLibraryFolder(LibraryIndex index, string id)
    {
        if (string.IsNullOrEmpty(id) || !index.Folders.ContainsKey(id))
            throw new WorkspaceException("目录不存在，请刷新。", HttpStatusCode.Conflict);
    }

    public LibraryFolder SaveLibraryFolder(string token, string device, string? id, LibraryFolderEdit edit)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var name = ValidateLibraryValue(() => LibraryCatalog.NormalizeFolderName(edit.Name));
            using var db = Open();
            var index = FolderIndex(db);
            LibraryFolder folder;
            if (id == null)
            {
                var parent = edit.ParentId ?? "";
                if (parent != "")
                {
                    RequireLibraryFolder(index, parent);
                    RequireProjectAdd(index, parent, device);
                    if (index.PathOf(parent).Count(ch => ch == '/') + 1 >= LibraryCatalog.MaxDepth)
                        throw new WorkspaceException("目录层级已达上限。", HttpStatusCode.BadRequest);
                }
                folder = new(Guid.NewGuid().ToString("N"), parent, name, device);
            }
            else
            {
                RequireLibraryFolder(index, id);
                if (!index.CanManage(id, device))
                    throw new WorkspaceException("只有目录或上级目录的创建者可以重命名。", HttpStatusCode.Forbidden);
                folder = index.Folders[id] with { Name = name };
            }
            if (index.Folders.Values.Any(f => f.Id != id && f.ParentId == folder.ParentId && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new WorkspaceException("同一位置已有同名项目或目录。", HttpStatusCode.Conflict);
            using var cmd = Command(db, """
                INSERT INTO library_folders(id,parent,name,owner) VALUES($id,$parent,$name,$owner)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name
                """, "$id", folder.Id, "$parent", folder.ParentId, "$name", name, "$owner", folder.Owner);
            cmd.ExecuteNonQuery();
            Audit(id == null ? "library.folder.create" : "library.folder.rename", device, folder.Id, "OK");
            Signal();
            return folder;
        }
    }

    public bool DeleteLibraryFolder(string token, string device, string id)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var index = new LibraryIndex(new([], ReadLibraryFolders(db), []));
            RequireLibraryFolder(index, id);
            if (!index.CanManage(id, device))
                throw new WorkspaceException("只有目录或上级目录的创建者可以删除。", HttpStatusCode.Forbidden);
            using var links = Command(db, "SELECT 1 FROM library_references WHERE folder=$id LIMIT 1", "$id", id);
            if (index.Folders.Values.Any(f => f.ParentId == id) || links.ExecuteScalar() != null || ReadLibrary(db).Any(i => i.FolderId == id))
                throw new WorkspaceException("只能删除空目录。请先移出资源、移除引用和子目录。", HttpStatusCode.Conflict);
            using var cmd = Command(db, "DELETE FROM library_projects WHERE id=$id; DELETE FROM library_folders WHERE id=$id", "$id", id);
            cmd.ExecuteNonQuery();
            Audit("library.folder.delete", device, id, "OK");
            Signal();
            return true;
        }
    }

    public bool SetLibraryReference(string token, string device, string folder, string item, bool add)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var index = FolderIndex(db);
            RequireLibraryFolder(index, folder);
            if (add)
            {
                RequireProjectAdd(index, folder, device);
                var source = VisibleLibraryItem(item, device);
                if (source.FolderId != "") throw new WorkspaceException("只能引用全局资源。", HttpStatusCode.Conflict);
                using var insert = Command(db, "INSERT OR IGNORE INTO library_references(folder,item,creator) VALUES($f,$i,$d)",
                    "$f", folder, "$i", item, "$d", device);
                if (insert.ExecuteNonQuery() == 0) return true;
            }
            else
            {
                using var find = Command(db, "SELECT creator FROM library_references WHERE folder=$f AND item=$i", "$f", folder, "$i", item);
                if (find.ExecuteScalar() is not string creator) return true;
                if (creator != device && !index.CanManage(folder, device) && !index.CanWork(folder, device))
                    throw new WorkspaceException("只有引用者或目录管理者可以移除此引用。", HttpStatusCode.Forbidden);
                using var delete = Command(db, "DELETE FROM library_references WHERE folder=$f AND item=$i", "$f", folder, "$i", item);
                delete.ExecuteNonQuery();
            }
            Audit(add ? "library.reference.add" : "library.reference.remove", device, item, folder);
            Signal();
            return true;
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapLibraryFolders(WebApplication app, string route)
    {
        var folders = route + "/folders";
        var reference = folders + "/{folder}/references/{item}";
        app.MapGet(route + "/catalog", (HttpContext c, WorkspaceHub h) =>
            Execute(() => Results.Ok(h.LibrarySnapshot(Token(c), Device(c)))));
        app.MapPost(folders, (HttpContext c, WorkspaceHub h, LibraryFolderEdit edit) =>
            Execute(() => Results.Ok(h.SaveLibraryFolder(Token(c), Device(c), null, edit))));
        app.MapPatch(folders + "/{id}", (HttpContext c, WorkspaceHub h, string id, LibraryFolderEdit edit) =>
            Execute(() => Results.Ok(h.SaveLibraryFolder(Token(c), Device(c), id, edit))));
        app.MapDelete(folders + "/{id}", (HttpContext c, WorkspaceHub h, string id) =>
            Execute(() => Results.Ok(h.DeleteLibraryFolder(Token(c), Device(c), id))));
        app.MapPut(reference, (HttpContext c, WorkspaceHub h, string folder, string item) =>
            Execute(() => Results.Ok(h.SetLibraryReference(Token(c), Device(c), folder, item, true))));
        app.MapDelete(reference, (HttpContext c, WorkspaceHub h, string folder, string item) =>
            Execute(() => Results.Ok(h.SetLibraryReference(Token(c), Device(c), folder, item, false))));
    }
}
