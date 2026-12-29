using System.IO;
using System.Windows;
using System.Windows.Threading;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    internal SoftwareCenter Software { get; private set; } = null!;
    private SoftwarePipe? softwarePipe;
    private readonly DispatcherTimer softwareTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private void InitializeSoftwareCenter(TimeProvider? clock)
    {
        Software = new SoftwareCenter(store, ResolveSoftwareAsync, DownloadSoftwareAsync, clock)
        {
            DownloadsChanged = RefreshDownloadsView
        };
        SoftwarePage.Initialize(Software);
        SoftwarePage.CloseRequested = () =>
        {
            SoftwarePage.Visibility = Visibility.Collapsed;
            DownloadTasks.Visibility = Visibility.Visible;
            RefreshDownloadsView();
        };
        Software.Changed = RefreshSoftwareCenter;
        RefreshSoftwareCenter();
        softwareTimer.Tick += (_, _) =>
        {
            try { Software.Tick(); }
            catch (Exception ex) { AppLog.Write("检查软件更新任务失败", ex); }
        };
    }

    private void RefreshSoftwareCenter()
    {
        var apps = Software.All.ToArray();
        var running = apps.FirstOrDefault(a => a.State == "downloading" && a.TotalBytes > 0);
        var attention = apps.Count(a => a.State is "available" or "ready" or "failed" or "rolledBack" or "waitingForExit");
        SoftwareEntry.Content = running != null ? $"软件更新 · {100d * running.DownloadedBytes / running.TotalBytes:0}%" :
            attention > 0 ? $"软件更新 · {attention}" : "软件更新";
        if (SoftwarePage.Visibility == Visibility.Visible) SoftwarePage.Refresh();
    }

    private void OpenSoftwareUpdates(object sender, RoutedEventArgs e)
    {
        DownloadTasks.Visibility = Visibility.Collapsed;
        SoftwarePage.Visibility = Visibility.Visible;
        SoftwarePage.Refresh();
    }

    internal void StartSoftwareCenter()
    {
        if (softwarePipe != null || exiting) return;
        softwarePipe = new SoftwarePipe((request, process, ct) =>
            Dispatcher.InvokeAsync(() => Software.RequestAsync(request, process, ct), DispatcherPriority.Background, ct).Task.Unwrap());
        softwareTimer.Start();
        Software.Tick();
    }

    private async Task StopSoftwareCenterAsync()
    {
        softwareTimer.Stop();
        if (softwarePipe != null)
        {
            await softwarePipe.DisposeAsync();
            softwarePipe = null;
        }
        await Software.StopAsync();
    }

    private async Task<(ServerBinding, LibraryItem)> ResolveSoftwareAsync(SoftwareUpdate software, CancellationToken token)
    {
        var row = OnlineLibrary(software.ServerIdentity);
        if (row?.Session == null || workspaceClient == null)
            throw new SoftwareOfflineException("资源库未连接，恢复后会自动重试。");
        var session = row.Session;
        var binding = row.Binding;
        var items = await workspaceClient.LibraryAsync(binding, session, token);
        if (row.Session != session || row.Binding.ServerId != software.ServerIdentity || !Servers.Contains(row))
            throw new SoftwareOfflineException("资源库连接已变更，稍后重试。");
        var item = items.SingleOrDefault(i => i.Id == software.ItemId) ??
            throw new InvalidOperationException("找不到登记的更新资源，请核对权限或资源编号。");
        return (binding, item);
    }

    private async Task<DownloadJob> DownloadSoftwareAsync(DownloadJob job, CancellationToken token)
    {
        var pending = QueueDownload(job.Id, animate: false, token);
        if (pending == null) throw new IOException("无法加入下载队列。");
        await pending.Task;
        token.ThrowIfCancellationRequested();
        return store.GetDownload(job.Id) ?? throw new IOException("软件包下载任务已移除。");
    }
}
