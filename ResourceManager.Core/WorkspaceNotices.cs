namespace ResourceManager.Core;

public sealed record ScheduledNotice(string Id, int Number, string Title, string Message, DateTime ScheduledLocal,
    int SnoozeMinutes = 0);

public sealed partial class WorkspaceClient
{
    public Task<ScheduledNotice[]> PendingNoticesAsync(ServerBinding b, WorkspaceSession s, CancellationToken ct) =>
        SendJsonAsync<ScheduledNotice[]>(b, s, HttpMethod.Get, "notices", null, ct);

    public Task<bool> AcknowledgeNoticeAsync(ServerBinding b, WorkspaceSession s, ScheduledNotice notice, CancellationToken ct) =>
        RespondToNoticeAsync(b, s, notice, "ack", ct);

    public Task<bool> SnoozeNoticeAsync(ServerBinding b, WorkspaceSession s, ScheduledNotice notice, CancellationToken ct) =>
        RespondToNoticeAsync(b, s, notice, "snooze", ct);

    private Task<bool> RespondToNoticeAsync(ServerBinding b, WorkspaceSession s, ScheduledNotice notice, string action, CancellationToken ct)
    {
        if (!Guid.TryParseExact(notice.Id, "N", out _) || notice.Number < 1) throw new InvalidDataException("提醒编号无效。");
        return SendJsonAsync<bool>(b, s, HttpMethod.Post, $"notices/{notice.Id}/{notice.Number}/{action}", null, ct);
    }
}
