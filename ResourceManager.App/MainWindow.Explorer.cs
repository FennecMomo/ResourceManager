using System.IO;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim explorerActions = new(1, 1);

    internal async Task HandleExplorerFileActionAsync(ExplorerFileAction action)
    {
        // Dispatcher callbacks may re-enter while a modal dialog is open. Process each accepted action in order.
        await explorerActions.WaitAsync();
        try
        {
            if (exiting) return;
            ShowWindow();
            if (!File.Exists(action.Path) && !Directory.Exists(action.Path))
            {
                SetStatus("要递交的文件或文件夹已不存在，或当前无法访问。");
                return;
            }

            if (action.Command == ExplorerFileAction.Publish)
            {
                if (publishing) { SetStatus("请等待当前发布完成后重试。"); return; }
                if (!await CanNavigateFromSettingsAsync(1)) return;
                SetSettingsNavigationPage(1);
                currentPageIndex = 1;
                UpdatePageHeader();
                RefreshLocalView();
                await ConfirmPublicationAsync([action.Path]);
                return;
            }

            if (preparingChatResource || preparingChatClipboardImage)
            {
                SetStatus("请等待当前聊天文件处理完成后重试。");
                return;
            }

            var notes = store.GetPeerNotes();
            var recipients = store.GetPeers()
                .Where(peer => store.GetPeerCapabilities(peer.DeviceId).Contains(NodeDefaults.PrivateResourceCapability, StringComparer.Ordinal))
                .Select(peer =>
                {
                    var note = notes.GetValueOrDefault(peer.DeviceId);
                    var name = string.IsNullOrWhiteSpace(note) ? peer.Nickname : $"{peer.Nickname}（{note}）";
                    var status = $"{peer.Ip}:{peer.Port} · {peerStatus.GetValueOrDefault(peer.DeviceId, "未检查")}";
                    return new ChatConversationRow(peer.DeviceId, name, status, 0);
                })
                .OrderBy(peer => peer.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (recipients.Length == 0) { SetStatus("请先连接一台支持私发文件的设备。"); return; }
            var dialog = new PublishModeDialog(Path.GetFileName(Path.TrimEndingDirectorySeparator(action.Path)), recipients)
                { Owner = this, Icon = Icon };
            if (dialog.ShowDialog() != true || dialog.SelectedRecipient is not { } recipient) return;
            if (!await OpenChatNotificationAsync(recipient)) return;
            if (!CanSendPrivateFiles(recipient) || preparingChatClipboardImage)
            {
                SetStatus("收件设备已不可用，或正在准备另一项私发文件，请重试。");
                return;
            }
            await SendPrivateChatBatchAsync(recipient, [action.Path], dialog.SelectedMode);
        }
        catch (Exception ex)
        {
            AppLog.Write("处理 Windows 文件右键操作失败", ex);
            SetStatus($"右键操作失败：{ex.Message}");
        }
        finally { explorerActions.Release(); }
    }
}
