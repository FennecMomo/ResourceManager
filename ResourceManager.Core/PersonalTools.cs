using System.Text.Json;

namespace ResourceManager.Core;

public sealed record PersonalReminder(string Id, string Title, string Message, DateTime Start, bool Daily, int Limit,
    int SnoozeMinutes, int Confirmed = 0, DateTimeOffset? SnoozedUntil = null, bool Stopped = false)
{
    public bool Completed => Limit != 0 && Confirmed >= Limit;
    public DateTime? Next => Stopped || Completed ? null : SnoozedUntil?.LocalDateTime ?? Start.AddDays(Confirmed);

    public static PersonalReminder Schedule(PersonalReminder? previous, string title, string message, DateTime start,
        bool daily, int limit, int snoozeMinutes, DateTimeOffset now, bool enable = false)
    {
        title = title.Trim();
        message = message.Trim();
        if (title.Length is 0 or > 80 || message.Length is 0 or > 2000)
            throw new ArgumentException("请填写标题和提醒内容。");
        var reset = previous == null || previous.Start != start || previous.Daily != daily;
        if (start.Kind != DateTimeKind.Unspecified || TimeZoneInfo.Local.IsInvalidTime(start) ||
            ((reset || enable) && start < now.LocalDateTime.AddMinutes(-1)))
            throw new ArgumentException("请设置有效的本机提醒时间，首次时间不能早于现在。");
        if (limit < 0 || snoozeMinutes < 0) throw new ArgumentException("次数和延时分钟数不能为负。");
        if (!daily) limit = 1;
        var confirmed = reset ? 0 : previous!.Confirmed;
        if (limit != 0 && limit < confirmed) throw new ArgumentException("总次数不能少于已确认次数，请修改首次时间。");
        var delay = !reset && snoozeMinutes > 0 ? previous!.SnoozedUntil : null;
        return new(previous?.Id ?? Guid.NewGuid().ToString("N"), title, message, start, daily, limit,
            snoozeMinutes, confirmed, delay, !enable && previous?.Stopped == true);
    }

    public ScheduledNotice? Due(DateTimeOffset now)
    {
        if (Stopped || Completed || SnoozedUntil > now || now.LocalDateTime < Start.AddDays(Confirmed)) return null;
        return new(Id, Confirmed + 1, Title, Message, Start.AddDays(Confirmed), SnoozeMinutes);
    }

    public PersonalReminder Respond(ScheduledNotice notice, DateTimeOffset now, bool snooze)
    {
        if (Due(now) != notice) throw new InvalidOperationException("提醒已更改或已处理。");
        if (!snooze) return this with { Confirmed = Confirmed + 1, SnoozedUntil = null };
        if (SnoozeMinutes <= 0) throw new InvalidOperationException("当前提醒不允许延时。");
        return this with { SnoozedUntil = now.AddMinutes(SnoozeMinutes) };
    }
}

public sealed record DesktopMemo(string Id, string Text, DateTime? Deadline, DateTime Created,
    bool Pinned, bool Locked, double? Left = null, double? Top = null, int Transparency = 0)
{
    public static DesktopMemo Save(DesktopMemo? previous, string text, DateTime? deadline, DateTime now,
        bool pinned, bool locked, int? transparency = null)
    {
        text = text.Trim();
        if (text.Length is 0 or > 2000) throw new ArgumentException("请填写备忘内容，最多 2000 字。");
        if (deadline is { } end && TimeZoneInfo.Local.IsInvalidTime(end)) throw new ArgumentException("截止时间无效。");
        if (transparency is < 0 or > 80) throw new ArgumentException("透明度范围为 0% 到 80%。");
        return new(previous?.Id ?? Guid.NewGuid().ToString("N"), text, deadline,
            previous != null && previous.Deadline == deadline ? previous.Created : now,
            pinned, locked, previous?.Left, previous?.Top, transparency ?? previous?.Transparency ?? 0);
    }

    public string Line => Text.ReplaceLineEndings(" ").Replace('\t', ' ');
    // Green at the start of the last day (or creation for a shorter memo),
    // amber halfway through that interval and red from the deadline onwards.
    public double Urgency(DateTime now)
    {
        if (Deadline is not { } end) return 0;
        if (now >= end) return 1;
        var span = Math.Clamp((end - Created).TotalSeconds, 1, TimeSpan.FromDays(1).TotalSeconds);
        return Math.Clamp(1 - (end - now).TotalSeconds / span, 0, 1);
    }
}

public sealed partial class NodeStore
{
    public PersonalReminder[] PersonalReminders() => ReadTools<PersonalReminder>("reminder");
    public DesktopMemo[] DesktopMemos() => ReadTools<DesktopMemo>("memo");
    public void SaveReminder(PersonalReminder reminder) => WriteTool(reminder.Id, "reminder", reminder);
    public void SaveMemo(DesktopMemo memo) => WriteTool(memo.Id, "memo", memo);

    private T[] ReadTools<T>(string kind)
    {
        lock (gate)
        {
            using var db = Open();
            using var read = Cmd(db, "SELECT json FROM personal_tools WHERE kind=$kind ORDER BY rowid DESC", "$kind", kind);
            using var reader = read.ExecuteReader();
            var result = new List<T>();
            while (reader.Read()) result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
            return result.ToArray();
        }
    }

    private static readonly JsonSerializerOptions ToolJson = new() { IgnoreReadOnlyProperties = true };

    private void WriteTool<T>(string id, string kind, T value)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("记录编号无效。");
        lock (gate)
        {
            using var db = Open();
            using var save = Cmd(db, """
                INSERT INTO personal_tools VALUES($id,$kind,$json)
                ON CONFLICT(id) DO UPDATE SET json=excluded.json WHERE kind=excluded.kind
                """, "$id", id, "$kind", kind, "$json", JsonSerializer.Serialize(value, ToolJson));
            if (save.ExecuteNonQuery() != 1) throw new InvalidOperationException("工具箱记录类型已变更。");
        }
    }

    public void DeleteTool(string id)
    {
        lock (gate)
        {
            using var db = Open();
            using var delete = Cmd(db, "DELETE FROM personal_tools WHERE id=$id", "$id", id);
            delete.ExecuteNonQuery();
        }
    }
}
