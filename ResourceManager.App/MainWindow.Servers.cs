using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ResourceManager.Core;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace ResourceManager.App;

public partial class MainWindow
{
    public ObservableCollection<ServerTabRow> Servers { get; } = [];
    private WorkspaceClient? workspaceClient;
    private bool editingServer;
    private bool changingServer;
    private void InitializeServers()
    {
        workspaceClient = new WorkspaceClient(store, AppVersion);
        Servers.CollectionChanged += (_, _) => { RefreshServerDirectory(); RefreshDeviceSources(); };
        var device = store.DeviceId;
        foreach (var binding in store.GetServerBindings()) Servers.Add(new(binding, device));
        RefreshUploads();
        Sites.Initialize(Servers, workspaceClient, device);
        Projects.Initialize(store, workspaceClient, UpdateProjectControls, OpenProjectResources, updateCancellation.Token);
        Projects.DirectoriesChanged += ProjectDirectoriesChanged;
    }
    private bool AutoConnectServers => savedSettings?.AutoConnectServer == true;

    private void StartServers()
    {
        if (!AutoConnectServers)
        {
            foreach (var row in Servers) row.Update("未连接", null);
            return;
        }
        foreach (var row in Servers) StartServer(row);
        if (CanChooseServerAutomatically) ScanServers();
    }

    private void ApplyServerConnectionPreference(bool enabled)
    {
        if (!enabled)
        {
            automaticJoin?.Cancel();
            return;
        }
        deferAutomaticJoin = false;
        if (IsLoaded && chatDesktopIntegration) StartServers();
    }
    private void StartServer(ServerTabRow row)
    {
        if (exiting || row.Worker is { IsCompleted: false }) return;
        row.Cancellation = new(); row.Worker = RunServerAsync(row, row.Cancellation.Token);
    }

    private void ApplyServerCapabilities(ServerTabRow row, WorkspaceCapabilities capabilities, CancellationToken token)
    {
        row.ServerVersion = capabilities.Version;
        row.SupportsReachability = capabilities.Features?.Contains(WorkspaceProtocol.Reachability) == true;
        row.SupportsNotices = capabilities.Features?.Contains("notices-v1") == true;
        if (chatDesktopIntegration && row.SupportsNotices && row.NoticeWorker is not { IsCompleted: false })
            row.NoticeWorker = PollNoticesAsync(row, token);
        row.SupportsResources = capabilities.Features?.Contains("published-resources-v1") == true;
        row.SupportsLibraryEditing = capabilities.Features?.Contains("library-edit-v1") == true;
        row.SupportsLibraryFolders = capabilities.Features?.Contains(LibraryCatalog.Feature) == true;
        row.SupportsLibrarySkills = capabilities.Features?.Contains(LibrarySkill.Feature) == true;
        row.SupportsSoftwareCategories = capabilities.Features?.Contains(LibraryItem.SoftwareCategoriesFeature) == true;
        if (LibraryServer.SelectedItem == row && libraryEditing) UpdateSource();
        row.SupportsLibraryCollaboration = capabilities.Features?.Contains(LibraryRequest.Feature) == true;
        row.SupportsWebsites = capabilities.Features?.Contains(Website.Feature) == true;
        row.SupportsGitProjects = capabilities.Features?.Contains(GitProject.Feature) == true;
        row.SupportsProjectOrganization = capabilities.Features?.Contains(ProjectOrganization.Feature) == true;
        row.SupportsLibraryTrash = capabilities.Features?.Contains(LibraryTrashEntry.Feature) == true;
        row.SupportsLibrary = capabilities.Features?.Contains("library-v1") == true;
        row.SupportsStorage = capabilities.Features?.Contains("stored-resources-v1") == true;
    }

