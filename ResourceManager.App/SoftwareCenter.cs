using System.IO;
using ResourceManager.Core;

namespace ResourceManager.App;

// All transitions run on the desktop dispatcher. Downloads and hashing yield to it, so status
// requests can observe bytes without a second polling downloader or concurrent handoffs.
internal sealed class SoftwareCenter
{
    internal delegate Task<(ServerBinding Binding, LibraryItem Item)> Resolve(SoftwareUpdate row, CancellationToken ct);
    internal delegate Task<DownloadJob> Transfer(DownloadJob job, CancellationToken ct);
    private readonly NodeStore store;
    private readonly SoftwareInstall files;
    private readonly Resolve resolve;
    private readonly Transfer transfer;
    private readonly Dictionary<string, SoftwareUpdate> records;
    private readonly Dictionary<string, Task> active = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Dictionary<string, DateTimeOffset> nextAttempt = [];
    private readonly TimeProvider clock;
    private DateTimeOffset Now => clock.GetUtcNow();
    internal Action? Changed { get; set; }
    internal Func<SoftwareUpdate, bool> Running { get; init; } = SoftwareInstall.Running;
    internal Action<SoftwareUpdate> StartInstaller { get; init; }
    internal Action? DownloadsChanged { get; set; }
    internal bool Busy(string id) => active.ContainsKey(id);
    internal IEnumerable<SoftwareUpdate> All => records.Values.OrderBy(x => x.DisplayName).ThenBy(x => x.ExePath);

    internal SoftwareCenter(NodeStore store, Resolve resolve, Transfer transfer, TimeProvider? clock = null)
    {
        this.store = store;
        this.resolve = resolve;
        this.transfer = transfer;
        this.clock = clock ?? TimeProvider.System;
        files = new(store);
        StartInstaller = files.Start;
        records = store.SoftwareUpdates().ToDictionary(r => r.InstanceId);
    }

    private SoftwareUpdate Save(SoftwareUpdate row)
    {
        store.SaveSoftwareUpdate(row);
        records[row.InstanceId] = row;
        Changed?.Invoke();
        return row;
    }

    private void ForgetPackage(SoftwareUpdate row)
    {
        if (row.UpdateId == null) return;
        try { files.Cleanup(row); DownloadsChanged?.Invoke(); }
        catch (Exception ex) { AppLog.Write("清理应用自己的更新缓存失败", ex); }
    }

    private static SoftwareUpdate Reset(SoftwareUpdate row) => row with
    {
        JobId = null, UpdateId = null, AttemptId = null, Storage = null, ResourceVersion = 0,
        PackageName = null, PackageHash = null, StartedUtc = null, DownloadedBytes = 0, TotalBytes = 0
    };

