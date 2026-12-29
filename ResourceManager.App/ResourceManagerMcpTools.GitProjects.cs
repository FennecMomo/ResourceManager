using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_project_list", ReadOnly = true, OpenWorld = true),
     Description("列出当前设备可见的 Git 项目、成员权限、默认分支、最新提交、修订号和本机工作目录。serverId 使用 list_servers 的绑定 id。支持原名、个人和团队备注、目录、分支或成员检索。directory 精确筛选本机生效目录及下级，空串仅未分类，省略查全部。")]
    public static Task<string> ProjectList(string serverId, string query = "", int offset = 0, int limit = 20,
        string? directory = null, CancellationToken cancellationToken = default) =>
        Call("project_list", new { serverId, query, offset, limit, directory }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_create", Destructive = false, OpenWorld = true),
     Description("新建仅所有者可见的服务器 Git 仓库。可用顶层资源目录 folderId 关联资源，权限独立。接入已有工程时先核对当前分支，再用 project_attach。创建本身不会上传工程。teamAlias、teamDirectory 是共享备注和分类，与关联资源目录 folderId 独立。")]
    public static Task<string> ProjectCreate(string serverId, string name, string description = "", string defaultBranch = "main", string? folderId = null,
        string? teamAlias = null, string? teamDirectory = null, CancellationToken cancellationToken = default) =>
        Call("project_create", new { serverId, name, description, defaultBranch, folderId, teamAlias, teamDirectory }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_organize", Destructive = true, OpenWorld = true),
     Description("设置 Git 项目备注名或分类。scope 必填 personal 仅本机、team 全体成员可见。团队更改需最新 organizationRevision 和项目管理权限。遗漏字段保留，alias 空串清除，directory 用 / 分级、空串设为未分类，个人目录传 inheritDirectory=true 恢复跟随团队。原仓库名和远程不变。")]
    public static Task<string> ProjectOrganize(string serverId, string projectId, string scope, string? alias = null,
        string? directory = null, bool inheritDirectory = false, int? organizationRevision = null, CancellationToken cancellationToken = default) =>
        Call("project_organize", new { serverId, projectId, scope, alias, directory, inheritDirectory, organizationRevision }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_request_access", Destructive = false, OpenWorld = true),
     Description("按成员提供的 Git 项目编号向管理员申请加入。申请成功仍须等待授权。")]
    public static Task<string> ProjectRequestAccess(string serverId, string projectId,
        CancellationToken cancellationToken = default) =>
        Call("project_request_access", new { serverId, projectId }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_set_member", Destructive = true, OpenWorld = true),
     Description("按最新项目 revision 分配 Git 项目权限或审批申请。role 用 read 只读、write 可推送、admin 管理、none 撤销或拒绝、owner 转交给已有成员。转交和撤销须用户明确要求。")]
    public static Task<string> ProjectSetMember(string serverId, string projectId, string deviceId, string role, int revision,
        CancellationToken cancellationToken = default) =>
        Call("project_set_member", new { serverId, projectId, deviceId, role, revision }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_archive", Destructive = true, OpenWorld = true),
     Description("仅所有者按最新 revision 归档或恢复 Git 项目。归档后暂停仓库访问，保留文件和成员，恢复时会重新开放访问。")]
    public static Task<string> ProjectArchive(string serverId, string projectId, bool archived, int revision,
        CancellationToken cancellationToken = default) =>
        Call("project_archive", new { serverId, projectId, archived, revision }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_attach", Destructive = false, OpenWorld = true),
     Description("关联本机现有 Git 仓库根目录的绝对路径。initialize=true 在独立工程初始化并补缺失的忽略和 LFS 文件。保留已有远程，不提交或推送。")]
    public static Task<string> ProjectAttach(string serverId, string projectId, string path, bool initialize = false,
        CancellationToken cancellationToken = default) =>
        Call("project_attach", new { serverId, projectId, path, initialize }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_clone", Destructive = false, OpenWorld = true),
     Description("克隆有权限的 Git 项目到本机新目录或空目录，下载 LFS 内容并建立关联。path 是要创建或填充的工作目录绝对路径。")]
    public static Task<string> ProjectClone(string serverId, string projectId, string path,
        CancellationToken cancellationToken = default) =>
        Call("project_clone", new { serverId, projectId, path }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_unlink", Destructive = true, OpenWorld = true),
     Description("仅解除本机工程目录与 Git 项目的关联，保留工程、历史、现有 Git 远程及服务器仓库。path 使用已关联的绝对路径。")]
    public static Task<string> ProjectUnlink(string serverId, string projectId, string path,
        CancellationToken cancellationToken = default) =>
        Call("project_unlink", new { serverId, projectId, path }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_status", ReadOnly = true, OpenWorld = true),
     Description("查看本机 Git 工作目录的当前分支、HEAD、与上次获取的远程记录之差及分页改动。path 用已关联绝对路径。要刷新远程记录另用 project_fetch。")]
    public static Task<string> ProjectStatus(string serverId, string projectId, string path, int offset = 0, int limit = 50,
        CancellationToken cancellationToken = default) =>
        Call("project_status", new { serverId, projectId, path, offset, limit }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_commit", Destructive = false, OpenWorld = true),
     Description("仅在本机提交明确选择的改动。files 用 project_status 返回的相对路径原文。expectedHead 和 expectedBranch 复制最新状态的 head 和 branch，首次提交 head 传空串。不会推送。")]
    public static Task<string> ProjectCommit(string serverId, string projectId, string path, string[] files, string message,
        string expectedHead, string expectedBranch,
        CancellationToken cancellationToken = default) =>
        Call("project_commit", new { serverId, projectId, path, files, message, expectedHead, expectedBranch }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_fetch", Destructive = false, OpenWorld = true),
     Description("获取 Git 项目远程分支状态并更新本机远程跟踪引用。不会合并或改写工程文件。")]
    public static Task<string> ProjectFetch(string serverId, string projectId, string path,
        CancellationToken cancellationToken = default) =>
        Call("project_fetch", new { serverId, projectId, path }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_pull", Destructive = true, OpenWorld = true),
     Description("从 Git 服务器拉取当前分支和 LFS 文件，只允许干净目录快进。按最新 project_status 的 head 与 branch 核对，未提交过的 head 传空串。")]
    public static Task<string> ProjectPull(string serverId, string projectId, string path,
        string expectedHead, string expectedBranch,
        CancellationToken cancellationToken = default) =>
        Call("project_pull", new { serverId, projectId, path, expectedHead, expectedBranch }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_push", Destructive = true, OpenWorld = true),
     Description("将当前 Git 分支已提交的历史和 LFS 文件推送到此项目。用 project_status 的 head 和 branch 校验。需明确授权推送，拒绝强推。")]
    public static Task<string> ProjectPush(string serverId, string projectId, string path,
        string expectedHead, string expectedBranch,
        CancellationToken cancellationToken = default) =>
        Call("project_push", new { serverId, projectId, path, expectedHead, expectedBranch }, cancellationToken);

    [McpServerTool(Name = "resource_manager_project_history", ReadOnly = true, OpenWorld = true),
     Description("查看 Git 提交历史。省略 path 读服务器默认分支，传关联工作目录绝对路径读本机当前分支。limit 为 1 到 100。")]
    public static Task<string> ProjectHistory(string serverId, string projectId, string? path = null, int limit = 20,
        CancellationToken cancellationToken = default) =>
        Call("project_history", new { serverId, projectId, path, limit }, cancellationToken);
}
