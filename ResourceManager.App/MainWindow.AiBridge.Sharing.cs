using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private async Task<AiBridgeResponse> SharingActionAsync(string command, JsonElement args, CancellationToken token)
    {
        if (command == "list_resource_reminders")
            return new(true, Data: new { reminders = openReminders.Values.Select(r => new
            {
                deviceId = r.Delivery.Sender.DeviceId, r.Delivery.Sender.Nickname, r.Delivery.SentUtc,
                resource = ResourceInfo(r.Delivery.Resource)
            }).ToArray() });

        var deviceId = Required(args, "deviceId", 100);
        if (store.GetPeer(deviceId) is not { } peer) return new(false, "device_not_found");
        if (command is "get_message_image" or "save_sent_image")
        {
            var outgoing = command == "save_sent_image" || RequiredBool(args, "outgoing");
            var messageId = Required(args, "messageId", 100);
            var message = store.GetChatMessage(deviceId, messageId, outgoing);
            if (message == null || !ChatImageService.IsImageMessage(message)) return new(false, "image_message_not_found");
            if (command == "save_sent_image")
            {
                var source = ChatImages.GetOutgoingResource(message);
                var directory = Required(args, "targetDirectory", 2048);
                if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
                    return new(false, "existing_absolute_target_directory_required");
                var fileName = Optional(args, "fileName", 255);
                if (fileName != null && !StoredPaths.Valid(fileName)) return new(false, "保存文件名无效。");
                var path = await SaveSentChatImageAsync(source, new(directory, fileName), token);
                return new(true, Data: new { deviceId, messageId, path });
            }
            var bitmap = OptionalBool(args, "original") == true
                ? await ChatImages.LoadOriginalAsync(message, token) : await ChatImages.LoadThumbnailAsync(message, token);
            ChatImages.ValidateMessage(message);
            var bytes = await Task.Run(() =>
            {
                using var output = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(output);
                if (output.Length > ChatImageService.MaxImageBytes)
                    throw new InvalidDataException("图片预览过大，请使用缩略图或下载原件。");
                return output.ToArray();
            }, token);
            ChatImages.ValidateMessage(message);
            return new(true, Data: new { bytes });
        }
        if (command == "mute_resource_reminders")
        {
            reminders.Mute(deviceId, RequiredBool(args, "muted") ? TimeSpan.FromHours(1) : TimeSpan.Zero);
            return new(true, Data: new { deviceId, muted = reminders.IsMuted(deviceId) });
        }
        var resourceId = Required(args, "resourceId", 100);
        if (command == "send_resource_reminder")
        {
            var source = store.GetResource(resourceId);
            if (source == null || !catalog.Describe(source).Available) return new(false, "publication_unavailable");
            var capabilities = store.GetPeerCapabilities(deviceId);
            if (capabilities.Contains(NodeDefaults.ChatCapability))
            {
                var message = chat.QueueResource(deviceId, resourceId);
                RefreshChatConversations();
                if (SelectedChatPeerId == deviceId) RefreshChatTimeline();
                _ = PumpChatSafeAsync();
                return new(true, Data: new { deviceId, resourceId, message.MessageId, state = "Queued" });
            }
            if (!capabilities.Contains(NodeDefaults.ReminderCapability) || peerStatus.GetValueOrDefault(deviceId) != "在线")
                return new(false, "reminder_device_unavailable");
            var reminder = new ResourceReminderRequest(NodeDefaults.ReminderCapability, Guid.NewGuid().ToString("N"),
                store.GetSettings().Profile.DeviceId, resourceId, source.Name, source.Kind, source.Note, DateTimeOffset.UtcNow);
            var receipt = await client.SendReminderAsync(peer, reminder, token);
            return receipt.Accepted
                ? new(true, Data: new { deviceId, resourceId, state = "Accepted" })
                : new(false, receipt.Reason ?? "reminder_rejected");
        }
        if (!openReminders.TryGetValue((deviceId, resourceId), out var active)) return new(false, "reminder_not_found");
        if (command == "dismiss_resource_reminder")
        {
            active.Window.Close();
            return new(true, Data: new { deviceId, resourceId, dismissed = true });
        }
        if (command != "download_reminder_resource") return new(false, "unsupported_command");
        var target = Required(args, "targetDirectory", 2048);
        if (!Path.IsPathFullyQualified(target) || !Directory.Exists(target))
            return new(false, "existing_absolute_target_directory_required");
        var item = await client.GetResourceAsync(peer, resourceId, token);
        if (item is not { Available: true } || item.Id != resourceId) return new(false, "resource_unavailable");
        var job = downloader.CreateJob(peer, item, target, Optional(args, "fileName", 255));
        QueueDownload(job.Id, animate: false);
        if (openReminders.GetValueOrDefault((deviceId, resourceId)).Window == active.Window) active.Window.Close();
        return new(true, Data: DownloadInfo(job.Id));
    }
}
