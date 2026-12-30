using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckProjectOrganization(MainWindow w, MainWindow.ServerTabRow row, WorkspaceClient client,
        WorkspaceClient other, WorkspaceSession otherSession, NodeStore store)
    {
        var page = (FrameworkElement)w.Content;
        var self = store.GetSettings().Profile.DeviceId;
        var second = row.Members.Single(m => m.DeviceId != self).DeviceId;
        var binding = row.Binding;
        var s = row.Session!;
        var v = w.Projects;
        w.IdentityText.Text = "示例用户";
        w.AddressText.Text = "192.0.2.10 : 37642";
        w.StatusText.Text = "演示资料已就绪";
        void Render(string name, bool small = false) => DrawTool(page, name, small ? 1010 : 1260, small ? 670 : 820, "organize-");
        async Task Ready(string? message = null)
        {
            await Until(() => w.LibraryTab.IsEnabled && !v.Busy);
            await Dispatcher.Yield(DispatcherPriority.Background);
            page.UpdateLayout();
            if (message != null) Require(v.Message.Text.Contains(message), $"{message} / {v.Message.Text}");
        }
        async Task Click(Button b)
        {
            Require(b.IsEnabled && b.Visibility == Visibility.Visible, $"{b.Content} available");
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Ready();
        }
        TreeViewItem ProjectsNode() => w.LibraryTree.Items.OfType<TreeViewItem>().Single(n => n.Tag is MainWindow.GitProjectsKey);
        IEnumerable<TreeViewItem> Subtree(TreeViewItem parent)
        {
            yield return parent;
            foreach (var child in parent.Items.OfType<TreeViewItem>())
                foreach (var n in Subtree(child)) yield return n;
        }
        async Task Select(string? path)
        {
            var key = MainWindow.GitProjectsKey + (path == null ? "" : "/" + path);
            var node = Subtree(ProjectsNode()).Single(n => (string)n.Tag == key);
            node.IsSelected = true;
            await Ready();
            Require(w.LibraryTree.SelectedItem is TreeViewItem t && (string)t.Tag == key, "selected directory " + key);
        }
        ProjectsView.Card Card(string id) => v.Catalog.Items.OfType<ProjectsView.Card>().Single(x => x.Project.Id == id);
        Button Named(string id, string name)
        {
            var card = Card(id);
            v.Catalog.ScrollIntoView(card);
            page.UpdateLayout();
            return ProjectControls<Button>(v.Catalog).Single(b => ReferenceEquals(b.DataContext, card) && b.Content as string == name);
        }
        static void Choose(ComboBox box, string? path, bool create = false) =>
            box.SelectedItem = box.Items.OfType<ProjectsView.DirectoryChoice>().Single(o => o.IsNew == create && o.Path == path);

        var first = await client.CreateProjectAsync(binding, s, new("MachineVision", "相机标定与坐标转换"), default);
        var otherProject = await other.CreateProjectAsync(binding, otherSession, new("Calibration", "标定板与工装",
            TeamAlias: "标定工具", TeamDirectory: "视觉/工具"), default);
        await other.SetProjectMemberAsync(binding, otherSession, otherProject.Id, new(self, "read", 1), default);
        await client.SetProjectMemberAsync(binding, s, first.Id, new(second, "read", 1), default);
        await other.CreateProjectAsync(binding, otherSession, new("不可见", TeamDirectory: "隐藏目录"), default);
        w.Tabs.SelectedItem = w.LibraryTab;
        await Ready();
        w.LibraryServer.SelectedItem = row;
        await Ready();
        Render("navigation");
        await Select(null);
        Require(row.SupportsProjectOrganization && v.Catalog.Items.Count == 2 &&
            Subtree(ProjectsNode()).All(n => !((string)n.Tag).Contains("隐藏目录")), "only accessible project categories");
        var entry = Named(first.Id, "整理");
        CheckActionStates(entry);
        await Click(entry);
        Require(v.Form.Visibility == Visibility.Visible && !w.LibraryTree.IsEnabled && v.TeamEdit.Visibility == Visibility.Visible,
            "owner sees both sections and cannot lose an unsaved edit");
        v.TeamAlias.Text = "视觉工作站";
        Choose(v.TeamDirectory, null, true);
        v.TeamPath.Text = "视觉/实训";
        v.PersonalAlias.Text = "我的标定工程";
        Choose(v.PersonalDirectory, null, true);
        v.PersonalPath.Text = "常用/标定";
        Require(v.PreviewName.Text == "我的标定工程" && v.PreviewDirectory.Text == "常用 / 标定", "live personal preview");
        ProjectInputStates(v.PersonalAlias, v.PersonalDirectory, v.PersonalPath, v.TeamAlias, v.TeamDirectory, v.TeamPath);
        CheckActionStates(v.Confirm);
        CheckActionStates(v.Discard);
        Render("editor");
        Render("editor-small", true);
        Require(v.OrganizationPreview.ActualWidth > 155 && v.OrganizationPreview.Visibility == Visibility.Visible &&
            v.OrganizationPreview.TranslatePoint(new Point(v.OrganizationPreview.ActualWidth, 0), page).X <
            v.Discard.TranslatePoint(new Point(), page).X, "live preview and buttons fit at minimum width");
        v.EditorScroll.ScrollToBottom();
        page.UpdateLayout();
        Render("editor-bottom", true);
        v.PersonalPath.Text = "常用//标定";
        await Click(v.Confirm);
        Require(v.Message.Text.Contains("目录") && v.Locked &&
            (await other.ProjectsAsync(binding, otherSession, default)).Single(p => p.Id == first.Id).TeamAlias == "",
            "invalid private path rejects both edits before writes");
        v.PersonalPath.Text = "常用/标定";
        await Click(v.Confirm);
        await Ready("已保存");
        Require(!v.Locked && Card(first.Id).DisplayName == "我的标定工程" &&
            Card(first.Id).Location.Contains("MachineVision") && Card(first.Id).Location.Contains("常用 / 标定"), "personal alias, path and original on card");
        var visible = (await other.ProjectsAsync(binding, otherSession, default)).Single(p => p.Id == first.Id);
        Require(visible.TeamAlias == "视觉工作站" && visible.TeamDirectory == "视觉/实训" && visible.Name == "MachineVision",
            "other member receives only team fields and immutable repository name");
        await Select("常用");
        Require(v.Catalog.Items.Count == 1 && Card(first.Id).Role == "所有者", "recursive parent scope");
        await Select("常用/标定");
        var selected = (TreeViewItem)w.LibraryTree.SelectedItem;
        Require(((Border)selected.Template.FindName("Row", selected)).Background is GradientBrush, "selected directory surface");
        foreach (var term in new[] { "标定工程", "MachineVision", "视觉工作站", "常用/标定", "视觉/实训", "wdbdgc", "sjgzz", "changybd", "sj实训" })
        {
            w.LibraryQuery.Text = term;
            Require(v.Catalog.Items.Count == 1, "search " + term);
        }
        w.LibraryQuery.Clear();
        await Click(Named(first.Id, "打开项目"));
        Require(v.Title.Text == "我的标定工程" && v.Description.Text.Contains("MachineVision"), "detail preserves raw name");
        Render("detail", true);
        CheckActionStates(v.Organize);
        await Click(v.Organize);
        Require(v.TeamDirectory.Items.OfType<ProjectsView.DirectoryChoice>().All(c => c.Path != "常用/标定"),
            "team suggestions exclude private categories");
        v.PersonalAlias.Clear();
        Choose(v.PersonalDirectory, null);
        Require(v.PreviewName.Text == "视觉工作站" && v.PreviewDirectory.Text == "视觉 / 实训", "clear local preview follows team");
        await Click(v.Confirm);
        await Ready("已保存");
        Require(v.Title.Text == "视觉工作站" && !store.PersonalProjects(binding.ServerId).ContainsKey(first.Id), "clearing both overrides removes local record");
        await Click(v.Back);
        Require(v.Catalog.Items.Count == 1 && ((string)((TreeViewItem)w.LibraryTree.SelectedItem).Tag).EndsWith("/视觉/实训"),
            "move follows effective directory instead of leaving a stale empty selection");
        await Select("视觉");
        Require(v.Catalog.Items.Count == 2, "parent contains both child directories");
        await Click(Named(otherProject.Id, "整理"));
        Require(v.TeamEdit.Visibility == Visibility.Collapsed && v.TeamSummary.Text.Contains("标定工具"), "read member sees only personal controls");
        v.PersonalAlias.Text = "教学版工具";
        Choose(v.PersonalDirectory, "");
        Render("reader", true);
        await Click(v.Confirm);
        await Select("");
        Require(Card(otherProject.Id).DisplayName == "教学版工具", "explicit personal unfiled scope");
        await Select(null);
        await Click(w.LibraryNew);
        v.ProjectName.Text = "TrainingStation";
        v.TeamAlias.Text = "装配实训";
        Choose(v.TeamDirectory, null, true);
        v.TeamPath.Text = "机器人/装配";
        await Click(v.Confirm);
        await Ready("已创建");
        Require(v.Title.Text == "装配实训", "new project accepts team name and directory");
        await Click(v.Back);
        Render("overview");
        Render("overview-small", true);
        await Select("机器人/装配");
        await Click(w.LibraryReload);
        await Ready();
        Require(v.Catalog.Items.Count == 1, "directory selection survives refresh");
        await Select(null);
        row.SupportsProjectOrganization = false;
        await Click(Named(first.Id, "整理"));
        Require(v.TeamEdit.Visibility == Visibility.Collapsed && v.TeamReadOnly.Text.Contains("0.13.3"), "old server keeps local editing only");
        v.PersonalAlias.Text = "本机名称";
        await Click(v.Confirm);
        await Ready("已保存");
        Require(Card(first.Id).DisplayName == "本机名称", "private edit works on old server");
        row.SupportsProjectOrganization = true;
        await Click(Named(first.Id, "整理"));
        v.PersonalAlias.Clear();
        v.TeamAlias.Clear();
        Choose(v.TeamDirectory, "");
        await Click(v.Confirm);
        await Ready("已保存");
        Require(Card(first.Id).DisplayName == "MachineVision" && !w.IsVisible, "clearing both restores raw name offscreen");
    }
}
