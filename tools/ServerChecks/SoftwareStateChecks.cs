using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private sealed class SoftwareClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task CheckSoftwareStates(string root, MainWindow.ServerTabRow row, NodeStore store)
    {
        var clock = new SoftwareClock();
        var source = typeof(NodeStore).Assembly.Location;
        var pathA = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "one-app")).FullName, "Example.exe");
        var pathB = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "other-app")).FullName, "Example.exe");
        File.Copy(source, pathA);
        File.Copy(source, pathB);
        var id = SoftwareUpdate.IdFor("Example", pathA);
        var second = SoftwareUpdate.IdFor("Example", pathB);
        var name = "更新中心验证";
        var version = new LibraryVersion(3, "storage-id", "Example-90.0.0.0-win-x64.zip", ResourceKind.File, 4,
            "author", clock.Now, "新版说明");
        var item = new LibraryItem(Guid.NewGuid().ToString("N"), name, "其他", "author", [], [version]);
        SoftwareRequest Register(string path, string policy) => new(1, "register", AppId: "Example", ExePath: path, DisplayName: "示例工具",
            ResourceName: name, ServerIdentity: row.Binding.ServerId, ItemId: item.Id, Policy: policy);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var online = true;
        int reads = 0, downloads = 0, installs = 0;
        var held = true;
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new SoftwareInstall(store);
        SoftwareCenter center = null!;
        SoftwareUpdate? attempt = null;
        SoftwareCenter Make()
        {
            return new SoftwareCenter(store, (_, _) =>
            {
                reads++;
                if (!online) throw new SoftwareOfflineException("offline");
                return Task.FromResult((row.Binding, item));
            }, async (job, token) =>
            {
                downloads++;
                center.Progress(job with { DownloadedBytes = 2, Status = "下载中" });
                await complete.Task.WaitAsync(token);
                await File.WriteAllBytesAsync(job.TargetPath, [1, 2, 3, 4], token);
                var saved = job with { Status = "已完成", DownloadedBytes = 4 };
                store.SaveDownload(saved);
                return saved;
            }, clock)
            {
                Running = _ => held,
                StartInstaller = app => { attempt = app; installs++; }
            };
        }

        void Report(string state)
        {
            var a = attempt!;
            var dir = Directory.CreateDirectory(Path.Combine(files.WorkDirectory(a), a.AttemptId!));
            var result = new SoftwareInstall.Reply(1, a.UpdateId!, state,
                state == "installed" ? a.LatestVersion : a.InstalledVersion, "安装返回 " + state);
            File.WriteAllText(Path.Combine(dir.FullName, "result.json"), JsonSerializer.Serialize(result));
        }
        center = Make();
        SoftwareUpdate First() => center.All.Single(s => s.InstanceId == id);
        Task<object> Send(string command, string? policy = null, bool restart = false) =>
            center.RequestAsync(new(1, command, id, Policy: policy, RestartAfterInstall: restart), null, ct);
        Task Settled() => Until(() => !center.Busy(id));
        async Task Rejected(Func<Task<object>> call, string reason)
        {
            try { await call(); throw new Exception("not rejected: " + reason); }
            catch (InvalidOperationException ex) when (ex.Message == reason) { Require(true, "refused " + reason); }
        }
        await Rejected(() => center.RequestAsync(Register(pathA, "paused"), pathB, ct), "caller_mismatch");
        await center.RequestAsync(Register(pathA, "paused"), pathA, ct);
        await center.RequestAsync(Register(pathB, "paused"), pathB, ct);
        await Rejected(() => center.RequestAsync(Register(pathA, "paused") with { ItemId = Guid.NewGuid().ToString("N") }, pathA, ct), "source_mismatch");
        await Rejected(() => center.RequestAsync(new(1, "install", id), pathB, ct), "caller_mismatch");
        center.Tick();
        Require(reads == 0 && center.All.Count() == 2 && First().Policy == "paused", "two registrations isolated, paused stays idle");
        await Send("setPolicy", "notify");
        await Settled();
        Require(First().State == "available" && downloads == 0 && reads == 1, "notify checks only");
        clock.Now = clock.Now.AddMinutes(14);
        center.Tick();
        Require(reads == 1 && !center.Busy(id), "15-minute cadence");
        online = false;
        clock.Now = clock.Now.AddMinutes(2);
        center.Tick();
        await Settled();
        Require(First().State == "offline", "offline reported, not mistaken for current");
        online = true;
        clock.Now = clock.Now.AddSeconds(25);
        center.Tick();
        await Settled();
        Require(First().State == "available" && reads == 3, "offline resumes when connected");
        await Send("setPolicy", "download");
        await Until(() => First().DownloadedBytes == 2);
        var snapshot = JsonSerializer.SerializeToElement(await Send("status"), LocalAiBridge.Json);
        Require(snapshot.GetProperty("downloadedBytes").GetInt64() == 2 && snapshot.GetProperty("totalBytes").GetInt64() == 4 &&
            snapshot.GetProperty("autoDownload").GetBoolean() && !snapshot.GetProperty("autoInstall").GetBoolean(),
            "status can read real partial progress during transfer");
        await Send("prepare");
        await Send("check");
        await center.RequestAsync(Register(pathA, "automatic"), pathA, ct);
        Require(downloads == 1 && First().Policy == "download", "repeat registration and actions do not replace policy or duplicate download");
        complete.SetResult();
        await Settled();
        Require(First().State == "ready" && installs == 0 && First().ReleaseNotes == version.Note, "download-only waits with notes");
        await Send("install", restart: true);
        await Settled();
        Require(First().State == "waitingForExit" && First().RestartAfterInstall && installs == 0, "manual update waits for app exit");
        await Send("cancelInstall");
        Require(First().State == "ready" && !First().RestartAfterInstall, "cancel preserves package and drops restart intent");
        await Send("install", restart: true);
        await Settled();
        await center.StopAsync();
        center = Make();
        Require(First().State == "waitingForExit" && First().RestartAfterInstall, "restart recovers pending handoff");
        held = false;
        center.Tick();
        await Settled();
        Require(installs == 1 && attempt!.RestartAfterInstall && First().State == "installing", "only explicit handoff carries restart");
        await Rejected(() => Send("install"), "installation_in_progress");
        await center.StopAsync();
        center = Make();
        center.Tick();
        await Settled();
        Require(installs == 1, "restart while installing never starts a competing installer");
        Report("busy");
        center.Tick();
        await Settled();
        Require(First().State == "waitingForExit", "app started again during handoff");
        clock.Now = clock.Now.AddSeconds(5);
        center.Tick();
        await Settled();
        Require(installs == 2 && downloads == 1, "busy retry reuses downloaded package");
        Report("rolledBack");
        center.Tick();
        await Settled();
        Require(First().State == "rolledBack" && !First().RestartAfterInstall, "rollback visible and restart suppressed");
        await Send("retry");
        await Settled();
        Require(installs == 3 && downloads == 2, "retry obtains fresh package");
        Report("installed");
        center.Tick();
        await Settled();
        Require(First().State == "failed" && First().Message.Contains("不一致"), "wrong post-install version rejected");
        await Send("unregister");
        Require(center.All.Single().InstanceId == second && File.Exists(pathA) && File.Exists(pathB),
            "unregister affects only selected directory, application retained");
        await center.StopAsync();
    }
}
