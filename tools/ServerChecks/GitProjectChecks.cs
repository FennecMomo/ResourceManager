using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static void RemoveCheckFixture(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!(dir.Name.StartsWith("rm-git-check-") || dir.Name.StartsWith("rm-software-check-") || dir.Name.StartsWith("rm-release-check-") || dir.Name.StartsWith("rm-perf-check-")) ||
            !string.Equals(dir.Parent!.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException(path);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in dir.EnumerateFiles("*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (f.IsReadOnly) f.IsReadOnly = false;
        dir.Delete(true);
    }

    private static IEnumerable<T> ProjectControls<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T matching) yield return matching;
            else foreach (var nested in ProjectControls<T>(child)) yield return nested;
        }
    }

    private static void ProjectCheckStates(CheckBox check)
    {
        check.ApplyTemplate();
        var surface = (Border)check.Template.FindName("Base", check);
        var box = (Border)check.Template.FindName("Tick", check);
        var mark = (UIElement)check.Template.FindName("Mark", check);
        var normal = box.Background;
        var background = surface.Background;
        bool good = normal is GradientBrush && mark.Visibility == Visibility.Collapsed;
        SetVisualState(check, UIElement.IsMouseOverProperty, true);
        var hover = surface.Background;
        good &= hover != background && hover is GradientBrush;
        SetVisualState(check, ButtonBase.IsPressedProperty, true);
        good &= surface.Background != hover && surface.Background is GradientBrush;
        SetVisualState(check, ButtonBase.IsPressedProperty, false);
        good &= surface.Background == hover;
        SetVisualState(check, UIElement.IsMouseOverProperty, false);
        check.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        good &= box.Background is GradientBrush && box.Background != normal && mark.Visibility == Visibility.Visible;
        check.IsEnabled = false;
        good &= surface.Opacity < 1;
        check.IsEnabled = true;
        check.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Require(good && mark.Visibility == Visibility.Collapsed && surface.Background == background &&
            surface.Opacity == 1 && box.Background == normal, "project file and all-file states, checked, disabled and restored");
    }

    private static void ProjectInputStates(params Control[] fields)
    {
        foreach (var field in fields)
        {
            field.ApplyTemplate();
            var border = (Border)field.Template.FindName("InputBorder", field);
            var original = border.BorderBrush;
            bool ok = border.Background is GradientBrush;
            if (field is ComboBox)
            {
                SetVisualState(field, UIElement.IsMouseOverProperty, true);
                ok &= border.BorderBrush != original;
                SetVisualState(field, UIElement.IsMouseOverProperty, false);
            }
            var focus = field is ComboBox ? UIElement.IsKeyboardFocusWithinProperty : UIElement.IsKeyboardFocusedProperty;
            SetVisualState(field, focus, true);
            ok &= border.BorderBrush != original;
            SetVisualState(field, focus, false);
            field.IsEnabled = false;
            ok &= border.Opacity < 1;
            field.IsEnabled = true;
            Require(ok && border.BorderBrush == original && border.Opacity == 1, field.Name + " input surface and state restoration");
        }
    }

    private static async Task CheckGitView(MainWindow window, MainWindow.ServerTabRow row, WorkspaceClient client,
        WorkspaceClient other, WorkspaceSession session, string rootDir)
    {
        var page = (FrameworkElement)window.Content;
        var v = window.Projects;
        var tree = window.LibraryTree;
        void Render(string name, bool small = false) => DrawTool(page, name, small ? 1010 : 1260, small ? 670 : 820, "git-");
        void Click(Button button)
        {
            Require(button.IsEnabled && button.Visibility == Visibility.Visible, $"{button.Content} enabled {v.Message.Text}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            page.UpdateLayout();
        }
        async Task Ready(string? check = null)
        {
            await Until(() => window.LibraryTab.IsEnabled && !v.Busy);
            await Dispatcher.Yield(DispatcherPriority.Background);
            page.UpdateLayout();
            if (check != null) Require(v.Message.Text.Contains(check), check + " / " + v.Message.Text);
        }
        void CheckButtons(params Button[] buttons) { foreach (var button in buttons) CheckActionStates(button); }
        void Open()
        {
            var open = ProjectControls<Button>(v.Catalog).Single(b => b.Content as string == "打开项目");
            CheckActionStates(open);
            Click(open);
        }
        var folder = await client.CreateLibraryFolderAsync(row.Binding, row.Session!, new("工站配套资源"), default);
        window.Tabs.SelectedItem = window.LibraryTab;
        await Ready();
        window.LibraryServer.SelectedItem = row;
        await Ready();
        Render("navigation");
        TreeViewItem Node() => tree.Items.OfType<TreeViewItem>().Single(n => n.Tag is MainWindow.GitProjectsKey);
        Require(row.SupportsGitProjects && row.Features.Contains("Git 项目"), "Git capability detected");
        var node = Node();
        var rowSurface = (Border)node.Template.FindName("Row", node);
        var treeScroll = (ScrollViewer)tree.Template.FindName("TreeScroll", tree);
        var normal = rowSurface.Background;
        SetVisualState(rowSurface, UIElement.IsMouseOverProperty, true);
        Require(rowSurface.Background is GradientBrush && rowSurface.Background != normal, "project tree hover");
        SetVisualState(rowSurface, UIElement.IsMouseOverProperty, false);
        Require(rowSurface.Background == normal, "project tree hover restored");
        row.SupportsGitProjects = false;
        node.IsSelected = true;
        await Ready("0.13.1");
        Require(rowSurface.Background is GradientBrush && rowSurface.Background != normal, "project tree selection");
        Require(!window.LibraryNew.IsEnabled && !window.LibraryJoinGit.IsEnabled, "unavailable server prevents project mutation");
        Render("unavailable", true);
        row.SupportsGitProjects = true;
        Click(window.LibraryReload);
        await Ready();
        Require(v.Visibility == Visibility.Visible && window.LibraryResources.Visibility == Visibility.Collapsed &&
            v.Catalog.Items.Count == 0 && v.Empty.Visibility == Visibility.Visible, "separate project mode and empty catalog");
        Render("empty", true);
        CheckButtons(window.LibraryJoinGit, window.LibraryNew, window.LibraryReload);
        Click(window.LibraryJoinGit);
        ProjectInputStates(v.ProjectId);
        Click(v.Discard);
        Click(window.LibraryNew);
        Require(v.Locked && !tree.IsEnabled && treeScroll.Opacity < 1 && !window.LibraryServer.IsEnabled && v.Mode.Items.Count == 3, "project draft locks navigation");
        v.ProjectName.Text = "装配实训工作站";
        v.Notes.Text = "工位装配、调试与实训项目";
        v.Mode.SelectedIndex = 2;
        v.Folder.SelectedIndex = 1;
        var local = Directory.CreateDirectory(Path.Combine(rootDir, "装配工程")).FullName;
        var asset = "底座.fbx";
        File.WriteAllText(Path.Combine(local, "README.md"), "# 工位装配");
        var model = new byte[1200400];
        Random.Shared.NextBytes(model);
        File.WriteAllBytes(Path.Combine(local, asset), model);
        v.LocalPath.Text = local;
        Render("new");
        Render("new-small", true);
        ProjectInputStates(v.ProjectName, v.DefaultBranch, v.Notes, v.Folder, v.Mode, v.LocalPath);
        CheckButtons(v.Confirm, v.Discard, v.Browse);
        Click(v.Confirm);
        if (v.Busy) CheckActionStates(v.CancelWork);
        await Ready("目录已关联");
        Require(tree.IsEnabled && treeScroll.Opacity == 1, "project tree reenabled");
        var project = (await client.ProjectsAsync(row.Binding, row.Session!, default)).Single();
        Require(project.FolderId == folder.Id && v.Detail.Visibility == Visibility.Visible && v.Files.Items.Count == 4 &&
            v.Related.Visibility == Visibility.Visible && !v.Commit.IsEnabled && !v.Push.IsEnabled, "created and associated, changes enumerated but not submitted");
        Require((await other.ProjectsAsync(row.Binding, session, default)).Length == 0, "resource association does not expose a repository");
        Render("changes", true);
        ProjectInputStates(v.Page, v.Paths, v.CommitText);
        ProjectCheckStates(v.AllFiles);
        var file = ProjectControls<CheckBox>(v.Files).First();
        ProjectCheckStates(file);
        file.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        file.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!v.Back.IsEnabled && !v.Page.IsEnabled && !v.Paths.IsEnabled && v.ListTitle.Text.Contains("1 / 4"), "file selection locks sensitive actions");
        v.AllFiles.IsChecked = true;
        v.AllFiles.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        v.CommitText.Text = "初始化装配工程和底座模型";
        Require(v.Commit.IsEnabled && v.CommitPush.IsEnabled && v.ListTitle.Text.Contains("4 / 4"), "all file changes selected");
        Render("selected");
        CheckButtons(v.Commit, v.CommitPush);
        Click(v.CommitPush);
        await Ready("已提交并推送");
        Require(v.History.Items.Count == 1 && !v.Locked && v.Page.SelectedIndex == 2 && v.Push.IsEnabled, "remote history and commands restored");
        Render("history", true);
        CheckButtons(v.Back, v.Copy, v.Members, v.Related, v.Clone, v.Attach, v.Unlink, v.Fetch, v.Pull, v.Push);
        v.Page.SelectedIndex = 1;
        await Ready();
        Require(v.History.Items.Count == 1, "local history");
        Click(v.Members);
        Render("members", true);
        ProjectInputStates(v.Member, v.Permission);
        CheckButtons(v.Archive);
        Require(v.Member.Items.Count == 1 && v.Permission.SelectedIndex == 0, "read is the default grant");
        Click(v.Confirm);
        await Ready("已更新成员权限");
        Require((await other.ProjectsAsync(row.Binding, session, default)).Single().Id == project.Id, "granted device can see project");
        Click(v.Clone);
        var clone = Path.Combine(rootDir, "工作站副本");
        v.LocalPath.Text = clone;
        Click(v.Confirm);
        await Ready("已克隆到本机");
        Require(v.Paths.Items.Count == 2 && File.ReadAllBytes(Path.Combine(clone, asset)).SequenceEqual(model), "second checkout with real LFS content");
        Click(v.Fetch);
        await Ready("检查更新完成");
        Click(v.Pull);
        await Ready("拉取完成");
        Click(v.Push);
        await Ready("推送完成");
        Click(v.Unlink);
        Click(v.Confirm);
        await Ready("已解除关联");
        Require(v.Paths.Items.Count == 1 && Directory.Exists(Path.Combine(clone, ".git")), "unlink preserves local checkout");
        Click(v.Attach);
        v.LocalPath.Text = clone;
        Click(v.Confirm);
        await Ready("目录已关联");
        Click(v.Back);
        window.LibraryQuery.Text = "unknown";
        Require(v.Catalog.Items.Count == 0, "filter nonmatch");
        window.LibraryQuery.Text = "装配";
        Require(v.Catalog.Items.Count == 1, "filter project name");
        window.LibraryQuery.Clear();
        Render("overview");
        Render("overview-small", true);
        Open();
        await Ready();
        Click(v.Members);
        Click(v.Archive);
        Click(v.Confirm);
        await Ready("已归档");
        Require((await other.ProjectsAsync(row.Binding, session, default)).Length == 0, "archive removes member access");
        Open();
        Click(v.Confirm);
        await Ready("已恢复");
        Click(v.Related);
        await Ready();
        Require(window.LibraryResources.Visibility == Visibility.Visible && window.Projects.Visibility == Visibility.Collapsed &&
            (string)((TreeViewItem)tree.SelectedItem).Tag == folder.Id, "linked resource folder opens and restores library tools");
        Require(rowSurface.Background == normal, "deselect restores project row");
        Require(!window.IsVisible, "project UI remained offscreen");
    }
}
