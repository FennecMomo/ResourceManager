using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckToolboxMcp(MainWindow window, NodeStore store)
    {
        await using var bridge = new TestBridge(window);
        await RejectMcp(ListMemos(), "toolbox_not_ready");
        var clock = new ToolboxTime(new DateTimeOffset(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Local)));
        var dialogs = new List<ReminderWindow>();
        var bars = new List<MemoBar>();
        var view = window.Tools;
        view.Start(store, dialogs.Add, bars.Add, clock, false);
        static string Id(JsonElement item) => item.GetProperty("id").GetString()!;
        static string Revision(JsonElement item) => item.GetProperty("revision").GetString()!;
        var planned = ReadMcp(await SavePersonalReminder(title: "提醒", message: "核对数据", start: "2026-12-20 09:02:00",
            daily: true, limit: 2, snoozeMinutes: 3));
        var id = Id(planned);
        Require(store.PersonalReminders().Single().Id == id &&
            ReadMcp(await ListPersonalReminders("核对")).GetProperty("total").GetInt32() == 1, "local scheduling and search");
        await RejectMcp(SavePersonalReminder(id, Revision(planned), start: "2026-12-20T15:00:00Z"), "太长");
        await RejectMcp(RespondPersonalReminder(id, Revision(planned), 1, false), "reminder_not_due");
        view.Entries.SelectedIndex = 0;
        view.Body.Text = "正在修改";
        await RejectMcp(DeletePersonalReminder(id, Revision(planned)), "toolbox_unsaved");
        var memo = ReadMcp(await SaveMemo(text: "会议记录", pinned: true, locked: true, transparency: 25));
        Require(view.Body.Text == "正在修改" && view.HasDrafts && bars.Count == 1 && !bars[0].IsVisible &&
            store.DesktopMemos().Single().Transparency == 25, "other record write preserves unsaved editor and syncs hidden pinned bar");
        view.Body.Text = "核对数据";
        var paused = ReadMcp(await SavePersonalReminder(id, Revision(planned), enabled: false));
        Require(!paused.GetProperty("enabled").GetBoolean() && store.PersonalReminders().Single().Stopped,
            "stop reminder, no schedule reset");
        await RejectMcp(SavePersonalReminder(id, Revision(planned), message: "stale"), "toolbox_revision_changed");
        var resumed = ReadMcp(await SavePersonalReminder(id, Revision(paused), enabled: true));
        clock.Current += TimeSpan.FromMinutes(2);
        view.Tick();
        var due = ReadMcp(await ListPersonalReminders()).GetProperty("reminders")[0];
        Require(due.GetProperty("dueNumber").GetInt32() == 1 && Revision(due) == Revision(resumed) && dialogs.Count == 1,
            "real reminder delivery using fake clock");
        await RejectMcp(RespondPersonalReminder(id, Revision(due), 2, false), "reminder_not_due");
        var delayed = ReadMcp(await RespondPersonalReminder(id, Revision(due), 1, true));
        Require(store.PersonalReminders().Single().SnoozedUntil == clock.Current.AddMinutes(3), "delay uses configured minutes");
        clock.Current += TimeSpan.FromMinutes(3);
        view.Tick();
        var acknowledged = ReadMcp(await RespondPersonalReminder(id, Revision(delayed), 1, false));
        Require(acknowledged.GetProperty("confirmed").GetInt32() == 1 && dialogs.Count == 2 &&
            store.PersonalReminders().Single().Next!.Value.Day == 21, "acknowledge once and retain repeat plan");
        await DeletePersonalReminder(id, Revision(acknowledged));
        var mid = Id(memo);
        await RejectMcp(DeletePersonalReminder(mid, Revision(memo)), "toolbox_item_not_found");
        await RejectMcp(SaveMemo(mid, Revision(memo), transparency: 81), "transparency");
        await RejectMcp(SaveMemo(mid, text: "无修订号"), "revision");
        var edited = ReadMcp(await SaveMemo(mid, Revision(memo), deadline: "2026-12-21 11:30", pinned: false));
        Require(store.DesktopMemos().Single() is { Pinned: false, Locked: true, Transparency: 25, Deadline: not null },
            "partial edit preserves memo attributes");
        await RejectMcp(DeleteMemo(mid, Revision(memo)), "toolbox_revision_changed");
        var restored = ReadMcp(await SaveMemo(mid, Revision(edited), deadline: ""));
        Require(store.DesktopMemos().Single().Deadline == null &&
            Revision(ReadMcp(await ListMemos("会议")).GetProperty("memos")[0]) == Revision(restored), "clear deadline and verify from list");
        await DeleteMemo(mid, Revision(restored));
        Require(store.DesktopMemos().Length == 0 && store.PersonalReminders().Length == 0 &&
            !window.IsVisible && dialogs.All(d => !d.IsVisible) && !view.HasDrafts, "remove only requested items, no visible windows");
        view.Stop();
    }
}
