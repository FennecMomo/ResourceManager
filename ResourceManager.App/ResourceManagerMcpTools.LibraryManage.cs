using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_library_rename_folder", Destructive = false),
     Description("重命名可管理的项目或目录。folder 使用已有路径或目录 ID。")]
    public static Task<string> LibraryRenameFolder(string serverId, string folder, string name) =>
        LibraryCall("library_rename_folder", new { serverId, folder, name });

    [McpServerTool(Name = "resource_manager_library_delete_folder", Destructive = true),
     Description("删除可管理的空项目或目录。非空、存在引用或属于他人时遵循服务器权限。")]
    public static Task<string> LibraryDeleteFolder(string serverId, string folder) =>
        LibraryCall("library_delete_folder", new { serverId, folder });

    [McpServerTool(Name = "resource_manager_library_delete", Destructive = true),
     Description("删除资源库原件，移至发布者回收站。发布者或对该项目原件有项目权限的设备可用。先从 library_get 核对 canDelete、item.revision 与 currentVersion（填 baseVersion）。不能破坏引用，移除单个项目引用用 library_unreference。")]
    public static Task<string> LibraryDelete(string serverId, string itemId, int revision, int baseVersion) =>
        LibraryCall("library_delete", new { serverId, itemId, revision, baseVersion });

    [McpServerTool(Name = "resource_manager_library_list_trash", ReadOnly = true),
     Description("查看本人资源库回收站。每页 20 项，含恢复位置、修订号、当前版本和清理状态。")]
    public static Task<string> LibraryListTrash(string serverId, int offset = 0) =>
        LibraryCall("library_list_trash", new { serverId, offset });

    [McpServerTool(Name = "resource_manager_library_restore", Destructive = false),
     Description("恢复本人回收站中的资源和所有版本。参数来自 library_list_trash，baseVersion 填 currentVersion，目录被移除时恢复到全局。")]
    public static Task<string> LibraryRestore(string serverId, string itemId, int revision, int baseVersion) =>
        LibraryCall("library_restore", new { serverId, itemId, revision, baseVersion });

    [McpServerTool(Name = "resource_manager_library_purge", Destructive = true),
     Description("彻底删除本人回收站中的原件和所有历史文件，无法撤销。用户明确要求永久清除时才调用，参数取自 library_list_trash，baseVersion 填 currentVersion。")]
    public static Task<string> LibraryPurge(string serverId, string itemId, int revision, int baseVersion) =>
        LibraryCall("library_purge", new { serverId, itemId, revision, baseVersion });

    [McpServerTool(Name = "resource_manager_library_ignore_update", Destructive = false),
     Description("忽略已下载资源的指定新版提醒。用 library_check_updates 核对 latestVersion，后续版本仍会提醒。")]
    public static Task<string> LibraryIgnoreUpdate(string serverId, string itemId, int version) =>
        LibraryCall("library_ignore_update", new { serverId, itemId, version });
}
