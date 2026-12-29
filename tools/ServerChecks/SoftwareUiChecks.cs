using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckSoftwareUi(MainWindow window, string root)
    {
        var page = (FrameworkElement)window.Content;
        window.IdentityText.Text = "示例用户";
        window.AddressText.Text = "192.0.2.10 : 37642";
        window.StatusText.Text = "演示资料已就绪";
        var view = window.SoftwarePage;
        void Render(string name, bool small = false) => DrawTool(page, name, small ? 1010 : 1260, small ? 670 : 820, "software-");
        void Click(Button button)
        {
            Require(button.IsEnabled && button.Visibility == Visibility.Visible, $"{button.Content} available");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            page.UpdateLayout();
        }
        window.Tabs.SelectedIndex = 4;
        Render("downloads", true);
        CheckActionStates(window.SoftwareEntry);
        CheckActionStates(window.CheckLibraryUpdatesButton);
        Click(window.SoftwareEntry);
        Require(view.Empty.Visibility == Visibility.Visible && !view.CheckAll.IsEnabled &&
            window.DownloadTasks.Visibility == Visibility.Collapsed, "empty software center replaces only download content");
        Render("empty", true);
        CheckActionStates(view.Back);
        Click(view.Back);
        var database = new NodeStore(Path.Combine(root, "examples"));
        var now = DateTimeOffset.Now;
        SoftwareUpdate Fake(string name, string title, string folder, string state, string message, string policy = "automatic")
        {
            var exe = Path.Combine(@"D:\团队应用", folder, name + ".exe");
            return new(SoftwareUpdate.IdFor(name, exe), name, exe, title, "example", name, title, "0.14.98.0", policy, "")
            {
                State = state, LatestVersion = state == "current" ? "0.14.98.0" : "0.14.99.0",
                Message = message, LastCheckedUtc = now, ReleaseNotes = "可在更新中心查看下载进度和安装结果。支持在软件关闭后完成更新。",
                TotalBytes = 109254947, DownloadedBytes = state == "downloading" ? 68485120 : 0, JobId = name + folder
            };
        }
        var main = Fake("BidDesk", "标书填报客户端", "标书填报", "downloading", "正在下载…");
        var current = Fake("BidDesk", "标书填报客户端", "培训用副本", "current", "已是最新版。", "notify");
        var waiting = Fake("Tools", "工艺管理", "工艺", "waitingForExit", "请先保存工作并关闭软件，退出后将自动安装。") with
            { DownloadedBytes = 109254947, PackageHash = "test" };
        var failure = Fake("Inspector", "检测工具", "视觉", "failed", "下载连接中断。请检查网络后重试。");
        var available = Fake("Teaching", "教学资源工具", "教学", "available", "有新版本可下载。", "notify");
        var installing = Fake("Trainer", "实训软件", "培训", "installing", "已交给应用验证签名并安装。") with
            { DownloadedBytes = 109254947 };
        foreach (var example in new[] { main, current, waiting, failure, available, installing }) database.SaveSoftwareUpdate(example);
        var center = new SoftwareCenter(database, (_, _) => throw new SoftwareOfflineException("演示服务器离线。"),
            (_, _) => throw new InvalidOperationException("unexpected transfer"));
        var entries = center.All.ToList();
        view.Initialize(center);
        center.Changed = view.Refresh;
        Click(window.SoftwareEntry);
        void Select(SoftwareUpdate entry)
        {
            view.Applications.SelectedIndex = entries.FindIndex(r => r.InstanceId == entry.InstanceId);
            page.UpdateLayout();
            Require(view.Heading.Text == entry.DisplayName && view.Location.Text == entry.InstallRoot,
                "selected " + entry.DisplayName + " at " + Path.GetFileName(entry.InstallRoot));
        }
        Select(main);
        Render("download");
        Render("compact", true);
        Require(view.Progress.Value is > 62 and < 63 && view.Download.Visibility == Visibility.Visible &&
            view.Current.Text == main.InstalledVersion && view.Latest.Text == main.LatestVersion &&
            !view.Check.IsEnabled && view.ReleaseNotes.Text == main.ReleaseNotes, "exact bytes, versions, notes and busy state");
        var track = (Border)view.Progress.Template.FindName("PART_Track", view.Progress);
        var fill = (Border)view.Progress.Template.FindName("PART_Indicator", view.Progress);
        Require(fill.Background is GradientBrush && track.Background is GradientBrush && fill.ActualWidth > 0 &&
            Math.Abs(fill.ActualWidth / track.ActualWidth * 100 - view.Progress.Value) < 1, "progress meter matches reported bytes");
        CheckActionStates(view.CheckAll);
        ProjectInputStates(view.Policy);
        var item = (ListBoxItem)view.Applications.ItemContainerGenerator.ContainerFromIndex(entries.FindIndex(r => r.InstanceId == current.InstanceId));
        var face = (Border)item.Template.FindName("ItemBorder", item);
        var normal = face.Background;
        SetVisualState(item, UIElement.IsMouseOverProperty, true);
        Require(normal is GradientBrush && face.Background == window.FindResource("SoftSurface"), "software row hover");
        SetVisualState(item, UIElement.IsMouseOverProperty, false);
        Require(face.Background == normal, "row pointer leave restores surface");
        Select(current);
        Require(face.Background == window.FindResource("SelectionSurface") && view.Download.Visibility == Visibility.Collapsed &&
            view.Status.Text == "已是最新版" && view.Policy.SelectedIndex == 2, "selected copy and latest state");
        Render("current", true);
        var paused = (ComboBoxItem)view.Policy.Items[3];
        paused.ApplyTemplate();
        var option = (Border)paused.Template.FindName("ItemBorder", paused);
        var idle = option.Background;
        SetVisualState(paused, ComboBoxItem.IsHighlightedProperty, true);
        Require(option.Background == window.FindResource("SoftSurface"), "policy option highlighted");
        SetVisualState(paused, ComboBoxItem.IsHighlightedProperty, false);
        paused.IsEnabled = false;
        Require(option.Background == idle && option.Opacity < 1, "option leaves hover and disables");
        paused.IsEnabled = true;
        view.Policy.SelectedIndex = 3;
        Require(option.Opacity == 1 && option.Background == window.FindResource("SelectionSurface"), "policy selection visible");
        Require(database.SoftwareUpdates().Single(x => x.InstanceId == current.InstanceId).Policy == "paused" &&
            database.SoftwareUpdates().Single(x => x.InstanceId == main.InstanceId).Policy == "automatic", "policy change scoped to one installation");
        Select(available);
        Require(option.Background == idle, "changing installation restores policy option");
        Require(face.Background == normal && view.Action.Content as string == "立即更新", "row deselection and available actions");
        CheckActionStates(view.Prepare);
        CheckActionStates(view.Check);
        CheckActionStates(view.Action);
        Render("available", true);
        Select(installing);
        Require(!view.Policy.IsEnabled && !view.Check.IsEnabled, "handed-off installation disables repeat actions");
        Select(waiting);
        Render("waiting", true);
        CheckActionStates(view.Action);
        Click(view.Action);
        Require(view.Status.Text == "等待安装" && view.Policy.IsEnabled, "cancel pending installation restores controls");
        Select(failure);
        Render("failed", true);
        CheckActionStates(view.Action);
        Click(view.Action);
        await Dispatcher.Yield(DispatcherPriority.Background);
        await Until(() => view.Status.Text == "服务器离线");
        Require(view.Message.Text.Contains("离线") && view.Action.IsEnabled, "retry exposes offline state and restores actions");
        Click(view.Back);
        Require(!window.IsVisible && window.DownloadTasks.Visibility == Visibility.Visible &&
            view.Visibility == Visibility.Collapsed, "downloads restored without activating a window");
        await center.StopAsync();
    }
}
