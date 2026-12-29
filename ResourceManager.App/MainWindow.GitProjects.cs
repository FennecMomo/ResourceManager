using System.Windows;

namespace ResourceManager.App;

public partial class MainWindow
{
    private void SetProjectMode(bool enabled)
    {
        gitProjects = enabled;
        coverLoad?.Cancel();
        LibraryFeedback.Clear();
        if (!enabled) Projects.Close();
        LibraryResources.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        Projects.Visibility = LibraryJoinGit.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LibraryHint.Text = enabled ? "搜索项目、分支或成员" : "搜索资源或标签";
        LibraryNew.Content = enabled ? "＋  新建 Git 项目" : "＋  新建资源";
        LibraryFilter.Visibility = LibraryAddProject.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        changingLibraryFilters = true;
        try { ResetLibraryFilters(); }
        finally { changingLibraryFilters = false; }
        if (enabled && LibraryServer.SelectedItem is ServerTabRow row)
        {
            Projects.Filter("");
            Projects.Open(row, libraryIndex.Catalog.Folders);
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
