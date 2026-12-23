using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.Http;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    public ObservableCollection<ServerTabRow> ServerDirectory { get; } = [];
    private bool selectingServer, userSelectedServer, deferAutomaticJoin;
    private Task? serverScanTask;
    private CancellationTokenSource? automaticJoin;
    private bool CanChooseServerAutomatically => AutoConnectServers && Servers.Count == 0 && !exiting &&
        !deferAutomaticJoin && !userSelectedServer && !editingServer && !changingServer;
    private ServerTabRow[] discoveredServers = [];

    private sealed record DeviceSourceEntry(string Name, ServerTabRow? Server);

    private void RefreshDeviceSources()
    {
        var selected = (DeviceSource.SelectedItem as DeviceSourceEntry)?.Server;
        var choices = Servers.Select(s => new DeviceSourceEntry("服务器 · " + s.Name, s))
            .Prepend(new("直连设备", null)).ToArray();
        DeviceSource.ItemsSource = choices;
        DeviceSource.SelectedItem = choices.FirstOrDefault(c => c.Server == selected) ?? choices[0];
        DeviceSource.Visibility = Servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeviceSourceChanged(object sender, RoutedEventArgs e)
    {
        var server = (DeviceSource.SelectedItem as DeviceSourceEntry)?.Server;
        DirectDevices.Visibility = server == null ? Visibility.Visible : Visibility.Collapsed;
        ServerDevices.Visibility = server == null ? Visibility.Collapsed : Visibility.Visible;
        ServerDevices.DataContext = server;
    }

    private void RefreshServerDirectory()
    {
        var selected = ServerList.SelectedItem as ServerTabRow;
        var offset = ServerDetailsScroll.VerticalOffset;
        selectingServer = true;
        try
        {
            ServerDirectory.Clear();
            foreach (var server in Servers) ServerDirectory.Add(server);
            foreach (var candidate in discoveredServers)
                if (!ServerDirectory.Any(s => s.Binding.ServerId == candidate.Binding.ServerId ||
                    s.Address.Equals(candidate.Address, StringComparison.OrdinalIgnoreCase)))
                    ServerDirectory.Add(candidate);
            var retained = ServerDirectory.FirstOrDefault(s => s.Binding.ServerId == selected?.Binding.ServerId);
            if (retained == null) userSelectedServer = false;
            ServerList.SelectedItem = (userSelectedServer ? retained : null) ??
                Servers.FirstOrDefault(s => s.Status == "在线") ?? retained ?? ServerDirectory.FirstOrDefault();
            if (retained != null && retained == ServerList.SelectedItem)
                ServerDetailsScroll.ScrollToVerticalOffset(offset);
        }
        finally { selectingServer = false; }
    }

    private void ServerSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (ServerInspector == null) return;
        var row = ServerList.SelectedItem as ServerTabRow;
        if (!selectingServer && row != null)
        {
            userSelectedServer = true;
            automaticJoin?.Cancel();
        }
        ServerInspector.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        ServerEmpty.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        ServerDetailsScroll.ScrollToTop();
    }

    private void SelectConnectedServer(ServerTabRow row)
    {
        if (userSelectedServer || ServerList.SelectedItem is ServerTabRow { Status: "在线" }) return;
        selectingServer = true;
        try { ServerList.SelectedItem = row; }
        finally { selectingServer = false; }
    }

    private void OpenServerDirectory()
    {
        userSelectedServer = false;
        if (Servers.FirstOrDefault(s => s.Status == "在线") is { } online)
            SelectConnectedServer(online);
        if (ServerList.SelectedItem is { } selected) ServerList.ScrollIntoView(selected);
        if (IsLoaded) ScanServers();
    }

    private void ScanServers_Click(object sender, RoutedEventArgs e) => ScanServers();

    private void ScanServers()
    {
        if (serverScanTask is { IsCompleted: false } || exiting || !chatDesktopIntegration) return;
        serverScanTask = ScanServersAsync(updateCancellation.Token);
    }

    private async Task ScanServersAsync(CancellationToken token)
    {
        ServerScan.IsEnabled = false;
        ServerScan.Content = "搜索中…";
        ServerScanError.Text = "";
        try
        {
            var found = await FeedbackServerDiscovery.DiscoverAsync(cancellationToken: token, allInterfaces: true, inDiscoveryOrder: true);
            var results = await ProbeServersAsync(found.Where(ad => !Servers.Any(s => s.Binding.ServerId == ad.ServerId)), token);
            if (exiting) return;
            discoveredServers = results;
            RefreshServerDirectory();
            await TryAutoConnectAsync(results, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { ServerScanError.Text = "局域网搜索失败。" + ex.Message; }
        finally { ServerScan.IsEnabled = true; ServerScan.Content = "刷新局域网"; }
    }

    internal async Task TryAutoConnectAsync(IEnumerable<ServerTabRow> candidates, CancellationToken token)
    {
        if (!CanChooseServerAutomatically || automaticJoin != null) return;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        automaticJoin = pending;
        pending.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            foreach (var candidate in candidates)
            {
                if (!CanChooseServerAutomatically || pending.IsCancellationRequested) return;
                if (!candidate.Discovered || !candidate.Verified) continue;
                var endpoint = new Uri(candidate.Address);
                if (endpoint.Scheme != Uri.UriSchemeHttps && !WorkspaceProtocol.CanUseHttp(endpoint)) continue;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(pending.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await AddDiscoveredServerAsync(candidate, candidate.Name, candidate.Address, true, attempt.Token);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or WorkspaceException
                    or System.IO.InvalidDataException or System.Text.Json.JsonException or System.IO.IOException)
                {
                    if (!token.IsCancellationRequested)
                    {
                        candidate.Update("已发现 · 连接失败", ServerDiagnosis.Explain(ex, candidate.Address));
                        AppLog.Write($"无法自动连接服务器 {candidate.Address}", ex);
                    }
                }
            }
        }
        finally { automaticJoin = null; }
    }

    private async Task<ServerTabRow> AddDiscoveredServerAsync(ServerTabRow candidate, string name, string address,
        bool automatic, CancellationToken token)
    {
        var binding = candidate.Binding with
        {
            Id = Guid.NewGuid().ToString("N"), Name = name, Address = WorkspaceProtocol.NormalizeAddress(address), Status = "待连接"
        };
        if (Servers.Any(s => s.Binding.ServerId == binding.ServerId || s.Address == binding.Address))
            throw new ArgumentException("这台服务器已经添加。");

        if (!candidate.Verified)
        {
            // The UDP row is only a hint. Require a fresh, matching service response before sending registration data.
            var info = await workspaceClient!.InspectAsync(binding.Address, token);
            if (info.ServerId != binding.ServerId) throw new InvalidOperationException("该地址返回了其他服务器的身份，请刷新局域网。");
            binding = binding with { PublicKey = info.PublicKey };
        }
        // JoinAsync checks the discovery ID, public key and signed session before saving anything.
        var session = await workspaceClient!.JoinAsync(binding, token);
        var accepted = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (exiting || automatic && !CanChooseServerAutomatically) throw new OperationCanceledException();
            var row = new ServerTabRow(binding, store.GetSettings().Profile.DeviceId) { Session = session };
            store.SaveServerBinding(binding);
            Servers.Add(row);
            if (!automatic) ServerList.SelectedItem = row;
            StartServer(row);
            accepted = true;
            return row;
        }
        finally
        {
            if (!accepted)
            {
                using var leave = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await workspaceClient!.LeaveAsync(binding, session, leave.Token); } catch { }
            }
        }
    }

    internal static async Task<ServerTabRow[]> ProbeServersAsync(IEnumerable<FeedbackServerAdvertisement> advertisements, CancellationToken token = default)
    {
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address.ToString()).ToHashSet();
        using var http = WorkspaceNetwork.CreateClient(TimeSpan.FromSeconds(2), discovery: true);
        // Resolve candidate addresses concurrently, retaining UDP response order regardless of HTTP latency.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        using var slots = new SemaphoreSlim(8);
        var checks = advertisements.Where(f => Guid.TryParse(f.ServerId, out _)).Select(async ad =>
        {
            try { await slots.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) { return null; }
            try { return await ProbeServerAsync(http, ad, local.Contains(ad.Address), deadline.Token); }
            finally { slots.Release(); }
        });
        return (await Task.WhenAll(checks)).OfType<ServerTabRow>().ToArray();
    }

    internal static async Task<ServerTabRow?> ProbeServerAsync(HttpClient http, FeedbackServerAdvertisement ad,
        bool local, CancellationToken token)
    {
        if (!IPAddress.TryParse(ad.Address, out var sender) || sender.AddressFamily != AddressFamily.InterNetwork ||
            ad.ApiPort is < 1 or > 65535 || !Guid.TryParse(ad.ServerId, out _))
            return null;

        Exception? lanFailure = null;
        async Task<WorkspaceCapabilities?> ReadCapabilities(string address)
        {
            try
            {
                var info = await WorkspaceClient.ReadCapabilitiesAsync(http, address, token);
                return info.ServerId == ad.ServerId ? info : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
                or System.IO.IOException or System.IO.InvalidDataException or WorkspaceException)
            {
                if (address.StartsWith("http://", StringComparison.Ordinal)) lanFailure = ex;
                return null;
            }
        }

        // Use the UDP packet's source address, not a name supplied by the advertiser.
        var loopback = local || IPAddress.IsLoopback(sender);
        var api = $"http://{(loopback ? IPAddress.Loopback : sender)}:{ad.ApiPort}";
        if (WorkspaceProtocol.CanUseHttp(new Uri(api)))
        {
            var info = await ReadCapabilities(api);
            if (info != null) return ServerTabRow.Candidate(info, api);
            if (lanFailure == null) return null; // A different server answered. Never display a mislabeled endpoint.
            if (loopback || lanFailure is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or OperationCanceledException)
                return ServerTabRow.Unreachable(ad, api, ServerDiagnosis.Explain(lanFailure, api));
        }

        async Task<ServerTabRow?> CheckHttps(string address)
        {
            var secure = await ReadCapabilities(address);
            return secure != null ? ServerTabRow.Candidate(secure, address) : null;
        }

        if (await CheckHttps($"https://{sender}") is { } proxy) return proxy;
        if (ad.ApiPort != 443 && await CheckHttps($"https://{sender}:{ad.ApiPort}") is { } direct)
            return direct;

        // An advertised DNS name is only a hint. Never use a hostname that points off the sender's address.
        var host = ad.Name;
        if (host is { Length: > 0 and <= 253 } && Uri.CheckHostName(host) == UriHostNameType.Dns)
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
            lookup.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, lookup.Token);
                if (addresses.Length > 0 && addresses.All(a => a.Equals(sender)) &&
                    await CheckHttps($"https://{host}") is { } named) return named;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException) { }
        }
        return lanFailure == null ? null : ServerTabRow.Unreachable(ad, api, ServerDiagnosis.Explain(lanFailure, api));
    }
}
