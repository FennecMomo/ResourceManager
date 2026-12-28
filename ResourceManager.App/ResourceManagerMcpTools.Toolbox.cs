using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ResourceManager.App;

public static partial class ResourceManagerMcpTools
{
    [McpServerTool(Name = "resource_manager_list_personal_reminders", ReadOnly = true, OpenWorld = false),
     Description("列出工具箱内已保存的本机定时提醒、revision、到期序号和本机时间。与服务器下发的 list_notices 分开。")]
    public static Task<string> ListPersonalReminders(string query = "", int offset = 0, int limit = 20) =>
        Call("list_personal_reminders", new { query, offset, limit });

    [McpServerTool(Name = "resource_manager_save_personal_reminder", Destructive = false, OpenWorld = false),
     Description("新建本机提醒传 title、message 和本机时间 start（yyyy-MM-dd HH:mm:ss）。daily 默认 false，每日 limit=0 不限次数。snoozeMinutes=0 禁用延时。修改传 id 和 revision，仅传变更字段。enabled 可启停，重新启用已过期的提醒需新时间。")]
    public static Task<string> SavePersonalReminder(string? id = null,
        string? revision = null, string? title = null, string? message = null,
        string? start = null, bool? daily = null, int? limit = null, int? snoozeMinutes = null, bool? enabled = null) =>
        Call("save_personal_reminder", new { id, revision, title, message, start, daily, limit, snoozeMinutes, enabled });

    [McpServerTool(Name = "resource_manager_respond_personal_reminder", Destructive = true, OpenWorld = false),
     Description("仅按本人要求确认或延后当前到期的工具箱提醒。number 用 list_personal_reminders 返回的 dueNumber。snooze=true 按已有设置延后，false 确认本次。")]
    public static Task<string> RespondPersonalReminder(string id, string revision, int number, bool snooze) =>
        Call("respond_personal_reminder", new { id, revision, number, snooze });

    [McpServerTool(Name = "resource_manager_delete_personal_reminder", Destructive = true, OpenWorld = false),
     Description("按 id 和 revision 删除工具箱中指定的本机定时提醒，停止后续提醒，无法恢复。")]
    public static Task<string> DeletePersonalReminder(string id, string revision) =>
        Call("delete_personal_reminder", new { id, revision });

    [McpServerTool(Name = "resource_manager_list_memos", ReadOnly = true, OpenWorld = false),
     Description("只读查看本机工具箱已保存的备忘录、revision、截止时间、置顶、锁定及透明度。")]
    public static Task<string> ListMemos(string query = "", int offset = 0, int limit = 20) =>
        Call("list_memos", new { query, offset, limit });

    [McpServerTool(Name = "resource_manager_save_memo", Destructive = false, OpenWorld = false),
     Description("新建工具箱备忘录需 text。修改传 id、revision 和需要改变的字段。deadline 传本机时间 yyyy-MM-dd HH:mm:ss，空字符串取消截止。pinned=true 显示桌面横条，locked 锁定位置，transparency 为 0 到 80。")]
    public static Task<string> SaveMemo(string? id = null,
        string? revision = null, string? text = null, string? deadline = null,
        bool? pinned = null, bool? locked = null, int? transparency = null) =>
        Call("save_memo", new { id, revision, text, deadline, pinned, locked, transparency });

    [McpServerTool(Name = "resource_manager_delete_memo", Destructive = true, OpenWorld = false),
     Description("按 id 和 revision 删除本机工具箱备忘录，收起对应的桌面横条，无法恢复。")]
    public static Task<string> DeleteMemo(string id, string revision) =>
        Call("delete_memo", new { id, revision });
}
