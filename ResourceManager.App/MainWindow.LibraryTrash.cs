using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private sealed record TrashRow(LibraryTrashEntry Entry, string RestorePath)
    {
        public string Summary => $"{Entry.Item.Category}  ·  {Entry.Item.Versions.Length} 个版本  ·  {LibrarySize(Entry.Item.Versions.Sum(v => v.Bytes))}";
        public string Deleted => Entry.DeletedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    }

    private async Task RefreshLibraryTrash(ServerTabRow row)
    {
        var entries = await workspaceClient!.LibraryTrashAsync(row.Binding, row.Session!, default);
        if (LibraryServer.SelectedItem != row) return;
        var selection = (LibraryTrashList.SelectedItem as TrashRow)?.Entry.Item.Id;
        var rows = entries.Select(e => new TrashRow(e,
            libraryIndex.PathOf(libraryIndex.Folders.ContainsKey(e.Item.FolderId) ? e.Item.FolderId : ""))).ToArray();
        LibraryTrashTitle.Text = $"我的回收站  ·  {row.Name}";
        LibraryTrashList.ItemsSource = rows;
        LibraryTrashList.SelectedItem = rows.FirstOrDefault(e => e.Entry.Item.Id == selection) ?? rows.FirstOrDefault();
        LibraryTrashEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryBrowse.Visibility = Visibility.Collapsed;
        LibraryTrashPanel.Visibility = Visibility.Visible;
        LibraryFeedback.Clear();
    }

    private void OpenLibraryTrash(object sender, RoutedEventArgs e) => RunLibrary(RefreshLibraryTrash);

    private void CloseLibraryTrash(object sender, RoutedEventArgs e)
    {
        LibraryTrashPanel.Visibility = Visibility.Collapsed;
        LibraryBrowse.Visibility = Visibility.Visible;
        LibraryTrashList.ItemsSource = null;
        ReloadLibrary();
    }

    private void TrashSelectionChanged(object sender, RoutedEventArgs e)
    {
        var row = LibraryTrashList.SelectedItem as TrashRow;
        LibraryRestore.IsEnabled = row is { Entry.Purging: false };
        LibraryPurge.IsEnabled = row != null;
        LibraryPurge.Content = row?.Entry.Purging == true ? "继续清理" : "彻底删除";
        LibraryTrashLocation.Text = row == null ? "" : row.Entry.Purging
            ? "清理已开始，不能恢复。文件占用解除后可继续清理。" : $"还原到  {row.RestorePath}";
    }

    private void TrashLibraryItem(object sender, RoutedEventArgs e)
    {
        if (SelectedLibrary is not { } item || choosingReference) return;
        var links = libraryIndex.References(item.Id).Select(l => libraryIndex.PathOf(l.FolderId)).ToArray();
        if (links.Length != 0)
        {
            LibraryFeedback.Text = $"请先核对并移除项目引用。{string.Join("、", links)}";
            return;
        }
        if (!libraryIndex.CanTrash(item, LibraryDevice)) return;
        var bin = item.Owner == LibraryDevice ? "我的回收站" : "上传者的回收站";
        if (System.Windows.MessageBox.Show(this, $"将「{item.Name}」和全部 {item.Versions.Length} 个版本移入{bin}？其他人将无法再下载。", "删除资源",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        RunLibrary(async row =>
        {
            await workspaceClient!.DeleteLibraryAsync(row.Binding, row.Session!, item.Id, LibraryDelete.For(item), default);
            await LoadLibraryCatalog(row, libraryScope, null);
            LibraryFeedback.Text = $"「{item.Name}」已移入{bin}。";
        });
    }

    private void RestoreLibraryItem(object sender, RoutedEventArgs e)
    {
        if (LibraryTrashList.SelectedItem is not TrashRow { Entry.Purging: false } selected) return;
        RunLibrary(async row =>
        {
            var item = selected.Entry.Item;
            var restored = await workspaceClient!.RestoreLibraryAsync(row.Binding, row.Session!, item.Id, LibraryDelete.For(item), default);
            LibraryTrashPanel.Visibility = Visibility.Collapsed;
            LibraryBrowse.Visibility = Visibility.Visible;
            LibraryTrashList.ItemsSource = null;
            await LoadLibraryCatalog(row, restored.FolderId, restored.Id, clearFilters: true);
            LibraryFeedback.Text = $"已还原「{restored.Name}」。";
        });
    }

    private void PurgeLibraryItem(object sender, RoutedEventArgs e)
    {
        if (LibraryTrashList.SelectedItem is not TrashRow selected) return;
        var item = selected.Entry.Item;
        if (System.Windows.MessageBox.Show(this, $"彻底删除「{item.Name}」的全部 {item.Versions.Length} 个版本？服务器文件将无法恢复。", "彻底删除",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        RunLibrary(async row =>
        {
            try { await workspaceClient!.PurgeLibraryAsync(row.Binding, row.Session!, item.Id, LibraryDelete.For(item), default); }
            finally { await RefreshLibraryTrash(row); }
            LibraryFeedback.Text = $"已彻底删除「{item.Name}」。";
        });
    }
}
