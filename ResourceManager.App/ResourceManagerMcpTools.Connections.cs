using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_list_server_directory", ReadOnly = true),
     Description("列出客户端的已保存服务器和局域网发现结果，含来源、连接状态和错误。已保存使用 serverId，尚未连接的使用 serverIdentity。")]
    public static Task<string> ListServerDirectory() =>
        Call("list_server_directory");

    [McpServerTool(Name = "resource_manager_discover_servers", Destructive = false),
     Description("按客户端设置刷新局域网服务器，未绑定时沿用当前用户的自动连接偏好。")]
    public static Task<string> DiscoverServers() =>
        Call("discover_servers");

    [McpServerTool(Name = "resource_manager_add_server", Destructive = false),
     Description("按完整地址添加并启动连接。仅可信内网可用 HTTP，公网使用 HTTPS。连接后会按我的发布的授权范围同步目录。")]
    public static Task<string> AddServer(string name, string address) =>
        Call("add_server", new { name, address });

    [McpServerTool(Name = "resource_manager_edit_server", Destructive = false),
     Description("修改已保存服务器的显示名或地址并重连。新地址必须通过原服务器身份核对。")]
    public static Task<string> EditServer(string serverId, string? name = null, string? address = null) =>
        Call("edit_server", new { serverId, name, address });

    [McpServerTool(Name = "resource_manager_connect_server", Destructive = false),
     Description("连接或重连已保存的服务器，连接新发现的服务器请传 list_server_directory 的 serverIdentity。会按用户的发布权限同步目录。")]
    public static Task<string> ConnectServer(string serverId) =>
        Call("connect_server", new { serverId });

    [McpServerTool(Name = "resource_manager_remove_server", Destructive = true),
     Description("断开并从本机移除服务器绑定及该绑定的发布选择，保留本地发布和服务器原件。")]
    public static Task<string> RemoveServer(string serverId) =>
        Call("remove_server", new { serverId });

    [McpServerTool(Name = "resource_manager_diagnose_server", ReadOnly = true),
     Description("按客户端连接诊断逐步检查资源管理器服务器地址，只有匹配已有连接时才检查会话。")]
    public static Task<string> DiagnoseServer(string address) =>
        Call("diagnose_server", new { address });

    [McpServerTool(Name = "resource_manager_list_notices", ReadOnly = true),
     Description("只查看当前设备到期且尚未确认的定时提醒，返回 id、number 和允许的延时分钟数。不会标已读。")]
    public static Task<string> ListNotices(string serverId) =>
        Call("list_notices", new { serverId });

    [McpServerTool(Name = "resource_manager_acknowledge_notice", Destructive = false),
     Description("代本人确认指定的这一次定时提醒，关闭对应弹窗。需用户明确要求，读取提醒不用确认。")]
    public static Task<string> AcknowledgeNotice(string serverId, string noticeId, int number) =>
        Call("acknowledge_notice", new { serverId, noticeId, number });

    [McpServerTool(Name = "resource_manager_snooze_notice", Destructive = false),
     Description("暂时隐藏本人的指定提醒，按发信方允许的时长稍后再提醒。不能改变提醒计划或确认其他人的提醒。")]
    public static Task<string> SnoozeNotice(string serverId, string noticeId, int number) =>
        Call("snooze_notice", new { serverId, noticeId, number });
}
