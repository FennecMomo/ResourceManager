using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private bool agentExitPending, backgroundStorageRestart;
    private string? gatewayRefreshId;
    private StorageLocation UserStorage => settingsServices?.Locations ?? StorageBootstrap.Locations;

    private object CurrentSettings(string[]? pendingProfileServers = null)
    {
        var value = store.GetSettings();
        var profile = JsonSerializer.Serialize(value.Profile, WorkspaceProtocol.Json);
        pendingProfileServers ??= Servers.Where(s => s.Status == "连接中" ||
            s.Status == "在线" && s.JoinedProfile != profile).Select(s => s.Binding.Id).ToArray();
        return new
        {
            value.Profile.DeviceId, value.Profile.Nickname, value.ListenPort, value.CloseToTray, value.AutoConnectServer,
            hasAvatar = value.Profile.Avatar is { Length: > 0 }, autoStart = ReadAutoStart(),
            address = AddressText.Text, discoveryRunning = discovery.IsRunning,
            unsaved = HasUnsavedSettings, saving = savingSettings,
            pendingProfileServers
        };
    }

    private static async Task<bool> AwaitProfileAsync(ServerTabRow row, string profile, CancellationToken token)
    {
        // Joining changes the server token. Do not let the next tool start a write using the previous one.
        bool Ready() => row.JoinedProfile == profile && row.Status == "在线" && row.Session != null;
        if (Ready()) return true;
        if (row.Worker is not { IsCompleted: false } worker || row.Status is not ("在线" or "连接中")) return false;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? _, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (Ready() || row.Status is not ("在线" or "连接中")) settled.TrySetResult();
        }
        row.PropertyChanged += Changed;
        try
        {
            if (row.JoinedProfile != profile) row.RosterWatch?.Cancel();
            await Task.WhenAny(worker, settled.Task).WaitAsync(TimeSpan.FromSeconds(18), token);
            return Ready();
        }
        catch (TimeoutException) { return false; }
        finally { row.PropertyChanged -= Changed; }
    }

    private async Task<AiBridgeResponse> PreferencesActionAsync(string command, JsonElement args, CancellationToken token)
    {
        switch (command)
        {
            case "get_settings":
                return new(true, Data: CurrentSettings());
            case "update_settings":
            {
                if (HasUnsavedSettings || savingSettings || resolvingSettingsNavigation) return new(false, "unsaved_settings");
                var settings = store.GetSettings();
                var nickname = Optional(args, "nickname", 80) ?? settings.Profile.Nickname;
                var port = OptionalLong(args, "listenPort") ?? settings.ListenPort;
                if (nickname.Length == 0 || port is < 1 or > 65535) return new(false, "昵称不能为空，端口须为 1 至 65535。");
                var avatarPath = Optional(args, "avatarPath", 2048);
                var clear = OptionalBool(args, "clearAvatar") == true;
                var closeToTray = OptionalBool(args, "closeToTray") ?? settings.CloseToTray;
                var autoConnect = OptionalBool(args, "autoConnectServer") ?? settings.AutoConnectServer;
                var autoStart = OptionalBool(args, "autoStart") ?? ReadAutoStart();
                if (clear && avatarPath != null) return new(false, "不能同时更换和清空头像。");
                if (avatarPath != null && !Path.IsPathFullyQualified(avatarPath)) return new(false, "absolute_path_required");
                var avatar = clear ? null : avatarPath == null ? settings.Profile.Avatar : ReadAvatarFile(avatarPath);
                NicknameBox.Text = nickname;
                ListenPortBox.Text = port.ToString();
                CloseToTrayBox.IsChecked = closeToTray;
                AutoStartBox.IsChecked = autoStart;
                AutoConnectServerBox.IsChecked = autoConnect;
                pendingAvatar = avatar;
                AvatarPreview.Source = AvatarImage(pendingAvatar);
                var connected = Servers.Where(s => s.Status == "连接中" || s.Status == "在线" && s.Session != null).ToArray();
                if (HasUnsavedGeneralSettings) await PersistSettingsAsync(fromAgent: true);
                var profile = JsonSerializer.Serialize(store.GetSettings().Profile, WorkspaceProtocol.Json);
                var synced = await Task.WhenAll(connected.Select(row => AwaitProfileAsync(row, profile, token)));
                return new(true, Data: CurrentSettings(connected.Where((_, i) => !synced[i]).Select(s => s.Binding.Id).ToArray()));
            }
            case "get_storage":
            {
                var drive = new DriveInfo(Path.GetPathRoot(store.DataDirectory)!);
                var profile = UserStorage.Read();
                return new(true, Data: new { directory = store.DataDirectory, profile?.PreviousDirectory,
                    pendingTarget = profile?.Pending?.Target, totalBytes = drive.TotalSize, availableBytes = drive.AvailableFreeSpace,
                    programBytes = measuredProgramBytes, measuringStorage });
            }
            case "migrate_storage":
                return MigrateUserStorage(args);
            case "get_router":
            {
                var router = await mappingManager.GetCurrentRouterAsync(token);
                var mapping = router == null ? null : store.GetLocalPortMappings().FirstOrDefault(m => m.RouterUdn == router.RouterUdn);
                return new(true, Data: new { router, mapping });
            }
            case "remove_router_mapping":
            {
                var removed = await mappingManager.RemoveCurrentMappingAsync(token);
                await RefreshRouterInfoAsync();
                return new(true, Data: new { removed });
            }
            case "list_gateways":
                return new(true, Data: new
                {
                    refreshing = gatewayRefreshCancellation != null, gatewayRefreshId, progress = GatewayProgressText.Text,
                    gateways = store.GetGateways().Select(g => new { g.Id, g.Name, g.WanIp, g.LastRefreshUtc, g.LastStatus,
                        devices = store.GetPeerEndpoints(gatewayId: g.Id).Select(e => e.DeviceId).Distinct().ToArray() }).ToArray()
                });
            case "cancel_gateway_refresh":
                if (gatewayRefreshCancellation == null) return new(false, "gateway_refresh_not_running");
                gatewayRefreshCancellation.Cancel();
                return new(true, Data: new { cancellationRequested = true });
            case "save_gateway":
            case "refresh_gateway":
            case "remove_gateway":
            {
                if (gatewayRefreshCancellation != null) return new(false, "gateway_refresh_busy");
                if (HasUnsavedGateway || savingSettings || resolvingSettingsNavigation) return new(false, "unsaved_gateway");
                var id = command == "save_gateway" ? Optional(args, "gatewayId", 100) : Required(args, "gatewayId", 100);
                var gateway = store.GetGateways().FirstOrDefault(g => g.Id == id);
                if (id != null && gateway == null) return new(false, "gateway_not_found");
                if (command == "save_gateway")
                {
                    var name = Required(args, "name", 80);
                    var address = Required(args, "wanIp", 100);
                    gateway = store.SaveGateway(name, address, id);
                    RefreshGatewaysView(gateway.Id);
                    RefreshPeersView();
                    return new(true, Data: new { gatewayId = gateway.Id, gateway.Name, gateway.WanIp });
                }
                if (command == "remove_gateway")
                {
                    RemoveGatewayEntry(id!);
                    return new(true, Data: new { gatewayId = id, removed = true });
                }
                _ = RefreshGatewayAsync(gateway!, fromAgent: true);
                return new(true, Data: new { gatewayId = id, started = true });
            }
            default:
                return new(false, "unsupported_command");
        }
    }

    private string? AgentExitBlocker()
    {
        if (exiting || agentExitPending) return "client_exiting";
        if (checkingUpdate) return "update_in_progress";
        if (libraryEditing || libraryNaming || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation)
            return "unsaved_settings";
        if (preparingChatResource || preparingChatClipboardImage || editingServer || changingServer ||
            publishing || libraryTransfers > 0 || feedbackBusy || removingUploads.Count > 0 || removingDownloads.Count > 0)
            return "client_busy";
        return null;
    }

    private AiBridgeResponse MigrateUserStorage(JsonElement args)
    {
        if (AgentExitBlocker() is { } blocker) return new(false, blocker);
        if (stagedUpdate != null) return new(false, "请先完成软件更新。");
        var expected = StorageLocation.Normalize(Required(args, "expectedCurrentDirectory", 2048));
        var target = StorageLocation.Normalize(Required(args, "targetDirectory", 2048));
        var profile = UserStorage.Read();
        if (profile == null || profile.Pending != null ||
            !expected.Equals(StorageLocation.Normalize(store.DataDirectory), StringComparison.OrdinalIgnoreCase) ||
            !expected.Equals(StorageLocation.Normalize(profile.Directory), StringComparison.OrdinalIgnoreCase))
            return new(false, "存储位置已更改或尚有待处理的迁移，请重新核对。");

        UserStorage.ScheduleMigration(profile, target);
        agentExitPending = true;
        return new(true, Data: new { scheduled = true, restarting = true, source = expected, target })
        {
            AfterResponse = () => Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    if (settingsServices?.RestartStorage is { } restart) { restart(); return; }
                    backgroundStorageRestart = restartForStorage = true;
                    await FinishExitAsync();
                }
                catch (Exception ex) { AppLog.Write("无法重启客户端完成存储迁移", ex); }
                finally { agentExitPending = false; }
            })
        };
    }
}
