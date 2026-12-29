using System.Windows;
using System.Windows.Controls.Primitives;
using ResourceManager.Core;
using Wpf = System.Windows.Controls;

namespace ResourceManager.App;

public partial class MainWindow
{
    private double libraryPreferredWidth = 232;
    private bool libraryManaging;
    private string? proposalItem;
    private bool requestingPermission;
    private LibraryRequest[] libraryRequests = [];
    private string reviewFilter = "pending";

    private void SizeLibraryWorkspace(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || LibraryNavigation == null) return;
        FitNavigation(libraryPreferredWidth);
    }

    private void ResizeLibraryNavigation(object sender, DragDeltaEventArgs e) =>
        libraryPreferredWidth = FitNavigation(LibraryNavigation.Width + e.HorizontalChange);

    private double FitNavigation(double width)
    {
        var max = Math.Clamp(LibraryWorkspace.ActualWidth - 496, 176, 480);
        return LibraryNavigation.Width = Math.Clamp(width, 176, max);
    }

    private void DisplayLibraryCollaboration(LibraryItem item)
    {
        LibraryCollaboration.Visibility = !choosingReference && libraryIndex.Catalog.Collaboration ? Visibility.Visible : Visibility.Collapsed;
        var owner = item.Owner == LibraryDevice;
        LibraryToggleVisibility.Visibility = owner ? Visibility.Visible : Visibility.Collapsed;
        LibraryToggleVisibility.Content = item.AdminHidden ? "管理员已关闭" : item.Hidden ? "开放资源" : "关闭资源";
        LibraryToggleVisibility.IsEnabled = !item.AdminHidden;
        LibraryToggleVisibility.ToolTip = item.AdminHidden ? "请联系服务端管理员" : item.Hidden ? "恢复对其他成员展示" : "仅自己可见，保留所有版本和引用";
        LibraryAsk.Visibility = !libraryIndex.CanEdit(item, LibraryDevice) ? Visibility.Visible : Visibility.Collapsed;
        LibrarySuggest.Visibility = owner ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleLibraryVisibility(object sender, RoutedEventArgs args)
    {
        if (SelectedLibrary is not { } item || item.Owner != LibraryDevice || item.AdminHidden) return;
        RunLibrary(async row =>
        {
            var result = await workspaceClient!.SetLibraryVisibilityAsync(row.Binding, row.Session!, item.Id,
                new(item.Revision, !item.Hidden), updateCancellation.Token);
            await LoadLibraryCatalog(row, libraryScope, result.Id);
            LibraryFeedback.Text = result.Hidden ? "已关闭，其他成员无法查看或下载。版本和引用已保留。" : "已重新开放。";
        });
    }

    private void ShowLibraryManagement(Wpf.Panel panel, string title)
    {
        CancelLibraryRefresh();
        libraryManaging = true;
        coverLoad?.Cancel();
        LibraryBrowse.Visibility = Visibility.Collapsed;
        LibraryManagement.Visibility = Visibility.Visible;
        LibraryManagementTitle.Text = title;
        foreach (var view in new Wpf.Panel[] { LibraryCompose, LibraryReview, LibraryPermissions })
            view.Visibility = view == panel ? Visibility.Visible : Visibility.Collapsed;
        LibraryFeedback.Clear();
    }

    private void CloseLibraryManagement()
    {
        if (!libraryManaging) return;
        libraryManaging = false;
        LibraryManagement.Visibility = Visibility.Collapsed;
        LibraryBrowse.Visibility = Visibility.Visible;
        proposalItem = null;
        LibraryMessage.Clear();
        libraryRequests = [];
        LibraryRequests.ItemsSource = null;
        QueueLibraryPictures();
    }

    private void BackFromLibraryManagement(object sender, RoutedEventArgs args)
    {
        CloseLibraryManagement();
        LibraryFeedback.Clear();
    }

    private void ComposeLibraryProposal(object sender, RoutedEventArgs args)
    {
        if (SelectedLibrary is not { } item || item.Owner == LibraryDevice) return;
        proposalItem = item.Id;
        requestingPermission = sender == LibraryAsk;
        ShowLibraryManagement(LibraryCompose, (requestingPermission ? "申请修改权限" : "提交修改意见") + "  ·  " + item.Name);
        LibraryPrompt.Text = requestingPermission ? "给上传者的申请理由（选填）" : "希望上传者修改什么？";
        LibrarySendProposal.Content = requestingPermission ? "提交申请" : "提交意见";
    }

    private void SendLibraryProposal(object sender, RoutedEventArgs args)
    {
        if (proposalItem is not { } id) return;
        var data = new LibraryProposal(requestingPermission, LibraryMessage.Text.Trim());
        if (!data.RequestEdit && data.Message.Length == 0) { LibraryFeedback.Text = "请填写修改意见。"; return; }
        RunLibrary(async row =>
        {
            await workspaceClient!.ProposeLibraryChangeAsync(row.Binding, row.Session!, id, data, updateCancellation.Token);
            CloseLibraryManagement();
            LibraryFeedback.Text = "已提交，可在“申请与修改意见”中查看进度。";
        });
    }

    private void OpenLibraryInbox(object sender, RoutedEventArgs args) => RunLibrary(async row =>
    {
        var result = await workspaceClient!.GetLibraryRequestsAsync(row.Binding, row.Session!, updateCancellation.Token);
        if (row != LibraryServer.SelectedItem) return;
        if (!libraryManaging) reviewFilter = "pending";
        ShowLibraryManagement(LibraryReview, "申请与修改意见");
        libraryRequests = result;
        ShowRequests();
    });

    private void ChangeReviewFilter(object sender, RoutedEventArgs args)
    {
        reviewFilter = (string)((FrameworkElement)sender).Tag;
        ShowRequests();
    }

    private bool MatchesLibraryRequest(LibraryRequest request, string filter) => filter == "sent"
        ? request.Author == LibraryDevice
        : request.Author != LibraryDevice && (request.Approved == null) == (filter == "pending");

    private void ShowRequests()
    {
        foreach (var button in new[] { LibraryPending, LibrarySent, LibraryHandled })
            button.Style = (Style)FindResource((string)button.Tag == reviewFilter ? "BlueAction" : "SoftAction");
        var rows = libraryRequests.Where(r => MatchesLibraryRequest(r, reviewFilter)).ToArray();
        LibraryReviewActions.Visibility = reviewFilter == "pending" ? Visibility.Visible : Visibility.Collapsed;
        LibraryRequestCount.Text = $"{rows.Length} 条";
        LibraryRequests.ItemsSource = rows;
        LibraryEmptyRequests.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibraryChecks();
    }

    private void SelectLibraryRequests(object sender, RoutedEventArgs args)
    {
        if (LibraryRequests.SelectedItems.Count == LibraryRequests.Items.Count) LibraryRequests.UnselectAll();
        else LibraryRequests.SelectAll();
    }

    private void LibraryRequestSelection(object sender, RoutedEventArgs args) => UpdateLibraryChecks();

    private void UpdateLibraryChecks()
    {
        var selected = LibraryRequests.SelectedItems.Count;
        LibraryApprove.IsEnabled = LibraryDecline.IsEnabled = selected is > 0 and <= 200;
        LibrarySelectAll.Content = selected > 0 && selected == LibraryRequests.Items.Count ? "取消全选" : "全选";
        LibraryChecked.Text = selected > 200 ? "每次最多处理 200 条" : $"已选 {selected} 条";
    }

    private void DecideLibraryRequests(object sender, RoutedEventArgs args)
    {
        var ids = LibraryRequests.SelectedItems.Cast<LibraryRequest>().Select(r => r.Id).ToArray();
        if (reviewFilter != "pending" || ids.Length is 0 or > 200) return;
        RunLibrary(async row =>
        {
            var result = await workspaceClient!.ReviewLibraryRequestsAsync(row.Binding, row.Session!,
                new(ids, sender == LibraryApprove), updateCancellation.Token);
            libraryRequests = libraryRequests.Select(r => ids.Contains(r.Id) ? r with { Approved = sender == LibraryApprove } : r).ToArray();
            ShowRequests();
            await LoadLibraryCatalog(row, libraryScope, SelectedLibrary?.Id);
            LibraryFeedback.Text = $"已处理 {result} 条。";
        });
    }

    private void OpenLibraryProject(object sender, RoutedEventArgs args)
    {
        if (LibraryServer.SelectedItem is not ServerTabRow row || libraryIndex.Project(libraryScope ?? "") is not { } project ||
            project.Owner != LibraryDevice) return;
        ShowProjectMembers(row, project);
    }

    private void ShowProjectMembers(ServerTabRow row, LibraryFolder project)
    {
        ShowLibraryManagement(LibraryPermissions, "项目权限  ·  " + project.Name);
        var members = project.ProjectMembers ?? [];
        var choices = row.Members.Where(m => m.DeviceId != LibraryDevice && !members.Contains(m.DeviceId))
            .Select(m => new EditorChoice(m.DeviceId, $"{m.Nickname}  ·  {m.DeviceId[..Math.Min(8, m.DeviceId.Length)]}")).ToArray();
        LibraryProjectCandidate.ItemsSource = choices;
        LibraryProjectCandidate.SelectedIndex = choices.Length == 0 ? -1 : 0;
        LibraryGrantProject.IsEnabled = choices.Length > 0;
        LibraryProjectMembers.ItemsSource = members.Select(id => new EditorChoice(id,
            (row.Members.FirstOrDefault(m => m.DeviceId == id)?.Nickname ?? "离线设备") + "  ·  " + id)).ToArray();
    }

    private void GrantProjectAccess(object sender, RoutedEventArgs args)
    {
        if (LibraryProjectCandidate.SelectedItem is EditorChoice choice) SetProjectAccess(choice.Id, true);
    }

    private void RevokeProjectAccess(object sender, RoutedEventArgs args) =>
        SetProjectAccess((string)((FrameworkElement)sender).Tag, false);

    private void SetProjectAccess(string device, bool allow)
    {
        if (libraryIndex.Project(libraryScope ?? "") is not { } project || project.Owner != LibraryDevice) return;
        RunLibrary(async row =>
        {
            var saved = await workspaceClient!.SetLibraryProjectMemberAsync(row.Binding, row.Session!, project.Id,
                new(device, allow), updateCancellation.Token);
            var catalog = libraryIndex.Catalog;
            libraryIndex = new(catalog with { Folders = catalog.Folders.Select(f => f.Id == saved.Id ? saved : f).ToArray() });
            ShowProjectMembers(row, saved);
            LibraryFeedback.Text = allow ? "已添加项目成员。" : "已撤销项目权限，单独授权保持不变。";
        });
    }
}
