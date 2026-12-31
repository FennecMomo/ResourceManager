using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private int libraryTransfers;

    private async Task<AiBridgeResponse> LibraryOperation(ServerTabRow row, string command, JsonElement args, CancellationToken token)
    {
        var client = workspaceClient!;
        var binding = row.Binding;
        var session = row.Session!;
        if (command is "library_set_visibility" or "library_set_project_member" or "library_propose_change"
            or "library_list_requests" or "library_review_requests")
            return await LibraryCollaborationActionAsync(row, command, args, token);
        var index = new LibraryIndex(await ReadLibraryCatalog(row, token));

        void RequireFolders()
        {
            if (!row.SupportsLibraryFolders) throw new InvalidOperationException("library_folders_require_server_0.8.0");
        }

        string Folder(string value, bool allowGlobal = false)
        {
            RequireFolders();
            var id = index.ResolveScope(value);
            if (id == null || id.Length == 0 && !allowGlobal) throw new ArgumentException("请指定已有项目或子目录。");
            return id;
        }

        AiBridgeResponse Saved(object result)
        {
            RefreshAfterLibraryWrite(row);
            return new(true, Data: result);
        }

        object Describe(LibraryItem item) => new
        {
            item, currentVersion = item.Versions[0].Number, path = index.PathOf(item.FolderId),
            canEdit = index.CanEdit(item, LibraryDevice), canManageEditors = item.Owner == LibraryDevice,
            canSetVisibility = row.SupportsLibraryCollaboration && item.Owner == LibraryDevice && !item.AdminHidden,
            canRequestEdit = row.SupportsLibraryCollaboration && !index.CanEdit(item, LibraryDevice),
            canSuggest = row.SupportsLibraryCollaboration && item.Owner != LibraryDevice,
            canDelete = row.SupportsLibraryTrash && index.CanTrash(item, LibraryDevice),
            canMove = row.SupportsLibraryFolders && item.CanEdit(LibraryDevice) && !index.References(item.Id).Any(),
            eligibleEditors = item.Owner == LibraryDevice
                ? OnlineChoices(row, item).Select(p => new { deviceId = p.Id, p.Label }).ToArray() : [],
            references = index.References(item.Id).Select(r => new
            {
                r.FolderId, path = index.PathOf(r.FolderId), r.Creator,
                canRemove = r.Creator == LibraryDevice || index.CanManage(r.FolderId, LibraryDevice) || index.CanWork(r.FolderId, LibraryDevice)
            }).ToArray()
        };

        LibraryDelete Basis() => new(RequiredInt(args, "revision", 0, int.MaxValue), RequiredInt(args, "baseVersion", 1, int.MaxValue));

        if (command is "library_delete" or "library_list_trash" or "library_restore" or "library_purge")
        {
            if (!row.SupportsLibraryTrash) return new(false, "library_trash_requires_server_0.10.0");
            if (command == "library_list_trash")
            {
                var trash = await client.LibraryTrashAsync(binding, session, token);
                var offset = OptionalLong(args, "offset") ?? 0;
                if (offset is < 0 or > int.MaxValue) return new(false, "invalid_offset");
                return new(true, Data: new
                {
                    total = trash.Length,
                    items = trash.Skip((int)offset).Take(20).Select(entry => new
                    {
                        itemId = entry.Item.Id, entry.Item.Name, entry.Item.Category, entry.Item.Revision,
                        currentVersion = entry.Item.Versions.Length, entry.DeletedUtc, entry.Purging,
                        canRestore = !entry.Purging, bytes = entry.Item.Versions.Sum(v => v.Bytes),
                        restorePath = index.PathOf(index.Folders.ContainsKey(entry.Item.FolderId) ? entry.Item.FolderId : "")
                    }).ToArray()
                });
            }
            var key = Required(args, "itemId", 64);
            if (command == "library_restore")
                return Saved(Describe(await client.RestoreLibraryAsync(binding, session, key, Basis(), token)));
            if (command == "library_purge")
                return Saved(new { itemId = key, purged = await client.PurgeLibraryAsync(binding, session, key, Basis(), token) });
            var deleted = await client.DeleteLibraryAsync(binding, session, key, Basis(), token);
            return Saved(new { itemId = key, trashed = true, deleted.Item.Revision, currentVersion = deleted.Item.Versions.Length, deleted.DeletedUtc });
        }
        if (command is "library_rename_folder" or "library_delete_folder")
        {
            var key = Folder(Required(args, "folder", 800));
            if (command == "library_delete_folder")
                return Saved(new { folderId = key, deleted = await client.DeleteLibraryFolderAsync(binding, session, key, token) });
            var name = LibraryCatalog.NormalizeFolderName(Required(args, "name", 64));
            var saved = await client.RenameLibraryFolderAsync(binding, session, key, name, token);
            return Saved(new { folder = saved, path = saved.ParentId == "" ? name : index.PathOf(saved.ParentId) + "/" + name });
        }
        if (command == "library_list_folders")
        {
            RequireFolders();
            return new(true, Data: new
            {
                global = LibraryCatalog.GlobalName,
                folders = index.Catalog.Folders.Select(f => new
                {
                    f.Id, f.ParentId, f.Name, f.Owner, path = index.PathOf(f.Id), canManage = index.CanManage(f.Id, LibraryDevice), canWork = index.CanWork(f.Id, LibraryDevice), canAdd = index.CanAdd(f.Id, LibraryDevice),
                    canManageMembers = row.SupportsLibraryCollaboration && f.ParentId == "" && f.Owner == LibraryDevice,
                    projectMembers = f.ParentId == "" && f.Owner == LibraryDevice ? f.ProjectMembers : null,
                    canDelete = index.CanManage(f.Id, LibraryDevice) && !index.Catalog.Folders.Any(c => c.ParentId == f.Id)
                        && !index.Catalog.Items.Any(i => i.FolderId == f.Id) && !index.Catalog.References.Any(r => r.FolderId == f.Id)
                }).OrderBy(f => f.path).ToArray(),
                index.Catalog.References
            });
        }
        if (command == "library_create_folder")
        {
            RequireFolders();
            var name = LibraryCatalog.NormalizeFolderName(Required(args, "name", 64));
            var parent = Optional(args, "parent", 800) is { } value ? Folder(value) : "";
            var folder = await client.CreateLibraryFolderAsync(binding, session, new(name, parent), token);
            return Saved(new { folder, path = parent == "" ? name : index.PathOf(parent) + "/" + name });
        }

        async Task<AiBridgeResponse> Upload(LibraryItem? previous, LibraryEdit? details)
        {
            var path = LocalLibrarySource(Required(args, "path", 32700));
            var note = Optional(args, "note", 500) ?? "";
            libraryTransfers++;
            try
            {
                var saved = await client.PublishLibraryAsync(binding, () => row.Session, previous,
                    previous?.Name ?? details!.Name, previous?.Category ?? details!.Category, note, path, null, token, details);
                return Saved(Describe(saved));
            }
            finally { libraryTransfers--; }
        }

        if (command == "library_publish")
        {
            var folder = Optional(args, "folder", 800) is { } value ? Folder(value, true) : null;
            return await Upload(null, ReadLibraryEdit(args, row, null, folder));
        }

        var id = Required(args, "itemId", 64);
        var item = index.Catalog.Items.SingleOrDefault(i => i.Id == id);
        if (item == null) return new(false, "library_item_not_found");
        switch (command)
        {
            case "library_get":
                return new(true, Data: Describe(item));
            case "library_get_cover":
            {
                if (!item.HasCover) return new(true, Data: new { itemId = id, hasCover = false });
                var bytes = (await client.LibraryCoverAsync(binding, session, id, token)).Bytes;
                if (bytes is not { Length: > 0 and <= 524288 }) return new(false, "invalid_library_cover");
                var mimeType = bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
                    : bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg" : null;
                return mimeType == null ? new(false, "invalid_library_cover")
                    : new(true, Data: new { itemId = id, hasCover = true, mimeType, bytes });
            }
            case "library_reference":
            case "library_unreference":
            {
                var folder = Folder(Required(args, "folder", 800));
                var add = command == "library_reference";
                if (add && item.FolderId.Length != 0) return new(false, "只能引用全局资源。");
                await client.SetLibraryReferenceAsync(binding, session, folder, id, add, token);
                return Saved(new { itemId = id, folderId = folder, path = index.PathOf(folder), referenced = add });
            }
            case "library_set_editor":
            {
                if (item.Owner != LibraryDevice) return new(false, "只有资源发布者可以变更编辑授权。");
                var device = Required(args, "deviceId", 100);
                var allow = OptionalBool(args, "allow") ?? throw new ArgumentException("缺少 allow。");
                if (device == LibraryDevice) return new(false, "不能更改发布者的权限。");
                if (item.Editors.Contains(device) == allow) return new(true, Data: Describe(item));
                var choice = allow ? OnlineChoices(row, item).FirstOrDefault(p => p.Id == device) : null;
                if (allow && choice == null) return new(false, "请选择 eligibleEditors 中当前在线的设备。");
                return Saved(Describe(await client.SetEditorAsync(binding, session, id, new(device, allow, choice?.Contact), token)));
            }
            case "library_commit":
                if (!index.CanEdit(item, LibraryDevice)) return new(false, "发布者尚未授权此设备提交版本。");
                if (RequiredInt(args, "baseVersion", 1, int.MaxValue) != item.Versions[0].Number)
                    return new(false, $"版本冲突。当前为 v{item.Versions[0].Number}，请先用 library_get 核对。");
                return await Upload(item, null);
            case "library_move":
            case "library_edit":
            {
                if (!index.CanEdit(item, LibraryDevice)) return new(false, "发布者尚未授权此设备编辑资料。");
                if (RequiredInt(args, "revision", 0, int.MaxValue) != item.Revision)
                    return new(false, $"资料已更改。当前 revision={item.Revision}，请先用 library_get 核对。");
                var folder = command == "library_move" ? Folder(Required(args, "folder", 800), true) : null;
                var details = ReadLibraryEdit(args, row, item, folder);
                return Saved(Describe(await client.EditLibraryAsync(binding, session, id, details, token)));
            }
            default: return new(false, "unsupported_command");
        }
    }

    private static string? ReadLibraryCategory(ServerTabRow row, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var category = LibraryItem.Categories.FirstOrDefault(c => c.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("资源分类须为" + string.Join("、", LibraryItem.Categories) + "。");
        if (category == LibrarySkill.Category && !row.SupportsLibrarySkills)
            throw new InvalidOperationException("library_skills_require_server_0.9.2");
        return category;
    }

    private static LibraryEdit ReadLibraryEdit(JsonElement args, ServerTabRow row, LibraryItem? item, string? folder)
    {
        if (!row.SupportsLibraryEditing) throw new InvalidOperationException("library_edit_requires_server_0.6.0");
        var name = Optional(args, "name", 100);
        var category = ReadLibraryCategory(row, Optional(args, "category", 16));
        if (LibraryItem.IsSoftwareCategory(category) && !row.SupportsSoftwareCategories)
            throw new InvalidOperationException("library_software_categories_require_server_0.14.2");
        var description = Optional(args, "description", 1000);
        var cover = Optional(args, "coverPath", 32700);
        var style = Optional(args, "coverStyle", 16);
        var title = Optional(args, "coverTitle", 20);
        var badge = Optional(args, "coverBadge", 10);
        var clear = OptionalBool(args, "clearCover") == true;
        if (style is not (null or "auto" or "project")) throw new ArgumentException("coverStyle 仅支持 auto 或 project。");
        if (style != "auto" && (title != null || badge != null)) throw new ArgumentException("coverTitle 和 coverBadge 需要 coverStyle=auto。");
        if (style == "project" && cover != null) throw new ArgumentException("统一项目封面不能同时指定 coverPath。");
        if (clear && (cover != null || style != null)) throw new ArgumentException("不能同时清除与设置封面。");
        string[]? tags = null;
        if (args.TryGetProperty("tags", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (!row.SupportsLibraryFolders) throw new InvalidOperationException("library_folders_require_server_0.8.0");
            if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(t =>
                    t.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(t.GetString())))
                throw new ArgumentException("tags 必须是标签字符串数组。");
            tags = LibraryCatalog.NormalizeTags(value.EnumerateArray().Select(t => t.GetString()!));
            if (tags.Length == 0 && value.GetArrayLength() != 0) throw new ArgumentException("清空标签请使用 []。");
        }
        if (item != null && name == null && category == null && description == null && tags == null && cover == null && style == null && !clear && folder == null)
            throw new ArgumentException("请指定要修改的资料。");
        name ??= item?.Name;
        category ??= item?.Category;
        if (string.IsNullOrEmpty(name) || category == null)
            throw new ArgumentException("请填写名称和资源分类。");
        byte[]? picture = style switch
        {
            "project" => LibraryCoverRenderer.Project(),
            "auto" => LibraryCoverRenderer.Render(title ?? name, category, badge, cover == null ? null : LocalLibrarySource(cover)),
            _ => clear ? [] : cover == null ? null : LibraryArtwork.Encode(LocalLibrarySource(cover))
        };
        return new(name, category, description ?? item?.Description ?? "", item?.Revision ?? 0, picture, tags, folder);
    }

    private static string LocalLibrarySource(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("请提供资源管理器所在电脑上的绝对路径。");
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(fullPath) == fullPath || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
            throw new ArgumentException("请选择已存在的文件或文件夹。");
        for (var current = fullPath; current != null; current = Path.GetDirectoryName(current))
        {
            if (Path.GetFileName(current).Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Git 元数据不作为资源上传。");
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("不支持上传符号链接。");
        }
        return fullPath;
    }
}
