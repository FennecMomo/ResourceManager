using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ResourceManager.Core;
using WinForms = System.Windows.Forms;

namespace ResourceManager.App;

public partial class MainWindow : Window
{
    private readonly NodeStore store = new();
    private readonly PeerNode node;
    private readonly LanDiscoveryService discovery;
    private readonly PeerClient client;
    private readonly UpnpGatewayClient upnpGatewayClient;
    private readonly UpnpPortMappingManager mappingManager;
    private readonly GatewayDiscoveryService gatewayDiscovery;
    private readonly DownloadManager downloader;
    private readonly ResourceCatalog catalog;
    private readonly UpdateClient updateClient;
    private readonly ReminderService reminders;
    private readonly ChatService chat;
    private readonly AiRequestService aiRequests;
    private readonly FeedbackStore feedbackStore = new();
    private readonly FeedbackSecretStore feedbackSecrets;
    private readonly FeedbackServerClient feedbackServerClient = new();
    private readonly GitHubFeedbackClient githubFeedbackClient = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer feedbackDraftTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly WinForms.NotifyIcon tray;
    private readonly MemoryStream iconStream;
    private readonly System.Drawing.Icon appIcon;
    private readonly Dictionary<string, string> peerStatus = [];
    private readonly Dictionary<string, long> peerProbeEpochs = [];
    private readonly Dictionary<string, (DiscoveredPeer Peer, string Status)> discoveryCandidates = [];
    private Func<CancellationToken, Action<DiscoveredPeer>, Task>? isolatedDeviceDiscovery = null;
    private long NextPeerProbe(string id) => peerProbeEpochs[id] = peerProbeEpochs.GetValueOrDefault(id) + 1;
    private readonly Dictionary<string, IReadOnlyList<RemoteResource>> peerCatalogs = [];
    private readonly Dictionary<(string Device, string Resource), (ReminderDelivery Delivery, ReminderWindow Window)> openReminders = [];
    private readonly List<ReminderWindow> reminderWindows = [];
    private readonly Dictionary<string, ActiveDownload> activeDownloads = [];
    private const int MaxParallelDownloads = 2;
    private long nextDownloadOrder;
    private readonly Dictionary<ScrollViewer, double> smoothScrollTargets = [];
    private readonly HashSet<string> removingDownloads = [];
    private byte[]? pendingAvatar;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly SemaphoreSlim deviceRefreshGate = new(1, 1);
    private readonly Dictionary<string, (int Failures, DateTimeOffset RetryAfter)> endpointFailures = [];
    private readonly Dictionary<string, (int Failures, DateTimeOffset RetryAfter)> gatewayFailures = [];
    private DateTimeOffset nextAutomaticDiscovery = DateTimeOffset.MinValue;
    private bool exiting;
    private bool checkingUpdate;
    private string? updateProgressKey;
    private DateTimeOffset updateProgressStarted;
    private long updateProgressStartBytes;
    private bool startupUpdateCheckStarted;
    private bool restartAfterUpdate;
    private StagedUpdate? stagedUpdate;
    private readonly bool startedWithWindows;
    private readonly CancellationTokenSource updateCancellation = new();
    private readonly CancellationTokenSource downloadCancellation = new();
    private CancellationTokenSource? gatewayRefreshCancellation;
    private readonly CancellationTokenSource feedbackCancellation = new();
    private DateTimeOffset nextMappingMaintenance = DateTimeOffset.MinValue;
    private DateTimeOffset nextRouterInfoRefresh = DateTimeOffset.MinValue;
    private bool routerInfoRefreshing;
    private string? currentRouterWanIp;
    private FeedbackServerBinding? feedbackServerBinding;
    private FeedbackServerBinding? lastFeedbackServer;
    private GitHubSession? feedbackGitHubSession;
    private string? feedbackGitHubLogin;
    private bool feedbackInitialized;
    private bool feedbackBusy;
    private bool feedbackRefreshBusy;
    private bool smoothScrollRendering;
    private DateTimeOffset lastFeedbackSubmitUtc = DateTimeOffset.MinValue;
    private static string GitHubClientId => Environment.GetEnvironmentVariable("ResourceManager_GitHubClientId") ??
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "GitHubClientId")?.Value ?? "";

    public ObservableCollection<PeerRow> Peers { get; } = [];
    public ObservableCollection<ResourceRow> RemoteResources { get; } = [];
    public ObservableCollection<LocalResourceRow> LocalResources { get; } = [];
    public ObservableCollection<FavoriteRow> Favorites { get; } = [];
    public ObservableCollection<DownloadRow> Downloads { get; } = [];
    public ObservableCollection<GatewayRow> Gateways { get; } = [];
    public ObservableCollection<FeedbackAttachmentRow> FeedbackAttachments { get; } = [];
    public ObservableCollection<FeedbackHistoryRow> FeedbackHistory { get; } = [];
    public ObservableCollection<FeedbackTargetOption> FeedbackTargets { get; } = [];

    public MainWindow(bool startedWithWindows = false) : this(startedWithWindows, null, true) { }

    internal MainWindow(bool startedWithWindows, SettingsEditorServices? services, bool desktopIntegration, Func<Task>? chatPump = null,
        ChatNotificationServices? notifications = null, IAiFileFinder? aiFinder = null, TimeProvider? softwareClock = null)
    {
        settingsServices = services;
        chatPumpOverride = chatPump;
        chatNotificationServices = notifications;
        chatDesktopIntegration = desktopIntegration;
        this.startedWithWindows = startedWithWindows;
        feedbackSecrets = new FeedbackSecretStore(NodeDefaults.DataDirectory);
        InitializeComponent();
        if (desktopIntegration)
        {
            // Start verification in parallel with the first layout. Only local Git operations wait for it.
            _ = GitTools.InitializeAsync(typeof(App).Assembly, store.DataDirectory,
                ex => AppLog.Write("内置 Git 工具初始化失败", ex), updateCancellation.Token);
            InitializeStorage();
        }
        PreviewMouseWheel += MainWindow_PreviewMouseWheel;
        AddHandler(System.Windows.Controls.Primitives.ScrollBar.ScrollEvent, new RoutedEventHandler(InterruptWheel), true);
        AddHandler(System.Windows.Controls.Primitives.Thumb.DragStartedEvent, new RoutedEventHandler(InterruptWheel), true);
        if (startedWithWindows)
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
        DataContext = this;
        discovery = new LanDiscoveryService(store);
        upnpGatewayClient = new UpnpGatewayClient();
        mappingManager = new UpnpPortMappingManager(store, upnpGatewayClient);
        client = new PeerClient(store, supportsReminders: true, supportsChat: true);
        reminders = new ReminderService(store, client);
        chat = new ChatService(store, client);
        aiRequests = new AiRequestService(store, chat, aiFinder ?? new CodexFileFinder());
        node = new PeerNode(store, discovery, mappingManager, reminders, chat, aiRequests);
        aiRequests.Changed += () => Dispatcher.BeginInvoke(OnAiRequestsChanged);
        gatewayDiscovery = new GatewayDiscoveryService(store, client);
        downloader = new DownloadManager(store, client);
        catalog = new ResourceCatalog(store);
        updateClient = new UpdateClient(store.DataDirectory);
        updateClient.CleanupOldDownloads();
        reminders.ReminderReceived += delivery => Dispatcher.BeginInvoke(() => ShowReminder(delivery));
        chat.MessageReceived += message => Dispatcher.BeginInvoke(() => OnChatReceived(message));
        chat.MessageChanged += message => Dispatcher.BeginInvoke(() => OnChatChanged(message));
        var settings = store.GetSettings();
        NicknameBox.Text = settings.Profile.Nickname;
        ListenPortBox.Text = settings.ListenPort.ToString();
        CloseToTrayBox.IsChecked = settings.CloseToTray;
        if (desktopIntegration)
        {
            try { AutoStartManager.ApplyInitialDefault(store, WriteAutoStart); }
            catch (Exception ex) { AppLog.Write("开机自启设置失败", ex); }
        }
        AutoStartBox.IsChecked = ReadAutoStart();
        AutoConnectServerBox.IsChecked = settings.AutoConnectServer;
        DeviceIdText.Text = settings.Profile.DeviceId;
        UpdateStatusText.Text = $"当前版本 v{AppVersion}";
        SetSidebarUpdateState(UpdateIndicatorState.Checking);
        pendingAvatar = settings.Profile.Avatar;
        AvatarPreview.Source = AvatarImage(pendingAvatar);
        InitializeSettingsEditor(settings);
        UpdateIdentity(settings);
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("ResourceManager.AppIcon.ico")
            ?? throw new InvalidOperationException("缺少应用图标资源。");
        using var iconBytes = new MemoryStream();
        source.CopyTo(iconBytes);
        var data = iconBytes.ToArray();
        iconStream = new MemoryStream(data);
        appIcon = new System.Drawing.Icon(iconStream);
        Icon = BitmapFrame.Create(new MemoryStream(data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        tray = new WinForms.NotifyIcon
        {
            Icon = appIcon,
            Text = "资源管理器",
            Visible = desktopIntegration,
            ContextMenuStrip = new WinForms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add("打开资源管理器", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        tray.ContextMenuStrip.Items.Add("检查更新", null, (_, _) => Dispatcher.Invoke(async () => await CheckForUpdatesAsync(true)));
        tray.ContextMenuStrip.Items.Add("退出并停止共享", null, (_, _) => Dispatcher.Invoke(async () => await ExitAsync()));
        tray.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) Dispatcher.Invoke(async () => await OpenUnreadChatAsync()); };
        tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(ShowWindow);
        badgeTimeout.Tick += HideBadge;
        timer.Tick += async (_, _) => await TimerTickAsync();
        feedbackDraftTimer.Tick += (_, _) =>
        {
            feedbackDraftTimer.Stop();
            SaveFeedbackDraft();
        };
        // File metadata can wait on disconnected shares. The publication page reads it when opened.
        if (!desktopIntegration) RefreshLocalView();
        RefreshPeersView();
        RefreshGatewaysView();
        RefreshFavoritesView();
        // After an unexpected exit the old transfer workers no longer exist.
        foreach (var stale in store.GetDownloads().Where(job => job.Status is "下载中" or "排队中" or "等待下载"))
            store.SaveDownload(stale with { Status = "已暂停", Error = null });
        RefreshDownloadsView();
        InitializeFeedback();
        InitializeServers();
        InitializeSoftwareCenter(softwareClock);
        InitializeChatEditor();
        InitializeChatNotifications();
        RefreshChatConversations();
        UpdatePageHeader();
    }

    private void MainWindow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        e.Handled = ScrollWheel(source, e.Delta, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    // A thumb or scroll-bar command takes over immediately from an unfinished wheel animation.
    private void InterruptWheel(object sender, RoutedEventArgs args)
    {
        for (var current = args.OriginalSource as DependencyObject; current != null; current = ParentOf(current))
            if (current is ScrollViewer viewer) { smoothScrollTargets.Remove(viewer); return; }
    }

    // WPF can pan to the end of a wide header when a branch expands or gains focus.
    // Keep horizontal scrolling manual while still revealing the selected row vertically.
    private void DirectoryItem_BringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (e.Handled || sender is not TreeViewItem item) return;
        for (var current = ParentOf(item); current != null; current = ParentOf(current))
        {
            if (current is not ScrollViewer scroll) continue;
            if (scroll.TemplatedParent is not System.Windows.Controls.TreeView || scroll.CanContentScroll) return;
            e.Handled = true;
            void Reveal()
            {
                if (!item.IsDescendantOf(scroll) || scroll.ViewportHeight <= 0) return;
                var header = item.Template?.FindName("Row", item) as FrameworkElement ??
                    item.Template?.FindName("PART_Header", item) as FrameworkElement ?? item;
                var viewport = scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) as FrameworkElement ?? scroll;
                var top = header.TranslatePoint(new System.Windows.Point(), viewport).Y;
                var bottom = top + Math.Min(header.ActualHeight, scroll.ViewportHeight);
                var delta = top < 0 ? top : Math.Max(0, bottom - scroll.ViewportHeight);
                if (Math.Abs(delta) < .5) return;
                smoothScrollTargets.Remove(scroll);
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + delta);
            }
            if (item.IsArrangeValid && scroll.IsArrangeValid) Reveal();
            else Dispatcher.InvokeAsync(Reveal, DispatcherPriority.Loaded);
            return;
        }
    }

    internal bool ScrollWheel(DependencyObject source, int delta, bool shift)
    {
        if (delta == 0) return false;
        bool horizontal = shift;
        for (DependencyObject? current = source; current != null; current = ParentOf(current))
        {
            if (current is System.Windows.Controls.Primitives.ScrollBar { Orientation: System.Windows.Controls.Orientation.Horizontal })
                horizontal = true;
            if (current is not ScrollViewer candidate) continue;
            if (horizontal && candidate.TemplatedParent is System.Windows.Controls.TreeView && candidate.ScrollableWidth > 0)
            {
                smoothScrollTargets.Remove(candidate);
                candidate.ScrollToHorizontalOffset(Math.Clamp(candidate.HorizontalOffset - delta * .68, 0, candidate.ScrollableWidth));
                return true;
            }
            break;
        }
        var viewer = FindScrollableViewer(source, delta);
        if (viewer is null) return false;
        var currentTarget = smoothScrollTargets.TryGetValue(viewer, out var target) ? target : viewer.VerticalOffset;
        // Reversing direction should start at the visible position, not a queued destination.
        if ((currentTarget - viewer.VerticalOffset) * delta > 0) currentTarget = viewer.VerticalOffset;
        smoothScrollTargets[viewer] = Math.Clamp(currentTarget - delta * 0.68, 0, viewer.ScrollableHeight);
        if (!smoothScrollRendering)
        {
            CompositionTarget.Rendering += SmoothScroll_Rendering;
            smoothScrollRendering = true;
        }
        return true;
    }

    private ScrollViewer? FindScrollableViewer(DependencyObject source, int delta)
    {
        for (DependencyObject? current = source; current is not null; current = ParentOf(current))
        {
            if (current is not ScrollViewer viewer || viewer.ScrollableHeight <= 0.5) continue;
            var target = smoothScrollTargets.TryGetValue(viewer, out var pending) ? pending : viewer.VerticalOffset;
            if (delta > 0 && target > 0.5 || delta < 0 && target < viewer.ScrollableHeight - 0.5) return viewer;
        }
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject value)
    {
        if (value is FrameworkContentElement content) return content.Parent;
        if (value is Visual or System.Windows.Media.Media3D.Visual3D) return VisualTreeHelper.GetParent(value);
        return LogicalTreeHelper.GetParent(value);
    }

    private void SmoothScroll_Rendering(object? sender, EventArgs e)
    {
        foreach (var item in smoothScrollTargets.ToArray())
        {
            if (!item.Key.IsVisible)
            {
                smoothScrollTargets.Remove(item.Key);
                continue;
            }
            var target = Math.Clamp(item.Value, 0, item.Key.ScrollableHeight);
            var remaining = target - item.Key.VerticalOffset;
            if (Math.Abs(remaining) < 2.5)
            {
                item.Key.ScrollToVerticalOffset(target);
                smoothScrollTargets.Remove(item.Key);
            }
            else item.Key.ScrollToVerticalOffset(item.Key.VerticalOffset + remaining * 0.24);
        }
        if (smoothScrollTargets.Count != 0) return;
        CompositionTarget.Rendering -= SmoothScroll_Rendering;
        smoothScrollRendering = false;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (startedWithWindows)
        {
            Hide();
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;
            ShowActivated = true;
        }
        if (chatDesktopIntegration)
        {
            Tools.Start(store, window =>
            {
                reminderWindows.Add(window);
                window.Loaded += (_, _) => PositionReminderWindows();
                window.SizeChanged += (_, _) => PositionReminderWindows();
                window.Closed += (_, _) => { reminderWindows.Remove(window); PositionReminderWindows(); };
                window.Show();
            }, bar => bar.Show(), TimeProvider.System);
        }
        try
        {
            await node.StartAsync(store.GetSettings().ListenPort);
            var discoveryReady = await TryStartDiscoveryAsync();
            SetStatus(discoveryReady
                ? $"共享服务已启动，端口 {node.Port}；可通过局域网查找设备。"
                : $"共享服务已启动，端口 {node.Port}；局域网自动发现不可用，可继续手动连接。");
        }
        catch (Exception ex) { SetStatus($"监听失败：{ex.Message}。可在设置中更换端口后重试。"); }
        StartServers();
        if (chatDesktopIntegration) StartSoftwareCenter();
        timer.Start();
        StartStartupUpdateCheck();
        await RefreshDevicesAsync(includeGatewayScan: false);
        await PumpChatSafeAsync();
        await RefreshRouterInfoAsync();
        await MaintainMappingsAsync();
        try { AutoStartManager.RefreshEnabledPath(); } catch { }
    }

    private void StartStartupUpdateCheck()
    {
        if (startupUpdateCheckStarted) return;
        startupUpdateCheckStarted = true;
        _ = CheckForUpdatesAsync(manual: false, downloadUpdate: false);
    }

    private async Task<bool> TryStartDiscoveryAsync()
    {
        if (discovery.IsRunning) return true;
        try
        {
            await discovery.StartAsync();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("局域网发现服务启动失败", ex);
            return false;
        }
    }

    private int addressQuery;
    private async void UpdateIdentity(AppSettings? settings = null)
    {
        settings ??= store.GetSettings();
        IdentityText.Text = settings.Profile.Nickname;
        var query = ++addressQuery;
        string[] ips = [];
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(Dns.GetHostName(), AddressFamily.InterNetwork, updateCancellation.Token);
            ips = addresses.Where(a => !IPAddress.IsLoopback(a)).Select(a => a.ToString()).Take(3).ToArray();
        }
        catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested) { return; }
        catch (SocketException ex) { AppLog.Write("本机地址查询失败", ex); }
        if (!exiting && query == addressQuery)
            AddressText.Text = (ips.Length == 0 ? "本机 IP 未找到" : string.Join(" / ", ips)) + $" : {settings.ListenPort}";
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private async Task TimerTickAsync()
    {
        if (DateTimeOffset.UtcNow >= nextLibraryUpdateCheck) _ = CheckLibraryUpdatesAsync(manual: false);
        if (DateTimeOffset.UtcNow >= nextAutomaticDiscovery)
        {
            if (CanChooseServerAutomatically) ScanServers();
            await RefreshDevicesAsync(includeGatewayScan: false);
        }
        else
            await RefreshAllAsync(skipIfBusy: true);
        await PumpChatSafeAsync();
        if (DateTimeOffset.UtcNow >= nextRouterInfoRefresh) await RefreshRouterInfoAsync();
        if (DateTimeOffset.UtcNow >= nextMappingMaintenance) await MaintainMappingsAsync();
    }

    private async Task MaintainMappingsAsync()
    {
        nextMappingMaintenance = DateTimeOffset.UtcNow.AddMinutes(5);
        try
        {
            await mappingManager.MaintainMappingsAsync(updateCancellation.Token);
            await RefreshRouterInfoAsync();
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) { AppLog.Write("维护 UPnP 映射失败", ex); }
    }

    private static string AppVersion => Assembly.GetExecutingAssembly().GetName().Version is { } version
        ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";
    private static bool IsPackaged
    {
        get
        {
#if PUBLISHED_SINGLE_FILE
            return true;
#else
            return false;
#endif
        }
    }
    private static string KindText(ResourceKind kind) => kind == ResourceKind.File ? "文件" : "文件夹";
    private static string ModeText(PublishMode mode) => mode == PublishMode.Copy ? "复制副本" : "引用原位置";
    internal static string SizeText(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.0} GB" : bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):0.0} MB" : bytes >= 1024 ? $"{bytes / 1024d:0.0} KB" : $"{bytes} B";

    private static ImageSource? AvatarImage(byte[]? bytes)
    {
        if (bytes is null) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    // Keep unchanged containers and selection alive when a poll only changed a few records.
    private static void ReconcileRows<T>(ObservableCollection<T> rows, IReadOnlyList<T> next)
    {
        var comparer = EqualityComparer<T>.Default;
        var end = rows.Count;
        var target = next.Count;
        while (end > 0 && target > 0 && comparer.Equals(rows[end - 1], next[target - 1]))
        {
            end--;
            target--;
        }
        for (var i = 0; i < Math.Min(end, target); ++i)
            if (!comparer.Equals(rows[i], next[i])) rows[i] = next[i];
        while (end > target) rows.RemoveAt(--end);
        for (var i = end; i < target; ++i) rows.Insert(i, next[i]);
    }

    private bool refreshingPeers;
    private DispatcherTimer? pendingPeerRefresh;
    private void QueuePeerRefresh()
    {
        if (exiting || pendingPeerRefresh != null) return;
        pendingPeerRefresh = new DispatcherTimer(TimeSpan.FromMilliseconds(100),
            DispatcherPriority.Background, (_, _) => RefreshPeersView(), Dispatcher);
    }

    private void RefreshPeersView()
    {
        pendingPeerRefresh?.Stop();
        pendingPeerRefresh = null;
        if (exiting) return;
        var selected = (PeersGrid.SelectedItem as PeerRow)?.Peer.DeviceId;
        var previous = Peers.ToDictionary(p => p.Peer.DeviceId);
        var rows = new List<PeerRow>();
        var notes = store.GetPeerNotes();
        var known = store.GetPeers();
        var byPeer = store.GetPeerEndpoints().Where(e => e.Source != "DeviceChanged").ToLookup(e => e.DeviceId);
        Dictionary<string, GatewayInfo>? gateways = null;
        foreach (var peer in known)
        {
            // An offline endpoint can recover. Hide only peers with no remaining usable endpoint.
            var endpoints = byPeer[peer.DeviceId];
            var endpoint = endpoints.FirstOrDefault(item => item.Ip == peer.Ip && item.Port == peer.Port)
                ?? endpoints.FirstOrDefault();
            if (endpoint == null) continue;
            var gateway = endpoint.GatewayId is null ? null
                : (gateways ??= store.GetGateways().ToDictionary(g => g.Id)).GetValueOrDefault(endpoint.GatewayId);
            var source = endpoint.Kind == PeerEndpointKind.Gateway
                ? $"{gateway?.Name ?? "路由器入口"} · {endpoint.Port}"
                : "局域网直连";
            var old = previous.GetValueOrDefault(peer.DeviceId);
            var reuse = old != null && (old.Peer.Avatar is null) == (peer.Avatar is null)
                && old.Peer.Avatar.AsSpan().SequenceEqual(peer.Avatar);
            rows.Add(new PeerRow(peer with { Ip = endpoint.Ip, Port = endpoint.Port, Avatar = reuse ? old!.Peer.Avatar : peer.Avatar },
                peerStatus.GetValueOrDefault(peer.DeviceId, "未检查"),
                reuse ? old!.Avatar : AvatarImage(peer.Avatar), source, notes.GetValueOrDefault(peer.DeviceId, "")));
        }
        foreach (var (id, candidate) in discoveryCandidates)
        {
            if (known.Any(p => p.DeviceId == id)) continue;
            var peer = candidate.Peer;
            rows.Add(new PeerRow(new PeerInfo(id, peer.Ip, peer.Port, peer.Nickname, null, null),
                candidate.Status, null, "局域网 · 待身份确认", ""));
        }
        refreshingPeers = true;
        try
        {
            ReconcileRows(Peers, rows);
            PeersGrid.SelectedItem = Peers.FirstOrDefault(p => p.Peer.DeviceId == selected);
        }
        finally { refreshingPeers = false; }
        RefreshSelectedResources();
    }

    private void RefreshGatewaysView(string? selectId = null)
    {
        var preserveDraft = HasUnsavedGateway;
        var selected = preserveDraft ? savedGatewayId : selectId ?? savedGatewayId;
        refreshingGatewaySelection = true;
        try
        {
            Gateways.Clear();
            foreach (var gateway in store.GetGateways())
                Gateways.Add(new GatewayRow(gateway, gateway.Name, gateway.WanIp,
                    $"端口 {gateway.PortStart}–{gateway.PortEnd}", gateway.LastStatus ?? "未检查"));
            GatewayList.SelectedItem = Gateways.FirstOrDefault(item => item.Gateway.Id == selected);
            if (!preserveDraft) LoadGatewayEditor((GatewayList.SelectedItem as GatewayRow)?.Gateway);
        }
        finally { refreshingGatewaySelection = false; }
    }

    private (string? Device, string? Nickname, string? Status, bool Stale, bool Loaded)? remoteView;
    private IReadOnlyList<ResourceGroup> displayedGroups = [];
    private void RefreshSelectedResources()
    {
        var current = PeersGrid.SelectedItem as PeerRow;
        var device = current?.Peer.DeviceId;
        var items = device != null && current?.Status == "在线" ? peerCatalogs.GetValueOrDefault(device) : null;
        var groups = items is null ? [] : peerResourceGroups.GetValueOrDefault(device!) ?? [];
        var view = (device, current?.Nickname, current?.Status, device != null && staleCatalogs.Contains(device), items != null);
        if (remoteView == view && displayedGroups.SequenceEqual(groups) &&
            RemoteResources.Select(r => r.Resource).SequenceEqual(items ?? []))
        {
            UpdateActions();
            return;
        }
        remoteView = view;
        displayedGroups = groups;
        var selected = SelectedRemoteResource?.Resource.Id;
        RemoteResources.Clear();
        RemoteResourceTree.Clear();
        PeerEmptyText.ClearValue(VisibilityProperty);
        if (PeersGrid.SelectedItem is not PeerRow row)
        {
            PeerHeading.Text = "选择一台设备";
            PeerEmptyText.Text = "从左侧选择一台设备，查看对方的资源。";
            UpdateActions();
            return;
        }
        PeerHeading.Text = $"{row.Nickname} 的资源 · {row.Status}";
        if (row.Status == "在线" && !peerCatalogs.TryGetValue(row.Peer.DeviceId, out var resources))
        {
            PeerEmptyText.Text = "设备在线，资源目录暂时未加载；稍后会自动重试。";
            UpdateActions();
            return;
        }
        if (row.Status != "在线" || !peerCatalogs.TryGetValue(row.Peer.DeviceId, out resources))
        {
            PeerEmptyText.Text = row.Status == "设备已变更"
                ? "这个地址现在属于另一台设备。请检查连接地址。"
                : "这台设备暂时无法连接。对方重新上线后会自动恢复。";
            UpdateActions();
            return;
        }
        if (staleCatalogs.Contains(row.Peer.DeviceId)) PeerHeading.Text += "（刷新失败，显示上次目录）";
        PeerEmptyText.Text = "这台设备还没有发布资源。";
        foreach (var resource in resources)
            RemoteResources.Add(new ResourceRow(resource, resource.Name, KindText(resource.Kind), ModeText(resource.Mode), resource.SizePending ? "计算中" : SizeText(resource.Size), resource.Available ? "可下载" : "原文件不可用", resource.Note));
        RebuildRemoteTree(selected);
        UpdateActions();
    }

    private readonly HashSet<string> staleCatalogs = [];
    private readonly Dictionary<(string Peer, string Resource), string> favoriteAccessStates = [];
    private void RefreshFavoritesView()
    {
        var selected = (FavoritesGrid.SelectedItem as FavoriteRow)?.Favorite;
        var rows = new List<FavoriteRow>();
        var favorites = store.GetFavorites();
        var names = favorites.Count > 0 ? store.GetPeerNames() : null;
        foreach (var item in favorites)
        {
            var name = names!.GetValueOrDefault(item.PeerId);
            var state = name is null ? "设备已移除" : peerStatus.GetValueOrDefault(item.PeerId, "未检查");
            var remote = peerCatalogs.GetValueOrDefault(item.PeerId)?.FirstOrDefault(r => r.Id == item.ResourceId);
            var status = state switch
            {
                "在线" when remote is null && staleCatalogs.Contains(item.PeerId) => "目录刷新失败",
                "在线" when remote is null => favoriteAccessStates.GetValueOrDefault((item.PeerId, item.ResourceId), "资源已撤销"),
                "在线" when !remote.Available => "原文件不可用",
                "在线" => "可下载",
                "身份校验失败" => "身份校验失败",
                "设备已变更" => "设备已变更",
                "设备已移除" => "设备已移除",
                _ => "离线/无法连接"
            };
            rows.Add(new FavoriteRow(item, item.Name, name ?? "未知设备", KindText(item.Kind), status, remote?.Note ?? ""));
        }
        AppendServerFavorites(rows);
        ReconcileRows(Favorites, rows);
        FavoritesGrid.SelectedItem = Favorites.FirstOrDefault(f => f.Favorite == selected);
        UpdateActions();
    }

    private void RefreshDownloadsView()
    {
        var selected = (DownloadsGrid.SelectedItem as DownloadRow)?.Job.Id;
        var jobs = store.GetDownloads();
        var sources = jobs.Any(job => job.Library is null) ? store.GetDownloadSources() : null;
        var rows = jobs.OrderBy(job => activeDownloads.GetValueOrDefault(job.Id)?.Order ?? long.MaxValue)
            .Select(job => DownloadDisplay(job, DownloadSourceName(job, sources))).ToArray();
        ReconcileRows(Downloads, rows);
        DownloadsGrid.SelectedItem = Downloads.FirstOrDefault(d => d.Job.Id == selected);
        UpdateActions();
    }

    private long lastFullRefresh;
    private async Task RefreshAllAsync(PeerEndpointKind? kind = null, bool skipIfBusy = false)
    {
        if (exiting) return;
        try
        {
            if (skipIfBusy)
            {
                if (!await refreshGate.WaitAsync(0)) return;
            }
            else await refreshGate.WaitAsync(updateCancellation.Token);
        }
        catch (OperationCanceledException) when (exiting) { return; }
        try
        {
            if (exiting) return;
            using var concurrency = new SemaphoreSlim(6);
            var endpoints = store.GetPeerEndpoints().ToLookup(item => item.DeviceId);
            var tasks = store.GetPeers().Select(async peer =>
            {
                await concurrency.WaitAsync(updateCancellation.Token);
                try { await RefreshPeerAsync(peer, kind, endpoints[peer.DeviceId]); }
                finally { concurrency.Release(); }
            }).ToArray();
            await Task.WhenAll(tasks);
            RefreshPeersView();
            RefreshFavoritesView();
            if (!skipIfBusy || Tabs.SelectedIndex == 4) RefreshDownloadsView();
            RefreshChatConversations();
            if (kind == null) lastFullRefresh = Environment.TickCount64;
        }
        catch (OperationCanceledException) when (exiting) { }
        finally { refreshGate.Release(); }
    }

    private async Task RefreshPeerAsync(PeerInfo peer, PeerEndpointKind? kind, IEnumerable<PeerEndpoint> endpoints)
    {
        if (kind == PeerEndpointKind.Gateway && peerStatus.GetValueOrDefault(peer.DeviceId) == "在线") return;
        var epoch = NextPeerProbe(peer.DeviceId);
        var candidates = endpoints
            .Where(item => item.Source != "DeviceChanged" && (kind is null || item.Kind == kind))
            .GroupBy(item => (item.Ip, item.Port))
            .Select(group => group.OrderByDescending(item => item.LastSuccessUtc).First())
            .OrderBy(item => item.Kind == PeerEndpointKind.Direct ? 0 : 1)
            .ThenByDescending(item => item.LastSuccessUtc).ToArray();
        using var probeBudget = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
        probeBudget.CancelAfter(TimeSpan.FromSeconds(8));
        foreach (var endpoint in candidates)
        {
            if (probeBudget.IsCancellationRequested) break;
            var circuitKey = $"{peer.DeviceId}|{endpoint.Ip}|{endpoint.Port}";
            if (endpointFailures.TryGetValue(circuitKey, out var failure) && failure.RetryAfter > DateTimeOffset.UtcNow)
                continue;
            var candidate = peer with { Ip = endpoint.Ip, Port = endpoint.Port };
            PeerHello hello;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(probeBudget.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                hello = await client.ProbeAsync(candidate, deadline.Token);
                endpointFailures.Remove(circuitKey);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("另一台设备") || ex.Message.Contains("另一台"))
            {
                if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
                store.MarkEndpointDeviceChanged(endpoint);
                peerStatus[peer.DeviceId] = "设备已变更";
                continue;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("身份"))
            {
                if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
                peerStatus[peer.DeviceId] = "身份校验失败";
                continue;
            }
            catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (probeBudget.IsCancellationRequested) { break; }
            catch
            {
                var count = failure.Failures + 1;
                endpointFailures[circuitKey] = (count, count >= 2 ? DateTimeOffset.UtcNow.AddSeconds(45) : DateTimeOffset.MinValue);
                continue;
            }
            if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
            if (peerStatus.GetValueOrDefault(peer.DeviceId) != "在线") store.WakeChatMessages(peer.DeviceId);
            peerStatus[peer.DeviceId] = "在线";
            QueuePeerRefresh();
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                var catalog = await client.GetCatalogAfterProbeAsync(candidate, hello, deadline.Token, summary: true);
                if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
                staleCatalogs.Remove(peer.DeviceId);
                peerCatalogs[peer.DeviceId] = catalog.Resources;
                peerResourceGroups[peer.DeviceId] = catalog.Groups;
                using var favoritesDeadline = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
                favoritesDeadline.CancelAfter(TimeSpan.FromSeconds(4));
                foreach (var favorite in store.GetFavorites().Where(item => item.PeerId == peer.DeviceId))
                {
                    favoriteAccessStates.Remove((peer.DeviceId, favorite.ResourceId));
                    if (catalog.Resources.Any(item => item.Id == favorite.ResourceId) || !(hello.Capabilities ?? []).Contains("resource-access-v1")) continue;
                    try
                    {
                        using var checkDeadline = CancellationTokenSource.CreateLinkedTokenSource(favoritesDeadline.Token);
                        checkDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                        var found = await client.GetResourceAsync(candidate, favorite.ResourceId, checkDeadline.Token);
                        favoriteAccessStates[(peer.DeviceId, favorite.ResourceId)] = found is null ? "资源已撤销" : "请刷新目录";
                    }
                    catch (UnauthorizedAccessException) { favoriteAccessStates[(peer.DeviceId, favorite.ResourceId)] = "无权访问"; }
                    catch { favoriteAccessStates[(peer.DeviceId, favorite.ResourceId)] = "无法核对权限"; }
                }
            }
            catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
                if (ex is OperationCanceledException or HttpRequestException { StatusCode: null or >= System.Net.HttpStatusCode.InternalServerError })
                    staleCatalogs.Add(peer.DeviceId);
                else
                {
                    peerCatalogs.Remove(peer.DeviceId);
                    peerResourceGroups.Remove(peer.DeviceId);
                }
                AppLog.Write("刷新设备资源目录失败", ex);
            }
            QueuePeerRefresh();
            return;
        }
        if (peerProbeEpochs.GetValueOrDefault(peer.DeviceId) != epoch) return;
        var status = peerStatus.GetValueOrDefault(peer.DeviceId);
        if (status != "身份校验失败" && (status != "设备已变更" ||
            store.GetPeerEndpoints(peer.DeviceId).Any(item => item.Source != "DeviceChanged")))
            peerStatus[peer.DeviceId] = "离线";
        peerCatalogs.Remove(peer.DeviceId);
        peerResourceGroups.Remove(peer.DeviceId);
        QueuePeerRefresh();
    }

    private void NavList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListBox list || list.Items.Count == 0) return;
        var step = Math.Clamp(Math.Floor((e.NewSize.Height - 2) / list.Items.Count), 26, 49);
        var gap = step < 32 ? 1 : step < 42 ? 3 : 5;
        foreach (ListBoxItem item in list.Items)
        {
            item.Height = step - gap;
            item.Margin = new Thickness(0, 0, 0, gap);
        }
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Keep page numbers stable for commands and local control when sidebar items move.
        if (Tabs is not null && int.TryParse(NavList.SelectedValue as string, out var page) && Tabs.SelectedIndex != page)
            Tabs.SelectedIndex = page;
    }

    private void UpdatePageHeader()
    {
        var pages = new (string Title, string Subtitle)[]
        {
            ("设备", "连接同事的电脑，浏览他们分享的资源"),
            ("我的发布", "决定哪些资源可以被其他设备看到"),
            ("聊天", "与已连接设备直接交谈，离线消息会在本机等待补发"),
            ("收藏", "常用资源的快捷入口和当前状态"),
            ("下载", "查看传输进度，继续中断的任务"),
            ("反馈", "向维护者提交问题、建议和使用体验"),
            ("设置", "管理资料、连接方式和运行偏好"),
            ("服务器", "查看已保存的连接和局域网服务器"),
            ("更新历程", "沿着时间轴回看每个版本的功能新增与变化"),
            ("资源库", ""),
            ("工具箱", ""),
            ("网站", ""),
        };
        var page = pages[Math.Clamp(Tabs.SelectedIndex, 0, pages.Length - 1)];
        AnimatePageChange(NavList.SelectedIndex);
        PageTitleText.Text = page.Title;
        PageSubtitleText.Text = page.Subtitle;
    }

    private int pageGeneration;
    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs) || NavList is null || restoringSettingsPage) return;
        var targetPage = Tabs.SelectedIndex;
        if (!await CanNavigateFromSettingsAsync(targetPage)) return;
        currentPageIndex = targetPage;
        NavList.SelectedValue = targetPage.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdatePageHeader();
        var navigation = ++pageGeneration;
        Sites?.SetActive(Tabs.SelectedItem == WebsitesTab);
        if (Tabs.SelectedItem != LibraryTab)
        {
            CancelLibraryRefresh();
            coverLoad?.Cancel();
        }
        if (IsLoaded)
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (navigation != pageGeneration || targetPage != Tabs.SelectedIndex || exiting) return;
        }
        if (Tabs.SelectedItem == LibraryTab && LibraryTab != null) OpenLibrary();
        if (targetPage == 7) OpenServerDirectory();
        if (!IsLoaded) return;
        switch (targetPage)
        {
            case 0 or 3:
                if (lastFullRefresh == 0 || Environment.TickCount64 - lastFullRefresh >= 5000)
                    await RefreshAllAsync(skipIfBusy: true);
                break;
            case 1: await RefreshPublicationPageAsync(navigation); break;
            case 2: RefreshChatConversations(); RefreshChatTimeline(); break;
            case 4: RefreshDownloadsView(); break;
            case 5: await RefreshFeedbackTargetHealthAsync(); break;
            case 6: await RefreshRouterInfoAsync(); break;
        }

    }

    private void PeersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingPeers) RefreshSelectedResources();
    }

    private void FavoritesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void DownloadsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (RemoteFavoriteButton is null || RemoteDownloadButton is null || FavoriteDownloadButton is null ||
            RemovePeerButton is null || RemoveResourceButton is null || RemoveFavoriteButton is null || PeerNoteButton is null ||
            SaveLocalNoteButton is null || ClearLocalNoteButton is null ||
            ResumeDownloadButton is null || OpenDownloadFolderButton is null || RemoveDownloadButton is null) return;
        var remote = SelectedRemoteResource;
        var peer = PeersGrid.SelectedItem as PeerRow;
        RemoteFavoriteButton.IsEnabled = remote is not null && peer?.Status == "在线";
        RemoteDownloadButton.IsEnabled = remote?.Resource.Available == true && peer?.Status == "在线";
        FavoriteDownloadButton.IsEnabled = (FavoritesGrid.SelectedItem as FavoriteRow)?.Status == "可下载";
        RemovePeerButton.IsEnabled = peer is not null;
        PeerNoteButton.IsEnabled = peer is not null;
        RemoveResourceButton.IsEnabled = SelectedLocalResource is LocalResourceRow;
        ReplaceResourceButton.IsEnabled = SelectedLocalResource is LocalResourceRow && !publishing;
        SaveLocalNoteButton.IsEnabled = SelectedLocalResource is LocalResourceRow;
        ClearLocalNoteButton.IsEnabled = SelectedLocalResource is LocalResourceRow localRow && !string.IsNullOrEmpty(localRow.Note);
        RemoveFavoriteButton.IsEnabled = FavoritesGrid.SelectedItem is FavoriteRow;
        var download = DownloadsGrid.SelectedItem as DownloadRow;
        var removing = download is not null && removingDownloads.Contains(download.Job.Id);
        var active = download is not null && activeDownloads.ContainsKey(download.Job.Id);
        ResumeDownloadButton.Content = active ? "暂停任务" : "继续任务";
        ResumeDownloadButton.IsEnabled = download is not null && download.Job.Status != "已完成" && !removing;
        OpenDownloadFolderButton.IsEnabled = download is not null && !removing;
        RemoveDownloadButton.IsEnabled = download is not null && !removing;
        RemoveDownloadButton.Content = active ? "暂停并移除" : "移除任务";
    }

    private async void RefreshPeers_Click(object sender, RoutedEventArgs e)
    {
        RefreshPeersButton.IsEnabled = false;
        RefreshPeersButton.Content = "正在刷新…";
        try
        {
            await RefreshDevicesAsync(includeGatewayScan: true);
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) { ShowError("查找设备失败", ex); }
        finally
        {
            if (!exiting)
            {
                RefreshPeersButton.Content = "刷新";
                RefreshPeersButton.IsEnabled = true;
            }
        }
    }

    private async Task RefreshDevicesAsync(bool includeGatewayScan)
    {
        if (exiting) return;
        if (includeGatewayScan)
            await deviceRefreshGate.WaitAsync(updateCancellation.Token);
        else if (!await deviceRefreshGate.WaitAsync(0)) return;
        nextAutomaticDiscovery = DateTimeOffset.UtcNow.AddMinutes(1);
        try
        {
            if (includeGatewayScan)
            {
                foreach (var peer in store.GetPeers()) peerStatus[peer.DeviceId] = "未检查";
                RefreshPeersView();
            }
            foreach (var server in Servers) StartServer(server);
            SetStatus("正在并行发现局域网与已保存设备…");
            discoveryCandidates.Clear();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(8));
            var probes = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
            var roundEpochs = new Dictionary<string, long>(StringComparer.Ordinal);
            var confirmedDevices = new HashSet<string>(StringComparer.Ordinal);
            using var savedGate = new SemaphoreSlim(4);
            using var lanGate = new SemaphoreSlim(4);
            Task ProbeAsync(string ip, int port, string id, SemaphoreSlim gate, bool discovered = false)
            {
                var key = $"{id}|{ip}|{port}";
                if (probes.TryGetValue(key, out var ongoing) && !ongoing.IsCompleted) return ongoing;
                return probes[key] = RunAsync();
                async Task RunAsync()
                {
                    if (!roundEpochs.TryGetValue(id, out var epoch)) roundEpochs[id] = epoch = NextPeerProbe(id);
                    var success = false;
                    var attempted = false;
                    try {
                        if (!discovered && endpointFailures.TryGetValue(key, out var cold) && cold.RetryAfter > DateTimeOffset.UtcNow) return;
                        await gate.WaitAsync(budget.Token);
                        try {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(3));
                            attempted = true;
                            var peer = await client.ConnectAsync(ip, port, id, deadline.Token);
                            if (peerProbeEpochs.GetValueOrDefault(id) != epoch) return;
                            success = true;
                            confirmedDevices.Add(id);
                            endpointFailures.Remove(key);
                            discoveryCandidates.Remove(id);
                            peerStatus[id] = "在线";
                            QueuePeerRefresh();
                        } finally { gate.Release(); }
                    } catch (OperationCanceledException) when (!exiting) { }
                    catch (Exception ex) {
                        if (peerProbeEpochs.GetValueOrDefault(id) != epoch) return;
                        if (ex is InvalidOperationException && ex.Message.Contains("另一台")) {
                            var changed = store.GetPeerEndpoints(id).FirstOrDefault(e => e.Ip == ip && e.Port == port);
                            if (changed is not null) store.MarkEndpointDeviceChanged(changed);
                        }
                        if (!confirmedDevices.Contains(id) && discoveryCandidates.TryGetValue(id, out var candidate))
                            discoveryCandidates[id] = (candidate.Peer, ex.Message.Contains("身份") ? "身份校验失败" : "连接失败");
                        AppLog.Write("设备身份探测未完成", ex);
                    } finally {
                        if (attempted && !success && peerProbeEpochs.GetValueOrDefault(id) == epoch) {
                            var failure = endpointFailures.GetValueOrDefault(key);
                            var count = failure.Failures + 1;
                            endpointFailures[key] = (count, count >= 2 ? DateTimeOffset.UtcNow.AddSeconds(45) : DateTimeOffset.MinValue);
                            if (!confirmedDevices.Contains(id) && store.GetPeer(id) is not null) peerStatus[id] = "离线";
                            if (!budget.IsCancellationRequested) QueuePeerRefresh();
                        }
                    }
                }
            }
            var channel = System.Threading.Channels.Channel.CreateUnbounded<DiscoveredPeer>();
            async Task DiscoverAsync()
            {
                try {
                    if (isolatedDeviceDiscovery is not null) await isolatedDeviceDiscovery(budget.Token, peer => channel.Writer.TryWrite(peer));
                    else await discovery.DiscoverAsync(TimeSpan.FromSeconds(2.5), budget.Token,
                        peerFound: peer => channel.Writer.TryWrite(peer));
                }
                catch (OperationCanceledException) when (!exiting) { }
                catch (Exception ex) { AppLog.Write("局域网设备搜索失败", ex); }
                finally { channel.Writer.TryComplete(); }
            }
            async Task ConsumeAsync()
            {
                var tasks = new List<Task>();
                await foreach (var item in channel.Reader.ReadAllAsync()) {
                    if (!discoveryCandidates.ContainsKey(item.DeviceId)) {
                        discoveryCandidates[item.DeviceId] = (item, "正在验证");
                        QueuePeerRefresh();
                    }
                    tasks.Add(ProbeAsync(item.Ip, item.Port, item.DeviceId, lanGate, discovered: true));
                }
                await Task.WhenAll(tasks);
            }
            var discoveryTask = DiscoverAsync();
            var lanTask = ConsumeAsync();
            var savedEndpoints = store.GetPeerEndpoints().ToLookup(e => e.DeviceId);
            var savedTasks = store.GetPeers().SelectMany(peer => savedEndpoints[peer.DeviceId]
                .Where(e => e.Kind == PeerEndpointKind.Direct && e.Source != "DeviceChanged")
                .Select(e => ProbeAsync(e.Ip, e.Port, peer.DeviceId, savedGate))).ToArray();
            await Task.WhenAll(savedTasks.Append(discoveryTask).Append(lanTask));
            RefreshPeersView();
            if (deviceDetailsRefresh.IsCompleted) deviceDetailsRefresh = Dispatcher.InvokeAsync(
                () => RefreshDeviceDetailsAsync(includeGatewayScan), DispatcherPriority.Background).Task.Unwrap();
            SetStatus("局域网发现已完成；资源目录、路由器与服务器在后台更新。");
        }
        catch (OperationCanceledException) when (exiting) { }
        finally { deviceRefreshGate.Release(); }
    }

    private Task deviceDetailsRefresh = Task.CompletedTask;
    private async Task RefreshDeviceDetailsAsync(bool includeGatewayScan)
    {
        try {
            await RefreshAllAsync(PeerEndpointKind.Direct);

            await RefreshAllAsync(PeerEndpointKind.Gateway);
            if (includeGatewayScan)
            {
                using var scanConcurrency = new SemaphoreSlim(2);
                var gatewayTasks = store.GetGateways().Select(async gateway =>
                {
                    if (gatewayFailures.TryGetValue(gateway.Id, out var failure) && failure.RetryAfter > DateTimeOffset.UtcNow)
                        return;
                    await scanConcurrency.WaitAsync(updateCancellation.Token);
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(12));
                        var progress = new Progress<PeerInfo>(peer =>
                        {
                            peerStatus[peer.DeviceId] = "在线";
                            QueuePeerRefresh();
                        });
                        await gatewayDiscovery.RefreshAsync(gateway, cancellationToken: deadline.Token, foundProgress: progress);
                        gatewayFailures.Remove(gateway.Id);
                    }
                    catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        var count = failure.Failures + 1;
                        gatewayFailures[gateway.Id] = (count, count >= 2 ? DateTimeOffset.UtcNow.AddSeconds(45) : DateTimeOffset.MinValue);
                        AppLog.Write($"路由器入口 {gateway.Name} 扫描未完成", ex);
                    }
                    finally { scanConcurrency.Release(); }
                }).ToArray();
                await Task.WhenAll(gatewayTasks);
                await RefreshAllAsync(PeerEndpointKind.Gateway);
            }

            foreach (var server in Servers) StartServer(server);
        } catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex) { AppLog.Write("后台设备资料更新失败", ex); }
    }

    private async void AddGateway_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = GatewayNameBox.Text.Trim();
            var ip = GatewayIpBox.Text.Trim();
            var existing = store.GetGateways().FirstOrDefault(item => item.WanIp == ip);
            var gateway = store.SaveGateway(name, ip, existing?.Id);
            LoadGatewayEditor(gateway);
            RefreshGatewaysView(gateway.Id);
            await RefreshGatewayAsync(gateway);
        }
        catch (Exception ex) { ShowError("添加路由器入口失败", ex); }
    }

    private async void SaveGatewayAddress_Click(object sender, RoutedEventArgs e)
    {
        if (GatewayList.SelectedItem is not GatewayRow row)
        {
            SetStatus("请先选择一个路由器入口。");
            return;
        }
        try
        {
            var gateway = store.SaveGateway(GatewayNameBox.Text, GatewayIpBox.Text, row.Gateway.Id);
            LoadGatewayEditor(gateway);
            RefreshGatewaysView(gateway.Id);
            await RefreshGatewayAsync(gateway);
        }
        catch (Exception ex) { ShowError("修改路由器入口失败", ex); }
    }

    private async void RefreshGateway_Click(object sender, RoutedEventArgs e)
    {
        if (gatewayRefreshCancellation is not null)
        {
            gatewayRefreshCancellation.Cancel();
            return;
        }
        if (GatewayList.SelectedItem is not GatewayRow row)
        {
            SetStatus("请先选择一个路由器入口。");
            return;
        }
        await RefreshGatewayAsync(row.Gateway);
    }

    private async Task RefreshGatewayAsync(GatewayInfo gateway, bool fromAgent = false)
    {
        gatewayRefreshCancellation?.Cancel();
        gatewayRefreshCancellation?.Dispose();
        var refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
        gatewayRefreshCancellation = refreshCancellation;
        gatewayRefreshId = gateway.Id;
        GatewayRefreshButton.Content = "取消扫描";
        GatewayRefreshButton.IsEnabled = true;
        GatewayAddButton.IsEnabled = false;
        GatewaySaveButton.IsEnabled = false;
        GatewayRemoveButton.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(message =>
            {
                SetStatus(message + "…");
                GatewayProgressText.Text = message;
            });
            var result = await gatewayDiscovery.RefreshAsync(gateway, progress, refreshCancellation.Token);
            SetStatus(result.Status);
            GatewayProgressText.Text = result.Status;
            RefreshGatewaysView(gateway.Id);
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            SetStatus("路由器入口扫描已取消。");
            GatewayProgressText.Text = "扫描已取消";
        }
        catch (Exception ex)
        {
            if (!fromAgent) ShowError("刷新路由器入口失败", ex);
            else { GatewayProgressText.Text = "入口刷新失败。" + ex.Message; SetStatus(GatewayProgressText.Text); }
        }
        finally
        {
            refreshCancellation.Dispose();
            if (ReferenceEquals(gatewayRefreshCancellation, refreshCancellation))
            {
                gatewayRefreshCancellation = null;
                gatewayRefreshId = null;
                GatewayRefreshButton.Content = "刷新";
                GatewayAddButton.IsEnabled = true;
                GatewaySaveButton.IsEnabled = true;
                GatewayRemoveButton.IsEnabled = true;
            }
        }
    }

    private void GatewayList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingGatewaySelection) return;
        var target = (GatewayList.SelectedItem as GatewayRow)?.Gateway;
        if (HasUnsavedGateway)
        {
            refreshingGatewaySelection = true;
            try { GatewayList.SelectedItem = Gateways.FirstOrDefault(item => item.Gateway.Id == savedGatewayId); }
            finally { refreshingGatewaySelection = false; }
            var choice = ConfirmSettingsLeave("路由器入口有未保存的修改。");
            if (choice == SettingsLeaveChoice.KeepEditing) return;
            if (choice == SettingsLeaveChoice.Save && !SaveGatewayDraft()) return;
        }
        LoadGatewayEditor(target);
        RefreshGatewaysView(target?.Id);
    }

    private void RemoveGateway_Click(object sender, RoutedEventArgs e)
    {
        if (GatewayList.SelectedItem is not GatewayRow row) return;
        RemoveGatewayEntry(row.Gateway.Id);
    }

    private void RemoveGatewayEntry(string gatewayId)
    {
        var affected = store.GetPeerEndpoints(gatewayId: gatewayId)
            .Select(item => item.DeviceId).Distinct(StringComparer.Ordinal).ToArray();
        store.RemoveGateway(gatewayId);
        if (savedGatewayId == gatewayId) LoadGatewayEditor(null);
        foreach (var deviceId in affected)
        {
            peerStatus[deviceId] = "离线";
            peerCatalogs.Remove(deviceId);
        }
        RefreshGatewaysView();
        RefreshPeersView();
        SetStatus("已移除本机保存的路由器入口和端点缓存。");
    }

    private async Task RefreshRouterInfoAsync()
    {
        if (routerInfoRefreshing || exiting) return;
        routerInfoRefreshing = true;
        nextRouterInfoRefresh = DateTimeOffset.UtcNow.AddMinutes(1);
        try
        {
            var router = await mappingManager.GetCurrentRouterAsync(updateCancellation.Token);
            if (router is null)
            {
                currentRouterWanIp = null;
                RouterAdapterText.Text = "无法确定";
                RouterLanText.Text = "未发现支持 UPnP IGD 的路由器";
                RouterWanText.Text = "无法读取，请在路由器信息页查看 WAN IP";
                RouterUpnpText.Text = "未检测到";
                RouterMappingText.Text = "尚未分配";
                CopyRouterWanButton.IsEnabled = false;
                RemoveRouterMappingButton.IsEnabled = false;
                return;
            }

            currentRouterWanIp = string.IsNullOrWhiteSpace(router.WanIp) ? null : router.WanIp;
            RouterAdapterText.Text = router.AdapterName;
            RouterLanText.Text = $"{router.RouterLanIp}（本机 {router.LanIp}）";
            RouterWanText.Text = currentRouterWanIp ?? "无法读取，请在路由器信息页查看 WAN IP";
            RouterUpnpText.Text = router.UpnpAvailable ? "已开启" : "不可用";
            var mapping = store.GetLocalPortMappings().FirstOrDefault(item => item.RouterUdn == router.RouterUdn);
            RouterMappingText.Text = mapping is null
                ? "尚未分配（只有外部设备请求扩展发现后才会申请）"
                : $"{mapping.ExternalPort} → {mapping.LanIp}:{mapping.InternalPort} · 长期保留";
            CopyRouterWanButton.IsEnabled = currentRouterWanIp is not null;
            RemoveRouterMappingButton.IsEnabled = mapping is not null;
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex)
        {
            AppLog.Write("读取当前路由器信息失败", ex);
            RouterWanText.Text = "无法读取，请在路由器信息页查看 WAN IP";
            RouterUpnpText.Text = "读取失败";
        }
        finally { routerInfoRefreshing = false; }
    }

    private void CopyRouterWan_Click(object sender, RoutedEventArgs e)
    {
        if (currentRouterWanIp is null) return;
        try
        {
            System.Windows.Clipboard.SetText(currentRouterWanIp);
            SetStatus($"已复制路由器外部入口 {currentRouterWanIp}，可提供给路由器外的设备。");
        }
        catch (Exception ex) { ShowError("复制外部入口失败", ex); }
    }

    private async void RemoveRouterMapping_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var removed = await mappingManager.RemoveCurrentMappingAsync(updateCancellation.Token);
            SetStatus(removed ? "已删除本机外部映射。" : "当前路由器没有本机映射。");
            await RefreshRouterInfoAsync();
        }
        catch (Exception ex) { ShowError("删除外部映射失败", ex); }
    }

    private void RemovePeer_Click(object sender, RoutedEventArgs e)
    {
        if (PeersGrid.SelectedItem is not PeerRow row) return;
        var choice = System.Windows.MessageBox.Show($"移除 {row.Nickname}？\n\n是：保留聊天记录（取消未送达消息）\n否：一并删除聊天记录\n取消：不移除设备\n\n收藏和本机备注都会删除，并从 {store.CountAllowedGroups(row.Peer.DeviceId)} 个分组的白名单中移除。",
            "移除设备", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return;
        RemoveRegisteredPeer(row.Peer.DeviceId, choice == MessageBoxResult.No);
        SetStatus("设备已移除，本机备注一并删除。");
    }

    private void RemoveRegisteredPeer(string peerId, bool deleteChatHistory)
    {
        aiRequests.RevokeDevice(peerId);
        store.RemovePeer(peerId, deleteChatHistory);
        peerStatus.Remove(peerId);
        peerCatalogs.Remove(peerId);
        peerResourceGroups.Remove(peerId);
        foreach (var active in openReminders.Values.Where(v => v.Delivery.Sender.DeviceId == peerId).ToArray())
            active.Window.Close();
        if (deleteChatHistory) ClearChatImageCache(peerId);
        RefreshPeersView(); RefreshFavoritesView(); RefreshChatConversations(); RefreshChatTimeline();
    }

    private void EditPeerNote_Click(object sender, RoutedEventArgs e)
    {
        if (PeersGrid.SelectedItem is not PeerRow row) { SetStatus("请先选中设备。"); return; }
        var dialog = new DeviceNoteDialog(row.Nickname, row.Note) { Owner = this, Icon = Icon };
        if (dialog.ShowDialog() != true) return;
        try
        {
            store.SavePeerNote(row.Peer.DeviceId, dialog.Note);
            RefreshPeersView();
            SetStatus(dialog.Note.Trim().Length == 0 ? "已清空本机备注。" : "备注已保存，仅本机可见。");
        }
        catch (Exception ex) { ShowError("保存备注失败", ex); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAllAsync();
    private void RefreshLocal_Click(object sender, RoutedEventArgs e) => RefreshLocalView();

    private async void ReplaceResource_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLocalResource is not LocalResourceRow row || publishing) return;
        string path;
        if (row.Resource.Kind == ResourceKind.File)
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择新的文件引用", CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            path = picker.FileName;
        }
        else
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择新的文件夹引用" };
            if (picker.ShowDialog(this) != true) return;
            path = picker.FolderName;
        }
        var cleanup = row.Resource.Mode == PublishMode.Copy ? "\n切换成功后清理软件管理的旧副本。" : "\n保留原位置的文件。";
        if (System.Windows.MessageBox.Show($"将“{row.Name}”引用更换为：\n{path}\n\n保留发布名称、备注和权限；已有收藏继续指向此发布。{cleanup}",
            "更换引用", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        publishing = true;
        UpdateActions();
        try
        {
            var result = await Task.Run(() => store.ReplaceResourceReference(row.Resource.Id, path));
            RefreshLocalView();
            SetStatus(result.CleanupWarning ?? "引用已更换，对方刷新后可下载新内容。");
        }
        catch (Exception ex) { ShowError("更换引用失败", ex); }
        finally { publishing = false; UpdateActions(); }
    }

    private async void RemoveResource_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLocalResource is not LocalResourceRow row) return;
        var message = row.Resource.Mode == PublishMode.Copy ? "撤销后，软件管理的副本也会删除。" : "撤销后，原位置的文件不会删除。";
        if (System.Windows.MessageBox.Show($"撤销“{row.Name}”？\n{message}", "确认撤销", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await Task.Run(() => store.RemoveResource(row.Resource.Id)); RefreshLocalView(); SetStatus("资源已撤销。"); }
        catch (Exception ex) { ShowError("撤销失败", ex); }
    }

    private void SaveLocalNote_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLocalResource is not LocalResourceRow row) { SetStatus("请先选中已发布的资源。"); return; }
        try
        {
            var text = LocalNoteBox.Text;
            store.SetResourceNote(row.Resource.Id, text);
            RefreshLocalView();
            LocalNoteBox.Text = "";
            SetStatus(string.IsNullOrWhiteSpace(text) ? "已清空资源备注。" : "资源备注已保存，对方刷新目录后可见。");
        }
        catch (Exception ex) { ShowError("保存资源备注失败", ex); }
    }

    private void ClearLocalNote_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedLocalResource is not LocalResourceRow row) { SetStatus("请先选中已发布的资源。"); return; }
        try
        {
            store.SetResourceNote(row.Resource.Id, "");
            LocalNoteBox.Text = "";
            RefreshLocalView();
            SetStatus("已清空资源备注。");
        }
        catch (Exception ex) { ShowError("清空资源备注失败", ex); }
    }

    private void SendReminderRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not LocalResourceRow row) return;
        if (row.Status != "可用") { SetStatus("资源原文件当前不可用，无法发送提醒。"); return; }
        var notes = store.GetPeerNotes();
        var targets = store.GetPeers().Select(peer => new ReminderTarget(peer,
                peerStatus.GetValueOrDefault(peer.DeviceId, "未检查"),
                store.GetPeerCapabilities(peer.DeviceId).Contains(NodeDefaults.ReminderCapability, StringComparer.Ordinal),
                store.GetPeerCapabilities(peer.DeviceId).Contains(NodeDefaults.ChatCapability, StringComparer.Ordinal),
                notes.GetValueOrDefault(peer.DeviceId, "")))
            .ToArray();
        if (targets.Length == 0) { SetStatus("本机还没有设备记录，请先在设备页连接设备。"); return; }
        var dialog = new SendReminderDialog($"{row.Name}（{row.Kind} · {row.Size}）", targets) { Owner = this, Icon = Icon };
        if (dialog.ShowDialog() != true || dialog.SelectedPeers.Count == 0) return;
        SendReminderAsync(row.Resource, dialog.SelectedPeers);
    }

    private async void SendReminderAsync(LocalResource resource, IReadOnlyList<PeerInfo> targets)
    {
        var settings = store.GetSettings();
        var sent = 0;
        var failures = new List<string>();
        foreach (var peer in targets)
        {
            try
            {
                if (store.GetPeerCapabilities(peer.DeviceId).Contains(NodeDefaults.ChatCapability, StringComparer.Ordinal))
                {
                    chat.QueueResource(peer.DeviceId, resource.Id);
                    sent++;
                    continue;
                }
                var request = new ResourceReminderRequest(NodeDefaults.ReminderCapability, Guid.NewGuid().ToString("N"),
                    settings.Profile.DeviceId, resource.Id, resource.Name, resource.Kind, resource.Note, DateTimeOffset.UtcNow);
                var receipt = await client.SendReminderAsync(peer, request);
                if (receipt.Accepted) sent++;
                else failures.Add($"{peer.Nickname}：{receipt.Reason}");
            }
            catch (Exception ex) { failures.Add($"{peer.Nickname}：{ex.Message}"); }
        }
        if (sent > 0) { RefreshChatConversations(); await PumpChatSafeAsync(); }
        if (failures.Count == 0) SetStatus($"已处理 {sent} 台设备；聊天卡片会在对方上线后自动补发。");
        else System.Windows.MessageBox.Show(
            $"已送达 {sent} 台设备，{failures.Count} 台失败：\n\n{string.Join("\n", failures)}",
            "发送提醒结果", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ShowReminder(ReminderDelivery delivery)
    {
        if (exiting) return;
        var key = (delivery.Sender.DeviceId, delivery.Resource.Id);
        if (openReminders.ContainsKey(key)) return;
        var window = new ReminderWindow(delivery.Sender, delivery.Resource, delivery.SentUtc);
        openReminders.Add(key, (delivery, window));
        reminderWindows.Add(window);
        window.Loaded += (_, _) => PositionReminderWindows();
        window.Closed += (_, _) =>
        {
            openReminders.Remove(key);
            reminderWindows.Remove(window);
            PositionReminderWindows();
        };
        window.DownloadRequested += (_, _) => { window.Close(); BeginDownload(delivery.Sender, delivery.Resource); };
        window.MuteRequested += (_, _) =>
        {
            reminders.Mute(delivery.Sender.DeviceId, TimeSpan.FromHours(1));
            SetStatus($"已静音 {delivery.Sender.Nickname} 的提醒 1 小时。");
        };
        if (chatDesktopIntegration) window.Show();
    }

    private void PositionReminderWindows()
    {
        const double edgeMargin = 16;
        const double gap = 10;
        var workArea = SystemParameters.WorkArea;
        var bottom = workArea.Bottom - edgeMargin;
        foreach (var window in reminderWindows.Cast<Window>().Concat(chatToastWindows).Where(item => item.IsLoaded).Reverse())
        {
            window.Left = workArea.Right - window.ActualWidth - edgeMargin;
            window.Top = Math.Max(workArea.Top + edgeMargin, bottom - window.ActualHeight);
            bottom = window.Top - gap;
        }
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (PeersGrid.SelectedItem is not PeerRow peer || SelectedRemoteResource is not ResourceRow row) return;
        store.SaveFavorite(new Favorite(peer.Peer.DeviceId, row.Resource.Id, row.Resource.Name, row.Resource.Kind));
        RefreshFavoritesView();
        PulseFavorite();
        SetStatus("已收藏资源入口。发布者离线时入口仍会保留。");
    }

    private void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (FavoritesGrid.SelectedItem is not FavoriteRow row) return;
        if (row.Favorite.ServerId is not null) store.RemoveServerFavorite(row.Favorite);
        else store.RemoveFavorite(row.Favorite.PeerId, row.Favorite.ResourceId);
        RefreshFavoritesView();
    }

    private void DownloadRemote_Click(object sender, RoutedEventArgs e)
    {
        if (PeersGrid.SelectedItem is not PeerRow peer || SelectedRemoteResource is not ResourceRow row) return;
        if (peer.Status != "在线" || !row.Resource.Available) { SetStatus("资源当前不可下载。"); return; }
        BeginDownload(peer.Peer, row.Resource, IsSaveAs(sender));
    }

    private void DownloadFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (FavoritesGrid.SelectedItem is not FavoriteRow row) return;
        if (row.Status != "可下载") { SetStatus("该收藏当前不可下载。"); return; }
        if (row.Favorite.ServerId is not null) { DownloadServerFavorite(row.Favorite, IsSaveAs(sender)); return; }
        var peer = store.GetPeer(row.Favorite.PeerId);
        var resource = peerCatalogs.GetValueOrDefault(row.Favorite.PeerId)?.FirstOrDefault(r => r.Id == row.Favorite.ResourceId);
        if (peer is not null && resource is not null) BeginDownload(peer, resource, IsSaveAs(sender));
    }

    private void BeginDownload(PeerInfo peer, RemoteResource resource, bool saveAs = false)
    {
        try
        {
            var job = ChooseDownloadJob(peer, resource, saveAs);
            if (job is null) return;
            QueueDownload(job.Id);
            SetStatus($"下载保存位置：{job.TargetPath}");
        }
        catch (Exception ex) { ShowError("创建下载失败", ex); }
    }

    private DownloadRow DownloadDisplay(DownloadJob job, string? existingSource = null)
    {
        var note = job.Library?.Note ?? peerCatalogs.GetValueOrDefault(job.PeerId)?.FirstOrDefault(r => r.Id == job.ResourceId)?.Note ?? "";
        return new DownloadRow(job, job.Library?.Name ?? job.ResourceName, existingSource ?? DownloadSourceName(job), job.Status,
            $"{SizeText(job.DownloadedBytes)} / {SizeText(job.TotalBytes)}", job.TargetPath, job.Error ?? "", note)
        {
            UpdateText = availableLibraryUpdates.TryGetValue(job.Id, out var update) ? $"查看更新 v{update.Latest.Number}" : ""
        };
    }

    private ActiveDownload? QueueDownload(string id, bool animate = true, CancellationToken token = default)
    {
        if (exiting || removingDownloads.Contains(id)) return null;
        if (activeDownloads.TryGetValue(id, out var existing)) return existing;
        if (store.GetDownload(id) is not { } job || job.Status == "已完成") return null;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(downloadCancellation.Token, token);
        job = job with { Status = activeDownloads.Count >= MaxParallelDownloads ? "排队中" : "等待下载", Error = null };
        store.SaveDownload(job);
        var active = new ActiveDownload(cancellation, ++nextDownloadOrder) { Progress = job };
        activeDownloads.Add(id, active);
        active.Task = StartDownloadAsync(id, active);
        StartWaitingDownloads();
        RefreshDownloadsView();
        try { ShowDownloadActivity(animate); }
        catch (Exception ex) { AppLog.Write("下载动效不可用", ex); }
        UpdateActions();
        return active;
    }

    private void StartWaitingDownloads()
    {
        if (exiting) return;
        var slots = MaxParallelDownloads - activeDownloads.Values.Count(a => a.Running);
        foreach (var next in activeDownloads.Values.Where(a => !a.Running && !a.Cancellation.IsCancellationRequested)
            .OrderBy(a => a.Order).Take(slots))
        {
            next.Running = true;
            next.Start.TrySetResult();
        }
    }

    private async Task StartDownloadAsync(string id, ActiveDownload transfer)
    {
        var cancellationToken = transfer.Cancellation.Token;
        try
        {
            await transfer.Start.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var starting = transfer.Progress! with { Status = "下载中" };
            store.SaveDownload(starting);
            UpdateDownloadProgressSafely(starting, cancellationToken);
            var progress = new Progress<DownloadJob>(job => UpdateDownloadProgressSafely(job, cancellationToken));
            await RunResourceDownloadAsync(id, progress, cancellationToken);
            if (!exiting && transfer.Progress?.Library is { Software: false } library) LibraryDownloadChanged(library);
            if (!exiting && !removingDownloads.Contains(id)) SetStatus("下载完成。本地文件在发布者离线时仍可使用。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (store.GetDownload(id) is { Status: not ("已完成" or "已暂停") } paused)
                store.SaveDownload(paused with { Status = "已暂停", Error = null });
            if (!exiting && !removingDownloads.Contains(id)) SetStatus("下载已暂停，可在下载页继续。");
        }
        catch (Exception ex)
        {
            AppLog.Write("资源下载失败", ex);
            if (store.GetDownload(id) is { } failed) store.SaveDownload(failed with { Status = "已中断", Error = ex.Message });
            if (!exiting) SetStatus($"下载中断：{ex.Message}。可在下载页继续。");
        }
        finally
        {
            if (activeDownloads.Remove(id, out var active)) active.Cancellation.Dispose();
            if (!exiting)
            {
                StartWaitingDownloads();
                try
                {
                    RefreshDownloadsView();
                    RefreshDownloadBadge(Downloads.FirstOrDefault(row => row.Job.Id == id)?.Status);
                }
                catch (Exception ex) { AppLog.Write("刷新下载列表失败", ex); }
            }
        }
    }

    private void UpdateDownloadProgressSafely(DownloadJob job, CancellationToken token)
    {
        // A queued report can arrive after cancellation, completion or a new resume.
        if (exiting || removingDownloads.Contains(job.Id) ||
            !activeDownloads.TryGetValue(job.Id, out var active) || active.Cancellation.Token != token) return;
        active.Progress = job;
        try
        {
            Software.Progress(job);
            RefreshDownloadBadge();
            var index = Downloads.ToList().FindIndex(row => row.Job.Id == job.Id);
            var row = DownloadDisplay(job, index >= 0 ? Downloads[index].PeerName : null);
            if (index >= 0)
            {
                var selected = DownloadsGrid.SelectedIndex == index;
                Downloads[index] = row;
                if (selected) DownloadsGrid.SelectedItem = row;
            }
            else Downloads.Insert(0, row);
            UpdateActions();
        }
        catch (Exception ex)
        {
            AppLog.Write("更新下载进度失败", ex);
            SetStatus("下载仍在后台进行，但进度显示暂时无法更新。");
        }
    }

    private void ResumeDownload_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is not DownloadRow row || row.Job.Status == "已完成") return;
        if (activeDownloads.TryGetValue(row.Job.Id, out var active)) active.Cancellation.Cancel();
        else if (!Software.Resume(row.Job.Id)) QueueDownload(row.Job.Id);
    }

    private async void RemoveDownload_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is not DownloadRow row || removingDownloads.Contains(row.Job.Id)) return;
        var active = activeDownloads.GetValueOrDefault(row.Job.Id);
        var completed = row.Job.Status == "已完成";
        var message = completed
            ? $"从下载列表移除“{row.Name}”？\n\n已经下载的文件会保留在原位置。"
            : active is not null
                ? $"暂停并移除“{row.Name}”？\n\n仅清理本任务可核实的临时文件，已保存文件和其他内容会保留。"
                : $"移除“{row.Name}”？\n\n仅清理本任务可核实的临时文件，已保存文件和其他内容会保留。";
        if (System.Windows.MessageBox.Show(message, "确认移除下载任务", MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        try { await RemoveDownloadTaskAsync(row.Job); }
        catch (Exception ex) { ShowError("移除下载任务失败", ex); }
    }

    private async Task RemoveDownloadTaskAsync(DownloadJob job)
    {
        if (!removingDownloads.Add(job.Id)) throw new InvalidOperationException("任务正在移除。");
        UpdateActions();
        try
        {
            if (activeDownloads.TryGetValue(job.Id, out var active))
            {
                active.Cancellation.Cancel();
                await active.Task;
            }
            var latest = store.GetDownload(job.Id) ?? job;
            await Task.Run(() => downloader.RemoveJob(job.Id, latest.Status != "已完成"));
            if (latest.Library is { Software: false }) LibraryDownloadChanged(latest.Library);
            SetStatus(latest.Status == "已完成" ? "下载记录已移除，本地文件已保留。" : "下载记录已移除，已保存文件和无法确认归属的内容已保留。");
        }
        finally
        {
            removingDownloads.Remove(job.Id);
            RefreshDownloadsView();
        }
    }

    private void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsGrid.SelectedItem is not DownloadRow row) return;
        var path = Directory.Exists(row.Job.TargetPath) ? row.Job.TargetPath : Path.GetDirectoryName(row.Job.TargetPath);
        if (path is null || !Directory.Exists(path)) { SetStatus("保存目录不存在。"); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    private void ChooseAvatar_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择头像", Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            pendingAvatar = ReadAvatarFile(dialog.FileName);
            AvatarPreview.Source = AvatarImage(pendingAvatar);
            UpdateSettingsSaveHint();
        }
        catch (Exception ex) { ShowError("读取头像失败", ex); }
    }

    private static byte[] ReadAvatarFile(string path)
    {
        using var stream = File.OpenRead(path);
        var source = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var scale = Math.Min(1.0, 128.0 / Math.Max(source.PixelWidth, source.PixelHeight));
        var resized = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(resized));
        using var output = new MemoryStream();
        encoder.Save(output);
        if (output.Length > 512 * 1024) throw new InvalidDataException("头像压缩后仍超过 512 KB，请换一张图片。");
        return output.ToArray();
    }

    private void ClearAvatar_Click(object sender, RoutedEventArgs e) { pendingAvatar = null; AvatarPreview.Source = null; UpdateSettingsSaveHint(); }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(true);

    private async void SidebarUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (stagedUpdate is not null)
        {
            if (System.Windows.MessageBox.Show(
                    $"新版 v{stagedUpdate.Version} 已下载并校验完成。\n\n现在退出共享、安装更新并重新启动吗？",
                    "资源管理器更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                restartAfterUpdate = true;
                await ExitAsync();
            }
            return;
        }
        await CheckForUpdatesAsync(true);
    }

    private async Task CheckForUpdatesAsync(bool manual, bool downloadUpdate = true, UpdateApproval? approval = null)
    {
        if (checkingUpdate)
        {
            if (manual) SetStatus("正在检查或下载更新，请稍候。");
            return;
        }
        checkingUpdate = true;
        CheckUpdateButton.IsEnabled = false;
        SetSidebarUpdateState(UpdateIndicatorState.Checking);
        if (!IsPackaged)
        {
            UpdateStatusText.Text = $"当前版本 v{AppVersion}。请使用打包后的 EXE 检查更新。";
            SetSidebarUpdateState(UpdateIndicatorState.Unpackaged);
            checkingUpdate = false;
            CheckUpdateButton.IsEnabled = true;
            return;
        }
        UpdateStatusText.Text = "正在检查 GitHub、局域网设备和已绑定服务器上的最新版本…";
        try
        {
            var localTask = FindLocalUpdatesAsync(updateCancellation.Token);
            var serverTask = FindServerUpdatesAsync(updateCancellation.Token);
            AppUpdate? github = null;
            Exception? githubError = null;
            try { github = await updateClient.GetLatestAsync(updateCancellation.Token); }
            catch (OperationCanceledException) when (exiting) { throw; }
            catch (Exception ex) { githubError = ex; }
            var candidates = (await localTask).Concat(await serverTask).OrderByDescending(c => c.Version).ToArray();
            var localUpdates = candidates.DistinctBy(c => (c.Version, Hash: c.Package.Sha256.ToUpperInvariant())).ToArray();
            var local = localUpdates.FirstOrDefault();
            if (github is null && local is null)
            {
                if (githubError is not null) throw new InvalidOperationException(
                    "GitHub 检查失败，设备和已绑定服务器也没有可用更新源。", githubError);
                UpdateStatusText.Text = "尚未发布可供更新的版本。";
                SetSidebarUpdateState(UpdateIndicatorState.Latest);
                if (manual) SetStatus("已完成检查的来源均未发布安装包。");
                return;
            }
            var current = UpdateClient.ParseVersion(AppVersion);
            if (githubError is not null && (local is null || local.Version <= current))
                throw new InvalidOperationException("GitHub 检查失败，已连接设备没有发布更高版本。", githubError);
            var latestVersion = github?.Version;
            if (local is not null && (latestVersion is null || local.Version > latestVersion))
                latestVersion = local.Version;
            if (latestVersion is null || latestVersion <= current)
            {
                UpdateStatusText.Text = $"当前已是最新版本 v{AppVersion}";
                SetSidebarUpdateState(UpdateIndicatorState.Latest);
                if (manual) SetStatus("当前已是最新版本。");
                return;
            }

            if (!downloadUpdate)
            {
                UpdateStatusText.Text = $"发现新版本 v{latestVersion}；点击左下角更新提示即可下载。";
                SetSidebarUpdateState(UpdateIndicatorState.Available, latestVersion);
                ShowUpdateAvailableNotification(latestVersion);
                return;
            }

            var localSource = localUpdates.FirstOrDefault(item => item.Version == latestVersion &&
                (github?.Version != latestVersion ||
                 string.Equals(item.Package.Sha256, github.Sha256, StringComparison.OrdinalIgnoreCase)));
            var githubSource = github?.Version == latestVersion ? github : null;
            if (approval != null)
            {
                (localSource, githubSource) = approval.Select(candidates, github, latestVersion);
                latestVersion = approval.Version;
            }
            var sourceName = localSource?.SourceName ?? "GitHub";
            if (approval == null && localSource is not null && githubSource is null)
            {
                var acceptUnconfirmedLocal = manual && System.Windows.MessageBox.Show(
                    $"{sourceName}发布了新版 v{latestVersion}，但 GitHub 当前无法确认这个版本的官方 SHA-256。\n\n仅当你信任该设备和它发布的程序时继续。是否下载？",
                    "确认本地更新源", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
                if (!acceptUnconfirmedLocal && github is not null && github.Version > current)
                {
                    latestVersion = github.Version;
                    githubSource = github;
                    localSource = localUpdates.FirstOrDefault(item => item.Version == github.Version &&
                        string.Equals(item.Package.Sha256, github.Sha256, StringComparison.OrdinalIgnoreCase));
                    sourceName = localSource?.SourceName ?? "GitHub";
                }
                else if (!acceptUnconfirmedLocal)
                {
                    UpdateStatusText.Text = manual
                        ? $"已取消从{sourceName}下载 v{latestVersion}。"
                        : $"{sourceName}发布了 v{latestVersion}；请手动检查并确认此来源。";
                    SetSidebarUpdateState(UpdateIndicatorState.Available, latestVersion);
                    return;
                }
            }
            UpdateStatusText.Text = $"发现 v{latestVersion}，正从{sourceName}下载并校验…";
            SetSidebarUpdateState(UpdateIndicatorState.Downloading, latestVersion);
            var progress = new Progress<long>(bytes => UpdateDownloadProgress(sourceName, latestVersion,
                bytes, localSource?.Package.Size ?? githubSource!.Size));
            string? package = null;
            string? packageHash = null;
            if (githubSource?.DeltaManifestUrl is not null && Environment.ProcessPath is { } currentExecutable)
            {
                var deltaProgress = new Progress<UpdateTransferProgress>(item =>
                    UpdateDownloadProgress("GitHub", latestVersion, item.Bytes, item.Total, item.Method));
                var attempt = await updateClient.TryDownloadDeltaAsync(githubSource, currentExecutable,
                    current, deltaProgress, updateCancellation.Token);
                if (attempt.Path is not null)
                {
                    package = attempt.Path;
                    packageHash = githubSource.Sha256;
                    sourceName = "GitHub 差分包";
                }
                else if (attempt.Reason is not null)
                {
                    AppLog.Write("差分更新不可用，改用完整包", new InvalidDataException(attempt.Reason));
                    UpdateStatusText.Text = $"差分更新不可用，正尝试完整包…";
                }
            }
            if (package is null && localSource is not null)
            {
                try
                {
                    package = await DownloadUpdateCandidateAsync(localSource, progress, updateCancellation.Token);
                    packageHash = localSource.Package.Sha256;
                }
                catch (Exception ex) when (githubSource is not null && ex is not OperationCanceledException)
                {
                    sourceName = "GitHub（本地源不可用，已回退）";
                    UpdateStatusText.Text = $"本地源下载失败，正从 GitHub 下载 v{latestVersion}…";
                    progress = new Progress<long>(bytes => UpdateDownloadProgress("GitHub", latestVersion,
                        bytes, githubSource.Size));
                    package = await updateClient.DownloadAsync(githubSource, progress, updateCancellation.Token);
                    packageHash = githubSource.Sha256;
                }
            }
            else if (package is null)
            {
                package = await updateClient.DownloadAsync(githubSource!, progress, updateCancellation.Token);
                packageHash = githubSource!.Sha256;
            }
            if (approval != null) ValidateServerUpdateFile(package, approval.Version);
            stagedUpdate = new StagedUpdate(package, packageHash!, latestVersion.ToString());
            UpdateStatusText.Text = $"v{latestVersion} 已从{sourceName}下载并校验，退出后安装。";
            SetSidebarUpdateState(UpdateIndicatorState.Ready, latestVersion);
            if (manual && System.Windows.MessageBox.Show(
                    $"新版 v{latestVersion} 已准备好（来源：{sourceName}）。\n\n现在退出共享、安装更新并重新启动吗？",
                    "资源管理器更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                restartAfterUpdate = true;
                await ExitAsync();
            }
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
            SetSidebarUpdateState(UpdateIndicatorState.Failed);
            if (manual) ShowError("检查更新失败", ex);
        }
        finally
        {
            if (updateServerFailures.Length > 0)
            {
                UpdateStatusText.Text += "\n部分服务器未完成检查：" + string.Join("；", updateServerFailures);
                if (stagedUpdate is null && SidebarUpdateTitleText.Text == "已是最新版本")
                {
                    UpdateStatusText.Text = $"已完成检查的来源未发现高于 v{AppVersion} 的版本。\n部分服务器未完成检查：" + string.Join("；", updateServerFailures);
                    SetSidebarUpdateState(UpdateIndicatorState.Failed); SidebarUpdateTitleText.Text = "部分来源未检查";
                }
            }
            checkingUpdate = false;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void UpdateDownloadProgress(string sourceName, Version version, long bytes, long size,
        string method = "完整更新")
    {
        var key = $"{sourceName}|{version}|{method}";
        if (updateProgressKey != key || bytes < updateProgressStartBytes)
        {
            updateProgressKey = key;
            updateProgressStarted = DateTimeOffset.UtcNow;
            updateProgressStartBytes = bytes;
        }
        var percent = Math.Clamp(bytes * 100d / size, 0, 100);
        var elapsed = Math.Max((DateTimeOffset.UtcNow - updateProgressStarted).TotalSeconds, 0.1);
        var bytesPerSecond = Math.Max(0, bytes - updateProgressStartBytes) / elapsed;
        var speed = bytesPerSecond < 1024 ? "计算中" : $"{bytesPerSecond / 1048576d:0.0} MB/s";
        var remaining = bytesPerSecond < 1024 ? "" :
            $" · 预计剩余 {Math.Ceiling((size - bytes) / bytesPerSecond):0} 秒";
        UpdateStatusText.Text = $"正从{sourceName}下载 v{version} {method} · {bytes / 1048576d:0.0}/{size / 1048576d:0.0} MB · {speed}{remaining}";
        SidebarUpdateTitleText.Text = $"正在下载 v{version}";
        SidebarUpdateDetailText.Text = $"{method} {percent:0}% · {speed}";
    }

    private void ShowUpdateAvailableNotification(Version version)
    {
        if (exiting) return;
        tray.BalloonTipTitle = "ResourceManager 有新版本";
        tray.BalloonTipText = $"v{version} 已发布。打开程序后点击左下角“可更新”即可下载。";
        tray.BalloonTipIcon = WinForms.ToolTipIcon.Info;
        tray.ShowBalloonTip(5000);
    }

    private void SetSidebarUpdateState(UpdateIndicatorState state, Version? version = null)
    {
        var current = $"当前版本 v{AppVersion}";
        (SidebarUpdateTitleText.Text, SidebarUpdateDetailText.Text, SidebarUpdateButton.IsEnabled,
            SidebarUpdateButton.Background, SidebarUpdateButton.BorderBrush,
            SidebarUpdateIconBadge.Background, SidebarUpdateIconText.Foreground) = state switch
        {
            UpdateIndicatorState.Checking => ("正在检查更新", current, false,
                BrushFromRgb(244, 248, 254), BrushFromRgb(221, 232, 246), BrushFromRgb(229, 238, 249), BrushFromRgb(78, 111, 156)),
            UpdateIndicatorState.Latest => ("已是最新版本", $"{current} · 点击复查", true,
                BrushFromRgb(244, 248, 254), BrushFromRgb(221, 232, 246), BrushFromRgb(229, 238, 249), BrushFromRgb(78, 111, 156)),
            UpdateIndicatorState.Available => ($"可更新到 v{version}", "点击下载并安装", true,
                BrushFromRgb(234, 244, 255), BrushFromRgb(145, 184, 252), BrushFromRgb(40, 103, 217), System.Windows.Media.Brushes.White),
            UpdateIndicatorState.Downloading => ($"正在下载 v{version}", "连接更新源…", false,
                BrushFromRgb(234, 244, 255), BrushFromRgb(145, 184, 252), BrushFromRgb(40, 103, 217), System.Windows.Media.Brushes.White),
            UpdateIndicatorState.Ready => ($"v{version} 已准备好", "点击安装并重新启动", true,
                BrushFromRgb(233, 248, 241), BrushFromRgb(150, 213, 188), BrushFromRgb(24, 118, 90), System.Windows.Media.Brushes.White),
            UpdateIndicatorState.Failed => ("更新检查失败", "点击重试", true,
                BrushFromRgb(255, 246, 232), BrushFromRgb(238, 205, 150), BrushFromRgb(155, 106, 18), System.Windows.Media.Brushes.White),
            _ => (current, "请使用打包后的 EXE", false,
                BrushFromRgb(244, 248, 254), BrushFromRgb(221, 232, 246), BrushFromRgb(229, 238, 249), BrushFromRgb(78, 111, 156))
        };
        SidebarUpdateChevron.Visibility = SidebarUpdateButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        SidebarUpdateButton.ToolTip = SidebarUpdateTitleText.Text + " · " + SidebarUpdateDetailText.Text;
    }

    private static SolidColorBrush BrushFromRgb(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private async Task<IReadOnlyList<LocalUpdateCandidate>> FindLocalUpdatesAsync(CancellationToken cancellationToken)
    {
        var tasks = store.GetPeers().Select(async peer =>
        {
            try
            {
                var package = await client.GetSharedUpdateAsync(peer, cancellationToken);
                if (package is null) return null;
                var version = UpdateClient.ParseVersion(package.Version);
                if (string.IsNullOrWhiteSpace(package.ResourceId) || package.ResourceId.Length > 100 ||
                    package.Size is <= 0 or > UpdateClient.MaxPackageBytes || package.Sha256.Length != 64 ||
                    package.Sha256.Any(character => !Uri.IsHexDigit(character))) return null;
                return new LocalUpdateCandidate(peer, package, version);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { return null; }
        }).ToArray();
        var results = await Task.WhenAll(tasks);
        return results.OfType<LocalUpdateCandidate>().OrderByDescending(item => item.Version).ToArray();
    }

    private void InitializeFeedback()
    {
        feedbackInitialized = false;
        FeedbackTargetBox.ItemsSource = FeedbackTargets;
        var secrets = feedbackSecrets.Load();
        feedbackGitHubSession = secrets.GitHub;
        feedbackGitHubLogin = secrets.GitHubLogin;
        feedbackServerBinding = lastFeedbackServer = secrets.Server;
        var draft = feedbackStore.GetDraft();
        if (DateTimeOffset.TryParse(feedbackStore.GetSetting("last_submit_utc"), out var previousSubmit))
            lastFeedbackSubmitUtc = previousSubmit;
        FeedbackCategoryBox.SelectedIndex = (int)draft.Category;
        FeedbackTitleBox.Text = draft.Title;
        FeedbackBodyBox.Text = draft.Body;
        FeedbackAttachments.Clear();
        foreach (var attachment in draft.Attachments.Where(item => File.Exists(item.StagedPath)))
            FeedbackAttachments.Add(new FeedbackAttachmentRow(attachment));
        FeedbackEnvironmentText.Text = EnvironmentSummary();
        RefreshFeedbackHistoryView();
        RefreshFeedbackTargets();
        UpdateFeedbackBindingStatus();
        feedbackInitialized = true;
        SaveFeedbackDraft();
    }

    private string EnvironmentSummary()
    {
        var username = store.GetSettings().Profile.Nickname;
        return $"提交时自动发送：用户名 {username} · ResourceManager {AppVersion} · {RuntimeInformation.OSDescription} · " +
               $"系统 {RuntimeInformation.OSArchitecture} / 进程 {RuntimeInformation.ProcessArchitecture}";
    }

    private void RefreshFeedbackTargets(bool preferServer = false)
    {
        var selected = (FeedbackTargetBox.SelectedItem as FeedbackTargetOption)?.Kind;
        FeedbackTargets.Clear();
        if (feedbackServerBinding is not null)
            FeedbackTargets.Add(new FeedbackTargetOption(FeedbackTargetKind.LanServer, $"局域网 · {feedbackServerBinding.Name}"));
        FeedbackTargets.Add(new FeedbackTargetOption(FeedbackTargetKind.Github, $"GitHub · {GitHubFeedbackClient.OfficialOwner}/{GitHubFeedbackClient.OfficialRepository}"));
        var wanted = preferServer && feedbackServerBinding is not null ? FeedbackTargetKind.LanServer : selected;
        if (wanted is null && Enum.TryParse<FeedbackTargetKind>(feedbackStore.GetSetting("active_target"), out var saved)) wanted = saved;
        FeedbackTargetBox.SelectedItem = FeedbackTargets.FirstOrDefault(item => item.Kind == wanted) ?? FeedbackTargets.FirstOrDefault();
        UpdateFeedbackTargetStatus();
    }

    private void UpdateFeedbackBindingStatus()
    {
        FeedbackGithubStatusText.Text = feedbackGitHubSession is null
            ? string.IsNullOrWhiteSpace(GitHubClientId) ? "此构建尚未配置 GitHub App Client ID" : "尚未登录"
            : $"已登录 {feedbackGitHubLogin ?? "GitHub 用户"}";
        FeedbackGithubLoginButton.IsEnabled = !githubLoginPending && feedbackGitHubSession is null && !string.IsNullOrWhiteSpace(GitHubClientId);
        FeedbackGithubLogoutButton.IsEnabled = feedbackGitHubSession is not null;
        UpdateFeedbackTargetStatus();
    }

    private void UpdateFeedbackTargetStatus()
    {
        if (FeedbackTargetBox.SelectedItem is not FeedbackTargetOption target)
        {
            FeedbackGithubAuthorizationPanel.Visibility = Visibility.Collapsed;
            FeedbackTargetStatusText.Text = "点击刷新查找局域网服务端。";
            FeedbackSubmitButton.IsEnabled = false;
            return;
        }
        FeedbackGithubAuthorizationPanel.Visibility = target.Kind == FeedbackTargetKind.Github
            ? Visibility.Visible : Visibility.Collapsed;
        var hasAttachments = FeedbackAttachments.Count > 0;
        if (target.Kind == FeedbackTargetKind.LanServer)
        {
            FeedbackTargetStatusText.Text = feedbackServerBinding is null
                ? "服务端当前不可用，请刷新后重试。"
                : $"反馈将发送到 {feedbackServerBinding.Name}；正文和附件通过可信局域网 HTTP 传输。";
            FeedbackSubmitButton.IsEnabled = feedbackServerBinding is not null && !feedbackBusy;
        }
        else
        {
            FeedbackTargetStatusText.Text = hasAttachments
                ? "GitHub API 不支持附件。请移除附件或改用局域网服务端。"
                : feedbackGitHubSession is null
                    ? "请先使用你自己的 GitHub 账号登录。客户端不包含共享写入密钥。"
                    : $"将以 {feedbackGitHubLogin} 的身份提交到 {GitHubFeedbackClient.OfficialOwner}/{GitHubFeedbackClient.OfficialRepository}。";
            FeedbackSubmitButton.IsEnabled = feedbackGitHubSession is not null && !hasAttachments && !feedbackBusy;
        }
    }

    private void FeedbackTargetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FeedbackTargetBox.SelectedItem is FeedbackTargetOption target)
            feedbackStore.SetSetting("active_target", target.Kind.ToString());
        UpdateFeedbackTargetStatus();
    }

    private async void FeedbackRefreshTargets_Click(object sender, RoutedEventArgs e) =>
        await RefreshFeedbackServerAsync();

    private void FeedbackDraftChanged(object sender, RoutedEventArgs e)
    {
        if (!feedbackInitialized) return;
        feedbackDraftTimer.Stop();
        feedbackDraftTimer.Start();
    }

    private void SaveFeedbackDraft()
    {
        if (!feedbackInitialized) return;
        var category = FeedbackCategoryBox.SelectedItem is ComboBoxItem item && Enum.TryParse<FeedbackCategory>(item.Tag?.ToString(), out var value)
            ? value : FeedbackCategory.Problem;
        feedbackStore.SaveDraft(new FeedbackDraft(category, FeedbackTitleBox.Text, FeedbackBodyBox.Text,
            FeedbackAttachments.Select(row => row.Attachment).ToArray(), DateTimeOffset.UtcNow));
    }

    private string FeedbackClientId()
    {
        var saved = feedbackStore.GetSetting("feedback_client_id");
        if (Guid.TryParse(saved, out var existing)) return existing.ToString("N");
        var created = Guid.NewGuid().ToString("N");
        feedbackStore.SetSetting("feedback_client_id", created);
        return created;
    }

    private async Task RefreshFeedbackServerAsync()
    {
        if (feedbackRefreshBusy) return;
        feedbackRefreshBusy = true;
        FeedbackRefreshTargetsButton.IsEnabled = false;
        FeedbackTargetStatusText.Text = "正在查找局域网服务端…";
        try
        {
            var found = await FindFeedbackServerAsync();
            if (found is null)
            {
                feedbackServerBinding = null;
                RefreshFeedbackTargets();
                FeedbackTargetStatusText.Text = "未找到可用的反馈服务端，请检查服务器连接后刷新。";
                return;
            }
            feedbackServerBinding = lastFeedbackServer = new FeedbackServerBinding(found.Value.Capabilities.ServerId,
                found.Value.Capabilities.Name, found.Value.BaseUrl, FeedbackClientId());
            SaveFeedbackSecrets();
            RefreshFeedbackTargets(preferServer: true);
            FeedbackTargetStatusText.Text = $"已发现 {found.Value.Capabilities.Name} · 服务端 v{found.Value.Capabilities.ServerVersion}";
        }
        catch (OperationCanceledException) when (feedbackCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            feedbackServerBinding = null;
            RefreshFeedbackTargets();
            FeedbackTargetStatusText.Text = $"刷新服务端失败：{ex.Message}";
        }
        finally
        {
            feedbackRefreshBusy = false;
            FeedbackRefreshTargetsButton.IsEnabled = true;
        }
    }

    private async Task<(FeedbackServerCapabilities Capabilities, string BaseUrl)?> FindFeedbackServerAsync()
    {
        var token = feedbackCancellation.Token;
        var checkedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        async Task<(FeedbackServerCapabilities Capabilities, string BaseUrl)?> Probe(string address, string? expected)
        {
            token.ThrowIfCancellationRequested();
            var candidate = address.TrimEnd('/') + "/";
            if (!checkedEndpoints.Add(candidate)) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var capabilities = await feedbackServerClient.GetCapabilitiesAsync(candidate, timeout.Token);
                if (capabilities.Protocol == FeedbackRules.Protocol && !string.IsNullOrWhiteSpace(capabilities.ServerId)
                    && (expected == null || capabilities.ServerId == expected)) return (capabilities, candidate);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException or ArgumentException or UriFormatException) { }
            return null;
        }

        var previous = feedbackServerBinding ?? lastFeedbackServer;
        var online = Servers.Where(row => !row.Discovered && row.Verified && row.Session != null
                && Uri.TryCreate(row.Address, UriKind.Absolute, out var uri) && WorkspaceProtocol.CanUseHttp(uri))
            .Select(row => row.Binding).OrderByDescending(b => b.ServerId == previous?.ServerId).ToArray();
        if (previous != null && !online.Any(b => b.ServerId == previous.ServerId)
            && await Probe(previous.BaseUrl, previous.ServerId) is { } saved) return saved;
        foreach (var binding in online)
            if (await Probe(binding.Address, binding.ServerId) is { } connected) return connected;
        if (await Probe($"http://127.0.0.1:{FeedbackRules.DefaultApiPort}/", null) is { } local) return local;
        var discovered = await FeedbackServerDiscovery.DiscoverAsync(duration: TimeSpan.FromSeconds(1.4),
            cancellationToken: token, allInterfaces: true);
        foreach (var server in discovered.OrderByDescending(s => s.ServerId == previous?.ServerId))
            if (await Probe(server.BaseUrl, server.ServerId) is { } found) return found;
        return null;
    }

    private Task RefreshFeedbackTargetHealthAsync() => RefreshFeedbackServerAsync();

    private bool githubLoginPending;
    private async void FeedbackGithubLogin_Click(object sender, RoutedEventArgs e)
    {
        if (githubLoginPending) return;
        try { await StartFeedbackLoginAsync(fromAgent: false); }
        catch (Exception ex) { ShowError("GitHub 登录失败", ex); }
    }

    private async Task<GitHubDeviceCode> StartFeedbackLoginAsync(bool fromAgent)
    {
        if (githubLoginPending || feedbackGitHubSession != null) throw new InvalidOperationException("正在登录或已经登录。");
        if (string.IsNullOrWhiteSpace(GitHubClientId)) throw new InvalidOperationException("此构建尚未配置 GitHub App Client ID。");
        githubLoginPending = true;
        FeedbackGithubLoginButton.IsEnabled = false;
        try
        {
            var flow = await githubFeedbackClient.StartDeviceFlowAsync(GitHubClientId, feedbackCancellation.Token);
            FeedbackGithubCodeText.Text = $"请在 GitHub 输入代码 {flow.UserCode}" + (fromAgent ? "" : "（已复制）");
            if (!fromAgent)
            {
                System.Windows.Clipboard.SetText(flow.UserCode);
                Process.Start(new ProcessStartInfo(flow.VerificationUri) { UseShellExecute = true });
            }
            _ = CompleteFeedbackLoginAsync(flow, fromAgent);
            return flow;
        }
        catch
        {
            githubLoginPending = false;
            UpdateFeedbackBindingStatus();
            throw;
        }
    }

    private async Task CompleteFeedbackLoginAsync(GitHubDeviceCode flow, bool fromAgent)
    {
        try
        {
            var expires = DateTimeOffset.UtcNow.AddSeconds(flow.ExpiresIn);
            var interval = TimeSpan.FromSeconds(flow.Interval);
            while (DateTimeOffset.UtcNow < expires)
            {
                await Task.Delay(interval, feedbackCancellation.Token);
                try
                {
                    var session = await githubFeedbackClient.PollDeviceFlowAsync(GitHubClientId, flow.DeviceCode, feedbackCancellation.Token);
                    if (session is null) continue;
                    var user = await githubFeedbackClient.GetUserAsync(session.AccessToken, feedbackCancellation.Token);
                    var repository = await githubFeedbackClient.GetRepositoryAsync(session.AccessToken,
                        GitHubFeedbackClient.OfficialOwner, GitHubFeedbackClient.OfficialRepository, feedbackCancellation.Token);
                    if (!repository.HasIssues) throw new InvalidOperationException("官方仓库没有启用 Issues。");
                    feedbackGitHubSession = session;
                    feedbackGitHubLogin = user.Login;
                    SaveFeedbackSecrets();
                    FeedbackGithubCodeText.Text = "GitHub 登录成功。";
                    UpdateFeedbackBindingStatus();
                    RefreshFeedbackTargets();
                    return;
                }
                catch (GitHubAuthorizationSlowDownException) { interval += TimeSpan.FromSeconds(5); }
            }
            throw new TimeoutException("GitHub 登录已超时，请重试。");
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception ex)
        {
            FeedbackGithubCodeText.Text = "登录没有完成，请重试。";
            if (!fromAgent) ShowError("GitHub 登录失败", ex);
        }
        finally { githubLoginPending = false; UpdateFeedbackBindingStatus(); }
    }

    private void FeedbackGithubLogout_Click(object sender, RoutedEventArgs e) => LogoutFeedbackAccount();

    private void LogoutFeedbackAccount()
    {
        feedbackGitHubSession = null;
        feedbackGitHubLogin = null;
        SaveFeedbackSecrets();
        FeedbackGithubCodeText.Text = "";
        UpdateFeedbackBindingStatus();
    }

    private async Task<GitHubSession> GetValidGithubSessionAsync()
    {
        var session = feedbackGitHubSession ?? throw new InvalidOperationException("请先登录 GitHub。");
        if (session.ExpiresUtc is null || session.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2)) return session;
        if (string.IsNullOrEmpty(session.RefreshToken)) throw new InvalidOperationException("GitHub 登录已过期，请重新登录。");
        session = await githubFeedbackClient.RefreshAsync(GitHubClientId, session.RefreshToken, feedbackCancellation.Token);
        feedbackGitHubSession = session;
        SaveFeedbackSecrets();
        return session;
    }

    private void SaveFeedbackSecrets() => feedbackSecrets.Save(feedbackGitHubSession, feedbackGitHubLogin, feedbackServerBinding ?? lastFeedbackServer);

    private void FeedbackAddAttachments_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Title = "选择反馈附件",
            Filter = "支持的附件|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.txt;*.md;*.log;*.json;*.jsonc;*.csv;*.tsv;*.pdf;*.docx;*.xlsx;*.pptx;*.zip;*.gz;*.tgz"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var additions = dialog.FileNames.Select(path => new FileInfo(path)).ToArray();
            FeedbackRules.ValidateAttachments(FeedbackAttachments.Select(row => (row.FileName, row.Attachment.Size))
                .Concat(additions.Select(file => (file.Name, file.Length))));
            StorageLocation.EnsureSpace(feedbackStore.DraftDirectory, additions.Sum(file => file.Length));
            foreach (var file in additions)
            {
                var staged = Path.Combine(feedbackStore.DraftDirectory, Guid.NewGuid().ToString("N") + file.Extension.ToLowerInvariant());
                File.Copy(file.FullName, staged);
                FeedbackAttachments.Add(new FeedbackAttachmentRow(new FeedbackAttachmentDraft(file.Name, staged, file.Length)));
            }
            SaveFeedbackDraft();
            UpdateFeedbackTargetStatus();
        }
        catch (Exception ex) { ShowError("添加附件失败", ex); }
    }

    private void FeedbackRemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (FeedbackAttachmentList.SelectedItem is not FeedbackAttachmentRow row) return;
        FeedbackAttachments.Remove(row);
        try { File.Delete(row.Attachment.StagedPath); } catch { }
        SaveFeedbackDraft();
        UpdateFeedbackTargetStatus();
    }

    private async void FeedbackSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (feedbackBusy || FeedbackTargetBox.SelectedItem is not FeedbackTargetOption target) return;
        try { await SubmitFeedbackDraftAsync(target, fromAgent: false); }
        catch (Exception ex) { ShowError("无法提交反馈", ex); }
    }

    private async Task<FeedbackHistoryItem> SubmitFeedbackDraftAsync(FeedbackTargetOption target, bool fromAgent)
    {
        var draft = CurrentFeedbackDraft();
        var version = FeedbackDraftVersion(draft);
        var category = draft.Category;
        var now = DateTimeOffset.UtcNow;
        var submission = new FeedbackSubmission(Guid.NewGuid().ToString(), category, draft.Title,
            draft.Body, store.GetSettings().Profile.Nickname, AppVersion, RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(), RuntimeInformation.ProcessArchitecture.ToString(), now);
        FeedbackRules.ValidateSubmission(submission);
        FeedbackRules.ValidateAttachments(draft.Attachments.Select(a => (a.FileName, a.Size)));
        if (target.Kind == FeedbackTargetKind.Github && draft.Attachments.Count > 0)
            throw new InvalidOperationException("GitHub 目标不支持附件，请先移除附件或改用局域网服务端。");
        if (now - lastFeedbackSubmitUtc < TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("两次反馈提交至少间隔一分钟。");
        SaveFeedbackDraft();
        var targetName = target.Kind == FeedbackTargetKind.Github
            ? $"GitHub · {GitHubFeedbackClient.OfficialOwner}/{GitHubFeedbackClient.OfficialRepository}"
            : feedbackServerBinding?.Name ?? "局域网服务端";
        var history = new FeedbackHistoryItem(submission.ClientSubmissionId, target.Kind, targetName, category,
            submission.Title.Trim(), submission.Body.Trim(), string.Join("；", draft.Attachments.Select(a => a.FileName)),
            null, null, "Submitting", now, now, null);
        feedbackStore.SaveHistory(history);
        RefreshFeedbackHistoryView();
        feedbackBusy = true;
        FeedbackSubmitButton.IsEnabled = false;
        FeedbackSubmitStatusText.Text = "正在提交…";
        try
        {
            if (target.Kind == FeedbackTargetKind.LanServer)
            {
                var binding = feedbackServerBinding ?? throw new InvalidOperationException("请先绑定局域网服务端。");
                var receipt = await feedbackServerClient.SubmitAsync(binding, submission,
                    draft.Attachments, feedbackCancellation.Token);
                history = history with { RemoteIssueId = receipt.IssueId, Status = receipt.Status.ToString(), UpdatedUtc = receipt.UpdatedUtc };
            }
            else
            {
                var session = await GetValidGithubSessionAsync();
                var issue = await githubFeedbackClient.CreateIssueAsync(session.AccessToken, GitHubFeedbackClient.OfficialOwner,
                    GitHubFeedbackClient.OfficialRepository, submission, feedbackCancellation.Token);
                history = history with { RemoteIssueId = issue.Number.ToString(), RemoteUrl = issue.HtmlUrl,
                    Status = issue.State == "closed" ? "Completed" : "Open", UpdatedUtc = issue.UpdatedUtc };
            }
            feedbackStore.SaveHistory(history);
            lastFeedbackSubmitUtc = DateTimeOffset.UtcNow;
            feedbackStore.SetSetting("last_submit_utc", lastFeedbackSubmitUtc.ToString("O"));
            if (FeedbackDraftVersion(CurrentFeedbackDraft()) == version)
            {
                feedbackInitialized = false;
                try
                {
                    feedbackStore.ClearDraft();
                    FeedbackTitleBox.Clear();
                    FeedbackBodyBox.Clear();
                    FeedbackCategoryBox.SelectedIndex = 0;
                    FeedbackAttachments.Clear();
                }
                finally { feedbackInitialized = true; }
            }
            SaveFeedbackDraft();
            FeedbackSubmitStatusText.Text = "反馈已提交。";
            return history;
        }
        catch (Exception ex)
        {
            var submitted = history.RemoteIssueId != null;
            if (!submitted)
                feedbackStore.SaveHistory(history with { Status = "Failed", UpdatedUtc = DateTimeOffset.UtcNow, Error = ex.Message });
            FeedbackSubmitStatusText.Text = submitted ? "远端已接收反馈，但本地记录更新失败，请先核对。" : $"提交失败：{ex.Message}；草稿已保留。";
            if (fromAgent) throw new InvalidOperationException(FeedbackSubmitStatusText.Text + " 提交编号 " + submission.ClientSubmissionId, ex);
            return history;
        }
        finally
        {
            feedbackBusy = false;
            RefreshFeedbackHistoryView();
            UpdateFeedbackTargetStatus();
        }
    }

    private void RefreshFeedbackHistoryView(string? selectId = null)
    {
        selectId ??= (FeedbackHistoryList?.SelectedItem as FeedbackHistoryRow)?.Item.ClientSubmissionId;
        FeedbackHistory.Clear();
        foreach (var item in feedbackStore.GetHistory()) FeedbackHistory.Add(new FeedbackHistoryRow(item));
        if (FeedbackHistoryList is not null)
            FeedbackHistoryList.SelectedItem = FeedbackHistory.FirstOrDefault(row => row.Item.ClientSubmissionId == selectId);
        UpdateFeedbackHistoryActions();
    }

    private async void FeedbackRefreshHistory_Click(object sender, RoutedEventArgs e) => await RefreshFeedbackRecordsAsync(null);

    private async Task RefreshFeedbackRecordsAsync(string? submissionId)
    {
        if (feedbackBusy) return;
        feedbackBusy = true;
        try
        {
            foreach (var item in feedbackStore.GetHistory().Where(item =>
                         (submissionId == null || submissionId == item.ClientSubmissionId) && item.Status != "UserClosed" &&
                         (item.TargetKind == FeedbackTargetKind.LanServer || item.RemoteIssueId is not null)))
            {
                try
                {
                    if (item.TargetKind == FeedbackTargetKind.LanServer)
                    {
                        var binding = feedbackServerBinding;
                        if (binding is null || binding.Name != item.TargetName) continue;
                        var status = await feedbackServerClient.GetStatusAsync(binding, item.ClientSubmissionId, feedbackCancellation.Token);
                        feedbackStore.SaveHistory(item with { RemoteIssueId = status.IssueId,
                            Status = status.Status.ToString(), UpdatedUtc = status.UpdatedUtc, Error = null });
                    }
                    else if (int.TryParse(item.RemoteIssueId, out var number) && feedbackGitHubSession is not null)
                    {
                        var session = await GetValidGithubSessionAsync();
                        var issue = await githubFeedbackClient.GetIssueAsync(session.AccessToken, GitHubFeedbackClient.OfficialOwner,
                            GitHubFeedbackClient.OfficialRepository, number, feedbackCancellation.Token);
                        feedbackStore.SaveHistory(item with { Status = issue.State == "closed" ? "Completed" : "Open",
                            UpdatedUtc = issue.UpdatedUtc, Error = null });
                    }
                }
                catch (Exception ex) { feedbackStore.SaveHistory(item with { Error = $"刷新失败：{ex.Message}" }); }
            }
            RefreshFeedbackHistoryView();
        }
        finally { feedbackBusy = false; }
    }

    private void FeedbackHistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFeedbackHistoryActions();

    private void UpdateFeedbackHistoryActions()
    {
        if (FeedbackCloseButton is null) return;
        var row = FeedbackHistoryList.SelectedItem as FeedbackHistoryRow;
        FeedbackOpenRemoteButton.IsEnabled = !string.IsNullOrEmpty(row?.Item.RemoteUrl);
        FeedbackCloseButton.IsEnabled = row?.CanClose == true;
        FeedbackDeleteHistoryButton.IsEnabled = row?.CanDelete == true;
    }

    private async void FeedbackClose_Click(object sender, RoutedEventArgs e)
    {
        if (FeedbackHistoryList.SelectedItem is not FeedbackHistoryRow row || !row.CanClose) return;
        if (System.Windows.MessageBox.Show("关闭后，后端会把反馈标记为“用户已关闭”；该操作不会物理删除反馈。", "关闭反馈",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try { await CloseFeedbackRecordAsync(row.Item); }
        catch (Exception ex) { ShowError("关闭反馈失败", ex); }
    }

    private async Task CloseFeedbackRecordAsync(FeedbackHistoryItem item)
    {
        if (item.TargetKind == FeedbackTargetKind.LanServer)
        {
            var binding = feedbackServerBinding ?? throw new InvalidOperationException("原局域网服务端尚未绑定。");
            if (binding.Name != item.TargetName) throw new InvalidOperationException("当前绑定的服务端与反馈目标不一致。");
            var result = await feedbackServerClient.CloseAsync(binding, item.ClientSubmissionId, feedbackCancellation.Token);
            feedbackStore.SaveHistory(item with { Status = result.Status.ToString(), UpdatedUtc = result.UpdatedUtc, Error = null });
        }
        else
        {
            if (!int.TryParse(item.RemoteIssueId, out var number)) throw new InvalidOperationException("GitHub Issue 编号无效。");
            var session = await GetValidGithubSessionAsync();
            var issue = await githubFeedbackClient.SetIssueStateAsync(session.AccessToken, GitHubFeedbackClient.OfficialOwner,
                GitHubFeedbackClient.OfficialRepository, number, "closed", "not_planned", feedbackCancellation.Token);
            feedbackStore.SaveHistory(item with { Status = "UserClosed", UpdatedUtc = issue.UpdatedUtc, Error = null });
        }
        RefreshFeedbackHistoryView(item.ClientSubmissionId);
    }

    private void FeedbackDeleteHistory_Click(object sender, RoutedEventArgs e)
    {
        if (FeedbackHistoryList.SelectedItem is not FeedbackHistoryRow row || !row.CanDelete) return;
        try
        {
            feedbackStore.DeleteHistory(row.Item.ClientSubmissionId);
            RefreshFeedbackHistoryView();
        }
        catch (Exception ex) { ShowError("删除反馈记录失败", ex); }
    }

    private void FeedbackOpenRemote_Click(object sender, RoutedEventArgs e)
    {
        if ((FeedbackHistoryList.SelectedItem as FeedbackHistoryRow)?.Item.RemoteUrl is not { } url) return;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void ShowError(string title, Exception ex)
    {
        SetStatus($"{title}：{ex.Message}");
        System.Windows.MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    internal void ShowWindow()
    {
        if (exiting) return;
        CancelWindowClose();
        ShowInTaskbar = true;
        ShowActivated = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        RequestWindowClose();
    }

    private async Task<bool> CanStartExitAsync()
    {
        if (exiting) return false;
        if (Projects.Busy) { SetStatus("正在处理 Git 项目，请等操作结束后再退出。"); return false; }
        if (Sites.Saving) { SetStatus("正在保存网站，请等操作结束后再退出。"); return false; }
        if (editingServer || changingServer) { SetStatus("请先完成服务器编辑或连接操作，再退出。"); return false; }
        return await CanExitWithSettingsAsync();
    }

    private async Task ExitAsync()
    {
        if (!await CanStartExitAsync()) return;
        CancelWindowClose();
        await FinishExitAsync();
    }

    private async Task FinishExitAsync()
    {
        if (exiting) return;
        exiting = true;
        if (stagedUpdate is { } update)
        {
            ShellRoot.IsEnabled = false;
            try { await ClientUpdate.StartWorkerAsync(update, AppVersion, restartAfterUpdate, backgroundUpdate); }
            catch (Exception ex)
            {
                ClientUpdate.Log("无法交接给更新器", ex);
                if (restartAfterUpdate || backgroundUpdate)
                {
                    ShellRoot.IsEnabled = true;
                    exiting = false;
                    restartAfterUpdate = false;
                    stagedUpdate = null;
                    SetSidebarUpdateState(UpdateIndicatorState.Failed);
                    UpdateStatusText.Text = "无法启动安装程序，请重新检查更新。";
                    if (!backgroundUpdate) ShowError("无法启动安装程序，当前版本继续运行", ex);
                    backgroundUpdate = false;
                    return;
                }
            }
        }
        await StopSoftwareCenterAsync();
        Sites.Stop();
        Tools.Stop();
        badgeTimeout.Stop();
        StopChatImages();
        aiRequestWindow?.Close();
        await aiRequests.DisposeAsync();
        updateCancellation.Cancel();
        pendingPeerRefresh?.Stop();
        if (chatDesktopIntegration) await GitTools.Initialization;
        chatResourceCancellation?.Cancel();
        try { await ChatClipboardPreparationTask; }
        catch (Exception ex) { AppLog.Write("退出时等待聊天图片准备失败", ex); }
        downloadCancellation.Cancel();
        await StopUploadsAsync();
        await StopServersAsync();
        localDetailsCancellation?.Cancel();
        localDetailsCancellation?.Dispose();
        chatNotificationTimer.Stop();
        if (publishingTask is not null)
        {
            try { await publishingTask; }
            catch (Exception ex) { AppLog.Write("退出时等待发布副本失败", ex); }
        }
        if (chatResourcePreparation is not null)
        {
            try { await chatResourcePreparation; }
            catch (Exception ex) { AppLog.Write("退出时等待私发副本失败", ex); }
        }
        storageTimer.Stop();
        storageWatcher?.Dispose();
        storageCancellation.Cancel();
        feedbackDraftTimer.Stop();
        try { if (feedbackInitialized) SaveFeedbackDraft(); }
        catch (Exception ex) { AppLog.Write("退出时保存反馈草稿失败", ex); }
        PreviewMouseWheel -= MainWindow_PreviewMouseWheel;
        if (smoothScrollRendering) CompositionTarget.Rendering -= SmoothScroll_Rendering;
        smoothScrollRendering = false;
        smoothScrollTargets.Clear();
        timer.Stop();
        gatewayRefreshCancellation?.Cancel();
        feedbackCancellation.Cancel();
        var downloads = activeDownloads.Values.Select(active => active.Task).ToArray();
        if (downloads.Length > 0)
        {
            try { await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
        try
        {
            await discovery.StopAsync();
            await node.DisposeAsync();
        }
        finally
        {
            gatewayRefreshCancellation?.Dispose();
            client.Dispose();
            upnpGatewayClient.Dispose();
            updateClient.Dispose();
            feedbackServerClient.Dispose();
            githubFeedbackClient.Dispose();
            updateCancellation.Dispose();
            downloadCancellation.Dispose();
            feedbackCancellation.Dispose();
            tray.Visible = false;
            tray.Dispose();
            chatUnreadIcon?.Dispose();
            appIcon.Dispose();
            iconStream.Dispose();
            if (restartForStorage && Environment.ProcessPath is not null)
            {
                var restart = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true };
#if !PUBLISHED_SINGLE_FILE
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    restart.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
#endif
                restart.ArgumentList.Add("--storage-restart");
                restart.ArgumentList.Add(Environment.ProcessId.ToString());
                if (backgroundStorageRestart) restart.ArgumentList.Add("--background");
                Process.Start(restart);
            }
            Close();
            System.Windows.Application.Current.Shutdown();
        }
    }
}

internal sealed record StagedUpdate(string PackagePath, string Sha256, string Version);
internal sealed record LocalUpdateCandidate(PeerInfo Peer, SharedUpdatePackage Package, Version Version, string? ServerBindingId = null, string? ServerName = null, bool ServerStored = false)
{
    public string SourceName => ServerBindingId is null ? $"“{Peer.Nickname}”的本地源" : $"服务器“{ServerName}” / {Peer.Nickname}";
}
internal enum UpdateIndicatorState { Checking, Latest, Available, Downloading, Ready, Failed, Unpackaged }

internal sealed class ActiveDownload(CancellationTokenSource cancellation, long order)
{
    public long Order { get; } = order;
    public bool Running { get; set; }
    public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationTokenSource Cancellation { get; } = cancellation;
    public DownloadJob? Progress { get; set; }
    public Task Task { get; set; } = Task.CompletedTask;
}

public sealed record PeerRow(PeerInfo Peer, string Status, ImageSource? Avatar, string Source, string Note)
{
    public string Nickname => Peer.Nickname;
    public string Ip => Peer.Ip;
    public string Address => $"{Peer.Ip}:{Peer.Port}";
    public string Title => string.IsNullOrEmpty(Note) ? Nickname : Note;
    public string NicknamePrefix => string.IsNullOrEmpty(Note) ? "" : $"{Nickname}  ·  ";
}

public sealed record GatewayRow(GatewayInfo Gateway, string Name, string WanIp, string PortRange, string Status);

public sealed record ResourceRow(RemoteResource Resource, string Name, string Kind, string Mode, string Size, string Status, string Note)
{
    public string NoteText => string.IsNullOrEmpty(Note) ? "" : $"备注：{Note}";
}
public sealed record LocalResourceRow(LocalResource Resource, string Name, string Kind, string Mode, string Size, string Status, string Path, string Note)
{
    public string NoteText => string.IsNullOrEmpty(Note) ? "" : $"备注：{Note}";
    public bool CanRemind => Status == "可用";
}
public sealed record FavoriteRow(Favorite Favorite, string Name, string PeerName, string Kind, string Status, string Note)
{
    public string NoteText => string.IsNullOrEmpty(Note) ? "" : $"备注：{Note}";
}
public sealed record DownloadRow(DownloadJob Job, string Name, string PeerName, string Status, string Progress, string Target, string Error, string Note)
{
    public string UpdateText { get; init; } = "";
    public string NoteText => string.IsNullOrEmpty(Note) ? "" : $"备注：{Note}";
    public double Percent => Job.TotalBytes > 0 ? Math.Clamp(Job.DownloadedBytes * 100d / Job.TotalBytes, 0, 100) : Job.Status == "已完成" ? 100 : 0;
}

public sealed record FeedbackTargetOption(FeedbackTargetKind Kind, string Display);

public sealed record FeedbackAttachmentRow(FeedbackAttachmentDraft Attachment)
{
    public string FileName => Attachment.FileName;
    public string SizeText => Attachment.Size >= 1024 * 1024
        ? $"{Attachment.Size / (1024d * 1024):0.0} MB" : $"{Attachment.Size / 1024d:0.0} KB";
}

public sealed record FeedbackHistoryRow(FeedbackHistoryItem Item)
{
    public string Title => Item.Title;
    public string TargetName => Item.TargetName;
    public string CategoryKey => Item.Category.ToString();
    public string CategoryText => FeedbackRules.CategoryText(Item.Category);
    public string CreatedText => Item.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Error => Item.Error ?? "";
    public string StatusKey => Item.Status;
    public string StatusText => Item.Status switch
    {
        "PendingReview" => "已提交",
        "Accepted" => "已接受",
        "Rejected" => "已拒绝",
        "Completed" => "已完成",
        "UserClosed" => "用户已关闭",
        "Open" => "处理中",
        "Submitting" => "提交中",
        "Failed" => "提交失败",
        _ => Item.Status
    };
    public bool CanClose => Item.RemoteIssueId is not null && Item.Status is not ("Completed" or "UserClosed" or "Failed" or "Submitting");
    public bool CanDelete => FeedbackRules.IsHistoryDeletable(Item.Status);
}
