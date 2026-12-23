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
        }
        finally { Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", previous); }
    }
}
