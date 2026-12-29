using System.Windows;
using Wpf = System.Windows.Controls;

namespace ResourceManager.App;

public partial class MainWindow
{
    private const string ProjectPrefix = GitProjectsKey + "/";
    private string? gitScope;
    private string[] projectDirectories = [];
    private readonly Dictionary<string, System.Windows.Controls.TreeViewItem> projectNodes = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsProjectKey(string key) => key == GitProjectsKey || key.StartsWith(ProjectPrefix, StringComparison.Ordinal);
    private static string ProjectKey(string? path) => path == null ? GitProjectsKey : ProjectPrefix + path;
    private static string ProjectCaption(string path) => path == "" ? "未分类" : path.Replace("/", " / ");
    private static string ParentProjectKey(string path)
    {
        var at = path.LastIndexOf('/');
        return at >= 0 ? ProjectKey(path[..at]) : GitProjectsKey;
    }

    private void BuildProjectGroups(Wpf.TreeViewItem root, HashSet<string> collapsed)
    {
        projectNodes.Clear();
        projectNodes[GitProjectsKey] = root;
        var paths = projectDirectories.ToLookup(ParentProjectKey, StringComparer.OrdinalIgnoreCase);
        void AddChildren(Wpf.TreeViewItem node, string key)
        {
            node.IsExpanded = !collapsed.Contains(key) ||
                gitProjects && ProjectKey(gitScope).StartsWith(key + "/", StringComparison.OrdinalIgnoreCase);
            foreach (var path in paths[key])
            {
                var id = ProjectKey(path);
                var group = NavigationNode(id, path == "" ? "未分类" : path[(path.LastIndexOf('/') + 1)..], "\uE8B7");
                node.Items.Add(group);
                projectNodes[id] = group;
                AddChildren(group, id);
            }
        }
        AddChildren(root, GitProjectsKey);
    }

    internal void ProjectDirectoriesChanged(string[] directories, string? scope)
    {
        if (!gitProjects || LibraryServer.SelectedItem is not ServerTabRow row) return;
        if (directories.SequenceEqual(projectDirectories) && gitScope == scope) return;
        var preserve = gitScope == scope;
        projectDirectories = directories;
        gitScope = scope;
        if (libraryTreeServer != row || !projectNodes.TryGetValue(GitProjectsKey, out var root)) return;
        var collapsed = projectNodes.Where(e => e.Value.HasItems && !e.Value.IsExpanded)
            .Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scroll = LibraryTree.Template?.FindName("TreeScroll", LibraryTree) as Wpf.ScrollViewer;
        var x = scroll?.HorizontalOffset ?? 0;
        var y = scroll?.VerticalOffset ?? 0;
        changingLibraryFilters = true;
        try
        {
            root.Items.Clear();
            BuildProjectGroups(root, collapsed);
            var node = projectNodes.GetValueOrDefault(ProjectKey(gitScope), root);
            node.IsSelected = true;
            if (!preserve) node.BringIntoView(new Rect(0, 0, 1, 34));
            else if (scroll != null)
            {
                scroll.ScrollToHorizontalOffset(x);
                scroll.ScrollToVerticalOffset(y);
            }
        }
        finally { changingLibraryFilters = false; }
        UpdateProjectControls();
    }

    private void SetProjectMode(bool enabled)
    {
        CancelLibraryRefresh();
        gitProjects = enabled;
        coverLoad?.Cancel();
        LibraryFeedback.Clear();
        if (!enabled) { gitScope = null; Projects.Close(); }
        LibraryResources.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        Projects.Visibility = LibraryJoinGit.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LibraryHint.Text = enabled ? "搜索项目、备注、目录或成员" : "搜索资源或标签";
        LibraryNew.Content = enabled ? "＋  新建 Git 项目" : "＋  新建资源";
        LibraryFilter.Visibility = LibraryAddProject.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        changingLibraryFilters = true;
        try { ResetLibraryFilters(); }
        finally { changingLibraryFilters = false; }
        if (enabled && LibraryServer.SelectedItem is ServerTabRow row)
        {
            Projects.Filter("");
            Projects.Open(row, libraryIndex.Catalog.Folders, gitScope);
        }
        UpdateProjectControls();
    }

    private void UpdateProjectControls()
    {
        var locked = gitProjects && Projects.Locked;
        LibraryTree.IsEnabled = LibraryServer.IsEnabled = LibraryQuery.IsEnabled = LibraryReload.IsEnabled = !locked;
        LibraryNew.IsEnabled = LibraryJoinGit.IsEnabled = !gitProjects || !locked && Projects.Available;
        LibraryTagFilter.Visibility = !gitProjects && LibraryServer.SelectedItem is ServerTabRow { SupportsLibraryFolders: true }
            ? Visibility.Visible : Visibility.Collapsed;
        LibraryInbox.Visibility = !gitProjects && libraryIndex.Catalog.Collaboration ? Visibility.Visible : Visibility.Collapsed;
        if (gitProjects)
        {
            LibraryOpenTrash.Visibility = LibraryFolderActions.Visibility = Visibility.Collapsed;
        }
    }

    private void RequestGitProject(object sender, RoutedEventArgs e) => Projects.Request();

    private void OpenProjectResources(string id)
    {
        if (!Projects.Locked && libraryNodes.TryGetValue(id, out var node))
        {
            node.IsSelected = true;
            node.BringIntoView();
        }
    }
}
