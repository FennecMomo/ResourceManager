using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_list_websites", ReadOnly = true, OpenWorld = true),
     Description("列出或搜索服务器网站、地址、类型、修订号和管理权限。serverId 用 list_servers 返回的绑定 id。只读目录，不访问网页。")]
    public static Task<string> ListWebsites(string serverId, string query = "", int offset = 0, int limit = 20,
        CancellationToken cancellationToken = default) =>
        Call("list_websites", new { serverId, query, offset, limit }, cancellationToken);

    [McpServerTool(Name = "resource_manager_check_website", ReadOnly = true, OpenWorld = true),
     Description("从当前客户端检查已发布网站的入口，返回地址、运行情况和 HTTP 探测结果。websiteId 取自 list_websites。不启动浏览器，不携带服务器凭据。")]
    public static Task<string> CheckWebsite(string serverId, string websiteId,
        CancellationToken cancellationToken = default) =>
        Call("check_website", new { serverId, websiteId }, cancellationToken);

    [McpServerTool(Name = "resource_manager_publish_website", Destructive = false, OpenWorld = true),
     Description("将其他设备可访问的已有 HTTP 或 HTTPS 网址发布到服务器网站列表。只登记链接，发布者留空。")]
    public static Task<string> PublishWebsite(string serverId, string name, string address, string description = "",
        CancellationToken cancellationToken = default) =>
        Call("publish_website", new { serverId, name, address, description }, cancellationToken);

    [McpServerTool(Name = "resource_manager_deploy_website", Destructive = false, OpenWorld = true),
     Description("新建服务器托管网站并启动。path 为本机静态站或签名的 Windows x64 自包含后端 ZIP 绝对路径，最大 256 MiB。只上传用户指定且已核对的包。")]
    public static Task<string> DeployWebsite(string serverId, string name, string path, string description = "",
        CancellationToken cancellationToken = default) =>
        Call("deploy_website", new { serverId, name, path, description }, cancellationToken);

    [McpServerTool(Name = "resource_manager_update_website", Destructive = true, OpenWorld = true),
     Description("创建条目的设备可修改网站名称、说明或已有网址。未传字段保留，说明可传空字符串清除。不能更改托管网站的地址。revision 取自最新列表。")]
    public static Task<string> UpdateWebsite(string serverId, string websiteId, int revision,
        string? name = null, string? description = null, string? address = null,
        CancellationToken cancellationToken = default) =>
        Call("update_website", new { serverId, websiteId, revision, name, description, address }, cancellationToken);

    [McpServerTool(Name = "resource_manager_replace_website_package", Destructive = true, OpenWorld = true),
     Description("发布者替换托管网站的同类型 ZIP 并重启，保留原网址和数据目录。path 传本机绝对路径。先查 list_websites 的 revision 和类型。")]
    public static Task<string> ReplaceWebsitePackage(string serverId, string websiteId, int revision, string path,
        CancellationToken cancellationToken = default) =>
        Call("replace_website_package", new { serverId, websiteId, revision, path }, cancellationToken);

    [McpServerTool(Name = "resource_manager_remove_website", Destructive = true, OpenWorld = true),
     Description("仅在明确要求时撤下本机可管理的条目。外部网站继续运行，托管网站会停止服务。先查 list_websites 核对 websiteId 与 revision。")]
    public static Task<string> RemoveWebsite(string serverId, string websiteId, int revision,
        CancellationToken cancellationToken = default) =>
        Call("remove_website", new { serverId, websiteId, revision }, cancellationToken);
}
