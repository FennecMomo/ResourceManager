using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private static object ServerConnectionInfo(ServerTabRow row) => new
    {
        serverId = row.Discovered ? null : row.Binding.Id, serverIdentity = row.Binding.ServerId,
        row.Name, row.Address, row.Discovered, row.Verified, row.Status, row.ServerVersion, row.Features,
        connected = row.Status == "在线" && row.Session != null, row.Detail, error = row.Binding.Error
    };

    private async Task<AiBridgeResponse> ConnectionsActionAsync(string command, JsonElement args, CancellationToken token)
    {
        switch (command)
        {
            case "list_server_directory":
            case "discover_servers":
                if (command == "discover_servers")
                {
                    ScanServers();
                    if (serverScanTask != null) await serverScanTask.WaitAsync(token);
                }
                return new(true, Data: new
                {
                    autoConnect = AutoConnectServers, scanning = serverScanTask is { IsCompleted: false },
                    scanError = ServerScanError.Text, servers = ServerDirectory.Select(ServerConnectionInfo).ToArray()
                });
            case "diagnose_server":
            {
                var address = WorkspaceProtocol.NormalizeAddress(Required(args, "address", 2048));
                var context = DiagnosisContext(address);
                var report = await ServerDiagnosis.RunAsync(address, context.Binding, context.Session, _ => { }, token);
                return new(true, Data: new { report.Address, report.Failed, report.Summary, report.CopyText });
            }
            case "list_notices":
            case "snooze_notice":
            case "acknowledge_notice":
                return await PersonalNoticeAsync(command, RequiredServer(args), args, token);
        }

        if (changingServer || editingServer || HasLibraryEdits || Sites.HasDraft || Sites.Saving || savingSettings)
            return new(false, "client_busy");
        var row = command switch
        {
            "add_server" => null,
            "connect_server" => FindServerToConnect(Required(args, "serverId", 100)),
            "edit_server" or "remove_server" => RequiredServer(args),
            _ => throw new ArgumentException("unsupported_command")
        };
        if (row is { Discovered: false } && (libraryTransfers > 0 ||
            store.GetUploads().Any(u => u.Server == row.Binding.Id && (activeUploads.ContainsKey(u.Id) || removingUploads.Contains(u.Id))) ||
            activeDownloads.Keys.Any(id => (store.GetDownload(id)?.Library?.BindingId ?? store.GetServerDownload(id)?.Server) == row.Binding.Id)))
            return new(false, "该连接仍有文件传输，请等完成或暂停任务后再试。");

        automaticJoin?.Cancel();
        changingServer = true;
        try
        {
            if (command == "remove_server")
            {
                await RemoveServerConnectionAsync(row!);
                return new(true, Data: new { serverId = row!.Binding.Id, removed = true });
            }
            if (command == "connect_server")
            {
                if (row!.Discovered)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    row = await AddDiscoveredServerAsync(row, row.Name, row.Address, false, timeout.Token);
                }
                else
                {
                    await StopServerAsync(row);
                    StartServer(row);
                }
            }
            else
            {
                var name = Optional(args, "name", 80);
                var address = Optional(args, "address", 2048);
                if (name == null && address == null) return new(false, "请指定名称或地址。");
                name ??= row?.Name;
                address ??= row?.Address;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(address)) return new(false, "服务器名称和地址不能为空。");
                row = await SaveAndConnectServerAsync(row, name, WorkspaceProtocol.NormalizeAddress(address), false, token);
            }
            return new(true, Data: ServerConnectionInfo(row));
        }
        finally { changingServer = false; }
    }

    private ServerTabRow FindServerToConnect(string id) =>
        Servers.FirstOrDefault(s => s.Binding.Id == id) ??
        ServerDirectory.FirstOrDefault(s => s.Binding.ServerId == id) ??
        throw new ArgumentException("server_not_found");

    private async Task<AiBridgeResponse> PersonalNoticeAsync(string command, ServerTabRow row, JsonElement args, CancellationToken token)
    {
        if (!row.SupportsNotices || row.Session is not { } session) return new(false, "server_notices_unavailable");
        var binding = row.Binding;
        await row.NoticeAccess.WaitAsync(token);
        try
        {
            var inbox = await workspaceClient!.PendingNoticesAsync(binding, session, token);
            if (command == "list_notices")
                return new(true, Data: new { serverId = binding.Id, notices = inbox.Where(n =>
                    !pendingConfirmations.ContainsKey((binding.ServerId, n.Id, n.Number))).ToArray() });
            var id = Required(args, "noticeId", 100);
            var number = RequiredInt(args, "number", 1, int.MaxValue);
            var key = (binding.ServerId, id, number);
            var notice = inbox.FirstOrDefault(n => n.Id == id && n.Number == number);
            if (notice == null || pendingConfirmations.ContainsKey(key)) return new(false, "notice_not_pending");
            if (activeNotices.GetValueOrDefault(key)?.Snoozing == true) return new(false, "notice_busy");
            var snooze = command == "snooze_notice";
            if (snooze && notice.SnoozeMinutes <= 0) return new(false, "该提醒未开启稍后延时。");
            var saved = snooze
                ? await workspaceClient.SnoozeNoticeAsync(binding, session, notice, token)
                : await workspaceClient.AcknowledgeNoticeAsync(binding, session, notice, token);
            if (!saved) return new(false, "notice_response_rejected");
            activeNotices.GetValueOrDefault(key)?.CloseAfterNoticeResponse(snooze);
            if (row.NoticeWake.CurrentCount == 0) row.NoticeWake.Release();
            return new(true, Data: new { noticeId = id, number, snoozed = snooze, confirmed = !snooze,
                delayMinutes = snooze ? notice.SnoozeMinutes : 0 });
        }
        finally { row.NoticeAccess.Release(); }
    }
}
