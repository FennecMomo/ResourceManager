using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckLibraryCollaborationMcp(MainWindow window, MainWindow.ServerTabRow row,
        string file, WorkspaceClient other, ServerBinding binding, WorkspaceSession session, string peer)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var info = ReadMcp(await ListServers()).GetProperty("servers").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == server);
        Require(info.GetProperty("supportsLibraryCollaboration").GetBoolean(), "collaboration capability advertised");
        row.SupportsLibraryCollaboration = false;
        await RejectMcp(LibraryListRequests(server), "library_collaboration_requires_server");
        row.SupportsLibraryCollaboration = true;

        var project = ReadMcp(await LibraryCreateFolder(server, "权限测试")).GetProperty("folder").GetProperty("id").GetString()!;
        await LibrarySetProjectMember(server, project, peer, true);
        var folder = ReadMcp(await LibraryListFolders(server)).GetProperty("folders").EnumerateArray().Single();
        Require(folder.GetProperty("canManageMembers").GetBoolean() &&
            folder.GetProperty("projectMembers")[0].GetString() == peer, "grant project permission and read membership");
        await LibrarySetProjectMember(server, project, peer, false);
        Require(ReadMcp(await LibraryListFolders(server)).GetProperty("folders")[0].GetProperty("projectMembers").GetArrayLength() == 0,
            "revoked member no longer appears");
        var own = ReadMcp(await LibraryPublish(server, file, "我的原件", "其他")).GetProperty("item");
        var ownId = own.GetProperty("id").GetString()!;
        var revision = own.GetProperty("revision").GetInt32();
        var foreign = await other.PublishLibraryAsync(binding, () => session, null, "另一设备原件", "其他", "", file, null, default);
        var detail = ReadMcp(await LibraryGet(server, foreign.Id));
        Require(ReadMcp(await LibrarySearch(server, mine: true)).GetProperty("total").GetInt32() == 1 &&
            ReadMcp(await LibrarySearch(server)).GetProperty("total").GetInt32() == 2 &&
            detail.GetProperty("canRequestEdit").GetBoolean() && !detail.GetProperty("canSetVisibility").GetBoolean(),
            "mine filters without hiding visible work from other devices by default");
        await RejectMcp(LibrarySetVisibility(server, foreign.Id, foreign.Revision, true), "只有上传者");
        var closed = ReadMcp(await LibrarySetVisibility(server, ownId, revision, true)).GetProperty("item");
        Require(closed.GetProperty("hidden").GetBoolean() &&
            !(await other.LibraryAsync(binding, session, default)).Any(i => i.Id == ownId), "closed item hidden from peer");
        await RejectMcp(LibrarySetVisibility(server, ownId, revision, false), "资源已更改");
        await LibrarySetVisibility(server, ownId, closed.GetProperty("revision").GetInt32(), false);
        Require((await other.LibraryAsync(binding, session, default)).Any(i => i.Id == ownId), "reopened item visible");

        await RejectMcp(LibraryProposeChange(server, foreign.Id, false, ""), "请填写修改意见");
        var sent = McpId(await LibraryProposeChange(server, foreign.Id, true, "申请"), "id");
        await LibraryProposeChange(server, foreign.Id, false, "更正说明");
        Require(ReadMcp(await LibraryListRequests(server, "sent")).GetProperty("total").GetInt32() == 2 &&
            ReadMcp(await LibraryListRequests(server)).GetProperty("total").GetInt32() == 0, "separate sent and pending");
        await RejectMcp(LibraryReviewRequests(server, [sent], true), "仅上传者");
        await RejectMcp(LibraryListRequests(server, "other"), "invalid_request_filter");
        await RejectMcp(LibraryReviewRequests(server, [], true), "请选择");
        var request = await other.ProposeLibraryChangeAsync(binding, session, ownId, new(true, "申请编辑"), default);
        var suggestion = await other.ProposeLibraryChangeAsync(binding, session, ownId, new(false, "修改意见"), default);
        Require(ReadMcp(await LibraryListRequests(server)).GetProperty("requests").GetArrayLength() == 2,
            "both incoming permission and suggestion listed");
        Require(ReadMcp(await LibraryReviewRequests(server, [request.Id, suggestion.Id], true)).GetProperty("reviewed").GetInt32() == 2 &&
            ReadMcp(await LibraryListRequests(server, "handled")).GetProperty("total").GetInt32() == 2 &&
            (await other.LibraryAsync(binding, session, default)).Single(i => i.Id == ownId).Editors.Contains(peer),
            "owner reviews selected requests and peer receives edit permission");
        await RejectMcp(LibraryReviewRequests(server, [request.Id], false), "请求已处理");
        Require(!window.IsVisible, "collaboration actions use the hidden test client");
    }
}