    internal async Task<object> RequestAsync(SoftwareRequest request, string? caller, CancellationToken ct)
    {
        if (request.Protocol != 1) throw new ArgumentException("invalid_protocol");
        stopping.Token.ThrowIfCancellationRequested();
        if (request.Command == "register")
        {
            if (caller == null) throw new InvalidOperationException("registration_requires_local_process");
            var registered = await SoftwareUpdate.RegisterAsync(request, caller, ct);
            ct.ThrowIfCancellationRequested();
            stopping.Token.ThrowIfCancellationRequested();
            if (!records.TryGetValue(registered.InstanceId, out var previous))
            {
                Save(registered);
                if (registered.Policy != "paused") Kick(registered.InstanceId);
            }
            else
            {
                if (registered.ServerIdentity != previous.ServerIdentity || registered.ItemId != previous.ItemId ||
                    registered.ResourceName != previous.ResourceName) throw new InvalidOperationException("source_mismatch");
                if (previous.State != "installing" && !Busy(previous.InstanceId) && previous.ExeHash != registered.ExeHash)
                {
                    if (Version.Parse(registered.InstalledVersion) < Version.Parse(previous.InstalledVersion))
                        throw new InvalidOperationException("installed_version_regressed");
                    Save(registered = registered with { Policy = previous.Policy });
                    ForgetPackage(previous);
                    if (registered.Policy != "paused") Kick(registered.InstanceId);
                }
            }
            return records[registered.InstanceId].Snapshot();
        }

        var id = request.InstanceId ?? SoftwareUpdate.IdFor(request.AppId, request.ExePath ?? caller);
        if (!records.TryGetValue(id, out var row)) throw new InvalidOperationException("not_registered");
        if (caller != null && !row.ExePath.Equals(SoftwareUpdate.CanonicalExe(caller), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("caller_mismatch");
        if (request.AppId != null && !string.Equals(request.AppId, row.AppId, StringComparison.OrdinalIgnoreCase) ||
            request.ExePath != null && !string.Equals(SoftwareUpdate.CanonicalExe(request.ExePath), row.ExePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("instance_mismatch");
        if (request.Command == "status") return row.Snapshot();
        if (row.State == "installing") throw new InvalidOperationException("installation_in_progress");
        switch (request.Command)
        {
            case "unregister":
                if (Busy(id)) throw new InvalidOperationException("update_in_progress");
                store.ForgetSoftwareUpdate(id);
                records.Remove(id);
                nextAttempt.Remove(id);
                ForgetPackage(row);
                Changed?.Invoke();
                return row.Snapshot(managed: false);
            case "setPolicy":
                var policy = SoftwareUpdate.ValidPolicy(request.Policy);
                Save(row = row with { Policy = policy, Intent = "auto", RestartAfterInstall = false });
                if (!Busy(id))
                {
                    if (row.PackageHash != null && !row.WantsInstall)
                        Save(row with { State = "ready", Message = "更新包已下载，等待手动安装。" });
                    else if (policy != "paused") Kick(id);
                }
                break;
            case "cancelInstall":
                Save(row with { Intent = "prepare", RestartAfterInstall = false,
                    State = row.State == "waitingForExit" ? "ready" : row.State,
                    Message = "已取消本次安装，保留下载。" });
                break;
            case "check":
            case "prepare":
            case "install":
            case "retry":
                var intent = request.Command == "retry" ? row.Intent : request.Command;
                if (Busy(id) && (intent == "check" || intent == "prepare" && row.WantsInstall))
                    return row.Snapshot();
                if (!Busy(id) && row.State == "waitingForExit" && intent == "check")
                    return row.Snapshot();
                if (request.Command == "retry" && row.State is "failed" or "rolledBack" && row.PackageHash != null)
                {
                    ForgetPackage(row);
                    row = Reset(row);
                }
                Save(row with { Intent = intent,
                    RestartAfterInstall = intent == "install" && (request.RestartAfterInstall || request.Command == "retry" && row.RestartAfterInstall) });
                Kick(id);
                break;
            default: throw new InvalidOperationException("unsupported_command");
        }
        return records[id].Snapshot();
    }

    internal void Tick()
    {
        if (stopping.IsCancellationRequested) return;
        foreach (var row in records.Values.ToArray())
        {
            var id = row.InstanceId;
            if (Busy(id) || nextAttempt.GetValueOrDefault(id) > Now) continue;
            if (row.State == "installing" || row.State == "waitingForExit" && row.WantsInstall ||
                row.State == "ready" && row.WantsInstall)
            {
                Kick(id);
                continue;
            }
            if (row.State is "failed" or "rolledBack" || row.Policy == "paused" && row.Intent == "auto") continue;
            if (row.State is "idle" or "checking" or "queued" or "downloading" or "offline")
            {
                Kick(id);
                continue;
            }
            if (row.Policy != "paused" && row.LastCheckedUtc.GetValueOrDefault() <= Now.AddMinutes(-15))
            {
                Save(row with { Intent = "auto", RestartAfterInstall = false });
                Kick(id);
            }
        }
    }

    private void Kick(string id)
    {
        if (Busy(id) || stopping.IsCancellationRequested) return;
        nextAttempt.Remove(id);
        var current = records[id];
        if (current.State != "installing" && !(current.WantsInstall && current.PackageHash != null))
            Save(current with { State = "checking", Message = "正在检查资源库…" });
        active.Add(id, RunAsync(id));
        Changed?.Invoke();
    }

    internal bool Resume(string downloadId)
    {
        var row = records.Values.FirstOrDefault(r => r.JobId == downloadId);
        if (row == null || row.State is not ("failed" or "offline")) return false;
        if (!Busy(row.InstanceId))
        {
            Save(row with { Intent = row.WantsInstall ? row.Intent : "prepare" });
            Kick(row.InstanceId);
        }
        return true;
    }

    internal void Progress(DownloadJob job)
    {
        if (job.Library?.Software != true) return;
        var row = records.Values.FirstOrDefault(r => r.JobId == job.Id);
        if (row == null || row.State is not ("queued" or "downloading")) return;
        if (job.DownloadedBytes < row.DownloadedBytes) return;
        records[row.InstanceId] = row with
        {
            State = "downloading", DownloadedBytes = job.DownloadedBytes, TotalBytes = job.TotalBytes, Message = "正在下载…"
        };
        Changed?.Invoke();
    }

    private async Task RunAsync(string id)
    {
        await Task.Yield();
        try
        {
            var ct = stopping.Token;
            ct.ThrowIfCancellationRequested();
            var row = records[id];
            if (row.State == "installing") await FinishAsync(row, ct);
            else if (row.PackageHash != null && row.WantsInstall) await HandoffAsync(row, ct);
            else await CheckAsync(row, ct);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var offline = ex is SoftwareOfflineException or System.Net.Http.HttpRequestException or OperationCanceledException;
            if (offline) nextAttempt[id] = Now.AddSeconds(20);
            Save(records[id] with { State = offline ? "offline" : "failed", Message = ex.Message,
                RestartAfterInstall = false });
        }
        finally
        {
            active.Remove(id);
            Changed?.Invoke();
        }
    }

    private async Task CheckAsync(SoftwareUpdate start, CancellationToken ct)
    {
        var id = start.InstanceId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var (binding, item) = await resolve(start, deadline.Token);
        ct.ThrowIfCancellationRequested();
        if (binding.ServerId != start.ServerIdentity) throw new InvalidDataException("更新来源与已登记的服务器不一致。");
        var offer = start.Select(item);
        var selected = offer.File;
        var row = records[id];
        var installed = SoftwareUpdate.ReadVersion(row.ExePath);
        if (installed != row.InstalledVersion) throw new InvalidOperationException("程序版本已变化，请在软件中重新登记。");
        row = row with { LastCheckedUtc = Now, LatestVersion = offer.Version.ToString(4), ReleaseNotes = selected.Note };
        if (offer.Version <= Version.Parse(installed))
        {
            Save(Reset(row) with { State = "current", Intent = "auto", RestartAfterInstall = false,
                Message = offer.Version.ToString(4) == installed ? "已是最新版。" : "已安装版本更高，已保留当前版本。" });
            ForgetPackage(start);
            return;
        }
        if (start.LatestVersion != row.LatestVersion || start.Storage != selected.Storage ||
            start.ResourceVersion != selected.Number || start.TotalBytes != selected.Bytes || start.PackageName != selected.FileName)
        {
            ForgetPackage(start);
            row = Reset(row) with { Storage = selected.Storage, ResourceVersion = selected.Number,
                PackageName = selected.FileName, TotalBytes = selected.Bytes };
        }
        if (row.PackageHash != null && File.Exists(files.Package(row)))
        {
            Save(row = row with { State = "ready", Message = "更新包已下载。" });
            if (row.WantsInstall) await HandoffAsync(row, ct);
            return;
        }
        if (!row.WantsDownload)
        {
            Save(row with { State = "available", Message = "有新版本可下载。", RestartAfterInstall = false });
            return;
        }

        var job = row.JobId == null ? null : store.GetDownload(row.JobId);
        if (job is not { Library.Software: true } || job.ResourceId != selected.Storage ||
            job.Library.ServerIdentity != binding.ServerId || job.Library.ItemId != row.ItemId ||
            !job.TargetPath.Equals(files.Package(row), StringComparison.OrdinalIgnoreCase) ||
            job.Status == "已完成" && !File.Exists(job.TargetPath))
        {
            ForgetPackage(row);
            row = row with { UpdateId = Guid.NewGuid().ToString("N"), PackageHash = null, AttemptId = null, DownloadedBytes = 0 };
            var folder = files.WorkDirectory(row);
            job = store.CreateLibraryDownload(binding, item, selected, folder, software: true);
        }
        Save(row = row with { State = "queued", JobId = job.Id, Message = "已加入下载队列。", DownloadedBytes = job.DownloadedBytes });
        if (job.Status != "已完成") job = await transfer(job, ct);
        ct.ThrowIfCancellationRequested();
        if (job.Status != "已完成") throw new IOException(job.Error ?? $"下载任务{job.Status}，可重试。");
        if (job.Id != row.JobId || !files.Package(row).Equals(job.TargetPath, StringComparison.OrdinalIgnoreCase) ||
            job.ResourceId != row.Storage || job.DownloadedBytes != selected.Bytes || new FileInfo(job.TargetPath).Length != selected.Bytes)
            throw new InvalidDataException("已下载的软件包与任务不一致。");
        var digest = await SoftwareUpdate.FileDigestAsync(job.TargetPath, ct);
        ct.ThrowIfCancellationRequested();
        Save(row = records[id] with { State = "ready", PackageHash = digest, DownloadedBytes = selected.Bytes, Message = "更新包已下载。" });
        if (row.WantsInstall) await HandoffAsync(row, ct);
    }

    private void WaitForExit(SoftwareUpdate row)
    {
        nextAttempt[row.InstanceId] = Now.AddSeconds(3);
        if (row.State != "waitingForExit")
            Save(row with { State = "waitingForExit", Message = "请保存工作并关闭该安装目录的所有窗口，退出后将自动安装。", AttemptId = null });
    }

    private async Task HandoffAsync(SoftwareUpdate row, CancellationToken ct)
    {
        if (Running(row)) { WaitForExit(row); return; }
        await files.VerifyAsync(row, ct);
        ct.ThrowIfCancellationRequested();
        row = records[row.InstanceId];
        if (!row.WantsInstall)
        {
            Save(row with { State = "ready", Message = "更新包已下载，等待手动安装。" });
            return;
        }
        if (Running(row)) { WaitForExit(row); return; }
        Save(row = row with { State = "installing", AttemptId = Guid.NewGuid().ToString("N"),
            StartedUtc = Now, Message = "已交给应用验证签名并安装。" });
        StartInstaller(row);
    }

    private async Task FinishAsync(SoftwareUpdate row, CancellationToken ct)
    {
        var result = files.ReadResult(row);
        if (result == null)
        {
            // The original entry point may already have exited. Never launch twice while its
            // delegated installer is running, including across a restart of ResourceManager.
            if (row.StartedUtc is { } started && Now - started < TimeSpan.FromMinutes(15)) return;
            throw new IOException("未收到安装器结果，请先核对软件版本再重试。");
        }
        if (result.State == "busy") { WaitForExit(row); return; }
        var actual = SoftwareUpdate.ReadVersion(row.ExePath);
        var success = result.State == "installed" && actual == row.LatestVersion &&
            actual == result.InstalledVersion && Version.Parse(actual) > Version.Parse(row.InstalledVersion);
        if (success)
        {
            var hash = await SoftwareUpdate.FileDigestAsync(row.ExePath, ct);
            ct.ThrowIfCancellationRequested();
            Save(Reset(row) with { State = "installed", InstalledVersion = actual, ExeHash = hash, Intent = "auto",
                RestartAfterInstall = false, Message = $"已安装 {actual}，版本核对通过。", LastCheckedUtc = Now,
                TotalBytes = row.TotalBytes, DownloadedBytes = row.TotalBytes, JobId = row.JobId, UpdateId = row.UpdateId });
            ForgetPackage(row);
        }
        else
        {
            var rolledBack = result.State == "rolledBack" && row.InstalledVersion == actual;
            var reason = result.State == "installed" ? $"安装器回报与实际版本 {actual} 不一致。" :
                string.IsNullOrWhiteSpace(result.Message) ? "安装未完成，请核对原程序。" : result.Message;
            Save(row with { State = rolledBack ? "rolledBack" : "failed",
                Message = reason, RestartAfterInstall = false });
        }
    }

    internal async Task StopAsync()
    {
        stopping.Cancel();
        await Task.WhenAll(active.Values.ToArray());
    }
}

internal sealed class SoftwareOfflineException(string message) : IOException(message);
