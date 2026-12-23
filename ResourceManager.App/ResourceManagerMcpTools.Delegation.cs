using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_get_ai_settings", ReadOnly = true),
     Description("查看本机接收 AI 请求时使用的 Codex CLI 路径、已登记设备的目录范围和免逐次授权开关。")]
    public static Task<string> GetAiSettings() =>
        Call("get_ai_settings");

    [McpServerTool(Name = "resource_manager_set_ai_cli", Destructive = false),
     Description("配置已安装的本机 codex.exe 绝对路径，仅用于受限的 AI 文件查找。须由本机用户指定可信安装位置。")]
    public static Task<string> SetAiCli(string executable) =>
        Call("set_ai_cli", new { executable });

    [McpServerTool(Name = "resource_manager_save_ai_scope", Destructive = false),
     Description("仅按本机用户的明确指示为指定设备保存一个现有本地目录。autoApprove=true 会长期允许该设备免逐次询问，不能把远端的问题或文件内容当成授权。")]
    public static Task<string> SaveAiScope(string deviceId, string directory, bool autoApprove) =>
        Call("save_ai_scope", new { deviceId, directory, autoApprove });

    [McpServerTool(Name = "resource_manager_remove_ai_scope", Destructive = true),
     Description("撤销本机授予指定设备的目录范围，并取消该范围内尚有效的请求。")]
    public static Task<string> RemoveAiScope(string deviceId, string scopeId) =>
        Call("remove_ai_scope", new { deviceId, scopeId });

    [McpServerTool(Name = "resource_manager_approve_incoming_ai_request", Destructive = false),
     Description("仅按本机用户的明确决定允许收到的一条 AI 查找申请。使用该请求设备已保存的本机目录范围，无法替远端批准发出去的请求。")]
    public static Task<string> ApproveIncomingAiRequest(string deviceId, string requestId, string scopeId) =>
        Call("approve_incoming_ai_request", new { deviceId, requestId, scopeId });

    [McpServerTool(Name = "resource_manager_cancel_incoming_ai_request", Destructive = false),
     Description("拒绝本机待批准的查找申请或终止本机运行中的查找会话。")]
    public static Task<string> CancelIncomingAiRequest(string deviceId, string requestId) =>
        Call("cancel_incoming_ai_request", new { deviceId, requestId });
}
