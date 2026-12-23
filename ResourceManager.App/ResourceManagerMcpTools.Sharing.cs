using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_get_message_image", ReadOnly = true),
     Description("按当前聊天记录和权限读取图片，默认缩略图，original=true 读取清晰图。原文件另存请用 download_message_resource 或 save_sent_image。")]
    public static async Task<CallToolResult> GetMessageImage(string deviceId, string messageId, bool outgoing, bool original = false,
        CancellationToken cancellationToken = default)
    {
        var result = await BridgeResult("get_message_image", new { deviceId, messageId, outgoing, original }, cancellationToken);
        return new() { Content = [ImageContentBlock.FromBytes(result.GetProperty("bytes").GetBytesFromBase64(), "image/png")] };
    }

    [McpServerTool(Name = "resource_manager_save_sent_image", Destructive = false),
     Description("将本人已发的聊天图片另存到现有本机目录，遇到同名文件自动避让。")]
    public static Task<string> SaveSentImage(string deviceId, string messageId, string targetDirectory, string? fileName = null) =>
        Call("save_sent_image", new { deviceId, messageId, targetDirectory, fileName });

    [McpServerTool(Name = "resource_manager_send_resource_reminder", Destructive = false),
     Description("按客户端的发送提醒功能向选定设备分享本人已发布资源。新版设备加入聊天队列，旧版设备在线时发送一次即时提醒。须明确收件人和资源。")]
    public static Task<string> SendResourceReminder(string deviceId, string resourceId) =>
        Call("send_resource_reminder", new { deviceId, resourceId });

    [McpServerTool(Name = "resource_manager_list_resource_reminders", ReadOnly = true),
     Description("查看本机当前仍然打开的旧版资源提醒。持久资源卡片用 list_messages，定时提醒用 list_notices。")]
    public static Task<string> ListResourceReminders() =>
        Call("list_resource_reminders");

    [McpServerTool(Name = "resource_manager_dismiss_resource_reminder", Destructive = false),
     Description("关闭当前对应的旧版资源提醒。")]
    public static Task<string> DismissResourceReminder(string deviceId, string resourceId) =>
        Call("dismiss_resource_reminder", new { deviceId, resourceId });

    [McpServerTool(Name = "resource_manager_mute_resource_reminders", Destructive = false),
     Description("将这个设备的旧版即时资源提醒静音一小时或解除静音。聊天请使用 mute_conversation。")]
    public static Task<string> MuteResourceReminders(string deviceId, bool muted) =>
        Call("mute_resource_reminders", new { deviceId, muted });

    [McpServerTool(Name = "resource_manager_download_reminder_resource", Destructive = false),
     Description("按当前收到的旧版即时提醒下载资源，校验原资源后创建本机下载任务。")]
    public static Task<string> DownloadReminderResource(string deviceId, string resourceId, string targetDirectory, string? fileName = null) =>
        Call("download_reminder_resource", new { deviceId, resourceId, targetDirectory, fileName });
}
