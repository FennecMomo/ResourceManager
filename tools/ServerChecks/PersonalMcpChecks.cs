using System.IO;
using System.Text.Json;
using ModelContextProtocol;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private sealed class TestBridge : IAsyncDisposable
    {
        private const string Target = "RESOURCEMANAGER_CLIENT_PID";
        private readonly string? previous = Environment.GetEnvironmentVariable(Target);
        private readonly LocalAiBridge pipe;
        internal TestBridge(MainWindow window)
        {
            pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
            Environment.SetEnvironmentVariable(Target, Environment.ProcessId.ToString());
        }
        public async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable(Target, previous);
            await pipe.DisposeAsync();
        }
    }

    private static JsonElement ReadMcp(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static string McpId(string value, string name) => ReadMcp(value).GetProperty(name).GetString()!;
    private static async Task RejectMcp(Task<string> action, string expected)
    {
        try { await action; throw new Exception("expected error " + expected); }
        catch (McpException ex) { Require(ex.Message.Contains(expected), $"MCP error {expected}: {ex.Message}"); }
    }

    private static async Task CheckPersonalMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var peer = Guid.NewGuid().ToString("N");
        var owner = store.GetSettings().Profile.DeviceId;
        store.UpsertPeer(new(peer, "127.0.0.1", 1, "测试", null, null));
        store.SavePeerCapabilities(peer, [NodeDefaults.ChatCapability]);
        await SetDeviceNote(peer, "试验机");
        Require(store.GetPeerNote(peer) == "试验机", "device note saved");
        await SetDeviceNote(peer, "");
        Require(store.GetPeerNote(peer) == "", "clear note");
        var parent = McpId(await CreateGroup("装配"), "groupId");
        var child = McpId(await CreateGroup("X1", parent), "groupId");
        await RejectMcp(MoveGroup(parent, child), "子分组");
        await RejectMcp(DeleteGroup("default", true), "默认组");
        await RenameGroup(child, "模块");
        await SetGroupPermission(parent, "AllowList", [peer]);
        await SetGroupPermission(child, "Inherit");
        await SetServerPublication(server, "group", parent, false);
        var resource = store.AddResource(source, PublishMode.Reference, groupId: child);
        await RefreshPublications();
        var permission = ReadMcp(await GetPublicationPermissions("resource", resource.Id));
        Require(permission.GetProperty("access").GetString() == "Inherit" &&
            permission.GetProperty("effectiveAllowedDeviceIds")[0].GetString() == peer &&
            permission.GetProperty("sourceGroupId").GetString() == parent &&
            !permission.GetProperty("servers").EnumerateArray().Single(s => s.GetProperty("serverId").GetString() == server)
                .GetProperty("enabled").GetBoolean(), "inherited ACL and server scope");
        await MoveGroup(child);
        Require(store.GetResourceGroups().Single(g => g.Id == child) is { Name: "模块", ParentId: null }, "move to root");
        await MoveGroup(child, parent);
        Require(ReadMcp(await GetPublicationPermissions("group", parent)).GetProperty("subtree")
            .GetProperty("resources")[0].GetProperty("id").GetString() == resource.Id, "inspect impact before deleting");
        await DeleteGroup(parent, false);
        Require(store.GetResource(resource.Id)?.GroupId == "default" && File.Exists(source), "keep publication in default group");
        var temp = McpId(await CreateGroup("临时"), "groupId");
        var managed = store.AddResource(source, PublishMode.Copy, groupId: temp);
        await DeleteGroup(temp, true);
        Require(store.GetResource(managed.Id) is null && !File.Exists(managed.SourcePath) && File.Exists(source),
            "revoke copy and leave source intact");

        var stamp = DateTimeOffset.UtcNow;
        store.AcceptChatMessage(new("fixture", Guid.NewGuid().ToString("N"), peer, owner, stamp, "Text", "收件"), "测试", null, stamp);
        var queued = store.QueueChatMessage(peer, "Text", "排队", null, null, stamp.AddSeconds(1));
        var card = store.QueueChatMessage(peer, "Resource", null, resource.Id, resource.Name, stamp.AddSeconds(2));
        Require(ReadMcp(await ListMessages(peer, 1, 1)).GetProperty("messages")[0].GetProperty("messageId").GetString() == queued.MessageId &&
            store.GetChatConversations().Single().Unread == 1, "history offset from newest without read receipt");
        await MarkConversationRead(peer);
        Require(store.GetChatConversations().Single().Unread == 0, "explicit mark read");
        Require(McpId(await GetMessageResource(peer, card.MessageId, true), "path") == source, "own card resolves verified path");
        await RejectMcp(DownloadMessageResource(peer, card.MessageId, Path.GetDirectoryName(source)!), "message_resource_not_found");
        await CancelMessage(peer, queued.MessageId);
        Require(store.GetChatMessage(peer, queued.MessageId, true)?.State == "Canceled", "canceled queued message");
        await ClearConversation(peer);
        Require(store.GetChatMessages(peer).Count == 0 && File.Exists(source), "clear local chat");
        await CleanPrivateCopies();
        await RejectMcp(CancelPrivateResourceOperation("missing"), "not_running");
        await RemoveDevice(peer, false);
        Require(store.GetPeer(peer) is null && store.GetPeerNote(peer) == "", "device removal");
        await RejectMcp(SetDeviceNote(peer, "不能重建"), "device_not_found");

        var job = McpId(await UploadToServer(server, source, "Private"), "jobId");
        await Until(() => store.GetUploads().Any(u => u.Id == job && u.Status == "已完成")
            && row.Catalogs.Any(c => c.Owner == owner && c.Catalog.Resources.Any(r => r.Id == job)));
        Require(McpId(await GetStoredPermission(server, job), "access") == "Private", "server confirmed ownership and access");
        var target = Path.GetDirectoryName(source)!;
        await RejectMcp(DownloadResource("server", owner, job, target, server, "../escape.txt"), "文件名");
        var download = McpId(await DownloadResource("server", owner, job, target, server, "另存.txt"), "jobId");
        await Until(() => store.GetDownload(download)?.Status == "已完成");
        await RemoveDownload(download);
        Require(store.GetDownload(download) is null && File.ReadAllText(Path.Combine(target, "另存.txt")) == File.ReadAllText(source),
            "task deleted, named output preserved");
        await RejectMcp(RemoveUpload(window.Servers.Single(s => s != row).Binding.Id, job), "upload_not_found");
        await RemoveUpload(server, job);
        Require(store.GetUploads().All(u => u.Id != job) && File.Exists(source) &&
            !row.Catalogs.Any(c => c.Catalog.Resources.Any(r => r.Id == job)), "owned upload removed, local source intact");
    }
}
