using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    internal Task<LocalControlResponse> HandleLocalControlAsync(LocalControlRequest request, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => request.Command == "connectLan"
            ? ConnectLanFromControlAsync(request, token)
            : Task.FromResult(HandleLocalControl(request)), System.Windows.Threading.DispatcherPriority.Background, token).Task.Unwrap();

    private async Task<LocalControlResponse> ConnectLanFromControlAsync(LocalControlRequest request, CancellationToken token)
    {
        if (exiting || !node.IsRunning || workspaceClient == null) return new(false, "client_not_ready");
        if (editingServer || changingServer || libraryEditing || libraryNaming || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation)
            return new(false, "client_busy");
        if (!Guid.TryParse(request.ServerId, out var expected) ||
            !Uri.TryCreate(request.ServerAddress, UriKind.Absolute, out var endpoint) ||
            !WorkspaceProtocol.CanUseHttp(endpoint) || endpoint.IsLoopback)
            return new(false, "invalid_lan_target");

        changingServer = true;
        automaticJoin?.Cancel();
        try
        {
            var address = WorkspaceProtocol.NormalizeAddress(request.ServerAddress!);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var found = await FeedbackServerDiscovery.DiscoverAsync(cancellationToken: deadline.Token, allInterfaces: true);
            var matches = found.Where(ad => ad.Address == endpoint.Host && ad.ApiPort == endpoint.Port &&
                Guid.TryParse(ad.ServerId, out var id) && id == expected);
            var candidate = (await ProbeServersAsync(matches, deadline.Token)).FirstOrDefault(s => s.Address == address);
            if (candidate == null) return new(false, "server_not_discovered");
            var row = await AddDiscoveredServerAsync(candidate, candidate.Name, address, false, deadline.Token);
            return new(true, Data: new { row.Binding.Id, row.Binding.ServerId, row.Name, row.Address });
        }
        catch (OperationCanceledException) { return new(false, "server_timeout"); }
        catch (Exception ex) { return new(false, ex.Message); }
        finally { changingServer = false; }
    }

    private LocalControlResponse HandleLocalControl(LocalControlRequest request)
    {
        var unsaved = libraryEditing || libraryNaming || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation;
        var state = new
        {
            protocol = 1,
            processId = Environment.ProcessId,
            executable = Environment.ProcessPath,
            version = AppVersion,
            dataDirectory = store.DataDirectory,
            ready = node.IsRunning,
            exiting,
            windowVisible = IsVisible,
            page = Tabs.SelectedIndex,
            unsavedSettings = unsaved,
            unreadChatMessages = chatUnreadCount,
            chatTrayFlashing = chatFlashing,
            preparingPrivateResource = preparingChatResource || preparingChatClipboardImage,
            publishingResources = publishing,
            editingServer = editingServer || changingServer,
            servers = Servers.Count,
            connectedServers = Servers.Count(s => s.Status == "在线"),
            activeDownloads = activeDownloads.Count,
            activeUploads = activeUploads.Count,
            publishedResources = store.GetResources().Count,
            peers = store.GetPeers().Count,
            aiRequests = aiRequests.ListLocal().Count(s => s.State is "AwaitingApproval" or "Running" or "Sending"),
            aiCodexConfigured = System.IO.File.Exists(store.GetAiCodexExecutable()),
            status = StatusText.Text
        };
        if (request.Command == "status") return new(true, Data: state);
        if (request.Command != "shutdown") return new(false, "unsupported_command");
        if (exiting) return new(true, Data: state);
        if (unsaved) return new(false, "unsaved_settings", state);
        if (preparingChatResource || preparingChatClipboardImage) return new(false, "preparing_private_resource", state);
        if (editingServer || changingServer) return new(false, "editing_server", state);
        if (publishing) return new(false, "publishing_resources", state);
        return new(true, Data: state)
        {
            AfterResponse = () => Dispatcher.BeginInvoke(async () =>
            {
                try { await ExitAsync(); }
                catch (Exception ex) { AppLog.Write("本机控制通道退出失败", ex); }
            })
        };
    }
}
