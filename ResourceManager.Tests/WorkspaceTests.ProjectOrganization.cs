using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public void ProjectOrganizationBackwardsCompatibilityAndPersonalOverrides()
    {
        var legacy = JsonSerializer.Deserialize<GitProject>(
            """{"id":"4ab803ec89fe472eb7e5206488deab1d","name":"原工程","description":"","defaultBranch":"main","owner":"a","members":[],"revision":1}""",
            WorkspaceProtocol.Json)!;
        Assert.Equal("", legacy.TeamDirectory);
        Assert.Equal("", legacy.TeamAlias);
        Assert.Equal(0, legacy.OrganizationRevision);
        var team = legacy with { TeamAlias = "装配工作站", TeamDirectory = "学校/机械" };
        using var scope = new Space();
        var first = new NodeStore(scope.Path("profile"));
        var mine = first.SavePersonalProject("office", team.Id, new("  工位 A ", @" 我用的 \ 项目 / 甲 "));
        var saved = new NodeStore(first.DataDirectory).PersonalProjects("office").Single();
        Assert.Equal(mine, saved.Value);
        Assert.Empty(first.PersonalProjects("other-server"));
        Assert.Empty(new NodeStore(scope.Path("other-profile")).PersonalProjects("office"));
        var view = new ProjectPresentation(team, saved.Value);
        Assert.Equal("工位 A", view.DisplayName);
        Assert.Equal("我用的/项目/甲", view.Directory);
        Assert.True(view.Matches("装配") && view.Matches("工位 A") && view.Matches("原工程") && view.Matches("甲"));
        Assert.True(view.InDirectory("我用的/项目"));
        Assert.False(view.InDirectory("我用的/项"));
        Assert.Equal(["我用的", "我用的/项目", "我用的/项目/甲"], ProjectOrganization.Parents(view.Directory).ToArray());
        Assert.Equal("学校/机械", new ProjectPresentation(team, new("本机别名")).Directory);
        Assert.Equal("装配工作站", new ProjectPresentation(team, new("", "我的目录")).DisplayName);
        Assert.Equal("原工程", new ProjectPresentation(legacy, new()).DisplayName);
        var unfiled = new ProjectPresentation(team, first.SavePersonalProject("office", team.Id, new("", "")));
        Assert.True(unfiled.InDirectory("") && unfiled.InDirectory(null));
        Assert.False(unfiled.InDirectory("学校"));
        first.SavePersonalProject("office", team.Id, new());
        Assert.Empty(first.PersonalProjects("office"));
        foreach (var invalid in new[] { "/root", "..", "a/../b", "a//b", "a/./b", "a/", "未分类/a",
                     "a/b/c/d/e/f/g/h/i", new string('x', 65) })
            Assert.Throws<ArgumentException>(() => ProjectOrganization.Directory(invalid));
        Assert.Throws<ArgumentException>(() => ProjectOrganization.Alias("换\n行"));
    }

    [Fact]
    public async Task ProjectOrganizationRestrictsTeamEditsAndKeepsTransfersAndResourceLinks()
    {
        using var scope = new GitTestSpace();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        var author = new NodeStore(scope.Path("a"));
        var member = new NodeStore(scope.Path("b"));
        var owner = author.GetSettings().Profile.DeviceId;
        var device = member.GetSettings().Profile.DeviceId;
        using var a = new WorkspaceClient(author, "1.18.2");
        using var b = new WorkspaceClient(member, "1.18.2");
        var root = scope.Path("server");
        string id;
        await using (var host = await Host.Start(root))
        {
            var binding = await Bind(a, host.Address);
            Assert.Contains(ProjectOrganization.Feature, (await a.InspectAsync(host.Address, ct)).Features!);
            var sa = await a.JoinAsync(binding, ct);
            var sb = await b.JoinAsync(binding, ct);
            var folder = host.Hub.SaveLibraryFolder(sa.Token, owner, null, new("工位资源"));
            var p = await a.CreateProjectAsync(binding, sa,
                new("git-origin", FolderId: folder.Id, TeamAlias: " 团队工程 ", TeamDirectory: @"校区\机器人"), ct);
            id = p.Id;
            var remote = GitProject.Remote(binding, id);
            Assert.Equal("团队工程", p.TeamAlias);
            Assert.Equal("校区/机器人", p.TeamDirectory);
            await Assert.ThrowsAsync<WorkspaceException>(() => b.OrganizeProjectAsync(binding, sb, id, new("", "", 0), ct));
            var read = await a.SetProjectMemberAsync(binding, sa, id, new(device, "read", p.Revision), ct);
            var my = member.SavePersonalProject(binding.ServerId, id, new("我的测试工程", "私有目录"));
            var mine = new ProjectPresentation(Assert.Single(await b.ProjectsAsync(binding, sb, ct)), my);
            Assert.Equal("我的测试工程", mine.DisplayName);
            var payload = JsonSerializer.Serialize(await a.ProjectsAsync(binding, sa, ct), WorkspaceProtocol.Json);
            Assert.DoesNotContain(JsonSerializer.Serialize(my.Directory), payload);
            Assert.DoesNotContain(JsonSerializer.Serialize(my.Alias), payload);
            await Assert.ThrowsAsync<WorkspaceException>(() => b.OrganizeProjectAsync(binding, sb, id, new("越权", "", 0), ct));
            var writer = await a.SetProjectMemberAsync(binding, sa, id, new(device, "write", read.Revision), ct);
            await Assert.ThrowsAsync<WorkspaceException>(() => b.OrganizeProjectAsync(binding, sb, id, new("越权", "", 0), ct));
            var admin = await a.SetProjectMemberAsync(binding, sa, id, new(device, "admin", writer.Revision), ct);
            var connection = await b.GitConnectionAsync(binding, sb, id, ct);
            var changed = await b.OrganizeProjectAsync(binding, sb, id, new("公共名称", "团队/装配", p.OrganizationRevision), ct);
            Assert.Equal(1, changed.OrganizationRevision);
            Assert.Equal(admin.Revision, changed.Revision);
            Assert.Equal("git-origin", changed.Name);
            Assert.Equal(folder.Id, changed.FolderId);
            Assert.Equal(remote, GitProject.Remote(binding, changed.Id));
            var work = Directory.CreateDirectory(scope.Path("transport")).FullName;
            (await connection.RunAsync(work, ct, "ls-remote", connection.Url)).Require();
            await Assert.ThrowsAsync<WorkspaceException>(() => a.OrganizeProjectAsync(binding, sa, id, new("过期", "", 0), ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => a.OrganizeProjectAsync(binding, sa, id, new("无效", "../bad", 1), ct));
            var current = Assert.Single(await a.ProjectsAsync(binding, sa, ct));
            Assert.Equal("公共名称", new ProjectPresentation(current, new()).DisplayName);
            Assert.Equal("我的测试工程", new ProjectPresentation(current, my).DisplayName);
            Assert.Equal("团队/装配", current.TeamDirectory);
            var archived = await a.ArchiveProjectAsync(binding, sa, id, new(true, changed.Revision), ct);
            await Assert.ThrowsAsync<WorkspaceException>(() => a.OrganizeProjectAsync(binding, sa, id, new("", "", 1), ct));
            await a.ArchiveProjectAsync(binding, sa, id, new(false, archived.Revision), ct);
        }
        await using var restarted = await Host.Start(root);
        var next = await Bind(b, restarted.Address);
        var session = await b.JoinAsync(next, ct);
        var after = Assert.Single(await b.ProjectsAsync(next, session, ct));
        Assert.Equal(id, after.Id);
        Assert.Equal("团队/装配", after.TeamDirectory);
        Assert.Equal("私有目录", member.PersonalProjects(next.ServerId)[id].Directory);
        var reset = await b.OrganizeProjectAsync(next, session, id, new("", "", after.OrganizationRevision), ct);
        Assert.Equal("git-origin", new ProjectPresentation(reset, new()).DisplayName);
    }
}
