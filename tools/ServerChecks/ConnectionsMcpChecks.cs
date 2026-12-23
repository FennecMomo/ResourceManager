using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;
using ResourceManager.Server;
using System.Net.Http;
using System.Net.Http.Json;

internal static partial class Program
{
    private static async Task CheckConnectionsMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, WorkspaceClient client, string otherDevice)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var second = window.Servers.Single(s => s != row);
        var directory = ReadMcp(await ListServerDirectory()).GetProperty("servers");
        Require(directory.GetArrayLength() == 2 && directory.EnumerateArray().All(s => s.GetProperty("connected").GetBoolean()),
            "inspect two online bindings");
        await RejectMcp(AddServer("重复", row.Address), "已经添加");
        await RejectMcp(EditServer(server, address: second.Address), "不是原服务器");
        Require(row.Status == "在线" && row.Session != null && store.GetServerBindings().Single(b => b.Id == server).Address == row.Address,
            "changed identity rejected before stopping working connection");
        var diagnosis = ReadMcp(await DiagnoseServer(row.Address));
        Require(!diagnosis.GetProperty("failed").GetBoolean() && diagnosis.GetProperty("copyText").GetString()!.Length > 20,
            "same personal diagnostic report");
        var old = second.Binding;
        await EditServer(old.Id, "改名");
        await Until(() => window.Servers.Any(s => s.Binding.Id == old.Id && s.Name == "改名" && s.Status == "在线"));
        await ConnectServer(old.Id);
        await Until(() => window.Servers.Any(s => s.Binding.Id == old.Id && s.Status == "在线"));
        await RemoveServer(old.Id);
        Require(store.GetServerBindings().Count == 1 && window.Servers.Single() == row, "remove local binding only");
        var added = McpId(await AddServer("手动连接", old.Address), "serverId");
        await Until(() => window.Servers.Any(s => s.Binding.Id == added && s.Status == "在线"));
        await RemoveServer(added);
        var candidate = MainWindow.ServerTabRow.Candidate(await client.InspectAsync(old.Address), old.Address);
        window.ServerDirectory.Add(candidate);
        var found = ReadMcp(await ListServerDirectory()).GetProperty("servers")[1];
        Require(found.GetProperty("discovered").GetBoolean() && found.GetProperty("serverId").ValueKind == JsonValueKind.Null,
            "discovered server represented separately");
        var rejoined = McpId(await ConnectServer(found.GetProperty("serverIdentity").GetString()!), "serverId");
        await Until(() => window.Servers.Any(s => s.Binding.Id == rejoined && s.Status == "在线"));
        Require(store.GetServerBindings().Single(b => b.Id == rejoined).ServerId == old.ServerId, "joined authenticated discovery candidate");
        var device = store.GetSettings().Profile.DeviceId;
        using var http = new HttpClient { BaseAddress = new Uri(row.Address) };
        const string route = "/admin/api/notices";
        async Task<string> Create(string recipient, int minutes)
        {
            var plan = new NoticePlan("个人提醒", "仅收件端", [recipient],
                DateTime.SpecifyKind(DateTime.Now.AddSeconds(-2), DateTimeKind.Unspecified), false, 1, minutes);
            using var response = await http.PostAsJsonAsync(route, plan);
            response.EnsureSuccessStatusCode();
            return McpId(await response.Content.ReadAsStringAsync(), "id");
        }
        var another = await Create(otherDevice, 1);
        var due = await Create(device, 1);
        var fixedTime = await Create(device, 0);
        var popups = new List<ReminderWindow>();
        Task Poll() => window.ReceiveNoticesAsync(row, row.Session!, popups.Add, default);
        await Poll();
        Require(ReadMcp(await ListNotices(server)).GetProperty("notices").GetArrayLength() == 2 &&
            popups.Count == 2 && popups.All(p => !p.IsVisible), "only caller inbox, no windows shown");
        await RejectMcp(AcknowledgeNotice(server, another, 1), "notice_not_pending");
        await RejectMcp(AcknowledgeNotice(server, due, 2), "notice_not_pending");
        await RejectMcp(SnoozeNotice(server, fixedTime, 1), "未开启");
        await SnoozeNotice(server, due, 1);
        await AcknowledgeNotice(server, fixedTime, 1);
        await Poll();
        Require(popups.Count == 2 && popups.Count(p => p.Confirmed) == 1 && popups.Count(p => p.Snoozed) == 1 &&
            ReadMcp(await ListNotices(server)).GetProperty("notices").GetArrayLength() == 0, "responses close matching popup without double handling");
        var plans = (await http.GetFromJsonAsync<JsonElement>(route)).GetProperty("tasks").EnumerateArray().ToArray();
        var delayed = plans.Single(p => p.GetProperty("id").GetString() == due);
        Require(delayed.GetProperty("snoozedUntil").TryGetProperty(device, out _) &&
            delayed.GetProperty("confirmed").GetProperty(device).GetInt32() == 0 &&
            plans.Single(p => p.GetProperty("id").GetString() == fixedTime).GetProperty("confirmed").GetProperty(device).GetInt32() == 1 &&
            plans.Single(p => p.GetProperty("id").GetString() == another).GetProperty("confirmed").GetProperty(otherDevice).GetInt32() == 0,
            "server confirms distinct outcomes, other recipient unaffected");
    }
}
