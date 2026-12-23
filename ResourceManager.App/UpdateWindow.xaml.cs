using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ResourceManager.App;

internal enum UpdateChoice { Retry, Restore, Close }

public partial class UpdateWindow : Window
{
    private TaskCompletionSource<UpdateChoice>? decision;
    private bool finished;
    private readonly string[] names = ["校验安装包", "关闭旧客户端", "安装新版本", "启动并确认"];

    internal UpdateWindow(string previous, string current, bool restart = true)
    {
        InitializeComponent();
        using var image = typeof(UpdateWindow).Assembly.GetManifestResourceStream("ResourceManager.AppIcon.ico");
        if (image != null) Icon = BitmapFrame.Create(image, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Versions.Text = $"v{previous}   →   v{current}";
        if (!restart) names[3] = "完成安装";
        Display(0, "正在准备安装…");
    }

    internal void Display(int index, string message, bool failed = false)
    {
        var ink = (SolidColorBrush)FindResource("Ink");
        var muted = (SolidColorBrush)FindResource("Muted");
        var blue = (SolidColorBrush)FindResource("Accent");
        var green = (SolidColorBrush)FindResource("Success");
        var red = (SolidColorBrush)FindResource("Failure");
        Heading.Text = failed ? "更新未完成" : "正在更新资源管理器";
        UpdateIcon.Text = failed ? "\uE7BA" : "\uE895";
        UpdateIcon.Foreground = failed ? red : blue;
        Steps.ItemsSource = names.Select((name, i) =>
        {
            var done = i < index;
            var active = i == index;
            var color = done ? green : active ? failed ? red : blue : muted;
            return new
            {
                Name = name,
                Mark = done ? "\uE73E" : active ? failed ? "\uE7BA" : "\uE895" : "\uEA3A",
                Color = color,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(25, color.Color.R, color.Color.G, color.Color.B)),
                Label = active ? color : done ? ink : muted,
                Weight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Status = done ? "已完成" : active ? failed ? "未完成" : "进行中" : "等待"
            };
        }).ToArray();
        Meter.Value = index;
        Meter.Foreground = failed ? red : blue;
        Meter.IsIndeterminate = !failed && index == 0;
        Details.Text = message;
        Details.Foreground = failed ? red : muted;
        Actions.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
    }

    internal Task<UpdateChoice> AskAsync(int step, string error, bool installed, bool canRestore)
    {
        Display(step, error, true);
        Restore.Content = installed ? "恢复原版本" : "打开原版本";
        Restore.IsEnabled = canRestore;
        decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return decision.Task;
    }

    internal void Reveal()
    {
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    internal void Finish()
    {
        finished = true;
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (finished) return;
        e.Cancel = true;
        if (decision != null) Choose(UpdateChoice.Close);
        else WindowState = WindowState.Minimized;
    }

    private void Choose(UpdateChoice choice)
    {
        decision?.TrySetResult(choice);
        decision = null;
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => Choose(UpdateChoice.Retry);
    private void Restore_Click(object sender, RoutedEventArgs e) => Choose(UpdateChoice.Restore);
    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(ClientUpdate.LogPath);
            ((System.Windows.Controls.Button)sender).Content = "已复制";
        }
        catch (Exception) { Details.Text = ClientUpdate.LogPath; }
    }
}
