using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    private static SoftwareUpdate ExampleSoftware(string exe) => new(SoftwareUpdate.IdFor("Desk", exe), "Desk", exe,
        "桌面应用", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "测试发行包",
        "1.2.0.0", "automatic", "fixture");

    [Fact]
    public async Task SoftwareUpdateIdentitySourceAndPolicyArePerInstallation()
    {
        using var space = new Space();
        var path = space.Path("程序甲/Desk.exe");
        var another = space.Path("程序乙/Desk.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(typeof(NodeStore).Assembly.Location, path);
        var example = ExampleSoftware(path);
        var request = new SoftwareRequest(1, "register", AppId: "Desk", ExePath: path, ServerIdentity: example.ServerIdentity,
            ResourceName: example.ResourceName, ItemId: example.ItemId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SoftwareUpdate.RegisterAsync(request, another, default));
        await Assert.ThrowsAsync<ArgumentException>(() => SoftwareUpdate.RegisterAsync(request with { ItemId = "bad" }, path, default));
        var app = await SoftwareUpdate.RegisterAsync(request, path, default);
        var data = space.Path("node");
        var store = new NodeStore(data);
        store.SaveSoftwareUpdate(app);
        var second = ExampleSoftware(another) with { Policy = "download" };
        store.SaveSoftwareUpdate(second);
        store.SaveSoftwareUpdate(app with { Policy = "paused", State = "ready" });
        var saved = new NodeStore(data).SoftwareUpdates();
        Assert.Equal(2, saved.Length);
        Assert.Equal(app.InstanceId, SoftwareUpdate.IdFor("desk", Path.Combine(Path.GetDirectoryName(path)!, ".", "Desk.exe")));
        Assert.NotEqual(app.InstanceId, second.InstanceId);
        Assert.True(app.AutoDownload && app.AutoInstall);
        Assert.True(second.AutoDownload && !second.AutoInstall);
        var first = saved.Single(x => x.InstanceId == app.InstanceId);
        Assert.False(first.AutoDownload || first.AutoInstall);
        Assert.Equal("ready", first.State);
        Assert.True((first with { Intent = "install" }).WantsInstall);
        Assert.False((app with { Policy = "notify" }).WantsDownload);
        Assert.Throws<ArgumentException>(() => SoftwareUpdate.ValidPolicy("other"));
        Assert.Throws<ArgumentException>(() => SoftwareUpdate.CanonicalExe(@"\\host\share\Desk.exe"));
        Assert.Throws<ArgumentException>(() => SoftwareUpdate.IdFor("Other", path));
        store.ForgetSoftwareUpdate(first.InstanceId);
        Assert.Equal(second.InstanceId, Assert.Single(store.SoftwareUpdates()).InstanceId);
    }

    [Fact]
    public void SoftwareUpdateVersionsUseFileVersionsAndStayOutOfOrdinaryResourceReminders()
    {
        using var space = new Space();
        var row = ExampleSoftware(space.Path("Desk.exe"));
        LibraryVersion V(int version, string file) =>
            new(version, Guid.NewGuid().ToString("N"), file, ResourceKind.File, 1024, "device", DateTimeOffset.UtcNow, "说明");
        var release = V(5, "Desk-1.10.0.0-win-x64.zip");
        var item = new LibraryItem(row.ItemId, row.ResourceName, "其他", "author", [],
            [V(9,"different-4.1.0.0-win-x64.zip"), V(7,"Desk-1.4.0.0-win-x64.zip"), release,
             V(3,"Desk-3.0.0.0-linux-x64.zip"), V(2,"Desk-3.0.0-win-x64.zip")]);
        Assert.Equal(new Version(1, 10, 0, 0), row.Select(item).Version);
        Assert.Equal(5, row.Select(item).File.Number);
        Assert.Throws<InvalidOperationException>(() => row.Select(item with { Name = "同名以外" }));
        Assert.Throws<InvalidOperationException>(() => row.Select(item with { Id = "other" }));
        Assert.Throws<InvalidDataException>(() => row.Select(item with { Versions = [release with { Bytes = -2 }] }));
        var store = new NodeStore(space.Path("profile"));
        var binding = new ServerBinding("binding", "test", "http://127.0.0.1:37644", row.ServerIdentity, "", "", null, null);
        var package = store.CreateLibraryDownload(binding, item, release, space.Path("cache"), software: true);
        store.SaveDownload(package with { Status = "已完成" });
        Assert.Empty(store.TrackedLibraryServers());
        Assert.Empty(store.CompareLibraryVersions(row.ServerIdentity, [item]).Updates);
        var ordinary = store.CreateLibraryDownload(binding, item, release, space.Path("manual"));
        store.SaveDownload(ordinary with { Status = "已完成" });
        Assert.Equal(row.ServerIdentity, Assert.Single(store.TrackedLibraryServers()));
        Assert.Equal(ordinary.Id, Assert.Single(store.CompareLibraryVersions(row.ServerIdentity, [item]).Updates).Download.Id);
    }

    [Fact]
    public async Task SoftwareUpdateHandoffPinsPackageExecutableAndResultToOneAttempt()
    {
        using var space = new Space();
        var store = new NodeStore(space.Path("data"));
        var files = new SoftwareInstall(store);
        var exe = space.Path("Desk.exe");
        File.Copy(typeof(NodeStore).Assembly.Location, exe);
        var row = ExampleSoftware(exe) with
        {
            InstalledVersion = SoftwareUpdate.ReadVersion(exe), LatestVersion = "90.0.0.0",
            ExeHash = await SoftwareUpdate.FileDigestAsync(exe, default),
            TotalBytes = 3, PackageName = "Desk-90.0.0.0-win-x64.zip",
            UpdateId = Guid.NewGuid().ToString("N"), AttemptId = Guid.NewGuid().ToString("N")
        };
        var dir = Directory.CreateDirectory(files.WorkDirectory(row));
        var archive = files.Package(row);
        File.WriteAllBytes(archive, [1, 2, 3]);
        row = row with { PackageHash = await SoftwareUpdate.FileDigestAsync(archive, default) };
        await files.VerifyAsync(row, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.VerifyAsync(row with { ExeHash = "other" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.VerifyAsync(row with
            { LatestVersion = "0.0.0.0", PackageName = "Desk-0.0.0.0-win-x64.zip" }, default));
        File.WriteAllBytes(archive, [1, 2, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => files.VerifyAsync(row, default));
        var attempt = dir.CreateSubdirectory(row.AttemptId!);
        var result = Path.Combine(attempt.FullName, "result.json");
        File.WriteAllText(result, JsonSerializer.Serialize(new SoftwareInstall.Reply(1, "wrong", "installed", row.LatestVersion, "")));
        Assert.Throws<InvalidDataException>(() => files.ReadResult(row));
        File.WriteAllText(result, JsonSerializer.Serialize(new SoftwareInstall.Reply(1, row.UpdateId!, "busy", null, "等待")));
        Assert.Equal("busy", files.ReadResult(row)!.State);
        Assert.Null(files.ReadResult(row with { AttemptId = Guid.NewGuid().ToString("N") }));
        var keep = Path.Combine(dir.FullName, "original");
        File.WriteAllText(keep, "unrelated");
        files.Cleanup(row);
        Assert.True(File.Exists(keep) && File.Exists(exe));
        Assert.False(File.Exists(result) || File.Exists(archive));
    }
}
