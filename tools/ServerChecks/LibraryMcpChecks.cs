using System.IO;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckLibraryMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source,
        WorkspaceClient other, ServerBinding otherBinding, WorkspaceSession session, string editor)
    {
        await using var pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
        var previous = Environment.GetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID");
        Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", Environment.ProcessId.ToString());
        static JsonElement Parse(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        static LibraryItem Item(string value) => Parse(value).GetProperty("item").Deserialize<LibraryItem>(LocalAiBridge.Json)!;
        static async Task Denied(Task<string> action, string expected)
        {
            try { await action; throw new Exception("expected error " + expected); }
            catch (McpException ex) { Require(ex.Message.Contains(expected), $"MCP error {expected}: {ex.Message}"); }
        }
        try
        {
            var server = row.Binding.Id;
            var local = store.GetSettings().Profile.DeviceId;
            var root = Parse(await LibraryCreateFolder(server, "训练"));
            var folder = Parse(await LibraryCreateFolder(server, "零件", root.GetProperty("folder").GetProperty("id").GetString()));
            var folderId = folder.GetProperty("folder").GetProperty("id").GetString()!;
            const string path = "训练/零件";
            Require(folder.GetProperty("path").GetString() == path && Parse(await LibraryListFolders(server))
                .GetProperty("folders").GetArrayLength() == 2, "root + nested folders by ID and path");
            await Denied(LibraryCreateFolder(server, "错误项目", "/"), "已有项目");
            await Denied(LibraryPublish(server, "relative.txt", "模块", "代码模块"), "绝对路径");
            var git = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, ".git")).FullName;
            var metadata = Path.Combine(git, "config");
            File.WriteAllText(metadata, "fixture");
            await Denied(LibraryPublish(server, metadata, "错误选择", "其他"), "Git 元数据");
            await Denied(LibraryPublish(server, source, "错误样式", "其他", coverStyle: "wrong"), "coverStyle");
            var auto = Item(await LibraryPublish(server, source, "程序包", "代码模块", coverStyle: "auto", coverTitle: "视觉模块", coverBadge: "C#"));
            var preview = (ImageContentBlock)(await LibraryGetCover(server, auto.Id)).Content.Single();
            Require(auto.HasCover && LibraryArtwork.Decode(preview.DecodedData.ToArray()).PixelWidth == 640, "generated cover round trip");
            File.WriteAllBytes(Path.Combine(Output, "library-auto-cover.png"), preview.DecodedData.ToArray());
            await Denied(LibraryEdit(server, auto.Id, auto.Revision, clearCover: true, coverStyle: "project"), "同时");
            var icon = Item(await LibraryEdit(server, auto.Id, auto.Revision, coverStyle: "auto",
                coverPath: Path.Combine(Output, "library-auto-cover.png"), coverTitle: "图标测试"));
            Require(icon.HasCover && icon.Revision > auto.Revision, "icon path embedded into automatic cover");
            var project = Item(await LibraryEdit(server, auto.Id, icon.Revision, coverStyle: "project"));
            var archive = (ImageContentBlock)(await LibraryGetCover(server, auto.Id)).Content.Single();
            Require(project.HasCover && project.Versions.Length == 1 && archive.DecodedData.Span.SequenceEqual(LibraryCoverRenderer.Project()),
                "fixed project cover without a new file version");
            var removed = Parse(await LibraryDelete(server, project.Id, project.Revision, 1));
            await LibraryPurge(server, project.Id, removed.GetProperty("revision").GetInt32(), 1);
            var published = Item(await LibraryPublish(server, source, "模块", "代码模块", "初版", "保留简介", ["C#", "Unity", "unity"]));
            var id = published.Id;
            Require(published.Owner == local && published.Tags!.Length == 2 && published.Versions.Length == 1 &&
                published.FolderId == "" && published.Versions[0].Author == local, "publish under current identity with normalized tags");
            var detail = Parse(await LibraryGet(server, id));
            Require(detail.GetProperty("canEdit").GetBoolean() && detail.GetProperty("canManageEditors").GetBoolean() &&
                detail.GetProperty("eligibleEditors").EnumerateArray().Single().GetProperty("deviceId").GetString() == editor,
                "detail shows online editor candidate, never self");
            Require((await LibraryGetCover(server, id)).Content.Single() is TextContentBlock noCover &&
                !Parse(noCover.Text).GetProperty("hasCover").GetBoolean(), "absent cover reported without generated preview");
            var png = Path.ChangeExtension(source, ".png");
            File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            var edited = Item(await LibraryEdit(server, id, published.Revision, name: "组件", tags: ["Unity"], coverPath: png));
            Require(edited.Description == "保留简介" && edited.Versions.Length == 1 && edited.HasCover && edited.Revision > published.Revision &&
                (await LibraryGetCover(server, id)).Content.Single() is ImageContentBlock { MimeType: "image/png" } image &&
                image.DecodedData.Length > 8, "partial edit, preserved payload and actual MCP image");
            await Denied(LibraryEdit(server, id, published.Revision, description: "过期"), "资料已更改");
            await Denied(LibraryEdit(server, id, edited.Revision, clearCover: true, coverPath: png), "同时");
            await LibraryReference(server, id, path);
            await LibraryReference(server, id, folderId);
            Require(Parse(await LibrarySearch(server, "组件", tag: "Unity", folder: "训练")).GetProperty("total").GetInt32() == 1 &&
                Parse(await LibraryGet(server, id)).GetProperty("references").GetArrayLength() == 1, "idempotent shared reference and tag search");
            await Denied(LibraryMove(server, id, edited.Revision, folderId), "仍被项目引用");
            Require(!Parse(await LibraryGet(server, id)).GetProperty("canDelete").GetBoolean(), "links prevent deletion even by owner");
            await Denied(LibraryDelete(server, id, edited.Revision, 1), "项目引用");
            await LibraryUnreference(server, id, path);
            var moved = Item(await LibraryMove(server, id, edited.Revision, folderId));
            Require(moved.FolderId == folderId && moved.HasCover && moved.Tags!.Single() == "Unity", "unlink and move preserve metadata");
            await Denied(LibraryReference(server, id, folderId), "只能引用全局资源");
            await Denied(LibrarySetEditor(server, id, "192.168.10.8", true), "当前在线");
            var granted = Item(await LibrarySetEditor(server, id, editor, true));
            Require(granted.Editors.Single() == editor && granted.Contacts!.ContainsKey(editor), "grant recorded to online device with IP");
            var second = await other.PublishLibraryAsync(otherBinding, () => session, granted, granted.Name, granted.Category,
                "同事提交", source, null, default);
            await Denied(LibraryCommit(server, id, 1, source, "过期"), "版本冲突");
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, "代码")).FullName;
            File.WriteAllText(Path.Combine(directory, "v3.txt"), "third version");
            var third = Item(await LibraryCommit(server, id, 2, directory, "第三版"));
            Require(third.Versions.Length == 3 && third.Versions[0].Kind == ResourceKind.Folder && third.Versions[1].Author == editor &&
                third.Revision == second.Revision && third.FolderId == folderId && third.HasCover && third.Description == "保留简介" &&
                third.Editors.Contains(editor), "commit directory without metadata loss or old-version replacement");
            var cleared = Item(await LibraryEdit(server, id, third.Revision, description: "", tags: [], clearCover: true));
            Require(!cleared.HasCover && cleared.Tags!.Length == 0 && cleared.Description == "" && cleared.Versions.Length == 3,
                "explicit clear preserves version history");
            Require(Item(await LibrarySetEditor(server, id, editor, false)).Editors.Length == 0, "revoke by existing device ID");
            var theirs = await other.PublishLibraryAsync(otherBinding, () => session, null, "别人的资源", "其他", "初版", source, null, default);
            await Denied(LibrarySetEditor(server, theirs.Id, local, true), "只有资源发布者");
            await Denied(LibraryEdit(server, theirs.Id, theirs.Revision, name: "不能改"), "尚未授权");
            await Denied(LibraryCommit(server, theirs.Id, 1, source, "不可写"), "尚未授权");
            Require(!Parse(await LibraryGet(server, theirs.Id)).GetProperty("canEdit").GetBoolean() &&
                store.GetUploads().Count == 0 && !window.IsVisible, "denials leave no pending uploads and no desktop activation");
            await Denied(LibraryDelete(server, theirs.Id, theirs.Revision, 1), "只有发布者");
            await Denied(LibraryDeleteFolder(server, folderId), "空目录");
            Require(Parse(await LibraryRenameFolder(server, folderId, "模块")).GetProperty("path").GetString() == "训练/模块" &&
                Parse(await LibraryGet(server, id)).GetProperty("canDelete").GetBoolean(), "MCP renames a project folder by id");
            await LibraryFetch(server, id, 1);
            await Denied(LibraryIgnoreUpdate(server, id, 2), "重新检查");
            await LibraryIgnoreUpdate(server, id, 3);
            Require(Parse(await LibraryCheckUpdates(server)).GetProperty("updates")[0].GetProperty("ignored").GetBoolean(),
                "MCP can ignore just the version that was checked");
            await Denied(LibraryDelete(server, id, cleared.Revision, 2), "版本已更改");
            await LibraryDelete(server, id, cleared.Revision, 3);
            await Denied(LibraryGet(server, id), "not_found");
            var entry = Parse(await LibraryListTrash(server)).GetProperty("items")[0];
            Require(entry.GetProperty("restorePath").GetString() == "训练/模块" && entry.GetProperty("canRestore").GetBoolean(),
                "trash identifies the original folder");
            T Control<T>(string name) => (T)window.FindName(name);
            Task Ready() => Until(() => Control<System.Windows.Controls.TabItem>("LibraryTab").IsEnabled);
            Control<System.Windows.Controls.ListBox>("NavList").SelectedIndex = 2;
            await Ready();
            Control<System.Windows.Controls.ComboBox>("LibraryServer").SelectedItem = row;
            await Ready();
            void Click(string key) => Control<System.Windows.Controls.Button>(key).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Click("LibraryOpenTrash");
            await Ready();
            RenderLibrary(window, "trash", 1010, 670);
            Require(Control<System.Windows.Controls.ListBox>("LibraryTrashList").Items.Count == 1 &&
                Control<System.Windows.Controls.Button>("LibraryRestore").IsEnabled, "offscreen trash list selects an owned item");
            Click("LibraryRestore");
            await Ready();
            var recovered = Item(await LibraryGet(server, id));
            Require(recovered.Versions.Length == 3 && Control<System.Windows.Controls.TextBlock>("LibraryTitle").Text == recovered.Name,
                "desktop restores an item deleted via MCP");
            RenderLibrary(window, "restored", 1010, 670);
            var again = Parse(await LibraryDelete(server, id, recovered.Revision, 3));
            await LibraryDeleteFolder(server, folderId);
            var restored = Item(await LibraryRestore(server, id, again.GetProperty("revision").GetInt32(), 3));
            Require(restored.FolderId == "", "MCP restores to global after the empty directory was removed");
            var last = Parse(await LibraryDelete(server, id, restored.Revision, 3));
            await LibraryPurge(server, id, last.GetProperty("revision").GetInt32(), 3);
            Require(Parse(await LibraryListTrash(server)).GetProperty("total").GetInt32() == 0 &&
                Parse(await LibrarySearch(server)).GetProperty("total").GetInt32() == 1 && !window.IsVisible,
                "MCP purge leaves other users' resources alone");
            await Ready();
        }
        finally { Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", previous); }
    }
}
