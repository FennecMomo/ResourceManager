using System.Windows;
using System.Windows.Threading;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class ReminderWindow : Window
{
    private readonly DispatcherTimer autoCloseTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Func<CancellationToken, Task<bool>>? snooze;
    private bool closed;
    private readonly bool personal;
    internal bool Snoozed { get; private set; }
    internal bool Confirmed { get; private set; }
    internal bool Snoozing => snooze != null && !SnoozeButton.IsEnabled && !closed;
    internal void CloseAfterNoticeResponse(bool snoozed)
    {
        if (closed) return;
        Snoozed = snoozed;
        Confirmed = !snoozed;
        Close();
    }

    internal ReminderWindow(LibraryUpdate update)
    {
        InitializeComponent();
        Title = ReminderHeading.Text = "资源库有新版本";
        SenderText.Text = update.Local.ServerName;
        ResourceNameText.Text = update.Item.Name;
        ResourceMetaText.Text = $"本地 v{update.Local.Version}   →   最新 v{update.Latest.Number}    ·    {SizeText(update.Latest.Bytes)}";
        NoteScroll.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 370, 90, 240);
        NoteText.Text = string.IsNullOrWhiteSpace(update.Latest.Note) ? "此版本未填写更新说明。" : update.Latest.Note;
        SentText.Text = $"发布于 {update.Latest.Created.LocalDateTime:yyyy-MM-dd HH:mm}。新版另存到原目录，保留本地文件。";
        DownloadButton.Content = "下载新版";
        ViewLibraryButton.Visibility = IgnoreLibraryButton.Visibility = Visibility.Visible;
        MuteButton.Visibility = DismissButton.Visibility = Visibility.Collapsed;
    }

    internal void ShowLibraryError(string message)
    {
        SnoozeError.Text = message;
        SnoozeError.Visibility = Visibility.Visible;
    }

    public ReminderWindow(string server, ScheduledNotice notice, Func<CancellationToken, Task<bool>>? snooze = null, bool personal = false)
    {
        InitializeComponent();
        this.snooze = snooze;
        this.personal = personal;
        Closed += (_, _) => closed = true;
        Title = ReminderHeading.Text = "定时提醒";
        SenderText.Text = server;
        ResourceNameText.Text = notice.Title;
        ResourceMetaText.Visibility = DownloadButton.Visibility = MuteButton.Visibility = Visibility.Collapsed;
        NoteScroll.MaxHeight = Math.Clamp(SystemParameters.WorkArea.Height - 370, 90, 240);
        NoteText.Text = notice.Message;
        UpdateSchedule(notice);
        DismissButton.Content = "我知道了";
        DismissButton.Style = (Style)FindResource("BaseButton");
        if (personal)
        {
            Background = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Colors.White, System.Windows.Media.Color.FromRgb(228, 238, 253), 90);
            ReminderContent.Background = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Colors.White, System.Windows.Media.Color.FromRgb(238, 245, 255), 90);
            DismissButton.Background = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Color.FromRgb(63, 124, 237), System.Windows.Media.Color.FromRgb(31, 82, 185), 90);
            SnoozeButton.Background = new System.Windows.Media.LinearGradientBrush(System.Windows.Media.Colors.White, System.Windows.Media.Color.FromRgb(214, 229, 250), 90);
        }
        // Only peer resource reminders subscribe to the five-second timer.
    }

    internal void UpdateSchedule(ScheduledNotice notice)
    {
        var enabled = snooze != null && notice.SnoozeMinutes > 0;
        SnoozeButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        var when = notice.ScheduledLocal.ToString(personal ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm");
        SentText.Text = $"{(personal ? "本机" : "服务器")}时间 {when}   ·   第 {notice.Number} 次" +
            (enabled ? $"   ·   可延时 {notice.SnoozeMinutes} 分钟" : "");
    }

    private async void Snooze_Click(object sender, RoutedEventArgs e)
    {
        if (snooze == null || !SnoozeButton.IsEnabled || SnoozeButton.Visibility != Visibility.Visible) return;
        SnoozeButton.IsEnabled = false;
        SnoozeError.Visibility = Visibility.Collapsed;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            if (!await snooze(timeout.Token)) throw new InvalidOperationException("未能保存延时。");
            if (closed) return;
            Snoozed = true;
            Close();
        }
        catch (Exception ex)
        {
            if (closed) return;
            SnoozeError.Text = personal ? "未能保存延时，请检查本机资料目录。" : ex is WorkspaceException { Code: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Conflict }
                ? "提醒任务已变更，无法延时。" : "未能确认延时，请检查服务器连接后重试。";
            SnoozeError.Visibility = Visibility.Visible;
            SnoozeButton.IsEnabled = true;
        }
    }

    public ReminderWindow(PeerInfo sender, RemoteResource resource, DateTimeOffset sentUtc)
    {
        InitializeComponent();
        SenderText.Text = $"{sender.Nickname}（{sender.Ip}:{sender.Port}）建议你下载这个资源：";
        ResourceNameText.Text = resource.Name;
        ResourceMetaText.Text = $"{(resource.Kind == ResourceKind.File ? "文件" : "文件夹")} · {SizeText(resource.Size)}";
        NoteText.Text = string.IsNullOrEmpty(resource.Note) ? "" : $"备注：{resource.Note}";
        NoteText.Visibility = string.IsNullOrEmpty(resource.Note) ? Visibility.Collapsed : Visibility.Visible;
        SentText.Text = $"发送时间：{sentUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        autoCloseTimer.Tick += AutoCloseTimer_Tick;
        Loaded += (_, _) => autoCloseTimer.Start();
        Closed += (_, _) => autoCloseTimer.Stop();
    }

    public event EventHandler? DownloadRequested;
    public event EventHandler? MuteRequested;

    private void Download_Click(object sender, RoutedEventArgs e) => DownloadRequested?.Invoke(this, EventArgs.Empty);
    private void Mute_Click(object sender, RoutedEventArgs e) => MuteRequested?.Invoke(this, EventArgs.Empty);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void AutoCloseTimer_Tick(object? sender, EventArgs e)
    {
        autoCloseTimer.Stop();
        Close();
    }

    private static string SizeText(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / (1024d * 1024 * 1024):0.0} GB"
        : bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):0.0} MB"
        : bytes >= 1024 ? $"{bytes / 1024d:0.0} KB" : $"{bytes} B";
}
