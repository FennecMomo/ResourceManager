using ResourceManager.Core;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public sealed class PersonalToolsTests
{
    private static readonly DateTime First = new(2028, 2, 28, 10, 0, 30, DateTimeKind.Unspecified);

    [Fact]
    public void PriorMemoJsonRetainsDeadlineAndNewUndatedMemosSurviveRoundTrip()
    {
        var prior = System.Text.Json.JsonSerializer.Deserialize<DesktopMemo>("""
            {"Id":"test","Text":"以前的备忘","Deadline":"2026-12-30T15:40:00","Created":"2026-12-23T10:00:00","Pinned":true,"Locked":false,"Left":44,"Top":88}
            """)!;
        Assert.Equal(new DateTime(2026,12,30,15,40,0), prior.Deadline);
        Assert.Equal(0, prior.Transparency);
        var untimed = DesktopMemo.Save(prior, prior.Text, null, First, true, false, 50);
        Assert.Null(untimed.Deadline);
        Assert.Equal(0, untimed.Urgency(First.AddYears(10)));
        Assert.Equal(44d, untimed.Left);
        Assert.Equal(untimed, System.Text.Json.JsonSerializer.Deserialize<DesktopMemo>(System.Text.Json.JsonSerializer.Serialize(untimed)));
        Assert.Throws<ArgumentException>(() => DesktopMemo.Save(null, "横条", null, First, true, true, 81));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    public void LocalOccurrencesFollowServerCalendarAcrossOfflineGaps(bool daily, int limit)
    {
        var server = new NoticePlan("会议", "查收", ["device"], First, daily, limit);
        var plan = PersonalReminder.Schedule(null, "会议", "查收", First, daily, limit, 0, new(First.AddHours(-1)));
        foreach (var day in new[] { 0, 1, 2, 15 })
        foreach (var offset in new[] { -1, 0, 1 })
        {
            var time = First.AddDays(day).AddSeconds(offset);
            var now = new DateTimeOffset(time);
            var expected = server.Due(time);
            while (plan.Due(now) is { } due)
            {
                Assert.InRange(due.Number, 1, expected);
                Assert.Equal(First.AddDays(due.Number - 1), due.ScheduledLocal);
                plan = plan.Respond(due, now, false);
                Assert.Throws<InvalidOperationException>(() => plan.Respond(due, now, false));
            }
            Assert.Equal(expected, plan.Confirmed);
        }
        Assert.Equal(limit != 0, plan.Completed);
    }

    [Fact]
    public void SnoozedDeadlineSurvivesMetadataAndDelayEditButNotReschedule()
    {
        var now = new DateTimeOffset(First);
        var original = PersonalReminder.Schedule(null, "提醒", "初稿", First, true, 4, 15, now);
        var delivery = original.Due(now)!;
        var waiting = original.Respond(delivery, now, true);
        var edited = PersonalReminder.Schedule(waiting, "提醒", "修改", First, true, 4, 5, now);
        Assert.Null(edited.Due(now.AddMinutes(14)));
        var resumed = edited.Due(now.AddMinutes(15))!;
        Assert.Equal("修改", resumed.Message);
        Assert.Equal(5, resumed.SnoozeMinutes);
        Assert.Throws<InvalidOperationException>(() => edited.Respond(delivery, now.AddMinutes(15), false));
        var newTime = PersonalReminder.Schedule(edited, "提醒", "再改", First.AddMinutes(3), true, 0, 0, now);
        Assert.Equal(original.Id, newTime.Id);
        Assert.Null(newTime.SnoozedUntil);
        Assert.Throws<InvalidOperationException>(() => newTime.Respond(newTime.Due(now.AddMinutes(3))!, now.AddMinutes(3), true));
        Assert.Throws<ArgumentException>(() => PersonalReminder.Schedule(null, "标题", "内容", First.AddHours(-1), true, 0, 0, now));
        Assert.Throws<ArgumentException>(() => PersonalReminder.Schedule(original with { Confirmed = 2 }, "标题", "内容", First, true, 1, 0, now));
    }

    [Fact]
    public void MemoUsesLastDayOrShorterLifetimeAndPreservesAnchorOnTextEdits()
    {
        var memo = DesktopMemo.Save(null, "步骤一\r\n步骤二", First.AddDays(4), First, true, true) with { Left = 0, Top = 8 };
        Assert.Equal("步骤一 步骤二", memo.Line);
        Assert.Equal(0, memo.Urgency(First.AddDays(3)));
        Assert.Equal(.5, memo.Urgency(First.AddHours(84)));
        Assert.Equal(1, memo.Urgency(First.AddDays(6)));
        var edited = DesktopMemo.Save(memo, "改名", memo.Deadline, First.AddHours(90), true, true);
        Assert.Equal(memo.Created, edited.Created);
        Assert.Equal(.75, edited.Urgency(First.AddHours(90)));
        var moved = DesktopMemo.Save(edited, "改名", First.AddHours(96), First.AddHours(90), false, true);
        Assert.Equal(edited, moved with { Pinned = true });
        var shortened = DesktopMemo.Save(edited, "改名", First.AddHours(92), First.AddHours(90), true, true);
        Assert.Equal(.5, shortened.Urgency(First.AddHours(91)));
        Assert.Equal(edited.Left, shortened.Left);
        Assert.Throws<ArgumentException>(() => DesktopMemo.Save(null, "  ", First, First, false, false));
    }
}
