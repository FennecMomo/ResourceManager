using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.Core;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    private sealed class NoticeClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 22, 13, 30, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan delta) => now += delta;
    }

    [Fact]
    public async Task SnoozeIsPerRecipientAndOccurrenceAndSurvivesRestart()
    {
        using var space = new Space();
        var clock = new NoticeClock();
        var a = new NodeStore(space.Path("a"));
        var b = new NodeStore(space.Path("b"));
        using var ca = new WorkspaceClient(a, "1.8.0");
        using var cb = new WorkspaceClient(b, "1.8.0");
        var recipient = a.GetSettings().Profile.DeviceId;
        var plan = new NoticePlan("例会", "会议室", [recipient, b.GetSettings().Profile.DeviceId],
            clock.GetLocalNow().DateTime, true, 2, 10);
        ScheduledNotice first;
        await using (var server = await Host.Start(space.Path("server"), clock))
        {
            var binding = await Bind(ca, server.Address);
            var sa = await ca.JoinAsync(binding);
            var sb = await cb.JoinAsync(binding);
            using var admin = new HttpClient { BaseAddress = new Uri(server.Address) };
            using var created = await admin.PostAsJsonAsync("admin/api/notices", plan);
            created.EnsureSuccessStatusCode();
            first = Assert.Single(await ca.PendingNoticesAsync(binding, sa, default));
            Assert.Equal(10, first.SnoozeMinutes);
            Assert.True(await ca.SnoozeNoticeAsync(binding, sa, first with { SnoozeMinutes = 99 }, default));
            Assert.Empty(await ca.PendingNoticesAsync(binding, sa, default));
            Assert.Equal(first, Assert.Single(await cb.PendingNoticesAsync(binding, sb, default)));
            Assert.True(await cb.AcknowledgeNoticeAsync(binding, sb, first, default));
            clock.Advance(TimeSpan.FromMinutes(3));
            Assert.True(await ca.SnoozeNoticeAsync(binding, sa, first, default));
            using var edited = await admin.PutAsJsonAsync("admin/api/notices/" + first.Id, plan with { Message = "改到二楼", SnoozeMinutes = 5 });
            edited.EnsureSuccessStatusCode();
            var info = await admin.GetFromJsonAsync<JsonElement>("admin/api/notices");
            var task = info.GetProperty("tasks")[0];
            Assert.Equal(1, task.GetProperty("due").GetInt32());
            Assert.Equal(0, task.GetProperty("confirmed").GetProperty(recipient).GetInt32());
            Assert.Equal(clock.GetUtcNow().AddMinutes(7), task.GetProperty("snoozedUntil").GetProperty(recipient).GetDateTimeOffset());
        }

        await using var restarted = await Host.Start(space.Path("server"), clock);
        var current = await Bind(ca, restarted.Address);
        var session = await ca.JoinAsync(current);
        var other = await cb.JoinAsync(current);
        Task<ScheduledNotice[]> Inbox() => ca.PendingNoticesAsync(current, session, default);
        clock.Advance(TimeSpan.FromMinutes(7) - TimeSpan.FromMilliseconds(1));
        Assert.Empty(await Inbox());
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var next = Assert.Single(await Inbox());
        Assert.Equal(first with { Message = "改到二楼", SnoozeMinutes = 5 }, next);
        Assert.Empty(await cb.PendingNoticesAsync(current, other, default));
        Assert.True(await ca.SnoozeNoticeAsync(current, session, next, default));
        Assert.Empty(await Inbox());
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(next, Assert.Single(await Inbox()));
        Assert.True(await ca.AcknowledgeNoticeAsync(current, session, next, default));
        Assert.Empty(await Inbox());
        clock.Advance(TimeSpan.FromDays(1));
        var second = Assert.Single(await Inbox());
        Assert.Equal(2, second.Number);
        Assert.Equal(first.ScheduledLocal.AddDays(1), second.ScheduledLocal);
        Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<WorkspaceException>(() =>
            ca.SnoozeNoticeAsync(current, session, first, default))).Code);
        Assert.True(await ca.AcknowledgeNoticeAsync(current, session, second, default));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(await Inbox());
    }

    [Fact]
    public async Task SnoozeRespectsRecipientChangesDisabledPlansAndScheduleReplacement()
    {
        using var space = new Space();
        var clock = new NoticeClock();
        await using var server = await Host.Start(space.Path("server"), clock);
        var a = new NodeStore(space.Path("a"));
        var b = new NodeStore(space.Path("b"));
        using var client = new WorkspaceClient(a, "1.8.0");
        using var other = new WorkspaceClient(b, "1.7.1");
        var binding = await Bind(client, server.Address);
        var session = await client.JoinAsync(binding);
        var outsider = await other.JoinAsync(binding);
        var plan = new NoticePlan("测试提醒", "内容", [a.GetSettings().Profile.DeviceId], clock.GetLocalNow().DateTime, false, 1);
        using var admin = new HttpClient { BaseAddress = new Uri(server.Address) };
        const string route = "/admin/api/notices";
        using var bad = await admin.PostAsJsonAsync(route, plan with { SnoozeMinutes = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        // A pre-snooze client or persisted plan omits the new field.
        using var legacy = await admin.PostAsJsonAsync(route, new { plan.Title, plan.Message, plan.Recipients, plan.Start, plan.Daily, plan.Limit });
        legacy.EnsureSuccessStatusCode();
        Task<ScheduledNotice[]> Inbox() => client.PendingNoticesAsync(binding, session, default);
        Task<bool> Defer(ScheduledNotice n) => client.SnoozeNoticeAsync(binding, session, n, default);
        var item = Assert.Single(await Inbox());
        Assert.Equal(0, item.SnoozeMinutes);
        Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<WorkspaceException>(() => Defer(item))).Code);
        var path = route + "/" + item.Id;
        async Task Edit(NoticePlan value)
        {
            using var response = await admin.PutAsJsonAsync(path, value);
            response.EnsureSuccessStatusCode();
        }
        var enabled = plan with { SnoozeMinutes = 15 };
        await Edit(enabled);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<WorkspaceException>(() =>
            other.SnoozeNoticeAsync(binding, outsider, item, default))).Code);
        Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<WorkspaceException>(() => Defer(item with { Number = 2 }))).Code);
        Assert.True(await Defer(item));
        await Edit(plan);
        Assert.Equal(item, Assert.Single(await Inbox()));
        await Edit(enabled);
        Assert.True(await Defer(item));
        await Edit(enabled with { Recipients = [b.GetSettings().Profile.DeviceId] });
        Assert.Empty(await Inbox());
        await Edit(enabled);
        Assert.Equal(15, Assert.Single(await Inbox()).SnoozeMinutes);
        Assert.True(await Defer(item));
        await Edit(enabled with { Start = plan.Start.AddSeconds(-1) });
        var replacement = Assert.Single(await Inbox());
        Assert.NotEqual(item.Id, replacement.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<WorkspaceException>(() => Defer(item))).Code);
        Assert.True(await Defer(replacement));
        using var stop = await admin.PostAsJsonAsync(path + "/stop", new { });
        stop.EnsureSuccessStatusCode();
        Assert.Empty(await Inbox());
        using var resume = await admin.PutAsJsonAsync(path + "?enable=true", enabled with { Start = plan.Start.AddSeconds(-1) });
        resume.EnsureSuccessStatusCode();
        Assert.Equal(replacement, Assert.Single(await Inbox()));
        Assert.True(await Defer(replacement));
        using var delete = await admin.DeleteAsync(path + "?permanent=true");
        delete.EnsureSuccessStatusCode();
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(await Inbox());
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<WorkspaceException>(() => Defer(replacement))).Code);
    }
}
