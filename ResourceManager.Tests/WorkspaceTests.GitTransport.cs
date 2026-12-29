using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    // Git writes loose objects read-only on Windows. Never follow links during fixture cleanup.
    private sealed class GitTestSpace : IDisposable
    {
        private readonly Space space = new();
        public string Path(string name) => space.Path(name);
        public void Dispose()
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(Path(".")).EnumerateFiles("*", options))
                if (file.IsReadOnly) file.IsReadOnly = false;
            space.Dispose();
        }
    }

    private static async Task<string> LocalGit(string path, CancellationToken ct, params string[] args)
    {
        var start = GitTools.Command(path, ["-c", "user.name=测试用户", "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false", "-c", "core.hooksPath=" + Path.Combine(path, ".git", "no-hooks"), .. args]);
        return (await GitTools.RunAsync(start, ct)).Require();
    }

    [Fact]
    public async Task GitProjectNativePushCloneLfsAndRevocation()
    {
        using var space = new GitTestSpace();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        var ct = timeout.Token;
        var storeA = new NodeStore(space.Path("author"));
        var storeB = new NodeStore(space.Path("reader"));
        var aId = storeA.GetSettings().Profile.DeviceId;
        var bId = storeB.GetSettings().Profile.DeviceId;
        using var a = new WorkspaceClient(storeA, "1.18.0");
        using var b = new WorkspaceClient(storeB, "1.18.0");
        var root = space.Path("office");
        await using var host = await Host.Start(root);
        var binding = await Bind(a, host.Address);
        var s = await a.JoinAsync(binding, ct);
        var t = await b.JoinAsync(binding, ct);
        var p = await a.CreateProjectAsync(binding, s, new("大文件工程"), ct);
        var id = p.Id;
        var read = await a.SetProjectMemberAsync(binding, s, id, new(bId, "read", p.Revision), ct);
        var primary = Directory.CreateDirectory(space.Path("初始 工程")).FullName;
        var other = space.Path("另一台设备");
        var source = await a.GitConnectionAsync(binding, s, id, ct);
        var reader = await b.GitConnectionAsync(binding, t, id, ct);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var refs = source.Url + "/info/refs?service=git-upload-pack";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(refs, ct)).StatusCode);
        var grant = await a.GetProjectGrantAsync(binding, s, id, ct);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(aId + ":" + grant.Password)));
        var unrelated = await a.CreateProjectAsync(binding, s, new("独立项目"), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(refs.Replace(id, unrelated.Id), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(refs, ct)).StatusCode);
        var lfs = source.Url + "/info/lfs/objects/";
        var invalidOid = new string('a', 64);
        async Task<string> ObjectLink(string? forwarded)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, lfs + "batch");
            request.Content = JsonContent.Create(new { operation = "upload", objects = new[] { new { oid = invalidOid, size = 3 } } });
            if (forwarded != null) request.Headers.Add("X-Forwarded-Proto", forwarded);
            using var reply = await http.SendAsync(request, ct);
            reply.EnsureSuccessStatusCode();
            var batch = await reply.Content.ReadFromJsonAsync<JsonElement>(ct);
            return batch.GetProperty("objects")[0].GetProperty("actions").GetProperty("upload").GetProperty("href").GetString()!;
        }
        var target = lfs + invalidOid + "?size=3";
        Assert.Equal(target, await ObjectLink(null));
        Assert.Equal(target.Replace("http://", "https://"), await ObjectLink("https"));
        Assert.Equal(target, await ObjectLink("other"));
        using var invalid = new ByteArrayContent([1, 2, 3]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.PutAsync(lfs + invalidOid + "?size=3", invalid, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(lfs + invalidOid, ct)).StatusCode);

        await LocalGit(primary, ct, "init", "-b", "main");
        await LocalGit(primary, ct, "lfs", "install", "--local", "--skip-repo");
        await File.WriteAllTextAsync(Path.Combine(primary, ".gitattributes"), "*.fbx filter=lfs diff=lfs merge=lfs -text\n", ct);
        var data = RandomNumberGenerator.GetBytes(2_300_137);
        await File.WriteAllBytesAsync(Path.Combine(primary, "零件.fbx"), data, ct);
        await LocalGit(primary, ct, "add", ".");
        await LocalGit(primary, ct, "commit", "-m", "第一版");
        Assert.Contains("oid sha256:", await LocalGit(primary, ct, "show", "HEAD:零件.fbx"));
        await LocalGit(primary, ct, "remote", "add", "office", source.Url);
        (await source.RunAsync(primary, ct, "lfs", "push", "--all", "office", "main")).Require();
        (await source.RunAsync(primary, ct, "push", "office", "HEAD:refs/heads/main")).Require();
        Assert.Equal("第一版", Assert.Single(await b.ProjectHistoryAsync(binding, t, id, 10, ct)).Message);
        Assert.Equal("第一版", Assert.Single(await b.ProjectsAsync(binding, t, ct)).Tip?.Message);
        (await reader.RunAsync(space.Path("."), ct, "clone", "--", reader.Url, other)).Require();
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(other, "零件.fbx"), ct));
        var oid = Convert.ToHexStringLower(SHA256.HashData(data));
        Assert.Equal(data, await http.GetByteArrayAsync(lfs + oid, ct));
        Assert.DoesNotContain("Authorization", await File.ReadAllTextAsync(Path.Combine(other, ".git", "config"), ct));
        await File.WriteAllTextAsync(Path.Combine(other, "改动.txt"), "change", ct);
        await LocalGit(other, ct, "add", ".");
        await LocalGit(other, ct, "commit", "-m", "第二版");
        Assert.NotEqual(0, (await reader.RunAsync(other, ct, "push", "origin", "HEAD:refs/heads/main")).ExitCode);
        var write = await a.SetProjectMemberAsync(binding, s, id, new(bId, "write", read.Revision), ct);
        reader = await b.GitConnectionAsync(binding, t, id, ct);
        (await reader.RunAsync(other, ct, "push", "origin", "HEAD:refs/heads/main")).Require();
        Assert.Equal(2, (await b.ProjectHistoryAsync(binding, t, id, 20, ct)).Length);
        await a.SetProjectMemberAsync(binding, s, id, new(bId, "none", write.Revision), ct);
        Assert.NotEqual(0, (await reader.RunAsync(other, ct, "fetch", "origin")).ExitCode);
        Assert.Empty(await b.ProjectsAsync(binding, t, ct));
        var valid = await a.GitConnectionAsync(binding, s, id, ct);
        host.Hub.SetBlocked(aId, true);
        Assert.NotEqual(0, (await valid.RunAsync(primary, ct, "ls-remote", valid.Url)).ExitCode);
    }
}
