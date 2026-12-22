using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    public ObservableCollection<ServerTabRow> ServerDirectory { get; } = [];
    private bool scanningServers, selectingServer, userSelectedServer;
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
        if (!selectingServer && row != null) userSelectedServer = true;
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

    private async void ScanServers()
    {
        if (scanningServers || exiting || !chatDesktopIntegration) return;
        scanningServers = true;
        ServerScan.IsEnabled = false;
        ServerScan.Content = "搜索中…";
        ServerScanError.Text = "";
        try
        {
            var found = await FeedbackServerDiscovery.DiscoverAsync(allInterfaces: true);
            var results = await ProbeServersAsync(found.Where(ad => !Servers.Any(s => s.Binding.ServerId == ad.ServerId)));
            if (exiting) return;
            discoveredServers = results;
            RefreshServerDirectory();
        }
        catch (Exception ex) { ServerScanError.Text = "局域网搜索失败。" + ex.Message; }
        finally { scanningServers = false; ServerScan.IsEnabled = true; ServerScan.Content = "刷新局域网"; }
    }

    internal static async Task<ServerTabRow[]> ProbeServersAsync(IEnumerable<FeedbackServerAdvertisement> advertisements)
    {
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address.ToString()).ToHashSet();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 65536 };
        // Only read the public capability document. Joining uses the normal verified workspace transport.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var slots = new SemaphoreSlim(8);
        var checks = advertisements.Where(f => Guid.TryParse(f.ServerId, out _)).Select(async ad =>
        {
            try
            {
                await slots.WaitAsync(deadline.Token);
                try
                {
                    var address = local.Contains(ad.Address) ? $"http://127.0.0.1:{ad.ApiPort}" : ad.BaseUrl.TrimEnd('/');
                    using var response = await http.GetAsync(address + "/api/v1/workspace/capabilities", deadline.Token);
                    if (!response.IsSuccessStatusCode) return null;
                    var info = await response.Content.ReadFromJsonAsync<WorkspaceCapabilities>(deadline.Token);
                    if (info == null || info.Protocol != WorkspaceProtocol.Protocol || info.ServerId != ad.ServerId ||
                        string.IsNullOrWhiteSpace(info.Name) || info.Name.Length > 80 ||
                        string.IsNullOrWhiteSpace(info.PublicKey) || info.PublicKey.Length > 256) return null;
                    return ServerTabRow.Candidate(info, address);
                }
                finally { slots.Release(); }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or System.IO.IOException)
            { return null; }
        });
        return (await Task.WhenAll(checks)).OfType<ServerTabRow>().ToArray();
    }
}
