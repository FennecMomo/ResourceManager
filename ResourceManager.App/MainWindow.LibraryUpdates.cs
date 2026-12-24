using System.IO;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private readonly Dictionary<string, LibraryUpdate> availableLibraryUpdates = [];
    private readonly HashSet<(string Server, string Item, int Version)> shownLibraryUpdates = [];
    private DateTimeOffset nextLibraryUpdateCheck;
    private bool checkingLibraryUpdates;
    private (ServerTabRow Server, string ItemId)? libraryUpdateTarget;
    private (LibraryUpdate Update, ReminderWindow Window)? libraryUpdatePopup;
    internal Action<ReminderWindow>? LibraryUpdatePresenter { get; set; }

    private ServerTabRow? OnlineLibrary(string identity) =>
        Servers.FirstOrDefault(row => row.Binding.ServerId == identity && row.Status == "在线" && row.Session != null && row.SupportsLibrary);

    // Shared with the read-only MCP command. No popup, badge, ignore flag or download is changed by a read.
    private async Task<LibraryUpdateReport> ReadLibraryUpdatesAsync(ServerTabRow row, CancellationToken token)
    {
        var session = row.Session ?? throw new IOException("资源库服务器未连接。");
        var binding = row.Binding;
        if (!store.TrackedLibraryServers().Contains(binding.ServerId)) return new(0, [], []);
        var items = await workspaceClient!.LibraryAsync(binding, session, token);
        token.ThrowIfCancellationRequested();
        if (!Servers.Contains(row) || row.Session != session || binding.ServerId != row.Binding.ServerId)
            throw new IOException("服务器连接已发生变化，请重新检查。");
        return store.CompareLibraryVersions(binding.ServerId, items);
    }

    private async void CheckLibraryUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckLibraryUpdatesAsync(manual: true);

    internal async Task CheckLibraryUpdatesAsync(bool manual)
    {
        if (exiting || workspaceClient == null) return;
        if (checkingLibraryUpdates)
        {
            nextLibraryUpdateCheck = DateTimeOffset.MinValue;
            return;
        }
        checkingLibraryUpdates = true;
        CheckLibraryUpdatesButton.IsEnabled = false;
        nextLibraryUpdateCheck = DateTimeOffset.UtcNow.AddMinutes(1);
        if (manual) SetStatus("正在检查已下载的资源库版本…");
        try
        {
            var tracked = store.TrackedLibraryServers();
            var checkedCount = 0;
            var unavailable = 0;
            var failed = 0;
            var found = 0;
            var before = availableLibraryUpdates.Values.Select(LibraryUpdateKey).ToHashSet();
            foreach (var id in availableLibraryUpdates.Where(p => !tracked.Contains(p.Value.Local.ServerIdentity))
                         .Select(p => p.Key).ToArray()) availableLibraryUpdates.Remove(id);

            foreach (var identity in tracked)
            {
                if (OnlineLibrary(identity) is not { } row) { failed++; continue; }
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(downloadCancellation.Token,
                        row.Cancellation?.Token ?? CancellationToken.None);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    var report = await ReadLibraryUpdatesAsync(row, deadline.Token);
                    if (exiting) return;
                    checkedCount += report.Checked;
                    unavailable += report.Unavailable.Length;
                    found += report.Updates.Length;
                    foreach (var id in availableLibraryUpdates.Where(p => p.Value.Local.ServerIdentity == identity)
                                 .Select(p => p.Key).ToArray()) availableLibraryUpdates.Remove(id);
                    foreach (var update in report.Updates) availableLibraryUpdates[update.Download.Id] = update;
                }
                catch (Exception) when (exiting) { return; }
                catch (Exception ex)
                {
                    failed++;
                    if (manual) AppLog.Write("检查资源库更新失败 " + row.Name, ex);
                }
            }

            if (libraryUpdatePopup is { } popup && (!availableLibraryUpdates.TryGetValue(popup.Update.Download.Id, out var live) ||
                LibraryUpdateKey(live) != LibraryUpdateKey(popup.Update))) popup.Window.Close();
            if (!before.SetEquals(availableLibraryUpdates.Values.Select(LibraryUpdateKey)) || manual) RefreshDownloadsView();
            if (manual)
            {
                var summary = tracked.Length == 0 ? "还没有已完成的资源库下载记录。" :
                    $"已检查 {checkedCount} 项资源，{found} 项有新版。" +
                    (failed == 0 ? "" : $" {failed} 台服务器未连接或检查失败。") +
                    (unavailable == 0 ? "" : $" {unavailable} 项原版本不可用。");
                SetStatus(summary);
            }
            ShowNextLibraryUpdate();
        }
        catch (Exception ex)
        {
            AppLog.Write("检查已下载资源失败", ex);
            if (manual) SetStatus("检查资源更新失败。" + ex.Message);
        }
        finally
        {
            checkingLibraryUpdates = false;
            CheckLibraryUpdatesButton.IsEnabled = true;
        }
    }

    private static (string Server, string Item, int Version) LibraryUpdateKey(LibraryUpdate update) =>
        (update.Local.ServerIdentity, update.Item.Id, update.Latest.Number);

    private void LibraryDownloadChanged(LibraryDownload local)
    {
        // Re-evaluate the highest successfully saved copy after a completion or a removal.
        nextLibraryUpdateCheck = DateTimeOffset.MinValue;
        foreach (var pair in availableLibraryUpdates.Where(p => p.Value.Local.ServerIdentity == local.ServerIdentity &&
                     p.Value.Item.Id == local.ItemId).ToArray())
        {
            availableLibraryUpdates.Remove(pair.Key);
            if (libraryUpdatePopup is { } current && LibraryUpdateKey(current.Update) == LibraryUpdateKey(pair.Value)) current.Window.Close();
        }
    }

    private bool DownloadingUpdate(LibraryUpdate update) => activeDownloads.Values.Any(transfer =>
        transfer.Progress?.Library is { } entry && entry.ServerIdentity == update.Local.ServerIdentity &&
        entry.ItemId == update.Item.Id && entry.Version >= update.Latest.Number);

    private void ShowNextLibraryUpdate()
    {
        if (exiting || libraryUpdatePopup != null || (!chatDesktopIntegration && LibraryUpdatePresenter == null)) return;
        var update = availableLibraryUpdates.Values.Where(u => !u.Ignored && !shownLibraryUpdates.Contains(LibraryUpdateKey(u)) &&
            OnlineLibrary(u.Local.ServerIdentity) != null && !DownloadingUpdate(u)).MaxBy(u => u.Latest.Created);
        if (update != null) ShowLibraryUpdate(update);
    }

    private void ReviewLibraryUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DownloadRow selected } ||
            !availableLibraryUpdates.TryGetValue(selected.Job.Id, out var update)) return;
        if (libraryUpdatePopup is { } previous) previous.Window.Close();
        ShowLibraryUpdate(update);
    }

    private void IgnoreLibraryUpdate(LibraryUpdate update)
    {
        store.IgnoreLibraryVersion(update);
        availableLibraryUpdates[update.Download.Id] = update with { Ignored = true };
    }

    private void ShowLibraryUpdate(LibraryUpdate update)
    {
        var window = new ReminderWindow(update);
        libraryUpdatePopup = (update, window);
        reminderWindows.Add(window);
        window.SizeChanged += (_, _) => PositionReminderWindows();
        window.Loaded += (_, _) => PositionReminderWindows();
        window.Closed += (_, _) =>
        {
            reminderWindows.Remove(window);
            libraryUpdatePopup = null;
            PositionReminderWindows();
            // Show at most one library popup at a time. Give explicit navigation precedence.
            if (!exiting) Dispatcher.BeginInvoke(ShowNextLibraryUpdate);
        };
        void Apply(Action action)
        {
            try { action(); window.Close(); }
            catch (Exception ex) { window.ShowLibraryError(ex.Message); }
        }
        window.IgnoreLibraryButton.Click += (_, _) => Apply(() => IgnoreLibraryUpdate(update));
        window.ViewLibraryButton.Click += (_, _) => Apply(() =>
        {
            var row = OnlineLibrary(update.Local.ServerIdentity) ?? throw new IOException("请先重新连接资源库服务器。");
            if (libraryBusy || libraryEditing || libraryNaming || libraryManaging || choosingReference || LibraryTrashPanel.Visibility == Visibility.Visible)
                throw new InvalidOperationException("请先完成当前资源库操作，再查看更新。");
            if (currentPageIndex == 6 && HasUnsavedSettings || resolvingSettingsNavigation || savingSettings)
                throw new InvalidOperationException("请先完成设置修改，再查看更新。");
            if (chatDesktopIntegration) ShowWindow();
            libraryUpdateTarget = (row, update.Item.Id);
            if (Tabs.SelectedItem == LibraryTab) OpenLibrary();
            else Tabs.SelectedItem = LibraryTab;
        });
        window.DownloadRequested += (_, _) => Apply(() =>
        {
            var row = OnlineLibrary(update.Local.ServerIdentity) ?? throw new IOException("请先重新连接资源库服务器。");
            if (DownloadingUpdate(update)) throw new InvalidOperationException("新版已在下载队列中。");
            var parent = Path.GetDirectoryName(update.Download.TargetPath)!;
            if (!Directory.Exists(parent)) throw new IOException("原保存目录不存在，请点“查看更新”另选位置。");
            var job = store.CreateLibraryDownload(row.Binding, update.Item, update.Latest, parent);
            QueueDownload(job.Id);
            SetStatus($"已加入下载 · {update.Item.Name} v{update.Latest.Number}");
        });

        if (LibraryUpdatePresenter is { } present) present(window);
        else if (chatDesktopIntegration) window.Show();
        shownLibraryUpdates.Add(LibraryUpdateKey(update));
    }
}
