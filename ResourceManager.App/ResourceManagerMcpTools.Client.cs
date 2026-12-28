using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_get_capabilities", ReadOnly = true),
     Description("查找本机客户端工具和用途。可传入中文、英文或空格分隔的组合词，例如「资源库」「删除资源」「资源库 上传」。实际操作仍受本人权限、对端版本和在线状态限制。")]
    public static Task<string> GetCapabilities(string? query = null) =>
        Call("get_capabilities", new { query });

    [McpServerTool(Name = "resource_manager_get_skill", ReadOnly = true, OpenWorld = false),
     Description("读取当前客户端内置的配套 Skill 正文、版本及启动时同步结果。name 仅接受 resource-manager 或 resource-library。不会读取用户自定义正文、写入或安装任何文件。")]
    public static Task<string> GetSkill(string name) => Call("get_skill", new { name });

    [McpServerTool(Name = "resource_manager_get_help", ReadOnly = true),
     Description("查看本版本客户端的帮助目录，指定章节编号或标题读取对应说明。MCP 与 AI 章节含当前程序的接入提示词。")]
    public static Task<string> GetHelp(string? chapter = null) =>
        Call("get_help", new { chapter });

    [McpServerTool(Name = "resource_manager_get_help_image", ReadOnly = true),
     Description("读取内置帮助章节的操作示意图，chapter 和 step 使用 get_help 返回的编号。")]
    public static async Task<CallToolResult> GetHelpImage(string chapter, string step, CancellationToken cancellationToken = default)
    {
        var image = await BridgeResult("get_help_image", new { chapter, step }, cancellationToken);
        return new() { Content = [ImageContentBlock.FromBytes(image.GetProperty("bytes").GetBytesFromBase64(), "image/png")] };
    }

    [McpServerTool(Name = "resource_manager_get_release_history", ReadOnly = true),
     Description("查看客户端更新历程，支持精确版本及关键词搜索。")]
    public static Task<string> GetReleaseHistory(string? query = null, int limit = 20, int offset = 0) =>
        Call("get_release_history", new { query, limit, offset });

    [McpServerTool(Name = "resource_manager_prepare_update", Destructive = false),
     Description("按 check_updates 返回的完整版本和 SHA-256 下载、校验客户端更新，后台进度用 get_update_status。没有 GitHub 同版摘要时仅在用户明确信任该来源后传入对应设备 ID。准备后退出时会安装。")]
    public static Task<string> PrepareUpdate(string version, string sha256, string? trustedDeviceId = null) =>
        Call("prepare_update", new { version, sha256, trustedDeviceId });

    [McpServerTool(Name = "resource_manager_install_update", Destructive = true),
     Description("安装 get_update_status 中已校验的同版本同摘要客户端更新。仅按用户明确要求执行，会停止共享并断开 MCP。restart=true 后台重启，重连后核对 status。")]
    public static Task<string> InstallUpdate(string version, string sha256, bool restart) =>
        Call("install_update", new { version, sha256, restart });

    [McpServerTool(Name = "resource_manager_exit_client", Destructive = true),
     Description("按用户明确的退出要求停止当前客户端的共享并正常退出。保留独立服务器运行。已有待安装包时请明确调用 install_update。")]
    public static Task<string> ExitClient() =>
        Call("exit_client");
}
