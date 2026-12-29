using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public async Task GitProjectRightsAreIndependentOfLibraryAccessAndSurviveRestart()
    {
        using var space = new GitTestSpace();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var storeA = new NodeStore(space.Path("a"));
        var storeB = new NodeStore(space.Path("b"));
        var aId = storeA.GetSettings().Profile.DeviceId;
        var bId = storeB.GetSettings().Profile.DeviceId;
        using var a = new WorkspaceClient(storeA, "1.18.0");
        using var b = new WorkspaceClient(storeB, "1.18.0");
        var root = space.Path("office");
        string id;
        await using (var host = await Host.Start(root))
        {
            var binding = await Bind(a, host.Address);
            var s = await a.JoinAsync(binding, ct);
            var t = await b.JoinAsync(binding, ct);
            Assert.Contains(GitProject.Feature, (await a.InspectAsync(host.Address, ct)).Features!);
            var folder = host.Hub.SaveLibraryFolder(s.Token, aId, null, new("资源项目"));
            var p = await a.CreateProjectAsync(binding, s, new("设备工程", "示例", "main", folder.Id), ct);
            id = p.Id;
            Assert.Equal(aId, p.Owner);
            Assert.Equal(folder.Id, p.FolderId);
            Assert.Empty(await b.ProjectsAsync(binding, t, ct));
            Assert.Empty(await a.ProjectHistoryAsync(binding, s, id, 5, ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => a.CreateProjectAsync(binding, s, new("设备工程"), ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => a.CreateProjectAsync(binding, s, new("无效", "", "a..b"), ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => b.GetProjectGrantAsync(binding, t, id, ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => b.ProjectHistoryAsync(binding, t, id, 5, ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => b.SetProjectMemberAsync(binding, t, id, new(bId, "write", 1), ct));
            Assert.True(await b.RequestProjectAsync(binding, t, id, ct));
            Assert.Empty(await b.ProjectsAsync(binding, t, ct));
            var pending = Assert.Single(await a.ProjectsAsync(binding, s, ct));
            Assert.Equal("pending", pending.Role(bId));
            await Assert.ThrowsAsync<WorkspaceException>(() => a.SetProjectMemberAsync(binding, s, id, new(bId, "read", 1), ct));
            var read = await a.SetProjectMemberAsync(binding, s, id, new(bId, "read", pending.Revision), ct);
            Assert.False(Assert.Single(await b.ProjectsAsync(binding, t, ct)).CanPush(bId));
            var admin = await a.SetProjectMemberAsync(binding, s, id, new(bId, "admin", read.Revision), ct);
            await Assert.ThrowsAsync<WorkspaceException>(() => b.SetProjectMemberAsync(binding, t, id, new(aId, "none", admin.Revision), ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => b.ArchiveProjectAsync(binding, t, id, new(true, admin.Revision), ct));
            var transferred = await a.SetProjectMemberAsync(binding, s, id, new(bId, "owner", admin.Revision), ct);
            Assert.Equal("admin", transferred.Role(aId));
            Assert.Equal(bId, transferred.Owner);
            var archived = await b.ArchiveProjectAsync(binding, t, id, new(true, transferred.Revision), ct);
            Assert.Empty(await a.ProjectsAsync(binding, s, ct));
            await Assert.ThrowsAsync<WorkspaceException>(() => b.GetProjectGrantAsync(binding, t, id, ct));
            var restored = await b.ArchiveProjectAsync(binding, t, id, new(false, archived.Revision), ct);
            Assert.True(restored.CanPush(aId));
        }
        await using var reboot = await Host.Start(root);
        var next = await Bind(b, reboot.Address);
        var session = await b.JoinAsync(next, ct);
        var saved = Assert.Single(await b.ProjectsAsync(next, session, ct));
        Assert.Equal(id, saved.Id);
        Assert.Equal(bId, saved.Owner);
        Assert.True(saved.CanManage(aId));
        reboot.Hub.SetBlocked(bId, true);
        await Assert.ThrowsAsync<WorkspaceException>(() => b.ProjectsAsync(next, session, ct));
        Assert.True(File.Exists(Path.Combine(root, "uploads", "git", "repositories", id + ".git", "HEAD")));
    }
}
