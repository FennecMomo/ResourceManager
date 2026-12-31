using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    private static async Task<JsonElement> BridgeResult(string command, object? arguments, CancellationToken token)
    {
        try { return await Client().CallAsync(command, arguments, token); }
        catch (InvalidOperationException ex) { throw new McpException(ex.Message); }
    }

    private static async Task<string> LibraryCall(string command, object arguments, CancellationToken token = default) =>
        (await BridgeResult(command, arguments, token)).GetRawText();

    [McpServerTool(Name = "resource_manager_library_get", ReadOnly = true),
     Description("读取资源、全部版本、资料修订号、目录、引用和当前设备权限。仅发布者可见 eligibleEditors 在线候选。serverId 用 list_servers 返回的 id。")]
    public static Task<string> LibraryGet(string serverId, string itemId) =>
        LibraryCall("library_get", new { serverId, itemId });

    [McpServerTool(Name = "resource_manager_library_check_updates", ReadOnly = true),
     Description("检查本机已成功下载的资源库版本，返回可更新项、原路径、最新版本说明和忽略状态。serverId 用 list_servers 的 id。不会弹窗、下载或改变提醒。")]
    public static Task<string> LibraryCheckUpdates(string serverId) =>
        LibraryCall("library_check_updates", new { serverId });

    [McpServerTool(Name = "resource_manager_library_get_cover", ReadOnly = true),
     Description("读取资源的示例图，返回 PNG/JPEG 图像。无封面时返回 hasCover=false。")]
    public static async Task<CallToolResult> LibraryGetCover(string serverId, string itemId, CancellationToken cancellationToken = default)
    {
        var result = await BridgeResult("library_get_cover", new { serverId, itemId }, cancellationToken);
        if (!result.GetProperty("hasCover").GetBoolean())
            return new() { Content = [new TextContentBlock { Text = result.GetRawText() }] };
        return new() { Content = [ImageContentBlock.FromBytes(result.GetProperty("bytes").GetBytesFromBase64(),
            result.GetProperty("mimeType").GetString()!)] };
    }

    [McpServerTool(Name = "resource_manager_library_list_folders", ReadOnly = true),
     Description("列出全局资源、项目和子目录的 ID、父目录、路径、管理权限和全局引用。")]
    public static Task<string> LibraryListFolders(string serverId) =>
        LibraryCall("library_list_folders", new { serverId });

    [McpServerTool(Name = "resource_manager_library_create_folder", Destructive = false),
     Description("新建项目。指定 parent 为已有项目/子目录路径或 ID 时，在其下创建子目录。")]
    public static Task<string> LibraryCreateFolder(string serverId, string name, string? parent = null) =>
        LibraryCall("library_create_folder", new { serverId, name, parent });

    [McpServerTool(Name = "resource_manager_library_publish", Destructive = false),
     Description("将本机文件或文件夹上传为资源库新资源 v1。path 和封面 coverPath 用绝对路径。AI 配图传 coverStyle=auto（可附短标题 coverTitle、标识 coverBadge 或图标 coverPath），项目交付与归档包传 coverStyle=project 共用固定图。省略样式时 coverPath 是完整封面。category 为模型、音频、图像、代码模块、软件、插件、Skill 或其他。软件与插件需服务器支持 supportsSoftwareCategories。SkillsHub 只收录独立 Skill，选择根目录有 SKILL.md 的完整目录或单文件 SKILL.md。folder 省略时存入全局资源，也可指定项目/子目录路径或 ID。")]
    public static Task<string> LibraryPublish(string serverId, string path, string name, string category, string note = "",
        string description = "", string[]? tags = null, string? folder = null, string? coverPath = null,
        string? coverStyle = null, string? coverTitle = null, string? coverBadge = null, CancellationToken cancellationToken = default) =>
        LibraryCall("library_publish", new { serverId, path, name, category, note, description, tags, folder, coverPath, coverStyle, coverTitle, coverBadge }, cancellationToken);

    [McpServerTool(Name = "resource_manager_library_edit"),
     Description("按 library_get 的 item.revision 修改资料。省略字段保留原值。tags 整体替换，[] 清空。coverPath 用本机绝对路径，clearCover=true 清除封面。AI 配图传 coverStyle=auto（可附短标题 coverTitle、标识 coverBadge 或图标 coverPath），项目交付与归档包传 coverStyle=project 共用固定图。省略样式时 coverPath 是完整封面。不会提交文件版本。")]
    public static Task<string> LibraryEdit(string serverId, string itemId, int revision, string? name = null, string? category = null,
        string? description = null, string[]? tags = null, string? coverPath = null, bool clearCover = false,
        string? coverStyle = null, string? coverTitle = null, string? coverBadge = null) =>
        LibraryCall("library_edit", new { serverId, itemId, revision, name, category, description, tags, coverPath, clearCover, coverStyle, coverTitle, coverBadge });

    [McpServerTool(Name = "resource_manager_library_commit", Destructive = false),
     Description("给已有资源追加版本。baseVersion 必须等于 library_get 的 currentVersion。path 为本机绝对路径，note 为此版说明。保留历史、资料和授权，冲突后先核对。")]
    public static Task<string> LibraryCommit(string serverId, string itemId, int baseVersion, string path, string note,
        CancellationToken cancellationToken = default) =>
        LibraryCall("library_commit", new { serverId, itemId, baseVersion, path, note }, cancellationToken);

    [McpServerTool(Name = "resource_manager_library_move"),
     Description("按 library_get 的 item.revision 移动原资源。folder 为目标项目/子目录路径、ID 或「全局资源」。仍被引用的全局资源不能移入项目。")]
    public static Task<string> LibraryMove(string serverId, string itemId, int revision, string folder) =>
        LibraryCall("library_move", new { serverId, itemId, revision, folder });

    [McpServerTool(Name = "resource_manager_library_reference", Destructive = false, Idempotent = true),
     Description("在项目或子目录中引用全局资源，不复制文件。folder 为目录路径或 ID。")]
    public static Task<string> LibraryReference(string serverId, string itemId, string folder) =>
        LibraryCall("library_reference", new { serverId, itemId, folder });

    [McpServerTool(Name = "resource_manager_library_unreference", Idempotent = true),
     Description("仅解除指定项目或子目录中的全局资源引用，保留源资源和所有版本。需要引用者或目录管理权限。")]
    public static Task<string> LibraryUnreference(string serverId, string itemId, string folder) =>
        LibraryCall("library_unreference", new { serverId, itemId, folder });

    [McpServerTool(Name = "resource_manager_library_set_editor"),
     Description("仅发布者可变更编辑授权。allow=true 时 deviceId 从 library_get 的 eligibleEditors 在线候选中选，false 时从 item.editors 中选。不能手填 IP。")]
    public static Task<string> LibrarySetEditor(string serverId, string itemId, string deviceId, bool allow) =>
        LibraryCall("library_set_editor", new { serverId, itemId, deviceId, allow });
}
