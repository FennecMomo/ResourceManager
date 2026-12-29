using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ResourceManager.Core;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;

namespace ResourceManager.App;

public partial class SoftwareUpdatesView : System.Windows.Controls.UserControl
{
    private static readonly string[] Policies = ["automatic", "download", "notify", "paused"];
    private sealed record Link(string Id, string Name, string Path, string Summary);
    private Link[] links = [];
    private bool changing;
    private SoftwareCenter center = null!;
    internal Action? CloseRequested { get; set; }

    public SoftwareUpdatesView()
    {
        InitializeComponent();
    }

    internal void Initialize(SoftwareCenter software) => center = software;

    private static string Phase(SoftwareUpdate item) => item.State switch
    {
        "checking" => "正在检查",
        "current" => "已是最新版",
        "available" => "有新版本",
        "queued" => "排队中",
        "downloading" => "正在下载",
        "ready" => "等待安装",
        "waitingForExit" => "等待应用退出",
        "installing" => "正在安装",
        "installed" => "更新成功",
        "offline" => "服务器离线",
        "failed" => "更新失败",
        "rolledBack" => "已回退",
        _ => item.Policy == "paused" ? "已暂停" : "等待检查"
    };

    private static Visibility Show(bool state) => state ? Visibility.Visible : Visibility.Collapsed;
    private string? Selection => (Applications.SelectedItem as Link)?.Id;
    private bool CanCheck(SoftwareUpdate row) => !center.Busy(row.InstanceId) &&
        row.State is not ("installing" or "waitingForExit" or "checking" or "downloading" or "queued");

    internal void Refresh()
    {
        var items = center.All.ToArray();
        var next = items.Select(r => new Link(r.InstanceId, r.DisplayName, r.InstallRoot,
            Phase(r) + (items.Count(i => i.AppId == r.AppId) > 1 ? "  ·  " + Path.GetFileName(r.InstallRoot) : ""))).ToArray();
        var id = Selection;
        Empty.Visibility = Show(items.Length == 0);
        ContentArea.Visibility = Show(items.Length != 0);
        CheckAll.IsEnabled = items.Any(CanCheck);
        changing = true;
        try
        {
            if (!links.SequenceEqual(next))
            {
                links = next;
                Applications.ItemsSource = links;
                Applications.SelectedItem = links.FirstOrDefault(l => l.Id == id) ?? links.FirstOrDefault();
            }
            if (items.FirstOrDefault(i => i.InstanceId == Selection) is { } row) Bind(row);
        }
        finally { changing = false; }
    }

    private static SolidColorBrush Ink(byte red, byte green, byte blue) => new(Color.FromRgb(red, green, blue));
    private void Bind(SoftwareUpdate row)
    {
        Heading.Text = row.DisplayName;
        Location.Text = row.InstallRoot;
        Status.Text = Phase(row);
        var warning = row.State is "failed" or "rolledBack" or "offline";
        Status.Foreground = warning ? Ink(163, 53, 54) : row.State is "current" or "installed" ? Ink(19, 113, 87) : Ink(40, 93, 172);
        Message.Foreground = warning ? Ink(163, 53, 54) : Ink(49, 89, 132);
        Current.Text = row.InstalledVersion;
        Latest.Text = row.LatestVersion ?? "待检查";
        CheckedAt.Text = row.LastCheckedUtc is { } date ? "上次检查   " + date.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "";
        CheckedAt.Visibility = Show(row.LastCheckedUtc != null);
        Download.Visibility = Show(row.State is "downloading" or "queued" or "installing" or "ready" or "waitingForExit");
        var pct = row.TotalBytes > 0 ? Math.Clamp(100d * row.DownloadedBytes / row.TotalBytes, 0, 100) : 0;
        Progress.Value = pct;
        Percent.Text = $"{pct:0.#}%";
        Bytes.Text = $"{MainWindow.SizeText(row.DownloadedBytes)} / {MainWindow.SizeText(row.TotalBytes)}";
        Bytes.ToolTip = $"{row.DownloadedBytes:N0} / {row.TotalBytes:N0} 字节";
        ReleaseNotes.Text = row.ReleaseNotes;
        NotesArea.Visibility = Show(!string.IsNullOrWhiteSpace(row.ReleaseNotes));
        Message.Text = row.Message;
        Message.Visibility = Show(row.Message != "" && (row.State is not ("checking" or "downloading" or "queued" or "current") ||
            row.State == "current" && row.LatestVersion != row.InstalledVersion));
        Check.IsEnabled = CanCheck(row);
        Policy.SelectedIndex = Array.IndexOf(Policies, row.Policy);
        Policy.IsEnabled = row.State != "installing";
        Prepare.Visibility = Show(row.State == "available");
        Prepare.IsEnabled = Check.IsEnabled;
        var command = row.State switch
        {
            "available" or "ready" => ("install", "立即更新"),
            "waitingForExit" => ("cancelInstall", "取消本次安装"),
            "failed" or "rolledBack" or "offline" => ("retry", "重试"),
            _ => ("", "")
        };
        Action.Tag = command.Item1;
        Action.Content = command.Item2;
        Action.Visibility = Show(command.Item1.Length > 0);
        Action.IsEnabled = !center.Busy(row.InstanceId);
    }

    private void AppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (changing) return;
        InfoScroll.ScrollToHome();
        Refresh();
    }

    private async Task Send(string id, string command, string? policy = null)
    {
        try
        {
            await center.RequestAsync(new(1, command, id, Policy: policy), null, default);
            Refresh();
        }
        catch (Exception ex)
        {
            Refresh();
            Message.Visibility = Visibility.Visible;
            Message.Foreground = Ink(163, 53, 54);
            Message.Text = ex.Message;
        }
    }

    private async void PolicyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changing && Selection is { } id && Policy.SelectedIndex >= 0)
            await Send(id, "setPolicy", Policies[Policy.SelectedIndex]);
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (Selection is { } id && sender is Button { Tag: string command }) await Send(id, command);
    }

    private async void AllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in center.All.Where(CanCheck).ToArray()) await Send(row.InstanceId, "check");
    }

    private void BackClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
