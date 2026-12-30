using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ResourceManager.Core;
using ServerRow = ResourceManager.App.MainWindow.ServerTabRow;

namespace ResourceManager.App;

public partial class WebsitesView : System.Windows.Controls.UserControl
{
    internal sealed class Card(Website site, Uri link, bool mine) : INotifyPropertyChanged
    {
        public Website Site => site;
        public Uri Link => link;
        public Visibility Manage => mine ? Visibility.Visible : Visibility.Collapsed;
        public string Glyph => site.Address != null ? "\uE774" : "\uE968";
        public string Byline => string.IsNullOrWhiteSpace(site.Publisher) ? site.Kind : $"{site.Kind}  ·  {site.Publisher}";
        public string Status { get; private set; } = "检测中";
        public string Color => Status switch
        {
            "在线" => "#127259", "检测中" => "#586F87", "需授权" => "#8C5C0C", _ => "#B2383C"
        };
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void ShowStatus(string status)
        {
            if (Status == status) return;
            Status = status;
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    private readonly DispatcherTimer refreshTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
    private readonly CancellationTokenSource lifetime = new();
    private WorkspaceClient client = null!;
    private string device = "";
    private ServerRow? current;
    private (string Status, bool Supports, WorkspaceSession? Session) connection;
    private CancellationTokenSource? reading;
    private Card[] cards = [];
    private Website? editing;
    private bool active, saving, confirming, readFailed;
    internal bool HasDraft => Editor.Visibility == Visibility.Visible;
    internal ServerRow? BridgeWriter { get; set; }
    internal bool Saving => saving || BridgeWriter != null;
    internal bool Editing(ServerRow row) => current == row && HasDraft || BridgeWriter == row;
    internal void Published(ServerRow row)
    {
        if (current == row && active && !HasDraft) _ = RefreshAsync();
    }
    internal Func<Website, string, CancellationToken, Task<string>> Probe { get; set; } = (site, server, token) => site.ProbeAsync(server, token);
    internal Action<Uri> Launch { get; set; } = uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    internal Action<string> Copy { get; set; } = System.Windows.Clipboard.SetText;

    public WebsitesView()
    {
        InitializeComponent();
        refreshTimer.Tick += (_, _) =>
        {
            if (IsVisible && !HasDraft && reading == null) _ = RefreshAsync();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) reading?.Cancel();
            else if (active && reading is not { IsCancellationRequested: false }) _ = RefreshAsync();
        };
    }

    internal void Initialize(ObservableCollection<ServerRow> servers, WorkspaceClient workspace, string owner)
    {
        client = workspace;
        device = owner;
        Server.ItemsSource = servers;
        servers.CollectionChanged += (_, _) =>
        {
            if (active && !HasDraft && current == null) SelectServer();
        };
    }

    private void SelectServer()
    {
        var rows = Server.Items.OfType<ServerRow>();
        Server.SelectedItem = rows.FirstOrDefault(r => r.Status == "在线" && r.SupportsWebsites)
            ?? rows.FirstOrDefault(r => r.Status == "在线") ?? rows.FirstOrDefault();
    }

    internal void SetActive(bool value)
    {
        if (active == value || lifetime.IsCancellationRequested) return;
        active = value;
        if (!active)
        {
            refreshTimer.Stop();
            reading?.Cancel();
            return;
        }
        _ = ChineseSearch.PrepareAsync();
        refreshTimer.Start();
        if (current == null) SelectServer();
        if (reading == null || reading.IsCancellationRequested) _ = RefreshAsync();
    }

    internal void Stop()
    {
        SetActive(false);
        lifetime.Cancel();
        if (current != null) current.PropertyChanged -= ConnectionChanged;
    }

    private void ServerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (current != null) current.PropertyChanged -= ConnectionChanged;
        current = Server.SelectedItem as ServerRow;
        if (current != null) current.PropertyChanged += ConnectionChanged;
        reading?.Cancel();
        cards = [];
        Search.Clear();
        Filter();
        Report("");
        connection = (current?.Status ?? "", current?.SupportsWebsites == true, current?.Session);
        _ = RefreshAsync();
    }

