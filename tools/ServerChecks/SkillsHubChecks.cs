using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ModelContextProtocol;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckSkillsHub(MainWindow window, MainWindow.ServerTabRow row, string rootDir, string shared)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Task Ready() => Until(() => Control<TabItem>("LibraryTab").IsEnabled);
        static JsonElement Parse(string data) => JsonSerializer.Deserialize<JsonElement>(data);
        await using var pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
        var old = Environment.GetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID");
        Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", Environment.ProcessId.ToString());
        try
        {
            var server = row.Binding.Id;
            Require(row.SupportsLibrarySkills && Parse(await ListServers()).GetProperty("servers").EnumerateArray()
                .Single(s => s.GetProperty("id").GetString() == server).GetProperty("supportsLibrarySkills").GetBoolean(),
                "the connected server advertises SkillsHub to the agent");
            var folder = Directory.CreateDirectory(Path.Combine(rootDir, "skydive-test")).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: skydive-test\ndescription: example\n---\n# Example");
            await LibraryPublish(server, shared, "Skill 示例代码", "代码模块", tags: ["Windows"]);
            try { await LibraryPublish(server, shared, "错误选择", "Skill"); throw new Exception("missing SKILL.md accepted"); }
            catch (McpException e) { Require(e.Message.Contains("SKILL.md"), "MCP explains the expected entry point"); }
            const string name = "Skydive 软件测试";
            var item = Parse(await LibraryPublish(server, folder, name, "skill", "首版",
                "使用 Skydive 在 Windows 桌面复现软件问题。需要 PowerShell 7。运行前确认测试范围，倒计时结束后会短暂使用鼠标和键盘。",
                ["Skydive", "Windows", "桌面测试"])).GetProperty("item");
            var id = item.GetProperty("id").GetString()!;
            var project = Parse(await LibraryCreateFolder(server, "训练项目")).GetProperty("folder").GetProperty("id").GetString()!;
            await LibraryReference(server, id, project);
            Require(item.GetProperty("category").GetString() == "Skill" &&
                Parse(await LibrarySearch(server, category: "Skill")).GetProperty("total").GetInt32() == 1 &&
                Parse(await LibrarySearch(server, tag: "Windows", folder: project, category: "SKILL"))
                    .GetProperty("items")[0].GetProperty("id").GetString() == id &&
                Parse(await LibrarySearch(server, offset: 1, category: "Skill")).GetProperty("items").GetArrayLength() == 0,
                "skill filtering is exact, scoped through references and applied before pagination");
            var file = Parse(await LibraryFetch(server, id)).GetProperty("path").GetString()!;
            Require(File.ReadAllBytes(Path.Combine(file, "SKILL.md")).SequenceEqual(File.ReadAllBytes(Path.Combine(folder, "SKILL.md"))),
                "MCP fetch preserves the skill entry point");
            Control<ListBox>("NavList").SelectedIndex = 2;
            await Ready();
            Control<ComboBox>("LibraryServer").SelectedItem = row;
            await Ready();
            var tree = Control<TreeView>("LibraryTree");
            var list = Control<ListBox>("LibraryList");
            var filter = Control<ComboBox>("LibraryFilter");
            TreeViewItem Node(string? key) => tree.Items.OfType<TreeViewItem>().Single(n => (string?)n.Tag == key);
            var query = Control<TextBox>("LibraryQuery");
            var tag = Control<ComboBox>("LibraryTagFilter");
            Node(project).IsSelected = true;
            filter.SelectedItem = "Skill";
            Require(list.Items.Count == 1 && Node(project).IsSelected, "category filter retains the current project");
            query.Text = "未匹配";
            tag.SelectedItem = "Windows";
            Node(":skills").IsSelected = true;
            Require(list.Items.Count == 1 && query.Text == "" && tag.SelectedIndex == 0 &&
                Control<TextBlock>("LibraryPathTitle").Text == "SkillsHub" && (string)filter.SelectedItem == "Skill" &&
                Control<TextBlock>("LibraryTitle").Text.Contains(name), "shortcut clears old filters and selects the Skill card");
            RenderLibrary(window, "skillshub");
            RenderLibrary(window, "skillshub-compact", 1010, 670);
            Require(Control<Border>("LibraryDetails").ActualWidth >= 280 && Node(":skills").ActualWidth > 90,
                "minimum window fits the shortcut and detail panel");
            Click("LibraryModify");
            Control<TextBox>("LibraryNote").Text = "";
            Control<TextBox>("LibraryIntro").Text = "修改后的说明";
            Click("LibrarySave");
            await Ready();
            Require(Node(":skills").IsSelected && list.Items.Count == 1 && Control<TextBlock>("LibrarySummary").Text == "修改后的说明",
                "metadata save returns to SkillsHub and leaves the edited item selected");
            filter.SelectedIndex = 0;
            Require(list.Items.Count == 2 && Node(null).IsSelected, "resetting category also returns to all resources");
            filter.SelectedItem = "Skill";
            Require(Node(":skills").IsSelected, "selecting Skill in the all-resources view selects SkillsHub");
            Click("LibraryNew");
            RenderLibrary(window, "skillshub-new", 1010, 670);
            Require((string)Control<ComboBox>("LibraryCategory").SelectedItem == "Skill" &&
                Control<TextBlock>("LibrarySource").Text.Contains("SKILL.md") &&
                Control<Border>("LibraryEditor").Visibility == Visibility.Visible && !window.IsVisible,
                "new resource defaults to Skill and explains package structure without activating a window");
        }
        finally { Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", old); }
    }
}
