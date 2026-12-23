using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_list_feedback_targets", ReadOnly = true),
     Description("查看客户端当前反馈目标、局域网服务器身份、GitHub 登录和提交冷却状态。仅限当前用户。")]
    public static Task<string> ListFeedbackTargets() =>
        Call("list_feedback_targets");

    [McpServerTool(Name = "resource_manager_refresh_feedback_targets", Destructive = false),
     Description("使用客户端查找当前可用的局域网反馈服务并刷新绑定。")]
    public static Task<string> RefreshFeedbackTargets() =>
        Call("refresh_feedback_targets");

    [McpServerTool(Name = "resource_manager_select_feedback_target", Destructive = false),
     Description("选择个人反馈目标 LanServer 或 Github，不会提交草稿。")]
    public static Task<string> SelectFeedbackTarget(string target) =>
        Call("select_feedback_target", new { target });

    [McpServerTool(Name = "resource_manager_get_feedback_draft", ReadOnly = true),
     Description("读取客户端当前反馈草稿及附件列表，返回 draftVersion。")]
    public static Task<string> GetFeedbackDraft() =>
        Call("get_feedback_draft");

    [McpServerTool(Name = "resource_manager_save_feedback_draft", Destructive = false),
     Description("基于 draftVersion 修改指定内容，类别为 Problem、Suggestion、Experience 或 Other。附件传绝对文件路径，移除只传草稿中的附件 ID。保存不会提交。")]
    public static Task<string> SaveFeedbackDraft(string draftVersion, string? category = null, string? title = null, string? body = null, string[]? addAttachmentPaths = null, string[]? removeAttachmentIds = null) =>
        Call("save_feedback_draft", new { draftVersion, category, title, body, addAttachmentPaths, removeAttachmentIds });

    [McpServerTool(Name = "resource_manager_submit_feedback", Destructive = false),
     Description("仅在用户明确要求提交时调用。先核对草稿、附件和目标。LanServer 要传反馈目标的 serverIdentity，Github 会以本人账号在官方仓库发 Issue 且不支持附件。")]
    public static Task<string> SubmitFeedback(string target, string draftVersion, string? serverIdentity = null) =>
        Call("submit_feedback", new { target, draftVersion, serverIdentity });

    [McpServerTool(Name = "resource_manager_list_feedback", ReadOnly = true),
     Description("分页查看本客户端反馈历史、远端链接、可关闭与可删除状态。")]
    public static Task<string> ListFeedback(int limit = 50, int offset = 0) =>
        Call("list_feedback", new { limit, offset });

    [McpServerTool(Name = "resource_manager_get_feedback", ReadOnly = true),
     Description("按本机提交标识读取本人反馈详情、附件名及状态。")]
    public static Task<string> GetFeedback(string submissionId) =>
        Call("get_feedback", new { submissionId });

    [McpServerTool(Name = "resource_manager_refresh_feedback", Destructive = false),
     Description("刷新本机反馈记录的远端状态，可限定为一条反馈。")]
    public static Task<string> RefreshFeedback(string? submissionId = null) =>
        Call("refresh_feedback", new { submissionId });

    [McpServerTool(Name = "resource_manager_close_feedback", Destructive = true),
     Description("按客户端规则关闭本人的反馈或对应 GitHub Issue，保留记录。")]
    public static Task<string> CloseFeedback(string submissionId) =>
        Call("close_feedback", new { submissionId });

    [McpServerTool(Name = "resource_manager_delete_feedback_history", Destructive = true),
     Description("仅移除客户端允许删除的本地反馈历史记录，保留远端反馈。")]
    public static Task<string> DeleteFeedbackHistory(string submissionId) =>
        Call("delete_feedback_history", new { submissionId });

    [McpServerTool(Name = "resource_manager_start_feedback_github_login", Destructive = false),
     Description("启动反馈页 GitHub 设备登录。用户本人在 GitHub 确认，验证码只在客户端反馈页显示，登录状态可通过 list_feedback_targets 查看。")]
    public static Task<string> StartFeedbackGithubLogin() =>
        Call("start_feedback_github_login");

    [McpServerTool(Name = "resource_manager_logout_feedback_github", Destructive = false),
     Description("退出本机反馈页的 GitHub 账号，保留反馈历史。")]
    public static Task<string> LogoutFeedbackGithub() =>
        Call("logout_feedback_github");
}