    private void ConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        var state = (current?.Status ?? "", current?.SupportsWebsites == true, current?.Session);
        if (state == connection) return;
        connection = state;
        if (active && !HasDraft) _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (!active || HasDraft) return;
        reading?.Cancel();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        reading = work;
        try
        {
            var row = current;
            var session = row?.Session;
            if (readFailed) Report("");
            var available = row is { Status: "在线", SupportsWebsites: true } && session != null;
            Refresh.IsEnabled = Publish.IsEnabled = available;
            if (!available)
            {
                cards = [];
                Filter();
                Empty.Text = row == null ? "请先在“服务器”页添加并连接一台服务器。" :
                    row.Status != "在线" || session == null ? "服务器尚未连接，请在“服务器”页检查连接。" :
                    "此服务器暂不支持网站，请升级至服务端 0.12.0 或更高版本。";
                return;
            }
            if (cards.Length == 0) Empty.Text = "正在读取网站…";
            var binding = row!.Binding;
            var sites = await client.WebsitesAsync(binding, session!, work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (!cards.Select(c => c.Site).SequenceEqual(sites))
                cards = sites.Select(s => new Card(s, s.Link(binding.Address), s.Owner == device)).ToArray();
            Filter();
            await Parallel.ForEachAsync(cards, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = work.Token },
                async (card, token) =>
                {
                    var status = await Probe(card.Site, binding.Address, token);
                    await Dispatcher.InvokeAsync(() => card.ShowStatus(status), DispatcherPriority.Background, token);
                });
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (work.IsCancellationRequested) return;
            cards = [];
            Filter();
            Empty.Text = "未能读取网站，请刷新重试。";
            Report(ex.Message, true);
            readFailed = true;
        }
        finally { if (reading == work) reading = null; }
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (Cards == null) return;
        Filter();
        Scroll.ScrollToTop();
    }

    internal static bool Matches(Website site, Uri link, ChineseSearch query) =>
        query.Matches(site.Name) || query.Matches(site.Publisher) || query.Matches(site.Description) ||
        query.Matches(link.AbsoluteUri) || query.Matches(site.Kind);

    private void Filter()
    {
        var query = Search.Text.Trim();
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var search = new ChineseSearch(query);
        var result = query.Length == 0 ? cards : cards.Where(c => Matches(c.Site, c.Link, search)).ToArray();
        Cards.ItemsSource = result;
        Empty.Visibility = result.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (current is { SupportsWebsites: true, Status: "在线" })
            Empty.Text = query.Length > 0 ? "没有匹配的网站" : "尚未发布网站";
    }

    private void CardsResized(object sender, SizeChangedEventArgs e) =>
        Cards.Tag = Math.Clamp((int)(e.NewSize.Width / 312), 1, 5);

    private void RefreshClick(object sender, RoutedEventArgs e) { Report(""); _ = RefreshAsync(); }

    private void OpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Card card }) return;
        try { Launch(card.Link); }
        catch (Exception ex) { Report("打开网站失败，" + ex.Message, true); }
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Card card }) return;
        try { Copy(card.Link.AbsoluteUri); Report("已复制网站地址。"); }
        catch (Exception ex) { Report("复制地址失败，" + ex.Message, true); }
    }

    private void Report(string text, bool error = false)
    {
        readFailed = false;
        Message.Text = text;
        Message.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        Message.Foreground = error ? System.Windows.Media.Brushes.Firebrick : System.Windows.Media.Brushes.DarkSlateBlue;
    }

    private void ManageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Card card } && card.Site.Owner == device) Edit(card.Site);
    }

    private void PublishClick(object sender, RoutedEventArgs e) => Edit(null);

    private void Edit(Website? site)
    {
        if (current == null || HasDraft || !Publish.IsEnabled) return;
        reading?.Cancel();
        editing = site;
        Toolbar.IsEnabled = false;
        Editor.Visibility = Visibility.Visible;
        Catalog.Visibility = Visibility.Collapsed;
        Editor.ScrollToHome();
        Target.Text = current.Name;
        Heading.Text = editing == null ? "发布网站" : "管理网站";
        SiteName.Text = editing?.Name ?? "";
        Description.Text = editing?.Description ?? "";
        Address.Text = editing?.Address ?? "";
        Mode.SelectedIndex = editing is { Address: null } ? 1 : 0;
        Mode.IsEnabled = editing == null;
        Package.Clear();
        PackageLabel.Text = editing == null ? "网站运行包" : "替换网站运行包（留空保留现有版本）";
        SetConfirmation(false);
        Report("");
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PackageFields == null) return;
        AddressFields.Visibility = Mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PackageFields.Visibility = Mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillLocalAddress(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        try
        {
            var endpoint = new Uri(current.Address);
            if (!IPAddress.TryParse(endpoint.DnsSafeHost, out var server) || IPAddress.IsLoopback(server))
                throw new InvalidOperationException("请直接填写本机的局域网 IP 和端口。");
            using var route = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(server, endpoint.Port);
            var ip = WorkspaceNetwork.PreferredSource(endpoint) ?? ((IPEndPoint)route.LocalEndPoint!).Address;
            var uri = string.IsNullOrWhiteSpace(Address.Text) ? new UriBuilder("http", ip.ToString()) : new UriBuilder(Address.Text);
            uri.Host = ip.ToString();
            Address.Text = Website.Parse(uri.Uri.AbsoluteUri).AbsoluteUri;
            Report("已填入本机在该局域网的 IP，请核对端口和路径。");
        }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private void ChooseZip(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择网站运行包", Filter = "网站 ZIP|*.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Package.Text = dialog.FileName;
    }

    private void SetConfirmation(bool value)
    {
        confirming = value;
        Fields.IsEnabled = !value;
        Remove.Visibility = value || editing == null ? Visibility.Collapsed : Visibility.Visible;
        Confirm.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        Confirm.Text = editing?.Address == null ? "撤下后此站点将停止运行，服务端保留后端数据。确认撤下？" :
            "撤下后其他成员将看不到这条网址，原网站继续运行。确认撤下？";
        Save.Content = value ? "确认撤下" : editing != null ? "保存" : "发布";
        Cancel.Content = value ? "返回" : "取消";
    }

    private void RemoveClick(object sender, RoutedEventArgs e) { Report(""); SetConfirmation(true); }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        if (saving) return;
        Report("");
        if (confirming) SetConfirmation(false);
        else CloseEditor();
    }

    private void CloseEditor()
    {
        editing = null;
        Toolbar.IsEnabled = true;
        Editor.Visibility = Visibility.Collapsed;
        Catalog.Visibility = Visibility.Visible;
        _ = RefreshAsync();
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (saving || !HasDraft) return;
        if (BridgeWriter != null) { Report("正在通过 MCP 保存网站，请稍后再试。", true); return; }
        if (current is not { Session: { } session, Status: "在线", SupportsWebsites: true } row)
        {
            Report("服务器已断开或暂不支持网站。请在恢复连接后重试。", true);
            return;
        }
        saving = true;
        Editor.IsEnabled = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            if (confirming && editing != null)
            {
                await client.RemoveWebsiteAsync(row.Binding, session, editing, timeout.Token);
                Report("已撤下网站。");
            }
            else
            {
                var hosted = Mode.SelectedIndex == 1;
                var draft = new WebsiteDraft(SiteName.Text, Description.Text, hosted ? null : Website.Parse(Address.Text).AbsoluteUri,
                    editing?.Id, editing?.Revision ?? 0).Normalize();
                var zip = Package.Text.Trim().Trim('"');
                if (hosted && zip.Length == 0 && editing == null) throw new InvalidDataException("请选择网站 ZIP。");
                if (hosted && zip.Length > 0)
                {
                    Report("正在上传并部署网站，请稍候…");
                    await client.DeployWebsiteAsync(row.Binding, session, draft, zip, timeout.Token);
                }
                else await client.SaveWebsiteAsync(row.Binding, session, draft, timeout.Token);
                Report(editing == null ? "网站已发布。" : "网站已更新。");
                Search.Clear();
                Scroll.ScrollToTop();
            }
            CloseEditor();
        }
        catch (OperationCanceledException) { Report("操作超时或已中断，请刷新网站列表确认结果。", true); }
        catch (Exception ex) { Report(ex.Message, true); }
        finally { saving = false; Editor.IsEnabled = true; }
    }
}
