using System.IO;
using System.Text.Json;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private LibraryItem[] libraryItems = [];
    private bool libraryBusy;
    private LibraryItem? SelectedLibrary => LibraryList.SelectedItem as LibraryItem;
    private string LibraryDevice => store.GetSettings().Profile.DeviceId;
    private sealed record EditorChoice(string Id, string Label);

    private async Task<AiBridgeResponse> LibraryBridge(string command, JsonElement args, CancellationToken token)
    {
        var row = RequiredOnlineServer(args);
        if (!row.SupportsLibrary) return new(false, "library_requires_server_0.4.0");
        var items = await workspaceClient!.LibraryAsync(row.Binding, row.Session!, token);
        if (command == "library_search")
        {
            var query = Optional(args, "query", 200) ?? "";
            var start = OptionalLong(args, "offset") ?? 0;
            if (start is < 0 or > int.MaxValue) return new(false, "invalid_offset");
            var offset = (int)start;
            var matches = items.Where(i => i.Matches(query)).ToArray();
            return new(true, Data: new { total = matches.Length, items = matches.Skip(offset).Take(20) });
        }
        var id = Required(args, "itemId", 64);
        var number = OptionalLong(args, "version") ?? 0;
        var version = items.SingleOrDefault(i => i.Id == id)?.Versions.FirstOrDefault(v => number == 0 || v.Number == number);
        if (version == null) return new(false, "library_version_not_found");
        var path = await workspaceClient.FetchLibraryAsync(row.Binding, () => row.Session, version,
            Path.Combine(store.DataDirectory, "library-downloads"), token);
        return new(true, Data: new { id, version.Number, version.Storage, path, version.Bytes });
    }

    private void OpenLibrary()
    {
        if (libraryBusy) return;
        if (Servers.Count == 0) DisplayLibrary();
        LibraryCategory.ItemsSource = LibraryItem.Categories;
        if (LibraryCategory.SelectedIndex < 0) LibraryCategory.SelectedIndex = 0;
        if (LibraryServer.SelectedIndex < 0 && Servers.Count > 0)
            LibraryServer.SelectedItem = Servers.FirstOrDefault(s => s.SupportsLibrary) ?? Servers[0];
        else ReloadLibrary();
    }

    private async void RunLibrary(Func<ServerTabRow, Task> work)
    {
        if (libraryBusy) return;
        libraryBusy = true;
        LibraryTab.IsEnabled = false;
        try
        {
            if (LibraryServer.SelectedItem is not ServerTabRow row || row.Session == null || row.Status != "在线")
                throw new IOException("请先在「服务器」页面连接服务器，然后刷新。");
            if (!row.SupportsLibrary) throw new IOException("此服务器尚未启用资源库，请升级到 0.4.0 或更高版本。");
            LibraryFeedback.Text = "处理中…";
            await work(row);
        }
        catch (WorkspaceException ex) when (ex.Code == System.Net.HttpStatusCode.Conflict)
        { LibraryFeedback.Text = "版本冲突，请刷新后核对最新内容。"; }
        catch (WorkspaceException ex) when (ex.Code == System.Net.HttpStatusCode.Forbidden)
        { LibraryFeedback.Text = "当前设备没有此操作的权限，请刷新后联系发布者。"; }
        catch (Exception ex) { LibraryFeedback.Text = ex.Message; }
        finally { libraryBusy = false; LibraryTab.IsEnabled = true; }
    }

    private void LibraryServerChanged(object sender, RoutedEventArgs e)
    {
        if (LibraryList == null) return;
        libraryItems = [];
        LibraryList.ItemsSource = null;
        DisplayLibrary();
        LibraryNote.Clear();
        ReloadLibrary();
    }

    private void RefreshLibrary(object sender, RoutedEventArgs e) => ReloadLibrary();
    private void ReloadLibrary() => RunLibrary(async row =>
    {
        libraryItems = await workspaceClient!.LibraryAsync(row.Binding, row.Session!, default);
        ShowLibrary(SelectedLibrary?.Id);
        LibraryFeedback.Text = libraryItems.Length == 0 ? "尚无资源，可以新建资源。" : "";
    });

    private void FilterLibrary(object sender, RoutedEventArgs e) => ShowLibrary(SelectedLibrary?.Id);
    private void ShowLibrary(string? id)
    {
        var list = libraryItems.Where(i => i.Matches(LibraryQuery.Text)).ToArray();
        LibraryList.ItemsSource = list;
        LibraryList.SelectedItem = list.FirstOrDefault(i => i.Id == id) ?? list.FirstOrDefault();
        DisplayLibrary();
    }

    private void NewLibraryItem(object sender, RoutedEventArgs e)
    {
        LibraryList.SelectedIndex = -1;
        LibraryName.Clear();
        LibraryNote.Clear();
        DisplayLibrary(true);
    }

    private void LibrarySelectionChanged(object sender, RoutedEventArgs e) => DisplayLibrary();
    private void DisplayLibrary(bool create = false)
    {
        var item = SelectedLibrary;
        LibraryTitle.Text = create ? "新建资源" : item?.Name ?? "请选择或新建资源";
        LibraryCreate.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        LibraryDetails.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        LibrarySubmit.Visibility = create || item?.CanEdit(LibraryDevice) == true ? Visibility.Visible : Visibility.Collapsed;
        if (item == null || LibraryServer.SelectedItem is not ServerTabRow row) return;
        string Name(string id) => row.Members.FirstOrDefault(m => m.DeviceId == id)?.Nickname ?? id;
        LibraryOwner.Text = $"{item.Category}   ·   发布者 {Name(item.Owner)}";
        LibraryAccess.Visibility = item.Owner == LibraryDevice ? Visibility.Visible : Visibility.Collapsed;
        LibraryEditors.Text = item.Editors.Length == 0 ? "仅发布者可提交" : string.Join("、", item.Editors.Select(Name));
        LibraryMember.ItemsSource = row.Members.Select(m => m.DeviceId).Union(item.Editors).Where(id => id != item.Owner)
            .Select(id => new EditorChoice(id, $"{Name(id)} · {id[..8]}")).ToArray();
        LibraryHistory.ItemsSource = item.Versions;
        LibraryHistory.SelectedIndex = 0;
    }

    private void LibraryVersionChanged(object sender, RoutedEventArgs e)
    {
        if (LibraryHistory.SelectedItem is LibraryVersion version && LibraryServer.SelectedItem is ServerTabRow row)
            LibraryDescription.Text = $"提交者 {row.Members.FirstOrDefault(m => m.DeviceId == version.Author)?.Nickname ?? version.Author}\n{version.Note}";
    }

    private void AcceptLibrary(LibraryItem item)
    {
        libraryItems = [item, .. libraryItems.Where(i => i.Id != item.Id)];
        LibraryQuery.Clear();
        ShowLibrary(item.Id);
    }

    private void ChangeEditor(object sender, RoutedEventArgs e)
    {
        if (SelectedLibrary is not { } item || LibraryMember.SelectedItem is not EditorChoice member)
        { LibraryFeedback.Text = "请选择需要调整权限的设备。"; return; }
        var allow = ((FrameworkElement)sender).Tag is "allow";
        RunLibrary(async row =>
        {
            AcceptLibrary(await workspaceClient!.SetEditorAsync(row.Binding, row.Session!, item.Id, new(member.Id, allow), default));
            LibraryFeedback.Text = allow ? "已授予提交权限。" : "已撤销提交权限。";
        });
    }

    private void SubmitLibrary(object sender, RoutedEventArgs e)
    {
        var item = SelectedLibrary;
        var name = item?.Name ?? LibraryName.Text.Trim();
        if (name.Length == 0) { LibraryFeedback.Text = "请输入资源名称。"; return; }
        string path;
        if (((FrameworkElement)sender).Tag is "folder")
        {
            var picker = new Microsoft.Win32.OpenFolderDialog();
            if (picker.ShowDialog(this) != true) return;
            path = picker.FolderName;
        }
        else
        {
            var picker = new Microsoft.Win32.OpenFileDialog();
            if (picker.ShowDialog(this) != true) return;
            path = picker.FileName;
        }
        RunLibrary(async row =>
        {
            var progress = new Progress<UploadJob>(j => { if (libraryBusy) LibraryFeedback.Text = $"{j.Status}  {j.Sent:N0} / {j.Total:N0} B"; });
            var saved = await workspaceClient!.PublishLibraryAsync(row.Binding, () => row.Session, item, name,
                item?.Category ?? (string)LibraryCategory.SelectedItem, LibraryNote.Text, path, progress, default);
            LibraryNote.Clear();
            AcceptLibrary(saved);
            LibraryFeedback.Text = $"已提交 {saved.Label}";
        });
    }

    private void FetchLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryHistory.SelectedItem is not LibraryVersion version) return;
        var picker = new Microsoft.Win32.OpenFolderDialog();
        if (picker.ShowDialog(this) != true) return;
        RunLibrary(async row =>
        {
            var path = await workspaceClient!.FetchLibraryAsync(row.Binding, () => row.Session, version, picker.FolderName, default);
            LibraryFeedback.Text = "已校验并保存到 " + path;
        });
    }
}
