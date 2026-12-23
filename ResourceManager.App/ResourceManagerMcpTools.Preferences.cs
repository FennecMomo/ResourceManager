using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_get_settings", ReadOnly = true),
     Description("读取当前用户的昵称、监听端口、头像状态、开机自启、关窗到托盘、服务器自动连接和未保存编辑标志。")]
    public static Task<string> GetSettings() =>
        Call("get_settings");

    [McpServerTool(Name = "resource_manager_update_settings", Destructive = false),
     Description("只更新指定的客户端设置。改端口会重新连接，头像传本机图片绝对路径，clearAvatar 用来清除头像。有未保存编辑时保护原稿。pendingProfileServers 中的连接还未同步个人资料，先从 list_servers 核对再进行后续操作。")]
    public static Task<string> UpdateSettings(string? nickname = null, int? listenPort = null, bool? closeToTray = null, bool? autoStart = null, bool? autoConnectServer = null, string? avatarPath = null, bool clearAvatar = false) =>
        Call("update_settings", new { nickname, listenPort, closeToTray, autoStart, autoConnectServer, avatarPath, clearAvatar });

    [McpServerTool(Name = "resource_manager_get_storage", ReadOnly = true),
     Description("查看当前及上次存储目录、磁盘空间、已统计的程序占用和迁移状态。旧目录里可能有引用原件，不能自动清理。")]
    public static Task<string> GetStorage() =>
        Call("get_storage");

    [McpServerTool(Name = "resource_manager_migrate_storage", Destructive = true),
     Description("按用户明确要求迁移本机全部资料到空目录并重启客户端。用 get_storage 核对原目录。重启后再次核对迁移结果，保留旧目录。")]
    public static Task<string> MigrateStorage(string targetDirectory, string expectedCurrentDirectory) =>
        Call("migrate_storage", new { targetDirectory, expectedCurrentDirectory });

    [McpServerTool(Name = "resource_manager_list_gateways", ReadOnly = true),
     Description("读取用户已保存的路由器入口、扫描状态和已关联设备。")]
    public static Task<string> ListGateways() =>
        Call("list_gateways");

    [McpServerTool(Name = "resource_manager_save_gateway", Destructive = false),
     Description("添加路由器入口或按 gatewayId 修改名称、WAN IPv4 地址。需要更新设备时再调用 refresh_gateway。")]
    public static Task<string> SaveGateway(string name, string wanIp, string? gatewayId = null) =>
        Call("save_gateway", new { name, wanIp, gatewayId });

    [McpServerTool(Name = "resource_manager_remove_gateway", Destructive = true),
     Description("移除本机保存的指定路由器入口和关联端点缓存。")]
    public static Task<string> RemoveGateway(string gatewayId) =>
        Call("remove_gateway", new { gatewayId });

    [McpServerTool(Name = "resource_manager_refresh_gateway", Destructive = false),
     Description("按客户端既有发现规则刷新指定的已保存入口，可用 list_gateways 跟踪。")]
    public static Task<string> RefreshGateway(string gatewayId) =>
        Call("refresh_gateway", new { gatewayId });

    [McpServerTool(Name = "resource_manager_cancel_gateway_refresh", Destructive = false),
     Description("取消当前正在进行的路由器入口刷新。")]
    public static Task<string> CancelGatewayRefresh() =>
        Call("cancel_gateway_refresh");

    [McpServerTool(Name = "resource_manager_get_router", ReadOnly = true),
     Description("读取本机当前路由器、WAN 地址和本客户端已有的端口映射。")]
    public static Task<string> GetRouter() =>
        Call("get_router");

    [McpServerTool(Name = "resource_manager_remove_router_mapping", Destructive = true),
     Description("移除当前路由器上的本客户端外部端口映射。仅对当前用户客户端维护的映射生效。")]
    public static Task<string> RemoveRouterMapping() =>
        Call("remove_router_mapping");
}
