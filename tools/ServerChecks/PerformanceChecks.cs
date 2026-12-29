using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    // Local microbenchmarks only. The window is never shown and the sample binding is offline.
    private static async Task<MainWindow> CheckPerformance(string root)
    {
        var data = new NodeStore();
        var device = data.GetSettings().Profile.DeviceId;
        var when = DateTimeOffset.UtcNow;
        var binding = new ServerBinding("office", "测试服务器", "http://127.0.0.1:37644", Guid.NewGuid().ToString("N"),
            "", "未连接", null, null);
        data.SaveServerBinding(binding);
        var peerIds = Enumerable.Range(0, 11).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var avatar = File.ReadAllBytes(Path.GetFullPath("ResourceManager.App/Assets/ResourceManager.png"));
        for (int i = 0; i < peerIds.Length; i++)
            data.UpsertPeer(new(peerIds[i], "127.0.0.1", 5000 + i, $"示例设备 {i}", avatar, when));
        var groups = Enumerable.Range(0, 5).Select(i => data.SaveResourceGroup($"分组 {i}")).ToArray();
        for (int i = 0; i < 21; i++)
        {
            var file = Path.Combine(root, $"组件 {i}.txt");
            File.WriteAllText(file, "fixture");
            data.AddResource(file, PublishMode.Reference, groupId: groups[i % groups.Length].Id);
        }
        for (int i = 0; i < 103; i++)
        {
            var key = $"item-{i}";
            data.SaveDownload(new($"task-{i}", peerIds[i % 11], key, $"资料 {i}", ResourceKind.File, Path.Combine(root, $"download-{i}"),
                "已完成", 1000, 1000, null, i < 72 ? new(binding.Id, binding.ServerId, binding.Name, key, $"资源 {i}", 1, "") : null));
        }
        var folders = Enumerable.Range(0, 33).Select(i => new LibraryFolder($"folder-{i}", i < 6 ? "" : $"folder-{i%6}", $"工程 {i}", device)).ToArray();
        var items = Enumerable.Range(0, 313).Select(i => new LibraryItem($"resource-{i}", $"工作站 {i:D3}", i % 2 == 0 ? "模型" : "图像",
            device, [], [new(1, $"stored-{i}", $"{i}.zip", ResourceKind.File, 208000, device, when, "初版")],
            "示例项目资料", Revision: 1, Tags: ["装配", "视觉"], Downloads: i)).ToArray();
        var references = items.Take(273).Select((item, i) => new LibraryReference($"folder-{i%33}", item.Id, device)).ToArray();
        var catalog = new LibraryCatalog(items, folders, references, true);
        var services = new SettingsEditorServices(() => false, _ => throw new InvalidOperationException(),
            (_, _) => Task.FromResult(true), _ => SettingsLeaveChoice.KeepEditing,
            (message, error) => throw new Exception(message, error));
        var initial = Stopwatch.StartNew();
        var window = new MainWindow(false, services, desktopIntegration: false);
        var content = (FrameworkElement)window.Content;
        void Layout()
        {
            content.Measure(new Size(1260, 820));
            content.Arrange(new Rect(0, 0, 1260, 820));
            content.UpdateLayout();
        }
        Layout();
        Console.WriteLine($"initial window and layout: {initial.Elapsed.TotalMilliseconds:0.00} ms");
        await Dispatcher.Yield(DispatcherPriority.Background);
        var row = window.Servers.Single();
        row.SupportsLibrary = row.SupportsLibraryFolders = row.SupportsLibrarySkills = true;
        var publisher = new WorkspacePublisher(data);
        void Call(string method) => typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, null);
        void Measure(string name, Action<int> step, int rounds = 7)
        {
            step(0);
            var times = new List<double>();
            var bytes = new List<double>();
            for (int i = 1; i <= rounds; i++)
            {
                var start = Stopwatch.GetTimestamp();
                long before = GC.GetAllocatedBytesForCurrentThread();
                step(i);
                bytes.Add((GC.GetAllocatedBytesForCurrentThread() - before) / 1024d);
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            times.Sort();
            bytes.Sort();
            Console.WriteLine(FormattableString.Invariant(
                $"METRIC {name} median_ms={times[rounds / 2]:F3} max_ms={times[^1]:F3} median_KiB={bytes[rounds / 2]:F1}"));
        }

        Measure("settings10", _ => { for (int n = 0; n < 10; n++) _ = data.GetSettings().ListenPort; });
        Measure("publication-scan", _ => publisher.BuildAsync(binding, default).GetAwaiter().GetResult());
        Measure("device-refresh", _ => { Call("RefreshPeersView"); Layout(); });
        window.Tabs.SelectedIndex = 4;
        Layout();
        Measure("download-refresh", _ => { Call("RefreshDownloadsView"); Layout(); });
        var untouched = window.Downloads.Single(d => d.Job.Id == "task-100");
        window.DownloadsGrid.SelectedItem = untouched;
        data.SaveServerDownload("task-101", binding.Id, "隔离用户", stored: true);
        data.SaveServerDownload("task-102", "removed", "原发布者");
        Call("RefreshDownloadsView");
        Require(window.Downloads.Single(d => d.Job.Id == "task-101").PeerName == "服务器存储 / 测试服务器 / 隔离用户" &&
            window.Downloads.Single(d => d.Job.Id == "task-102").PeerName == "服务器发布者 / 已移除服务器 / 原发布者" &&
            untouched.PeerName.StartsWith("设备直连 / 示例设备") && window.Downloads.Last().PeerName == "资源库 / 测试服务器 / v1" &&
            ReferenceEquals(window.DownloadsGrid.SelectedItem, untouched), "four source modes, unchanged download row and selection survive updates");
        var previous = window.Peers[0];
        Call("RefreshPeersView");
        Require(previous.Avatar != null && ReferenceEquals(previous, window.Peers[0]), "unchanged peer retains decoded avatar and row");
        data.UpsertPeer(previous.Peer with { Nickname = "更新后的设备名", Avatar = null });
        Call("RefreshPeersView");
        Require(window.Peers.Single(p => p.Peer.DeviceId == previous.Peer.DeviceId) is { Nickname: "更新后的设备名", Avatar: null },
            "saved name and avatar removal invalidate the peer row");
        window.Tabs.SelectedItem = window.LibraryTab;
        window.LibraryServer.SelectedItem = row;
        void Load(LibraryCatalog value) => window.ApplyLibraryCatalog(row, new LibraryIndex(value), null, null, false);
        Load(catalog);
        Layout();
        Require(window.LibraryList.Items.Count == 313, "full gallery present");
        Measure("same-catalog", _ => { Load(catalog); Layout(); });
        Measure("search", i => { window.LibraryQuery.Text = i % 2 == 0 ? "工作站" : "工作站 01"; Layout(); }, 10);
        window.LibraryQuery.Clear();
        Layout();
        var panel = (LibraryTilePanel)typeof(MainWindow).GetField("libraryPanel", Private)!.GetValue(window)!;
        Measure("scroll", i => { panel.SetVerticalOffset(230 * i); Layout(); }, 15);
        Measure("switch-roundtrip", _ =>
        {
            window.Tabs.SelectedIndex = 0;
            Layout();
            window.Tabs.SelectedItem = window.LibraryTab;
            Layout();
        });
        Require(window.LibraryList.Items.Count == 313 && !window.IsVisible && !window.IsLoaded, "offscreen sample remains isolated");
        await Dispatcher.Yield(DispatcherPriority.Background);
        return window;
    }
}
