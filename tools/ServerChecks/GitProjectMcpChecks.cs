using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckGitMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store,
        WorkspaceClient other, WorkspaceSession session, string root)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var self = store.GetSettings().Profile.DeviceId;
        var otherId = row.Members.Single(m => m.DeviceId != self).DeviceId;
        var tools = ReadMcp(await GetCapabilities("Git 项目")).GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).ToArray();
        Require(tools.Length == 15 && tools.All(t => t.StartsWith("resource_manager_project_")), "Git project tools searchable by category");
        Require(ReadMcp(await GetCapabilities("Git 克隆")).GetProperty("tools")[0].GetProperty("name").GetString() ==
            "resource_manager_project_clone", "clone action discoverable");
        await RejectMcp(ProjectList("not-bound"), "server_not_found");
        row.SupportsGitProjects = false;
        await RejectMcp(ProjectList(server), "projects_require_server_0.13.0_and_git");
        row.SupportsGitProjects = true;
        var empty = ReadMcp(await ProjectList(server));
        Require(empty.GetProperty("total").GetInt32() == 0 && empty.GetProperty("hasGit").GetBoolean() &&
            empty.GetProperty("hasLfs").GetBoolean(), "prerequisites available");
        var theirs = await other.CreateProjectAsync(row.Binding, session, new("团队源码"), default);
        Require(ReadMcp(await ProjectList(server)).GetProperty("total").GetInt32() == 0, "nonmember sees no private metadata");
        await RejectMcp(ProjectHistory(server, theirs.Id), "无权");
        var path = Path.Combine(root, "只读");
        await RejectMcp(ProjectClone(server, theirs.Id, path), "没有相应");
        Require(!Directory.Exists(path), "no directory created for unauthorized clone");
        Require(ReadMcp(await ProjectRequestAccess(server, theirs.Id)).GetProperty("requested").GetBoolean(), "access request submitted");
        await RejectMcp(ProjectHistory(server, theirs.Id), "无权");
        var pending = (await other.ProjectsAsync(row.Binding, session, default)).Single();
        var reader = await other.SetProjectMemberAsync(row.Binding, session, pending.Id, new(self, "read", pending.Revision), default);
        await RejectMcp(ProjectArchive(server, theirs.Id, true, reader.Revision), "无权");
        await RejectMcp(ProjectSetMember(server, theirs.Id, self, "write", reader.Revision), "无权");
        var visible = ReadMcp(await ProjectList(server, "团队")).GetProperty("projects")[0];
        Require(visible.GetProperty("role").GetString() == "read" && !visible.GetProperty("canPush").GetBoolean(), "read-only permissions reflected");
        var firstClone = ReadMcp(await ProjectClone(server, theirs.Id, path));
        Require(firstClone.GetProperty("branch").GetString() == theirs.DefaultBranch &&
            firstClone.GetProperty("head").GetString() == "", "empty clone uses the project default branch");
        await RejectMcp(ProjectPush(server, theirs.Id, path, "", "main"), "没有相应");
        await ProjectUnlink(server, theirs.Id, path);
        await RejectMcp(ProjectOrganize(server, theirs.Id, "team", alias: "未授权", organizationRevision: 0), "无权");
        var personal = ReadMcp(await ProjectOrganize(server, theirs.Id, "personal", "独立备注", "我的/试用")).GetProperty("project");
        Require(personal.GetProperty("displayName").GetString() == "独立备注" && !personal.GetProperty("canOrganizeTeam").GetBoolean(),
            "read member can organize locally only");
        Require(ReadMcp(await ProjectList(server, "独立备注", directory: "我的")).GetProperty("total").GetInt32() == 1 &&
            ReadMcp(await ProjectList(server, directory: "我")).GetProperty("total").GetInt32() == 0, "alias and exact directory recursion");
        await RejectMcp(ProjectOrganize(server, theirs.Id, "personal", directory: "", inheritDirectory: true), "invalid_organization");
        await RejectMcp(ProjectOrganize(server, theirs.Id, "personal", directory: "../private"), "目录");
        await RejectMcp(ProjectOrganize(server, theirs.Id, "other", alias: "x"), "invalid_organization");

        window.Tabs.SelectedItem = window.LibraryTab;
        await Until(() => window.LibraryTab.IsEnabled);
        window.LibraryServer.SelectedItem = row;
        await Until(() => window.LibraryTab.IsEnabled);
        window.LibraryTree.Items.OfType<TreeViewItem>().Single(n => n.Tag is MainWindow.GitProjectsKey).IsSelected = true;
        var view = window.Projects;
        await Until(() => !view.Busy);
        view.Create();
        view.ProjectName.Text = "界面草稿";
        await RejectMcp(ProjectCreate(server, "不能覆盖"), "project_busy_or_unsaved");
        Require(view.ProjectName.Text == "界面草稿" && ReadMcp(await ProjectList(server)).GetProperty("total").GetInt32() == 1,
            "unsaved WPF edit survives MCP request while reads work");
        view.Discard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var project = ReadMcp(await ProjectCreate(server, "装配控制", "控制模块")).GetProperty("project");
        var id = project.GetProperty("id").GetString()!;
        Require(project.GetProperty("canManage").GetBoolean() && project.GetProperty("owner").GetString() == self &&
            view.Catalog.Items.Count == 2 && !view.Busy, "create refreshes open project view");
        await RejectMcp(ProjectOrganize(server, id, "team", alias: "改名"), "organizationRevision");
        var labels = ReadMcp(await ProjectOrganize(server, id, "team", "团队控制", "校区/控制", organizationRevision: 0))
            .GetProperty("project");
        Require(labels.GetProperty("name").GetString() == "装配控制" &&
            labels.GetProperty("teamDirectory").GetString() == "校区/控制" &&
            labels.GetProperty("organizationRevision").GetInt32() == 1 && labels.GetProperty("revision").GetInt32() == 1,
            "shared project labels independently versioned");
        await RejectMcp(ProjectOrganize(server, id, "team", alias: "过期", organizationRevision: 0), "已更新");
        row.SupportsProjectOrganization = false;
        await RejectMcp(ProjectOrganize(server, id, "team", alias: "旧服务器", organizationRevision: 1), "requires_server");
        await RejectMcp(ProjectCreate(server, "不可静默忽略", teamDirectory: "共享目录"), "requires_server");
        var localLabels = ReadMcp(await ProjectOrganize(server, id, "personal", "我用的", "")).GetProperty("project");
        Require(localLabels.GetProperty("directory").GetString() == "" &&
            ReadMcp(await ProjectList(server, directory: "")).GetProperty("total").GetInt32() == 1,
            "legacy server permits local unfiled");
        row.SupportsProjectOrganization = true;
        var inherited = ReadMcp(await ProjectOrganize(server, id, "personal", alias: "", inheritDirectory: true)).GetProperty("project");
        Require(inherited.GetProperty("displayName").GetString() == "团队控制" &&
            inherited.GetProperty("directory").GetString() == "校区/控制" &&
            inherited.GetProperty("personalDirectory").ValueKind == JsonValueKind.Null, "restore team defaults via MCP");
        var result = ReadMcp(await ProjectSetMember(server, id, otherId, "write", 1)).GetProperty("project");
        Require(result.GetProperty("revision").GetInt32() == 2 && result.GetProperty("members").GetArrayLength() == 2, "member assigned once");
        await RejectMcp(ProjectArchive(server, id, true, 1), "已变更");
        await RejectMcp(ProjectSetMember(server, id, otherId, "none", 1), "已变更");
        Require(ReadMcp(await ProjectList(server, offset: 1, limit: 1)).GetProperty("projects").GetArrayLength() == 1,
            "paginated project list");
        var source = Directory.CreateDirectory(Path.Combine(root, "工作区 A")).FullName;
        var clone = Path.Combine(root, "工作区 B");
        const string asset = "模型.fbx";
        var bytes = new byte[1024032];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(source, asset), bytes);
        File.WriteAllText(Path.Combine(source, "草稿.txt"), "暂不上传");
        await RejectMcp(ProjectAttach(server, id, source), "仓库根目录");
        var initial = ReadMcp(await ProjectAttach(server, id, source, true));
        Require(initial.GetProperty("head").GetString() == "" && initial.GetProperty("branch").GetString() == "main" &&
            initial.GetProperty("total").GetInt32() == 4, "initialize retains user files and supplies templates");
        var status = ReadMcp(await ProjectStatus(server, id, source, offset: 1, limit: 2));
        Require(status.GetProperty("files").GetArrayLength() == 2 && status.GetProperty("total").GetInt32() == 4, "paginated status");
        await RejectMcp(ProjectCommit(server, id, source, [], "不允许空选择", "", "main"), "files");
        await RejectMcp(ProjectCommit(server, id, source, ["*"], "不允许通配符", "", "main"), "逐项");
        await RejectMcp(ProjectCommit(server, id, source, [asset], "旧分支", "", "wrong"), "分支或提交");
        var first = ReadMcp(await ProjectCommit(server, id, source, [".gitattributes", ".gitignore", asset], "首版模型", "", "main"));
        var head = first.GetProperty("head").GetString()!;
        Require(first.GetProperty("files")[0].GetProperty("path").GetString() == "草稿.txt" &&
            ReadMcp(await ProjectHistory(server, id, source)).GetProperty("commits")[0].GetProperty("id").GetString() == head &&
            ReadMcp(await ProjectHistory(server, id)).GetProperty("commits").GetArrayLength() == 0, "scoped local commit never pushes");
        await RejectMcp(ProjectPush(server, id, source, "", "main"), "分支或提交");
        var pushed = ReadMcp(await ProjectPush(server, id, source, head, "main"));
        Require(pushed.GetProperty("remoteHead").GetString() == head &&
            ReadMcp(await ProjectHistory(server, id)).GetProperty("commits")[0].GetProperty("message").GetString() == "首版模型", "push verified on server");
        var second = ReadMcp(await ProjectClone(server, id, clone));
        Require(second.GetProperty("clean").GetBoolean() && !File.Exists(Path.Combine(clone, "草稿.txt")) &&
            File.ReadAllBytes(Path.Combine(clone, asset)).SequenceEqual(bytes), "clone verifies binary and excludes local draft");
        var next = McpId(await ProjectCommit(server, id, source, ["草稿.txt"], "补充说明", head, "main"), "head");
        await ProjectPush(server, id, source, next, "main");
        Require(ReadMcp(await ProjectFetch(server, id, clone)).GetProperty("behind").GetInt32() == 1 &&
            !File.Exists(Path.Combine(clone, "草稿.txt")), "fetch does not rewrite files");
        await RejectMcp(ProjectPull(server, id, clone, next, "main"), "分支或提交");
        Require(McpId(await ProjectPull(server, id, clone, head, "main"), "head") == next &&
            File.ReadAllText(Path.Combine(clone, "草稿.txt")) == "暂不上传", "fast-forward pull with expected head");
        var current = ReadMcp(await ProjectList(server, id)).GetProperty("projects")[0];
        Require(current.GetProperty("checkouts").GetArrayLength() == 2 && !current.GetRawText().Contains("password") &&
            !current.GetRawText().Contains("Authorization"), "local paths without credentials");
        await ProjectUnlink(server, id, source);
        await RejectMcp(ProjectStatus(server, id, source), "先将此工作目录关联");
        var existing = ReadMcp(await ProjectAttach(server, id, source));
        Require(existing.GetProperty("head").GetString() == next, "reconnect existing repository");
        var rev = current.GetProperty("revision").GetInt32();
        var archived = ReadMcp(await ProjectArchive(server, id, true, rev)).GetProperty("project");
        await RejectMcp(ProjectHistory(server, id), "无权");
        Require(archived.GetProperty("archived").GetBoolean() && !archived.GetProperty("canPush").GetBoolean(), "owner archives safely");
        await ProjectArchive(server, id, false, archived.GetProperty("revision").GetInt32());
        Require(ReadMcp(await ProjectHistory(server, id)).GetProperty("commits").GetArrayLength() == 2 &&
            !view.Busy && !window.IsVisible, "restore preserves both commits without activating a window");
    }
}
