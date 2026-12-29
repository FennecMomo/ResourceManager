using System.Security.Cryptography;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    [Fact]
    public async Task GitWorktreeUnityLfsRoundTripAndDivergence()
    {
        using var space = new GitTestSpace();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = stop.Token;
        await using var host = await Host.Start(space.Path("office"));
        var a = new NodeStore(space.Path("a"));
        var b = new NodeStore(space.Path("b"));
        using var first = new WorkspaceClient(a, "1.18.0");
        using var second = new WorkspaceClient(b, "1.18.0");
        var binding = await Bind(first, host.Address);
        var s = await first.JoinAsync(binding, ct);
        var t = await second.JoinAsync(binding, ct);
        var project = await first.CreateProjectAsync(binding, s, new("工程"), ct);
        var id = project.Id;
        await first.SetProjectMemberAsync(binding, s, id, new(b.GetSettings().Profile.DeviceId, "write", 1), ct);
        var author = new GitWorkspace(a, first, binding, s);
        var peer = new GitWorkspace(b, second, binding, t);
        var source = space.Path("示例 Unity");
        Directory.CreateDirectory(Path.Combine(source, "Assets"));
        Directory.CreateDirectory(Path.Combine(source, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(source, "Library"));
        File.WriteAllText(Path.Combine(source, "Library", "temp"), "do not add");
        File.WriteAllText(Path.Combine(source, "Assets", "未选中.txt"), "staged separately");
        var initial = await author.AttachAsync(id, source, true, ct);
        Assert.Equal("main", initial.Branch);
        Assert.Null(initial.Head);
        Assert.DoesNotContain(initial.Files, f => f.Path.StartsWith("Library/"));
        var original = RandomNumberGenerator.GetBytes(1_505_978);
        var fbx = "Assets/装配 模型.FBX";
        File.WriteAllBytes(Path.Combine(source, fbx), original);
        File.WriteAllText(Path.Combine(source, fbx + ".meta"), "metadata");
        await LocalGit(source, ct, "add", "--", "Assets/未选中.txt");
        await Assert.ThrowsAsync<ArgumentException>(() => author.CommitAsync(id, source, ["../other"], "bad", "", "main", ct));
        var edited = await author.CommitAsync(id, source, [".gitignore", ".gitattributes", fbx, fbx + ".meta"], "模型", "", "main", ct);
        Assert.Equal("A ", Assert.Single(edited.Files).Code);
        Assert.Contains("oid sha256:", await LocalGit(source, ct, "show", "HEAD:" + fbx));
        Assert.DoesNotContain("未选中", await LocalGit(source, ct, "ls-tree", "--name-only", "-r", "HEAD"));
        Assert.NotNull(edited.Head);
        await Assert.ThrowsAsync<InvalidOperationException>(() => author.PushAsync(id, source, "", "main", ct));
        var published = await author.PushAsync(id, source, edited.Head!, edited.Branch, ct);
        Assert.Equal(edited.Head, published.RemoteHead);
        var destination = space.Path("克隆");
        var copy = await peer.CloneAsync(id, destination, ct);
        Assert.True(copy.Clean);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(destination, fbx)));
        Assert.False(File.Exists(Path.Combine(destination, "Assets", "未选中.txt")));
        await Assert.ThrowsAsync<ArgumentException>(() => peer.CloneAsync(id, destination, ct));

        var note = "Assets/未选中.txt";
        var replacement = RandomNumberGenerator.GetBytes(1_143_213);
        File.WriteAllBytes(Path.Combine(source, fbx), replacement);
        var next = await author.CommitAsync(id, source, [note, fbx], "单独暂存的内容", edited.Head!, "main", ct);
        await author.PushAsync(id, source, next.Head!, "main", ct);
        Assert.Equal(1, (await peer.FetchAsync(id, destination, ct)).Behind);
        File.WriteAllText(Path.Combine(destination, "local.txt"), "keep me");
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.PullAsync(id, destination, copy.Head!, "main", ct));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(destination, "local.txt")));
        File.Delete(Path.Combine(destination, "local.txt"));
        var pulled = await peer.PullAsync(id, destination, copy.Head!, "main", ct);
        Assert.Equal(next.Head, pulled.Head);
        Assert.Equal(replacement, File.ReadAllBytes(Path.Combine(destination, fbx)));
        Assert.Equal("staged separately", File.ReadAllText(Path.Combine(destination, note)));
        File.WriteAllText(Path.Combine(destination, note), "theirs");
        File.WriteAllText(Path.Combine(source, note), "ours");
        var theirs = await peer.CommitAsync(id, destination, [note], "乙", pulled.Head!, "main", ct);
        var ours = await author.CommitAsync(id, source, [note], "甲", next.Head!, "main", ct);
        await author.PushAsync(id, source, ours.Head!, "main", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.PullAsync(id, destination, theirs.Head!, "main", ct));
        Assert.True((await peer.StatusAsync(id, destination, ct)).Diverged);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peer.PushAsync(id, destination, theirs.Head!, "main", ct));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(destination, note)));
        Assert.Equal(ours.Head, (await first.ProjectHistoryAsync(binding, s, id, 1, ct)).Single().Id);
    }

    [Fact]
    public async Task GitWorktreeAttachesWithoutReplacingExistingRemotesAndUnlinksLocally()
    {
        using var space = new GitTestSpace();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = stop.Token;
        await using var host = await Host.Start(space.Path("server"));
        var store = new NodeStore(space.Path("desktop"));
        using var client = new WorkspaceClient(store, "1.18.0");
        var binding = await Bind(client, host.Address);
        var s = await client.JoinAsync(binding, ct);
        var p = await client.CreateProjectAsync(binding, s, new("已有项目", "", "dev"), ct);
        var git = new GitWorkspace(store, client, binding, s);
        var id = p.Id;
        var work = Directory.CreateDirectory(space.Path("existing")).FullName;
        var clone = space.Path("copy");
        const string upstream = "https://example.invalid/team.git";
        await LocalGit(work, ct, "init", "-b", "dev");
        await LocalGit(work, ct, "remote", "add", "origin", upstream);
        await LocalGit(work, ct, "remote", "add", "rm-" + id[..10], upstream);
        File.WriteAllText(Path.Combine(work, ".gitignore"), "# custom");
        File.WriteAllText(Path.Combine(work, "app.cs"), "// test");
        await LocalGit(work, ct, "add", ".");
        await LocalGit(work, ct, "commit", "-m", "before binding");
        var head = await LocalGit(work, ct, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(work, "app.cs"), "// keep this edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => git.AttachAsync(id, work, true, ct));
        var linked = await git.AttachAsync(id, work, false, ct);
        Assert.EndsWith("-2", linked.Checkout.Remote);
        Assert.Equal(head, linked.Head);
        Assert.Equal(upstream, await LocalGit(work, ct, "remote", "get-url", "origin"));
        Assert.Equal("# custom", File.ReadAllText(Path.Combine(work, ".gitignore")));
        Assert.False(File.Exists(Path.Combine(work, ".gitattributes")));
        var pushed = await git.PushAsync(id, work, head, "dev", ct);
        Assert.Equal(head, pushed.RemoteHead);
        Directory.CreateDirectory(clone);
        var copy = await git.CloneAsync(id, clone, ct);
        Assert.Equal(head, copy.Head);
        Assert.Equal("// test", File.ReadAllText(Path.Combine(clone, "app.cs")));
        Assert.Equal(2, new NodeStore(store.DataDirectory).ProjectCheckouts(binding.ServerId, id).Length);
        await LocalGit(work, ct, "remote", "set-url", "--push", linked.Checkout.Remote, upstream);
        await Assert.ThrowsAsync<InvalidOperationException>(() => git.PushAsync(id, work, head, "dev", ct));
        await git.UnlinkAsync(id, work, ct);
        Assert.Equal(clone, Assert.Single(store.ProjectCheckouts(binding.ServerId, id)).Path);
        Assert.Equal("// keep this edit", File.ReadAllText(Path.Combine(work, "app.cs")));
        Assert.Equal(head, await LocalGit(work, ct, "rev-parse", "HEAD"));
        Assert.Equal(upstream, await LocalGit(work, ct, "remote", "get-url", "origin"));
        Assert.Equal(id, Assert.Single(await client.ProjectsAsync(binding, s, ct)).Id);
    }
}
