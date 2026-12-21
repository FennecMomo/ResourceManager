using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private readonly HashSet<(string Server, string Id, int Number)> activeNotices = [];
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
                    var binding = row.Binding;
                    foreach (var pair in pendingConfirmations.Where(p => p.Key.Server == binding.ServerId).ToArray())
                    {
                        try { await workspaceClient!.AcknowledgeNoticeAsync(binding, session, pair.Value, token); }
                        catch (WorkspaceException ex) when (ex.Code == System.Net.HttpStatusCode.NotFound) { /* stopped */ }
                        pendingConfirmations.Remove(pair.Key);
                    }
                    var inbox = await workspaceClient!.PendingNoticesAsync(binding, session, token);
                    token.ThrowIfCancellationRequested();
                    if (exiting) return;
                    foreach (var notice in inbox)
                    {
                        if (activeNotices.Count >= 2) break;
                        var key = (binding.ServerId, notice.Id, notice.Number);
                        if (pendingConfirmations.ContainsKey(key) || activeNotices.Contains(key)) continue;
                        var window = new ReminderWindow(binding.Name, notice);
                        activeNotices.Add(key);
                        reminderWindows.Add(window);
                        window.Loaded += (_, _) => PositionReminderWindows();
                        window.Closed += (_, _) =>
                        {
                            activeNotices.Remove(key);
                            reminderWindows.Remove(window);
                            if (!exiting)
                            {
                                pendingConfirmations[key] = notice;
                                if (row.NoticeWake.CurrentCount == 0) row.NoticeWake.Release();
                            }
                            PositionReminderWindows();
                        };
                        window.Show();
                    }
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
}
