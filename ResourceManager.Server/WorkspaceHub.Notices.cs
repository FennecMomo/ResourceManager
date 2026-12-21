using System.Net;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed record NoticePlan(string Title, string Message, string[] Recipients, DateTime Start, bool Daily, int Limit)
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
    private sealed record NoticeRow(string Id, NoticePlan Plan, int StopMarker, Dictionary<string, int> Confirmed);

    private List<NoticeRow> NoticeRows(string? device = null, string? id = null)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT n.id,n.plan,n.stopped,a.device,a.confirmed FROM notices n
            JOIN notice_ack a ON n.id=a.notice
            WHERE ($device='' OR (a.device=$device AND n.stopped=0)) AND ($id='' OR n.id=$id)
            ORDER BY n.rowid DESC
            """, "$device", device ?? "", "$id", id ?? "");
        using var reader = cmd.ExecuteReader();
        var rows = new List<NoticeRow>();
        while (reader.Read())
        {
            if (rows.Count == 0 || rows[^1].Id != reader.GetString(0))
                rows.Add(new(reader.GetString(0), JsonSerializer.Deserialize<NoticePlan>(reader.GetString(1), WorkspaceProtocol.Json)!,
                    reader.GetInt32(2), new()));
            rows[^1].Confirmed.Add(reader.GetString(3), reader.GetInt32(4));
        }
        return rows;
    }

    public object NoticeAdmin()
    {
        lock (gate)
        {
            var now = DateTime.Now;
            var members = Snapshot().Members.Select(m => new { m.Profile.DeviceId, m.Profile.Nickname, m.Profile.Version, m.Online }).ToArray();
            var tasks = NoticeRows().Select(r => new { r.Id, r.Plan, stopped = r.StopMarker != 0, r.Confirmed, due = r.StopMarker == 0 ? r.Plan.Due(now) : r.StopMarker - 1 }).ToArray();
            return new { now, zone = TimeZoneInfo.Local.Id, members, tasks };
        }
    }

    public string Schedule(NoticePlan plan)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(plan.Title) || plan.Title.Length > 80 ||
                string.IsNullOrWhiteSpace(plan.Message) || plan.Message.Length > 2000 ||
                plan.Recipients is not { Length: > 0 } || plan.Recipients.Distinct().Count() != plan.Recipients.Length ||
                plan.Start.Kind != DateTimeKind.Unspecified || plan.Start < DateTime.Now.AddMinutes(-1) ||
                TimeZoneInfo.Local.IsInvalidTime(plan.Start) || plan.Limit < 0 || !plan.Daily && plan.Limit != 1)
                throw new WorkspaceException("请核对标题、内容、接收人、服务器时间和次数。", HttpStatusCode.BadRequest);
            var members = Snapshot().Members.Select(m => m.Profile.DeviceId).ToHashSet();
            if (plan.Recipients.Any(d => !members.Contains(d)))
                throw new WorkspaceException("接收设备已变更，请刷新。", HttpStatusCode.BadRequest);

            var id = Guid.NewGuid().ToString("N");
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var insert = Command(db, "INSERT INTO notices VALUES($id,$plan,0)", "$id", id,
                "$plan", JsonSerializer.Serialize(plan, WorkspaceProtocol.Json));
            insert.Transaction = tx;
            insert.ExecuteNonQuery();
            foreach (var device in plan.Recipients)
            {
                using var add = Command(db, "INSERT INTO notice_ack VALUES($id,$device,0)", "$id", id, "$device", device);
                add.Transaction = tx;
                add.ExecuteNonQuery();
            }
            tx.Commit();
            Audit("notice.schedule", "admin", id, "OK");
            return id;
        }
    }

    public bool StopNotice(string id)
    {
        lock (gate)
        {
            using var db = Open();
            var row = NoticeRows(id: id).SingleOrDefault() ?? throw new KeyNotFoundException();
            if (row.StopMarker != 0) return true;
            using var stop = Command(db, "UPDATE notices SET stopped=$marker WHERE id=$id", "$id", id,
                "$marker", row.Plan.Due(DateTime.Now) + 1);
            if (stop.ExecuteNonQuery() == 0) throw new KeyNotFoundException();
            Audit("notice.stop", "admin", id, "OK");
            return true;
        }
    }

    public ScheduledNotice[] PendingNotices(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var now = DateTime.Now;
            return NoticeRows(device).Where(r => r.Confirmed[device] < r.Plan.Due(now))
                .Select(r => new ScheduledNotice(r.Id, r.Confirmed[device] + 1, r.Plan.Title, r.Plan.Message,
                    r.Plan.Start.AddDays(r.Confirmed[device])))
                .OrderBy(n => n.ScheduledLocal).Take(10).ToArray();
        }
    }

    public bool ConfirmNotice(string token, string device, string id, int number)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            var row = NoticeRows(device, id).SingleOrDefault() ?? throw new KeyNotFoundException();
            if (number <= 0 || number > row.Plan.Due(DateTime.Now) || number > row.Confirmed[device] + 1)
                throw new WorkspaceException("提醒尚未到期或确认顺序无效。", HttpStatusCode.Conflict);
            if (number <= row.Confirmed[device]) return true;
            using var db = Open();
            using var update = Command(db, "UPDATE notice_ack SET confirmed=$n WHERE notice=$id AND device=$device",
                "$n", number, "$id", id, "$device", device);
            update.ExecuteNonQuery();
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
        app.MapDelete(admin + "/{id}", (WorkspaceHub h, string id) => Execute(() => Results.Ok(h.StopNotice(id))));
        app.MapGet(inbox, (WorkspaceHub h, HttpContext c) => Execute(() => Results.Ok(h.PendingNotices(Token(c), Device(c)))));
        app.MapPost(inbox + "/{id}/{number:int}/ack", (WorkspaceHub h, HttpContext c, string id, int number) =>
            Execute(() => Results.Ok(h.ConfirmNotice(Token(c), Device(c), id, number))));
    }
}
