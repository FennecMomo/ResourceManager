using System.IO;
using System.Windows.Controls;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckPreferencesMcp(string root)
    {
        var locations = new StorageLocation(Path.Combine(root, "bootstrap", "storage.json"));
        var store = new NodeStore();
        var profile = locations.PrepareForStartup(new StorageConfiguration(store.DataDirectory), Path.Combine(root, "recovery"));
        var autoStart = false;
        var network = 0;
        var restarts = 0;
        var services = new SettingsEditorServices(() => autoStart, value => autoStart = value,
            (_, _) => { network++; return Task.FromResult(true); }, _ => throw new Exception("unexpected dialog"),
            (message, error) => throw new Exception(message, error), locations, () => restarts++);
        var window = new MainWindow(false, services, desktopIntegration: false);
        await using var bridge = new TestBridge(window);
        var device = McpId(await GetSettings(), "deviceId");
        await RejectMcp(UpdateSettings(listenPort: -1), "端口");
        var nickname = (TextBox)window.FindName("NicknameBox");
        var before = nickname.Text;
        nickname.Text = "原稿";
        await RejectMcp(UpdateSettings(nickname: "覆盖"), "unsaved_settings");
        Require(nickname.Text == "原稿", "draft not overwritten");
        nickname.Text = before;
        var image = Path.Combine(root, "portrait.png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        await RejectMcp(UpdateSettings(avatarPath: image, clearAvatar: true), "同时");
        var updated = ReadMcp(await UpdateSettings("新昵称", 44321, true, true, false, image));
        Require(updated.GetProperty("hasAvatar").GetBoolean() && !updated.GetProperty("autoConnectServer").GetBoolean() &&
            autoStart && network == 1 && store.GetSettings().Profile.DeviceId == device, "settings including avatar and startup with mock integration");
        await UpdateSettings(clearAvatar: true);
        var current = store.GetSettings();
        Require(current.Profile.Avatar == null && current.CloseToTray && current.ListenPort == 44321 &&
            current.Profile.Nickname == "新昵称" && autoStart, "partial update preserves omitted fields");
        var id = McpId(await SaveGateway("网关", "192.0.2.1"), "gatewayId");
        await RejectMcp(SaveGateway("有误", "bad-address", id), "IPv4");
        await SaveGateway("改名", "192.0.2.2", id);
        Require(ReadMcp(await ListGateways()).GetProperty("gateways")[0].GetProperty("wanIp").GetString() == "192.0.2.2",
            "modify gateway with same identity");
        await RejectMcp(CancelGatewayRefresh(), "not_running");
        await RemoveGateway(id);
        Require(!store.GetGateways().Any(), "removed fixture gateway without network activity");
        var old = McpId(await GetStorage(), "directory");
        var destination = Path.Combine(root, "target");
        await RejectMcp(MigrateStorage(destination, destination), "存储位置");
        await RejectMcp(MigrateStorage(Path.Combine(old, "child"), old), "互相包含");
        Directory.CreateDirectory(destination);
        var unrelated = Path.Combine(destination, "existing");
        File.WriteAllText(unrelated, "unrelated");
        await RejectMcp(MigrateStorage(destination, old), "空文件夹");
        Require(File.ReadAllText(unrelated) == "unrelated" && restarts == 0, "occupied target and previous profile intact");
        destination = Path.Combine(root, "migrated");
        Require(ReadMcp(await MigrateStorage(destination, old)).GetProperty("scheduled").GetBoolean(), "acknowledgement before restart");
        await Until(() => restarts == 1);
        var result = await StorageBootstrap.CompleteBackgroundMigrationAsync(locations, locations.Read()!);
        Require(result.Directory == destination && result.PreviousDirectory == old && result.Pending == null &&
            new NodeStore(destination).GetSettings().Profile.DeviceId == device && new NodeStore(old).GetSettings().Profile.DeviceId == device,
            "verified migration keeps both profiles and identity");
        var blocked = Path.Combine(root, "blocked");
        var pending = locations.ScheduleMigration(result, blocked);
        File.WriteAllText(Path.Combine(blocked, "new.txt"), "arrived after schedule");
        var restored = await StorageBootstrap.CompleteBackgroundMigrationAsync(locations, pending);
        Require(restored == result && locations.Read() == result && File.ReadAllText(Path.Combine(blocked, "new.txt")) == "arrived after schedule",
            "failure keeps existing profile and concurrent target data");
    }
}
