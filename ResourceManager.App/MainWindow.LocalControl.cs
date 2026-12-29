using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private bool HasLibraryEdits => Projects.Locked || libraryEditing || libraryNaming || !string.IsNullOrWhiteSpace(LibraryMessage.Text);
    private bool HasPendingClientEdits => HasLibraryEdits || Sites.HasDraft || Tools.HasDrafts || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation;

    internal Task<LocalControlResponse> HandleLocalControlAsync(LocalControlRequest request, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => request.Command switch
        {
            "connectLan" => ConnectLanFromControlAsync(request, token),
            "diagnoseServer" => DiagnoseFromControlAsync(request, token),
            _ => Task.FromResult(HandleLocalControl(request))
        }, System.Windows.Threading.DispatcherPriority.Background, token).Task.Unwrap();

    private async Task<LocalControlResponse> DiagnoseFromControlAsync(LocalControlRequest request, CancellationToken token)
    {
        if (exiting || workspaceClient == null) return new(false, "client_not_ready");
        // Only an existing server may be checked. The pipe cannot supply arbitrary network destinations.
        var row = string.IsNullOrEmpty(request.ServerId)
            ? Servers.FirstOrDefault(r => r.Status == "在线") ?? ServerList.SelectedItem as ServerTabRow
            : ServerDirectory.FirstOrDefault(r => r.Binding.ServerId == request.ServerId || r.Binding.Id == request.ServerId);
        if (row == null || request.ServerAddress != null) return new(false, "unknown_server");
        var context = DiagnosisContext(row.Address);
        var report = await ServerDiagnosis.RunAsync(row.Address, context.Binding, context.Session, _ => { }, token);
        return new(true, Data: new { report.Failed, report.Summary, report.CopyText });
    }

    private async Task<LocalControlResponse> ConnectLanFromControlAsync(LocalControlRequest request, CancellationToken token)
    {
        if (exiting || !node.IsRunning || workspaceClient == null) return new(false, "client_not_ready");
        if (editingServer || changingServer || HasLibraryEdits || Sites.HasDraft || Sites.Saving || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation)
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
            var candidate = (await ProbeServersAsync(matches, deadline.Token)).FirstOrDefault(s => s.Verified && s.Address == address);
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
        var unsaved = HasPendingClientEdits;
        var state = new
        {
            protocol = 1,
            processId = Environment.ProcessId,
            executable = Environment.ProcessPath,
            version = AppVersion,
            gitRuntime = GitTools.Runtime,
            dataDirectory = store.DataDirectory,
            ready = node.IsRunning,
            exiting,
            windowVisible = IsVisible,
            page = Tabs.SelectedIndex,
            unsavedSettings = unsaved,
            unreadChatMessages = chatUnreadCount,
            chatTrayFlashing = chatFlashing,
            preparingPrivateResource = preparingChatResource || preparingChatClipboardImage,
            publishingResources = publishing || Sites.Saving || Projects.Busy || libraryTransfers > 0,
            editingServer = editingServer || changingServer,
            servers = Servers.Count,
            connectedServers = Servers.Count(s => s.Status == "在线"),
            activeDownloads = activeDownloads.Count,
            activeUploads = activeUploads.Count + libraryTransfers + (Sites.BridgeWriter == null ? 0 : 1),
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
        if (publishing || Sites.Saving || libraryTransfers > 0) return new(false, "publishing_resources", state);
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
