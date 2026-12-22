using System.Net;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed record NoticePlan(string Title, string Message, string[] Recipients, DateTime Start, bool Daily, int Limit,
    int SnoozeMinutes = 0)
{
    // Local calendar days keep the selected wall-clock time across daylight-saving changes.
    public int Due(DateTime localNow)
    {
        if (localNow < Start) return 0;
        if (!Daily) return 1;
        int count = (localNow.Date - Start.Date).Days + (localNow.TimeOfDay >= Start.TimeOfDay ? 1 : 0);
        return Limit == 0 ? count : Math.Min(Limit, count);
    }
}

public sealed partial class WorkspaceHub
{
    private sealed record NoticeRow(string Id, string Delivery, NoticePlan Plan, int StopMarker,
        Dictionary<string, int> Confirmed, Dictionary<string, DateTimeOffset> SnoozedUntil);

    private List<NoticeRow> NoticeRows(string? device = null, string? id = null)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT n.id,n.plan,n.stopped,a.device,a.confirmed,COALESCE(d.delivery,n.id),s.until_ms FROM notices n
            JOIN notice_ack a ON n.id=a.notice LEFT JOIN notice_delivery d ON d.notice=n.id
            LEFT JOIN notice_snooze s ON s.notice=n.id AND s.device=a.device AND s.number=a.confirmed+1 AND s.until_ms>$now
            WHERE ($device='' OR (a.device=$device AND n.stopped=0)) AND ($id='' OR n.id=$id)
            ORDER BY n.rowid DESC
            """, "$device", device ?? "", "$id", id ?? "", "$now", noticeClock.GetUtcNow().ToUnixTimeMilliseconds());
        using var reader = cmd.ExecuteReader();
        var rows = new List<NoticeRow>();
        while (reader.Read())
        {
            if (rows.Count == 0 || rows[^1].Id != reader.GetString(0))
                rows.Add(new(reader.GetString(0), reader.GetString(5), JsonSerializer.Deserialize<NoticePlan>(reader.GetString(1), WorkspaceProtocol.Json)!,
                    reader.GetInt32(2), new(), new()));
            rows[^1].Confirmed.Add(reader.GetString(3), reader.GetInt32(4));
            if (!reader.IsDBNull(6))
                rows[^1].SnoozedUntil.Add(reader.GetString(3), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)).ToLocalTime());
        }
        return rows;
    }

    public object NoticeAdmin()
    {
        lock (gate)
        {
            var now = noticeClock.GetLocalNow().DateTime;
            var members = Snapshot().Members.Select(m => new { m.Profile.DeviceId, m.Profile.Nickname, m.Profile.Version, m.Online, m.Ip }).ToArray();
            var tasks = NoticeRows().Select(r => new { r.Id, r.Plan, stopped = r.StopMarker != 0, r.Confirmed,
                r.SnoozedUntil, due = r.StopMarker == 0 ? r.Plan.Due(now) : r.StopMarker - 1 }).ToArray();
            return new { now, zone = TimeZoneInfo.Local.Id, members, tasks };
        }
    }

    public string Schedule(NoticePlan plan, string? existingId = null, bool enable = false)
    {
        lock (gate)
        {
            var previous = existingId == null ? null : NoticeRows(id: existingId).SingleOrDefault() ?? throw new KeyNotFoundException();
            bool reschedule = previous == null || plan.Start != previous.Plan.Start || plan.Daily != previous.Plan.Daily;
            var now = noticeClock.GetLocalNow().DateTime;
            if (plan.SnoozeMinutes < 0)
                throw new WorkspaceException("延时时间应为正整数分钟，关闭延时请填 0。", HttpStatusCode.BadRequest);
            if (string.IsNullOrWhiteSpace(plan.Title) || plan.Title.Length > 80 ||
                string.IsNullOrWhiteSpace(plan.Message) || plan.Message.Length > 2000 ||
                plan.Recipients is not { Length: > 0 } || plan.Recipients.Distinct().Count() != plan.Recipients.Length ||
                plan.Start.Kind != DateTimeKind.Unspecified || reschedule && plan.Start < now.AddMinutes(-1) ||
                TimeZoneInfo.Local.IsInvalidTime(plan.Start) || plan.Limit < 0 || !plan.Daily && plan.Limit != 1)
                throw new WorkspaceException("请核对标题、内容、接收人、服务器时间和次数。", HttpStatusCode.BadRequest);
            var members = Snapshot().Members.Select(m => m.Profile.DeviceId).ToHashSet();
            if (plan.Recipients.Any(d => d == null || !members.Contains(d) && previous?.Confirmed.ContainsKey(d) != true))
                throw new WorkspaceException("接收设备已变更，请刷新。", HttpStatusCode.BadRequest);

            if (previous != null && !reschedule && plan.Limit != 0 && plan.Limit < previous.Confirmed.Values.Max())
                throw new WorkspaceException("次数不能少于已确认次数，请改用新的首次时间。", HttpStatusCode.BadRequest);
            if (enable && previous?.StopMarker > 0 && plan.Start < now.AddMinutes(-1))
                throw new WorkspaceException("请为重新启用的任务设置新的首次时间。", HttpStatusCode.BadRequest);
            var id = existingId ?? Guid.NewGuid().ToString("N");
            var stopped = previous?.StopMarker > 0 && !enable ? (reschedule ? 1 :
                Math.Min(previous.StopMarker - 1, plan.Due(now)) + 1) : 0;
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var insert = Command(db, """
                INSERT INTO notices VALUES($id,$plan,$stopped)
                ON CONFLICT(id) DO UPDATE SET plan=excluded.plan,stopped=excluded.stopped
                """, "$id", id, "$stopped", stopped,
                "$plan", JsonSerializer.Serialize(plan, WorkspaceProtocol.Json));
            insert.Transaction = tx;
            insert.ExecuteNonQuery();
            if (previous != null)
            {
                // In-flight confirmations from an older schedule must not acknowledge its replacement.
                if (reschedule)
                {
                    using var rotate = Command(db, "INSERT OR REPLACE INTO notice_delivery VALUES($id,$delivery)",
                        "$id", id, "$delivery", Guid.NewGuid().ToString("N"));
                    rotate.Transaction = tx;
                    rotate.ExecuteNonQuery();
                }
                using var clear = Command(db, "DELETE FROM notice_ack WHERE notice=$id", "$id", id);
                clear.Transaction = tx;
                clear.ExecuteNonQuery();
            }
            foreach (var device in plan.Recipients)
            {
                using var add = Command(db, "INSERT INTO notice_ack VALUES($id,$device,$confirmed)", "$id", id, "$device", device,
                    "$confirmed", reschedule ? 0 : previous!.Confirmed.GetValueOrDefault(device));
                add.Transaction = tx;
                add.ExecuteNonQuery();
            }
            if (previous != null)
            {
                // Metadata edits keep the agreed deadline for recipients still on the same schedule.
                using var cleanup = Command(db, """
                    DELETE FROM notice_snooze WHERE notice=$id AND
                    ($reset OR device NOT IN (SELECT device FROM notice_ack WHERE notice=$id))
                    """, "$id", id, "$reset", reschedule || plan.SnoozeMinutes == 0 ? 1 : 0);
                cleanup.Transaction = tx;
                cleanup.ExecuteNonQuery();
            }
            tx.Commit();
            Audit(previous == null ? "notice.schedule" : "notice.edit", "admin", id, "OK");
            return id;
        }
    }

    public bool DeleteNotice(string id)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM notice_snooze WHERE notice=$id", "DELETE FROM notice_ack WHERE notice=$id", "DELETE FROM notice_delivery WHERE notice=$id",
                "DELETE FROM notices WHERE id=$id" })
            {
                using var command = Command(db, sql, "$id", id);
                command.Transaction = tx;
                command.ExecuteNonQuery();
            }
            tx.Commit();
            Audit("notice.delete", "admin", id, "OK");
            return true;
        }
    }

    public bool StopNotice(string id)
    {
        lock (gate)
        {
            using var db = Open();
            var row = NoticeRows(id: id).SingleOrDefault() ?? throw new KeyNotFoundException();
            if (row.StopMarker != 0) return true;
            using var tx = db.BeginTransaction();
            using var stop = Command(db, "UPDATE notices SET stopped=$marker WHERE id=$id", "$id", id,
                "$marker", row.Plan.Due(noticeClock.GetLocalNow().DateTime) + 1);
            stop.Transaction = tx;
            if (stop.ExecuteNonQuery() == 0) throw new KeyNotFoundException();
            using var clear = Command(db, "DELETE FROM notice_snooze WHERE notice=$id", "$id", id);
            clear.Transaction = tx;
            clear.ExecuteNonQuery();
            tx.Commit();
            Audit("notice.stop", "admin", id, "OK");
            return true;
        }
    }

    public ScheduledNotice[] PendingNotices(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var now = noticeClock.GetLocalNow().DateTime;
            return NoticeRows(device).Where(r => !r.SnoozedUntil.ContainsKey(device) && r.Confirmed[device] < r.Plan.Due(now))
                .Select(r => new ScheduledNotice(r.Delivery, r.Confirmed[device] + 1, r.Plan.Title, r.Plan.Message,
                    r.Plan.Start.AddDays(r.Confirmed[device]), r.Plan.SnoozeMinutes))
                .OrderBy(n => n.ScheduledLocal).Take(10).ToArray();
        }
    }

    public bool SnoozeNotice(string token, string device, string id, int number)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var row = NoticeRows(device).SingleOrDefault(r => r.Delivery == id) ?? throw new KeyNotFoundException();
            var now = noticeClock.GetLocalNow();
            if (row.Plan.SnoozeMinutes <= 0 || number != row.Confirmed[device] + 1 || number > row.Plan.Due(now.DateTime))
                throw new WorkspaceException("当前提醒不能延时，请刷新后重试。", HttpStatusCode.Conflict);
            // A retry after a lost response must not extend the original deadline.
            if (row.SnoozedUntil.ContainsKey(device)) return true;
            using var db = Open();
            using var save = Command(db, "INSERT OR REPLACE INTO notice_snooze VALUES($id,$device,$number,$until)",
                "$id", row.Id, "$device", device, "$number", number,
                "$until", now.ToUniversalTime().AddMinutes(row.Plan.SnoozeMinutes).ToUnixTimeMilliseconds());
            save.ExecuteNonQuery();
            return true;
        }
    }

    public bool ConfirmNotice(string token, string device, string id, int number)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var row = NoticeRows(device).SingleOrDefault(r => r.Delivery == id) ?? throw new KeyNotFoundException();
            if (number <= 0 || number > row.Plan.Due(noticeClock.GetLocalNow().DateTime) || number > row.Confirmed[device] + 1)
                throw new WorkspaceException("提醒尚未到期或确认顺序无效。", HttpStatusCode.Conflict);
            if (number <= row.Confirmed[device]) return true;
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var update = Command(db, "UPDATE notice_ack SET confirmed=$n WHERE notice=$id AND device=$device",
                "$n", number, "$id", row.Id, "$device", device);
            update.Transaction = tx;
            update.ExecuteNonQuery();
            using var clear = Command(db, "DELETE FROM notice_snooze WHERE notice=$id AND device=$device",
                "$id", row.Id, "$device", device);
            clear.Transaction = tx;
            clear.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapNotices(this WebApplication app)
    {
        const string admin = "/admin/api/notices";
        const string inbox = "/api/v1/workspace/notices";
        app.MapGet(admin, (WorkspaceHub h) => Results.Ok(h.NoticeAdmin()));
        app.MapPost(admin, (WorkspaceHub h, NoticePlan plan) => Execute(() => Results.Ok(new { id = h.Schedule(plan) })));
        app.MapPut(admin + "/{id}", (WorkspaceHub h, string id, NoticePlan plan, bool? enable) =>
            Execute(() => Results.Ok(new { id = h.Schedule(plan, id, enable == true) })));
        app.MapPost(admin + "/{id}/stop", (WorkspaceHub h, string id, HttpRequest request) =>
            request.HasJsonContentType() ? Execute(() => Results.Ok(h.StopNotice(id))) : Results.BadRequest());
        // Older admin pages used DELETE to stop. Require an explicit flag for permanent removal.
        app.MapDelete(admin + "/{id}", (WorkspaceHub h, string id, bool? permanent) =>
            Execute(() => Results.Ok(permanent == true ? h.DeleteNotice(id) : h.StopNotice(id))));
        app.MapGet(inbox, (WorkspaceHub h, HttpContext c) => Execute(() => Results.Ok(h.PendingNotices(Token(c), Device(c)))));
        app.MapPost(inbox + "/{id}/{number:int}/ack", (WorkspaceHub h, HttpContext c, string id, int number) =>
            Execute(() => Results.Ok(h.ConfirmNotice(Token(c), Device(c), id, number))));
        app.MapPost(inbox + "/{id}/{number:int}/snooze", (WorkspaceHub h, HttpContext c, string id, int number) =>
            Execute(() => Results.Ok(h.SnoozeNotice(Token(c), Device(c), id, number))));
    }
}
