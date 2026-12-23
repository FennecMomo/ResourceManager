using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private sealed class StubFinder : IAiFileFinder
    {
        public Task<AiFinderResult> FindAsync(string executable, string directory, string question, string? previousAnswer,
            CancellationToken token) => Task.FromResult(new AiFinderResult("模拟结果", ["test.txt"]));
    }

    private static async Task CheckDelegationMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var service = (AiRequestService)typeof(MainWindow).GetField("aiRequests", Private)!.GetValue(window)!;
        var peer = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        store.UpsertPeer(new(peer, "127.0.0.1", 1, "甲", null, null));
        store.UpsertPeer(new(other, "127.0.0.1", 2, "乙", null, null));
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, "shared")).FullName;
        File.Copy(source, Path.Combine(folder, "test.txt"));
        var exe = Path.Combine(Path.GetDirectoryName(source)!, "codex.exe");
        File.WriteAllText(exe, "fixture, never executed");
        await RejectMcp(SetAiCli(source), "codex.exe");
        await SetAiCli(exe);
        await RejectMcp(SaveAiScope(peer, "relative", false), "绝对路径");
        await RejectMcp(SaveAiScope(peer, Path.GetPathRoot(folder)!, true), "整个磁盘");
        var first = McpId(await SaveAiScope(peer, folder, false), "id");
        var second = McpId(await SaveAiScope(other, folder, false), "id");
        Require(ReadMcp(await GetAiSettings()).GetProperty("scopes").GetArrayLength() == 2, "scopes kept separate for two devices");
        var id = Guid.NewGuid().ToString("N");
        service.Receive(peer, new(id, "查找 test.txt", first));
        var incoming = ReadMcp(await ListAiRequests()).GetProperty("requests")[0];
        Require(incoming.GetProperty("deviceId").GetString() == peer && incoming.GetProperty("state").GetString() == "AwaitingApproval",
            "local request has sender identity, no implicit approval");
        await RejectMcp(ApproveIncomingAiRequest(other, id, second), "本机请求");
        await RejectMcp(ApproveIncomingAiRequest(peer, id, second), "目录授权");
        await RejectMcp(RemoveAiScope(other, first), "目录授权");
        await ApproveIncomingAiRequest(peer, id, first);
        await Until(() => service.Get(peer, id).State == "Ready");
        Require(service.Get(peer, id).Files.Single().RelativePath == "test.txt" &&
            !JsonSerializer.Serialize(service.Get(peer, id)).Contains("Directory") && !window.IsVisible, "scoped result via stub with receiver-only directory");
        await RemoveAiScope(peer, first);
        Require(service.Get(peer, id).State == "Canceled" && store.GetAiSearchScopes().Single().DeviceId == other,
            "revocation cancels own live scope only");
        id = Guid.NewGuid().ToString("N");
        service.Receive(other, new(id, "申请"));
        Require(McpId(await CancelIncomingAiRequest(other, id), "state") == "Rejected", "reject pending session");
        await SaveAiScope(other, folder, true);
        id = Guid.NewGuid().ToString("N");
        service.Receive(other, new(id, "再次查找", second));
        await Until(() => service.Get(other, id).State == "Ready");
        Require(McpId(await CancelIncomingAiRequest(other, id), "state") == "Canceled", "opt-in scope permits next request and can be stopped");
        await RemoveAiScope(other, second);
    }
}
