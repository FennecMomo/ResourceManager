using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    internal Task<LocalControlResponse> HandleLocalControlAsync(LocalControlRequest request, CancellationToken token) =>
        Dispatcher.InvokeAsync(() => HandleLocalControl(request), System.Windows.Threading.DispatcherPriority.Background, token).Task;

    private LocalControlResponse HandleLocalControl(LocalControlRequest request)
    {
        var unsaved = libraryEditing || HasUnsavedSettings || savingSettings || resolvingSettingsNavigation;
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
