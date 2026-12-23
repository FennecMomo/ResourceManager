using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private readonly Dictionary<(string Server, string Id, int Number), ReminderWindow> activeNotices = [];
    private readonly Dictionary<(string Server, string Id, int Number), ScheduledNotice> pendingConfirmations = [];

    private async Task PollNoticesAsync(ServerTabRow row, CancellationToken token)
    {
        var delay = 3;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (row.SupportsNotices && row.Session is { } session)
                {
                    await ReceiveNoticesAsync(row, session, static window => window.Show(), token);
                    delay = 3;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (delay == 3) AppLog.Write("定时提醒暂时不可用，稍后重试", ex);
                delay = Math.Min(30, delay * 2);
            }
            try { await row.NoticeWake.WaitAsync(TimeSpan.FromSeconds(delay), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }

    internal async Task ReceiveNoticesAsync(ServerTabRow row, WorkspaceSession session, Action<ReminderWindow> display, CancellationToken token)
    {
        await row.NoticeAccess.WaitAsync(token);
        try { await RefreshNoticeWindowsAsync(row, session, display, token); }
        finally { row.NoticeAccess.Release(); }
    }

    private async Task RefreshNoticeWindowsAsync(ServerTabRow row, WorkspaceSession session, Action<ReminderWindow> display, CancellationToken token)
    {
        var binding = row.Binding;
        foreach (var pair in pendingConfirmations.Where(p => p.Key.Server == binding.ServerId).ToArray())
        {
            try { await workspaceClient!.AcknowledgeNoticeAsync(binding, session, pair.Value, token); }
            catch (WorkspaceException ex) when (ex.Code == System.Net.HttpStatusCode.NotFound) { /* stopped */ }
            pendingConfirmations.Remove(pair.Key);
        }
        // A snooze can close a popup while an earlier inbox response is still in flight.
        var displayed = activeNotices.Keys.ToHashSet();
        var inbox = await workspaceClient!.PendingNoticesAsync(binding, session, token);
        token.ThrowIfCancellationRequested();
        if (exiting) return;
        foreach (var notice in inbox)
        {
            var key = (binding.ServerId, notice.Id, notice.Number);
            if (activeNotices.TryGetValue(key, out var current))
            {
                current.UpdateSchedule(notice);
                continue;
            }
            if (activeNotices.Count >= 2 || displayed.Contains(key) || pendingConfirmations.ContainsKey(key)) continue;
            var window = new ReminderWindow(binding.Name, notice, ct =>
                workspaceClient!.SnoozeNoticeAsync(binding, row.Session ?? throw new InvalidOperationException("服务器未连接。"), notice, ct));
            activeNotices.Add(key, window);
            reminderWindows.Add(window);
            window.SizeChanged += (_, _) => PositionReminderWindows();
            window.Loaded += (_, _) => PositionReminderWindows();
            window.Closed += (_, _) =>
            {
                activeNotices.Remove(key);
                reminderWindows.Remove(window);
                if (!exiting && !window.Snoozed && !window.Confirmed)
                {
                    pendingConfirmations[key] = notice;
                    if (row.NoticeWake.CurrentCount == 0) row.NoticeWake.Release();
                }
                PositionReminderWindows();
            };
            display(window);
        }
    }
}
