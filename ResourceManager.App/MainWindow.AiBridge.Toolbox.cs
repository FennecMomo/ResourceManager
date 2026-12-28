using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class ToolboxView
{
    internal DateTimeOffset LocalTime => Now;
    internal IReadOnlyDictionary<string, DesktopMemo> SavedMemos => memos;
    internal IReadOnlyDictionary<string, PersonalReminder> SavedReminders => reminders;
    internal bool Available => store != null && !stopped;

    // MCP and the editor share one dispatcher and one live model. Never replace a draft or select a new record.
    private void ApplyToolChange(bool memo, string id, Action save, bool deleting = false)
    {
        var selectedHere = memoMode == memo && selected == id;
        if (drafts.ContainsKey((memo, id)) || selectedHere && (saved != ReadForm() ||
            DeleteConfirm.Visibility == Visibility.Visible || Clock.Visibility == Visibility.Visible))
            throw new InvalidOperationException("toolbox_unsaved_changes");
        save();
        if (selectedHere) LoadEditor(deleting ? null : id);
        RefreshEntries();
        if (!memo) Tick();
    }

    internal void SaveFromBridge(DesktopMemo memo) =>
        ApplyToolChange(true, memo.Id, () => PersistMemo(memo));
    internal void SaveFromBridge(PersonalReminder plan) =>
        ApplyToolChange(false, plan.Id, () => PersistReminder(plan));
    internal void DeleteFromBridge(bool memo, string id) =>
        ApplyToolChange(memo, id, () => RemoveTool(memo, id), deleting: true);
}

public partial class MainWindow
{
    private static string ToolRevision<T>(T item) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item, LocalAiBridge.Json)));

    private static DateTime ToolTime(string value) =>
        DateTime.TryParseExact(value, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : throw new ArgumentException("请使用本机时间 yyyy-MM-dd HH:mm:ss。");

    private AiBridgeResponse ToolboxAction(string command, JsonElement args)
    {
        if (!Tools.Available) return new(false, "toolbox_not_ready");
        var now = Tools.LocalTime;
        static object MemoInfo(DesktopMemo note) => new
        {
            note.Id, revision = ToolRevision(note), note.Text, note.Deadline, note.Created, note.Pinned, note.Locked, note.Transparency
        };
        object ReminderInfo(PersonalReminder plan) => new
        {
            plan.Id, revision = ToolRevision(plan), plan.Title, plan.Message, plan.Start, plan.Daily, plan.Limit,
            plan.SnoozeMinutes, plan.SnoozedUntil, plan.Confirmed, plan.Completed, plan.Next,
            enabled = !plan.Stopped, dueNumber = plan.Due(now)?.Number
        };
        if (command is "list_memos" or "list_personal_reminders")
        {
            var query = Optional(args, "query", 200) ?? "";
            bool Match(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            var offset = Offset(args);
            var count = Limit(args, 20);
            if (command == "list_memos")
            {
                var matches = Tools.SavedMemos.Values.Where(m => Match(m.Text) || m.Id == query)
                    .OrderByDescending(m => m.Created).ToArray();
                return new(true, Data: new { now, total = matches.Length, memos = matches.Skip(offset).Take(count).Select(MemoInfo).ToArray() });
            }
            var plans = Tools.SavedReminders.Values.Where(r => Match(r.Title) || Match(r.Message) || r.Id == query)
                .OrderBy(r => r.Next ?? DateTime.MaxValue).ToArray();
            return new(true, Data: new { now, total = plans.Length, reminders = plans.Skip(offset).Take(count).Select(ReminderInfo).ToArray() });
        }

        int? ReadNumber(string name, int maximum = int.MaxValue)
        {
            var value = OptionalLong(args, name);
            if (value < 0 || value > maximum) throw new ArgumentException($"{name} 必须是 0 到 {maximum} 之间的整数。");
            return (int?)value;
        }
        var id = Optional(args, "id", 32);
        var revision = Optional(args, "revision", 64);
        if ((id == null) != (revision == null) || id == null && command is not ("save_memo" or "save_personal_reminder"))
            return new(false, "请从列表获取对应的 id 和 revision。");
        T? Previous<T>(IReadOnlyDictionary<string, T> records) where T : class
        {
            if (id == null) return null;
            if (!records.TryGetValue(id, out var item)) throw new InvalidOperationException("toolbox_item_not_found");
            if (ToolRevision(item) != revision) throw new InvalidOperationException("toolbox_revision_changed");
            return item;
        }
        if (command is "save_memo" or "delete_memo")
        {
            var previous = Previous(Tools.SavedMemos);
            if (command == "delete_memo")
            {
                Tools.DeleteFromBridge(true, id!);
                return new(true, Data: new { id, deleted = true });
            }
            var deadline = Optional(args, "deadline", 19) switch
            {
                null => previous?.Deadline,
                "" => null,
                var text => ToolTime(text)
            };
            var note = DesktopMemo.Save(previous, Optional(args, "text", 2000) ?? previous?.Text ?? "",
                deadline, now.LocalDateTime, OptionalBool(args, "pinned") ?? previous?.Pinned ?? false,
                OptionalBool(args, "locked") ?? previous?.Locked ?? false, ReadNumber("transparency", 80));
            Tools.SaveFromBridge(note);
            return new(true, Data: MemoInfo(Tools.SavedMemos[note.Id]));
        }

        var old = Previous(Tools.SavedReminders);
        if (command == "delete_personal_reminder")
        {
            Tools.DeleteFromBridge(false, id!);
            return new(true, Data: new { id, deleted = true });
        }
        PersonalReminder plan;
        if (command == "respond_personal_reminder")
        {
            var number = RequiredInt(args, "number", 1, int.MaxValue);
            if (old!.Due(now) is not { } notice || notice.Number != number) return new(false, "reminder_not_due_or_changed");
            plan = old.Respond(notice, now, RequiredBool(args, "snooze"));
        }
        else
        {
            var start = Optional(args, "start", 19) is { } value ? ToolTime(value)
                : old?.Start ?? throw new ArgumentException("请提供首次提醒时间 start。");
            var daily = OptionalBool(args, "daily") ?? old?.Daily ?? false;
            var enabled = OptionalBool(args, "enabled");
            var limit = ReadNumber("limit") ?? (old?.Daily == true ? old.Limit : daily ? 0 : 1);
            var delay = ReadNumber("snoozeMinutes") ?? old?.SnoozeMinutes ?? 0;
            plan = PersonalReminder.Schedule(old, Optional(args, "title", 80) ?? old?.Title ?? "",
                Optional(args, "message", 2000) ?? old?.Message ?? "", start, daily, limit, delay, now,
                enable: enabled == true && old?.Stopped == true);
            if (enabled == false) plan = plan with { Stopped = true, SnoozedUntil = null };
            if (enabled == true && plan.Completed) return new(false, "提醒已完成，请设置新的首次时间。");
        }
        Tools.SaveFromBridge(plan);
        return new(true, Data: ReminderInfo(plan));
    }
}
