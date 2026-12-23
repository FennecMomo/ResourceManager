using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_get_stored_permission", ReadOnly = true),
     Description("从服务器核对本人上传副本的当前权限和允许的设备。")]
    public static Task<string> GetStoredPermission(string serverId, string resourceId) =>
        Call("get_stored_permission", new { serverId, resourceId });

    [McpServerTool(Name = "resource_manager_set_device_note", Destructive = false),
     Description("设置设备的本机备注，空字符串清除备注。")]
    public static Task<string> SetDeviceNote(string deviceId, string note) =>
        Call("set_device_note", new { deviceId, note });

    [McpServerTool(Name = "resource_manager_remove_device", Destructive = true),
     Description("从本机移除设备和该设备的备注、收藏、白名单与 AI 授权。明确选择是否一并删除聊天历史，未送达消息会取消。")]
    public static Task<string> RemoveDevice(string deviceId, bool deleteChatHistory) =>
        Call("remove_device", new { deviceId, deleteChatHistory });

    [McpServerTool(Name = "resource_manager_refresh_publications", ReadOnly = true),
     Description("刷新本机发布列表及文件可用状态。")]
    public static Task<string> RefreshPublications() =>
        Call("refresh_publications");

    [McpServerTool(Name = "resource_manager_get_publication_permissions", ReadOnly = true),
     Description("查看分组或发布资源的配置权限、生效权限、继承来源及各服务器发布范围。kind 为 group 或 resource，id 来自 list_publications。")]
    public static Task<string> GetPublicationPermissions(string kind, string id) =>
        Call("get_publication_permissions", new { kind, id });

    [McpServerTool(Name = "resource_manager_create_group", Destructive = false),
     Description("在我的发布中新建分组，省略 parentId 时在顶层创建。")]
    public static Task<string> CreateGroup(string name, string? parentId = null) =>
        Call("create_group", new { name, parentId });

    [McpServerTool(Name = "resource_manager_rename_group", Destructive = false),
     Description("重命名我的发布分组，保留上级和已有权限。")]
    public static Task<string> RenameGroup(string groupId, string name) =>
        Call("rename_group", new { groupId, name });

    [McpServerTool(Name = "resource_manager_move_group", Destructive = false),
     Description("移动我的发布分组及子树，省略 parentId 移到顶层。继承范围会随上级变化。")]
    public static Task<string> MoveGroup(string groupId, string? parentId = null) =>
        Call("move_group", new { groupId, parentId });

    [McpServerTool(Name = "resource_manager_delete_group", Destructive = true),
     Description("删除分组及其全部子分组。revokePublications=false 将资源移入默认组，true 一并撤销发布并清理受管副本。先核对受影响资源及默认组权限。")]
    public static Task<string> DeleteGroup(string groupId, bool revokePublications) =>
        Call("delete_group", new { groupId, revokePublications });

    [McpServerTool(Name = "resource_manager_remove_download", Destructive = true),
     Description("停止并移除下载记录，保留本地成品，仅清理该任务可核对的临时文件。")]
    public static Task<string> RemoveDownload(string jobId) =>
        Call("remove_download", new { jobId });

    [McpServerTool(Name = "resource_manager_remove_upload", Destructive = true),
     Description("删除本人上传任务和对应服务器临时文件或已上传副本，保留本机源文件。")]
    public static Task<string> RemoveUpload(string serverId, string jobId) =>
        Call("remove_upload", new { serverId, jobId });

    [McpServerTool(Name = "resource_manager_mark_conversation_read", Destructive = false),
     Description("将指定聊天会话标为已读，按客户端逻辑更新回执。")]
    public static Task<string> MarkConversationRead(string deviceId) =>
        Call("mark_conversation_read", new { deviceId });

    [McpServerTool(Name = "resource_manager_clear_conversation", Destructive = true),
     Description("清空指定会话的本机历史、待发送消息和私发副本，保留对方记录与已下载文件。")]
    public static Task<string> ClearConversation(string deviceId) =>
        Call("clear_conversation", new { deviceId });

    [McpServerTool(Name = "resource_manager_cancel_message", Destructive = true),
     Description("取消本人排队消息或撤销本人已私发的资源，后者会停止提供下载并清理受管副本。")]
    public static Task<string> CancelMessage(string deviceId, string messageId) =>
        Call("cancel_message", new { deviceId, messageId });

    [McpServerTool(Name = "resource_manager_cancel_private_resource_operation", Destructive = false),
     Description("取消正在准备的私发文件或文件夹。已发出的私发资源改用 cancel_message。")]
    public static Task<string> CancelPrivateResourceOperation(string operationId) =>
        Call("cancel_private_resource_operation", new { operationId });

    [McpServerTool(Name = "resource_manager_clean_private_copies", Destructive = true),
     Description("清理本机失去记录的私发残留，保留有消息记录的有效附件。")]
    public static Task<string> CleanPrivateCopies() =>
        Call("clean_private_copies");

    [McpServerTool(Name = "resource_manager_get_message_resource", ReadOnly = true),
     Description("核对聊天资源卡片、图片或私发文件。返回本人已发文件的本地路径，或接收资源的可下载状态。")]
    public static Task<string> GetMessageResource(string deviceId, string messageId, bool outgoing) =>
        Call("get_message_resource", new { deviceId, messageId, outgoing });

    [McpServerTool(Name = "resource_manager_download_message_resource", Destructive = false),
     Description("下载收到的图片、资源卡片或私发资源。目标为已有绝对目录，fileName 可用于另存为，仍按接收设备授权检查。")]
    public static Task<string> DownloadMessageResource(string deviceId, string messageId, string targetDirectory, string? fileName = null) =>
        Call("download_message_resource", new { deviceId, messageId, targetDirectory, fileName });
}