    private async Task RunServerAsync(ServerTabRow row, CancellationToken token)
    {
        var retry = 1; var failures = 0; var cursor = "";
        row.JoinedProfile = null;
        var inspectedCursor = "";
        var nextInspection = DateTimeOffset.MinValue;
        var initialSession = row.Session;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (failures > 0 && !AutoConnectServers)
                    {
                        row.Update("未连接", null);
                        break;
                    }
                    var currentProfile = JsonSerializer.Serialize(store.GetSettings().Profile, WorkspaceProtocol.Json);
                    if (row.Session is null || currentProfile != row.JoinedProfile)
                    {
                        await StopPublicationAsync(row);
                        row.Update("连接中", null);
                        using var joinDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        joinDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                        row.Session = initialSession ?? await workspaceClient!.JoinAsync(row.Binding, joinDeadline.Token);
                        initialSession = null;
                        row.JoinedProfile = currentProfile;
                        cursor = "";
                        ApplyServerCapabilities(row, await workspaceClient!.InspectBoundAsync(row.Binding, joinDeadline.Token), token);
                        nextInspection = DateTimeOffset.MinValue;
                    }
                    using var watchDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    watchDeadline.CancelAfter(TimeSpan.FromSeconds(28));
                    WorkspaceSnapshot snapshot;
                    row.RosterWatch = watchDeadline;
                    try { snapshot = await workspaceClient!.WatchAsync(row.Binding, row.Session, cursor, watchDeadline.Token,
                        row.SupportsReachability && node.IsRunning && AutoConnectServers ? node.Port : 0); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                        row.JoinedProfile != JsonSerializer.Serialize(store.GetSettings().Profile, WorkspaceProtocol.Json))
                    {
                        // A saved profile interrupted only the roster long poll. Rejoin without counting a network failure.
                        continue;
                    }
                    finally { row.RosterWatch = null; }
                    token.ThrowIfCancellationRequested();
                    var justConnected = row.Status != "在线";
                    var accessChanged = snapshot.LibraryAccessCursor != row.Binding.Cached?.LibraryAccessCursor;
                    var libraryChanged = false;
                    // A fast restart changes the cursor but can preserve the authenticated session.
                    // Coalesce frequent roster changes and keep the newest cursor pending until inspected.
                    if (justConnected) inspectedCursor = snapshot.Cursor;
                    else if (snapshot.Cursor != inspectedCursor && DateTimeOffset.UtcNow >= nextInspection)
                    {
                        nextInspection = DateTimeOffset.UtcNow.AddSeconds(15);
                        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                        probe.CancelAfter(TimeSpan.FromSeconds(4));
                        try
                        {
                            var info = await workspaceClient!.InspectBoundAsync(row.Binding, probe.Token);
                            token.ThrowIfCancellationRequested();
                            var previous = row.LibraryFeatures;
                            ApplyServerCapabilities(row, info, token);
                            libraryChanged = previous != row.LibraryFeatures;
                            inspectedCursor = snapshot.Cursor;
                        }
                        catch (WorkspaceException ex) when (ex.StopRetry) { throw; }
                        catch (Exception ex) when (!token.IsCancellationRequested &&
                            ex is System.IO.IOException or System.Net.Http.HttpRequestException or OperationCanceledException or JsonException or WorkspaceException)
                        { AppLog.Write($"服务器 {row.Name} 功能检查暂时失败，保留当前连接", ex); }
                    }
                    var save = cursor != snapshot.Cursor || justConnected;
                    cursor = snapshot.Cursor; retry = 1; failures = 0;
                    row.Update("在线", null, snapshot);
                    SelectConnectedServer(row);
                    if ((justConnected || libraryChanged || accessChanged) && LibraryServer.SelectedItem == row)
                        lastLibraryLoad = null;
                    if ((justConnected || libraryChanged) && row.SupportsLibrary && chatDesktopIntegration)
                        _ = CheckLibraryUpdatesAsync(manual: false);
                    if ((justConnected || libraryChanged || accessChanged) && row.SupportsLibrary && Tabs.SelectedItem == LibraryTab &&
                        (LibraryServer.SelectedItem == null || LibraryServer.SelectedItem == row)) OpenLibrary();
                    if (save) SaveServerState(row);
                    if (row.SupportsResources)
                    {
                        if (row.CatalogRefreshWorker is not { IsCompleted: false } &&
                            DateTimeOffset.UtcNow >= row.CatalogRetryAfter)
                            row.CatalogRefreshWorker = RefreshServerCatalogsAsync(row, row.Session, token);
                        if (row.PublicationWorker is null)
                        {
                            row.PublicationCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                            row.PublicationWorker = new WorkspacePublisher(store).RunAsync(workspaceClient!, row.Binding, row.Session,
                                error => Dispatcher.BeginInvoke(() => { if (row.SyncError != error) { row.SyncError = error; row.Notify(); } }), row.PublicationCancellation.Token);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (WorkspaceException ex) when (ex.StopRetry)
                {
                    await StopPublicationAsync(row);
                    row.Session = null; row.Update("连接受限", ex.Message); SaveServerState(row); break;
                }
                catch (Exception ex)
                {
                    await StopPublicationAsync(row);
                    row.Session = null; cursor = ""; failures++;
                    if (!AutoConnectServers)
                    {
                        row.Update("未连接", ServerDiagnosis.Explain(ex, row.Address));
                        SaveServerState(row);
                        break;
                    }
                    var delay = failures >= 3 ? 45 : retry;
                    row.Update(failures >= 3 ? "连接失败 · 稍后重试" : "离线 · 自动重连", ServerDiagnosis.Explain(ex, row.Address));
                    SaveServerState(row);
                    await Task.Delay(TimeSpan.FromSeconds(delay), token);
                    retry = Math.Min(retry * 2, 30);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await StopPublicationAsync(row); }
    }
    private async Task RefreshServerCatalogsAsync(ServerTabRow row, WorkspaceSession session, CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var catalogs = await workspaceClient!.CatalogsAsync(row.Binding, session, deadline.Token);
            if (token.IsCancellationRequested || !ReferenceEquals(row.Session, session)) return;
            row.SetCatalogs(catalogs);
            row.CatalogFailures = 0;
            row.CatalogRetryAfter = DateTimeOffset.MinValue;
            row.SyncError = null;
            RefreshFavoritesView();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            row.CatalogFailures++;
            row.CatalogRetryAfter = DateTimeOffset.UtcNow.AddSeconds(row.CatalogFailures >= 2 ? 60 : 15);
            row.SyncError = "资源目录响应慢，稍后自动重试；在线名单仍会继续刷新。";
            row.Notify();
            AppLog.Write($"服务器 {row.Name} 资源目录刷新失败", ex);
        }
    }
    private static async Task StopPublicationAsync(ServerTabRow row)
    {
        row.PublicationCancellation?.Cancel();
        if (row.PublicationWorker is not null) await row.PublicationWorker;
        row.PublicationCancellation?.Dispose(); row.PublicationCancellation = null; row.PublicationWorker = null;
    }
    private void SaveServerState(ServerTabRow row)
    {
        try { store.SaveServerBinding(row.Binding); }
        catch (Exception ex) { AppLog.Write("服务器状态缓存保存失败", ex); }
    }
    private async Task StopServerAsync(ServerTabRow row)
    {
        row.Cancellation?.Cancel();
        if (row.Worker is not null) await row.Worker;
        if (row.NoticeWorker is not null) await row.NoticeWorker;
        row.NoticeWorker = null;
        if (row.CatalogRefreshWorker is not null) await row.CatalogRefreshWorker;
        if (row.Session is { } session)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await workspaceClient!.LeaveAsync(row.Binding, session, timeout.Token); } catch { }
        }
        row.Session = null; row.Cancellation?.Dispose(); row.Cancellation = null; row.Worker = null;
        row.CatalogRefreshWorker = null;
    }
    private async Task StopServersAsync()
    {
        automaticJoin?.Cancel();
        if (serverScanTask != null) await serverScanTask;
        await Task.WhenAll(Servers.Select(StopServerAsync)); workspaceClient?.Dispose();
    }
    private void AddServer_Click(object sender, RoutedEventArgs e) => EditServer(null);
    private void DiagnoseServer_Click(object sender, RoutedEventArgs e) =>
        ShowDiagnosis(this, (ServerList.SelectedItem as ServerTabRow)?.Address ?? "");

    private void ShowDiagnosis(Window owner, string address)
    {
        var dialog = new ServerDiagnosisWindow(address, DiagnosisContext) { Owner = owner, Icon = Icon };
        dialog.ShowDialog();
    }

    internal (ServerBinding? Binding, Func<CancellationToken, Task<bool>>? Session) DiagnosisContext(string address)
    {
        var selected = ServerDirectory.FirstOrDefault(r => r.Address.Equals(address, StringComparison.OrdinalIgnoreCase));
        if (selected?.Session is not { } session || workspaceClient == null) return (selected?.Binding, null);
        // An edited address must never receive the previous server's token.
        var binding = selected.Binding;
        var device = store.DeviceId;
        return (binding, async token =>
        {
            var snapshot = await workspaceClient.WatchAsync(binding, session, "", token);
            return snapshot.Members.Any(m => m.Profile.DeviceId == device && m.Online);
        });
    }
    private void EditServer_Click(object sender, RoutedEventArgs e) { if (ServerList.SelectedItem is ServerTabRow { Discovered: false } row) EditServer(row); }
    private void EditServer(ServerTabRow? row, ServerTabRow? candidate = null)
    {
        if (row != null && (Sites.Editing(row) || Projects.Editing(row))) { SetStatus("请先完成或取消该服务器上的网站或项目操作。"); return; }
        if (editingServer || changingServer || exiting) return;
        automaticJoin?.Cancel();
        var dialog = new ServerAddressDialog(row?.Binding, async (name, address) =>
        {
            if (candidate != null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await AddDiscoveredServerAsync(candidate, name, address, false, deadline.Token);
                return;
            }
            await SaveAndConnectServerAsync(row, name, address, select: true, default);
        }, candidate, ShowDiagnosis) { Owner = this, Icon = Icon };
        editingServer = true;
        try { dialog.ShowDialog(); } finally { editingServer = false; }
    }
    private async Task<ServerTabRow> SaveAndConnectServerAsync(ServerTabRow? row, string name, string address,
        bool select, CancellationToken token)
    {
        ServerBinding binding;
        if (row is not null && address == row.Binding.Address) binding = row.Binding with { Name = name };
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var info = await workspaceClient!.InspectAsync(address, timeout.Token);
            if (row is not null && (row.Binding.ServerId != info.ServerId || row.Binding.PublicKey != info.PublicKey)) throw new InvalidOperationException("新地址不是原服务器，不能覆盖原绑定；请另行添加。");
            binding = new(row?.Binding.Id ?? Guid.NewGuid().ToString("N"), name, address, info.ServerId, info.PublicKey, "待连接", null, row?.Binding.Cached);
        }
        // Validate duplicate binding before stopping a working connection.
        if (Servers.Any(other => other != row && (other.Binding.Address == binding.Address || other.Binding.ServerId == binding.ServerId))) throw new ArgumentException("这台服务器已经添加。");
        token.ThrowIfCancellationRequested();
        if (row is not null) await StopServerAsync(row);
        try { store.SaveServerBinding(binding); }
        catch { if (row is not null && !exiting) StartServer(row); throw; }
        if (row is not null) Servers.Remove(row);
        var replacement = new ServerTabRow(binding, store.DeviceId);
        Servers.Add(replacement);
        if (select) ServerList.SelectedItem = replacement;
        StartServer(replacement);
        return replacement;
    }

    private async Task RemoveServerConnectionAsync(ServerTabRow row)
    {
        await StopServerAsync(row);
        try { store.RemoveServerBinding(row.Binding.Id); }
        catch { if (!exiting) StartServer(row); throw; }
        deferAutomaticJoin = true;
        Servers.Remove(row);
    }

    private async void ReconnectServer_Click(object sender, RoutedEventArgs e)
    {
        if (changingServer || editingServer || exiting || ServerList.SelectedItem is not ServerTabRow row) return;
        if (row.Discovered) { EditServer(null, row); return; }
        changingServer = true;
        try { await StopServerAsync(row); if (!exiting) StartServer(row); } finally { changingServer = false; }
    }
    private async void RemoveServer_Click(object sender, RoutedEventArgs e)
    {
        if (changingServer || editingServer || exiting || ServerList.SelectedItem is not ServerTabRow { Discovered: false } row) return;
        if (Sites.Editing(row) || Projects.Editing(row)) { SetStatus("请先完成或取消该服务器上的网站或项目操作。"); return; }
        if (System.Windows.MessageBox.Show(this, $"移除服务器“{row.Binding.Name}”？本机发布资源和局域网设备记录会保留。", "移除服务器", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        changingServer = true;
        try { await RemoveServerConnectionAsync(row); }
        catch (Exception ex) { SetStatus("移除服务器失败：" + ex.Message); }
        finally { changingServer = false; }
    }

    public sealed class ServerTabRow : INotifyPropertyChanged
    {
        public ServerBinding Binding { get; private set; }
        public string Name => Binding.Name;
        public string Address => Binding.Address;
        public string Status => Binding.Status;
        public bool Discovered { get; private init; }
        public string Origin => Discovered ? "局域网" : "已保存";
        internal bool Verified => !string.IsNullOrWhiteSpace(Binding.PublicKey);
        public string StatusBrush => Status == "在线" ? "#14785E" : Binding.Error != null ? "#B43337" : Discovered ? "#2867D9" : "#806125";
        public Visibility SavedVisibility => Discovered ? Visibility.Collapsed : Visibility.Visible;
        public string ConnectLabel => Discovered && !Verified ? "重试连接" : Discovered || Status == "未连接" ? "连接" : "重新连接";
        public string Features => ServerVersion == null ? "等待连接" : string.Join("、", new[]
        {
            "工作区", SupportsResources ? "资源共享" : null, SupportsStorage ? "文件存储" : null,
            SupportsLibrary ? "资源库" : null, SupportsLibraryFolders ? "项目目录与标签" : null,
            SupportsLibrarySkills ? "SkillsHub" : null, SupportsLibraryTrash ? "资源回收站" : null, SupportsLibraryCollaboration ? "资源协作" : null, SupportsNotices ? "定时提醒" : null,
            SupportsWebsites ? "网站" : null, SupportsGitProjects ? "Git 项目" : null
        }.Where(f => f != null));
        internal static ServerTabRow Unreachable(FeedbackServerAdvertisement ad, string address, string reason)
        {
            var name = !string.IsNullOrWhiteSpace(ad.Name) && ad.Name.Length <= 80 && !ad.Name.Any(char.IsControl)
                ? ad.Name : ad.Address;
            var row = new ServerTabRow(new("", name, address, ad.ServerId, "", "", null, null)) { Discovered = true };
            row.Update("已发现 · 连接失败", reason);
            return row;
        }
        internal static ServerTabRow Candidate(WorkspaceCapabilities info, string address)
        {
            var row = new ServerTabRow(new("", info.Name, address, info.ServerId, info.PublicKey, "", null, null))
            {
                Discovered = true, ServerVersion = info.Version,
                SupportsLibrary = info.Features?.Contains("library-v1") == true,
                SupportsLibraryFolders = info.Features?.Contains(LibraryCatalog.Feature) == true,
                SupportsLibrarySkills = info.Features?.Contains(LibrarySkill.Feature) == true,
                SupportsSoftwareCategories = info.Features?.Contains(LibraryItem.SoftwareCategoriesFeature) == true,
                SupportsLibraryCollaboration = info.Features?.Contains(LibraryRequest.Feature) == true,
                SupportsWebsites = info.Features?.Contains(Website.Feature) == true,
                SupportsGitProjects = info.Features?.Contains(GitProject.Feature) == true,
                SupportsProjectOrganization = info.Features?.Contains(ProjectOrganization.Feature) == true,
                SupportsLibraryTrash = info.Features?.Contains(LibraryTrashEntry.Feature) == true,
                SupportsNotices = info.Features?.Contains("notices-v1") == true,
                SupportsStorage = info.Features?.Contains("stored-resources-v1") == true,
                SupportsResources = info.Features?.Contains("published-resources-v1") == true
            };
            row.Update("已发现 · 未连接", null);
            return row;
        }
        public string Header => Name + " · " + Status;
        public string VersionDetail => $"服务端 {ServerVersion ?? "待连接"} · 客户端 {AppVersion}";
        public string Detail
        {
            get
            {
                if (Binding.Error != null) return Binding.Error;
                if (Discovered)
                {
                    var endpoint = new Uri(Address);
                    if (endpoint.IsLoopback) return "本机服务，可连接。";
                    return WorkspaceProtocol.CanUseHttp(endpoint) ? "已发现局域网服务，可使用当前 IP 和端口直接连接。" :
                        "已找到可用的 HTTPS 入口。";
                }
                if (Status == "未连接") return "自动连接已关闭，可手动连接。";
                if (SyncError != null) return SyncError;
                if (Status != "在线") return "保留上次名单，等待服务器连接。";
                return $"{Members.Count(m => m.State == "在线")} 台设备在线 · {Members.Count} 台已登记" +
                    (SupportsResources ? "" : " · 资源功能需要服务端 0.2.0");
            }
        }
        internal bool SupportsReachability;
        internal bool SupportsResources;
        internal bool SupportsStorage;
        internal bool SupportsLibrary;
        internal bool SupportsLibraryEditing;
        internal bool SupportsLibraryFolders;
        internal bool SupportsLibrarySkills;
        internal bool SupportsSoftwareCategories;
        internal bool SupportsWebsites;
        internal bool SupportsGitProjects;
        internal bool SupportsProjectOrganization;
        internal bool SupportsLibraryTrash;
        internal bool SupportsLibraryCollaboration;
        internal (bool, bool, bool, bool, bool, bool, bool, bool, bool) LibraryFeatures =>
            (SupportsLibrary, SupportsLibraryEditing, SupportsLibraryFolders, SupportsLibrarySkills, SupportsSoftwareCategories, SupportsLibraryTrash, SupportsLibraryCollaboration, SupportsGitProjects, SupportsProjectOrganization);
        internal bool SupportsNotices;
        internal Task? NoticeWorker;
        internal readonly SemaphoreSlim NoticeWake = new(0, 1);
        internal readonly SemaphoreSlim NoticeAccess = new(1, 1);
        internal string? ServerVersion;
        internal string? SyncError;
        internal CancellationTokenSource? PublicationCancellation;
        internal Task? PublicationWorker;
        internal Task? CatalogRefreshWorker;
        internal int CatalogFailures;
        internal DateTimeOffset CatalogRetryAfter;
        internal WorkspaceOwnerCatalog[] Catalogs = [];
        public ObservableCollection<ResourceTreeNode> ResourceTree { get; } = [];
        private ServerMemberRow? selectedMember;
        private bool updatingMembers;
        public ServerMemberRow? SelectedMember
        {
            get => selectedMember;
            set
            {
                if (updatingMembers || selectedMember == value) return;
                selectedMember = value;
                RebuildResources();
                Notify();
            }
        }
        internal ResourceTreeNode? SelectedResource;
        private readonly string? ownDeviceId;
        public bool CanUpload => Status == "在线" && SupportsStorage && !Discovered;
        public bool CanManageStored => Status == "在线" && SelectedMember?.DeviceId == ownDeviceId && SelectedResource?.RemoteRow?.Resource.ServerStored == true;
        public bool CanDownload => Status == "在线" && SelectedResource?.RemoteRow?.Status == "可下载";
        public string ResourceDetail => SelectedResource?.RemoteRow is { } row ? $"{row.Name}\n{row.Kind} · {row.Size} · {(row.Resource.ServerStored ? "服务器存储" : "本机发布")} · {row.Status}\n{row.Note}" : "选择左侧设备，再选择资源查看详情。";
        internal void SetCatalogs(WorkspaceOwnerCatalog[] catalogs) { Catalogs = catalogs; Update(Status, Binding.Error); }
        private WorkspaceOwnerCatalog? displayed;
        private bool displayedOnline;
        private void RebuildResources()
        {
            var data = Catalogs.FirstOrDefault(c => c.Owner == selectedMember?.DeviceId);
            var previous = displayed;
            displayed = data;
            var sameState = displayedOnline == (Status == "在线");
            displayedOnline = Status == "在线";
            if (sameState && (ReferenceEquals(previous, data) ||
                previous != null && data != null && previous.Owner == data.Owner && previous.Online == data.Online &&
                previous.Catalog.Groups.SequenceEqual(data.Catalog.Groups) && previous.Catalog.Resources.SequenceEqual(data.Catalog.Resources))) return;
            var selected = SelectedResource?.Key; ResourceTree.Clear(); SelectedResource = null;
            if (data is null) return;
            var groups = BuildGroupTree(data.Catalog.Groups, ResourceTree, false);
            foreach (var item in data.Catalog.Resources)
            {
                var row = new ResourceRow(item, item.Name, KindText(item.Kind), ModeText(item.Mode), SizeText(item.Size), Status != "在线" ? "服务器离线" : !data.Online && !item.ServerStored ? "发布者离线" : item.Available ? "可下载" : "原文件不可用", item.Note);
                var node = new ResourceTreeNode { Key = item.Id, Name = item.Name, GroupId = item.GroupId, RemoteRow = row, IsFolder = item.Kind == ResourceKind.Folder, IsSelected = selected == item.Id };
                if (groups.TryGetValue(item.GroupId, out var parent)) parent.Children.Add(node); else ResourceTree.Add(node);
                if (node.IsSelected) SelectedResource = node;
            }
        }
        public ObservableCollection<ServerMemberRow> Members { get; } = [];
        internal CancellationTokenSource? Cancellation;
        internal CancellationTokenSource? RosterWatch;
        internal string? JoinedProfile;
        internal Task? Worker;
        internal WorkspaceSession? Session;
        public ServerTabRow(ServerBinding binding, string? ownDeviceId = null) { this.ownDeviceId = ownDeviceId; Binding = binding; Update("待连接", null); }
        internal void Update(string status, string? error, WorkspaceSnapshot? snapshot = null)
        {
            var oldMembers = (Binding.Cached?.Members ?? []).ToDictionary(m => m.Profile.DeviceId);
            Binding = Binding with { Status = status, Error = error, Cached = snapshot ?? Binding.Cached };
            if (status == "在线" && Binding.Cached is { } roster)
            {
                var online = roster.Members.ToDictionary(member => member.Profile.DeviceId, member => member.Online);
                Catalogs = Catalogs.Select(catalog => catalog with { Online = online.GetValueOrDefault(catalog.Owner) }).ToArray();
            }
            var selected = selectedMember?.DeviceId;
            var previous = Members.ToDictionary(row => row.DeviceId);
            var rows = new List<ServerMemberRow>();
            foreach (var member in (Binding.Cached?.Members ?? []).OrderByDescending(m => m.Online).ThenBy(m => m.Profile.Nickname))
            {
                var profile = member.Profile;
                var avatar = previous.TryGetValue(profile.DeviceId, out var old) &&
                    oldMembers.TryGetValue(profile.DeviceId, out var cached) && cached.Profile.Avatar.AsSpan().SequenceEqual(profile.Avatar)
                    ? old.Avatar : AvatarImage(profile.Avatar);
                rows.Add(new(profile.DeviceId, profile.Nickname, profile.Version,
                    status == "在线" ? member.Online ? "在线" : "离线" : "缓存 · 待核对",
                    member.LastSeenUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), avatar,
                    Catalogs.FirstOrDefault(c => c.Owner == profile.DeviceId)?.Catalog.Resources.Count ?? 0));
            }
            updatingMembers = true;
            try { ReconcileRows(Members, rows); }
            finally { updatingMembers = false; }
            selectedMember = Members.FirstOrDefault(m => m.DeviceId == selected) ?? Members.FirstOrDefault();
            RebuildResources();
            Notify();
        }
        internal void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    public sealed record ServerMemberRow(string DeviceId, string Nickname, string Version, string State, string LastSeen, ImageSource? Avatar, int ResourceCount = 0);
}

internal sealed class ServerAddressDialog : Window
{
    internal ServerAddressDialog(ServerBinding? binding, Func<string, string, Task> save, MainWindow.ServerTabRow? candidate = null,
        Action<Window, string>? diagnose = null)
    {
        Title = binding is null ? "添加服务器" : "编辑服务器"; Width = 490; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "服务器名称" }); var name = new TextBox { Text = binding?.Name ?? candidate?.Name ?? "我的服务器", MaxLength = 80, Margin = new Thickness(0, 6, 0, 14) }; panel.Children.Add(name);
        var endpoint = candidate == null ? null : new Uri(candidate.Address);
        panel.Children.Add(new TextBlock { Text = endpoint?.IsLoopback == true ? "本机连接地址" : "服务器地址" });
        var address = new TextBox { Text = binding?.Address ?? candidate?.Address ?? "", Margin = new Thickness(0, 6, 0, 14) };
        panel.Children.Add(address);
        panel.Children.Add(new TextBlock { Text = "可信局域网可用 http://内网IP:端口，公网请使用 HTTPS 地址。", TextWrapping = TextWrapping.Wrap });
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10) }; panel.Children.Add(error);
        var buttons = new DockPanel();
        var test = new Button { Content = "连接诊断", Padding = new Thickness(14, 8, 14, 8), Visibility = diagnose == null ? Visibility.Collapsed : Visibility.Visible };
        test.Click += (_, _) => diagnose?.Invoke(this, address.Text);
        buttons.Children.Add(test);
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
        var confirm = new Button { Content = "保存并连接", IsDefault = true, Padding = new Thickness(16, 8, 16, 8) };
        var saving = false; Closing += (_, e) => { if (saving) e.Cancel = true; };
        confirm.Click += async (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("请填写服务器名称。");
                var normalized = WorkspaceProtocol.NormalizeAddress(address.Text); saving = true; test.IsEnabled = confirm.IsEnabled = cancel.IsEnabled = false; error.Text = "正在核对服务器…";
                await save(name.Text.Trim(), normalized); saving = false; DialogResult = true;
            }
            catch (Exception ex)
            {
                error.Text = ServerDiagnosis.Explain(ex, address.Text);
            }
            finally { saving = false; test.IsEnabled = confirm.IsEnabled = cancel.IsEnabled = true; }
        };
        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        actions.Children.Add(cancel); actions.Children.Add(confirm); buttons.Children.Add(actions); panel.Children.Add(buttons); Content = panel;
    }
}
