using System.Windows;
using ResourceManager.Core;
using Wpf = System.Windows.Controls;

namespace ResourceManager.App;

public partial class MainWindow
{
    private string? libraryScope; // null = all, "" = global, otherwise the stable folder id
    private bool choosingReference, changingLibraryFilters, libraryNaming;
    private sealed record LibraryFolderChoice(string Id, string Label);
    private readonly Dictionary<string, Wpf.TreeViewItem> libraryNodes = [];
    private ServerTabRow? libraryTreeServer;
    // This shortcut is a category filter across the catalog, never a stored folder id.
    private const string SkillsHubKey = ":skills";
    private const string MineKey = ":mine";
    internal const string GitProjectsKey = ":git-projects";
    private bool gitProjects;
    private bool myLibrary;
    private bool InSkillsHub => !myLibrary && libraryScope == null && LibraryFilter.SelectedItem is LibrarySkill.Category;
    private string? NavigationKey => gitProjects ? ProjectKey(gitScope) : myLibrary ? MineKey : InSkillsHub ? SkillsHubKey : libraryScope;
    private static string[] AvailableLibraryCategories(ServerTabRow row) =>
        row.SupportsLibrarySkills ? LibraryItem.Categories : LibraryItem.Categories.Where(c => c != LibrarySkill.Category).ToArray();

    private async Task<LibraryCatalog> ReadLibraryCatalog(ServerTabRow row, CancellationToken token) =>
        row.SupportsLibraryFolders
            ? await workspaceClient!.LibraryCatalogAsync(row.Binding, row.Session!, token)
            : new(await workspaceClient!.LibraryAsync(row.Binding, row.Session!, token), [], []);

    private async Task LoadLibraryCatalog(ServerTabRow row, string? scope, string? selected, bool clearFilters = false)
    {
        var catalog = await ReadLibraryCatalog(row, updateCancellation.Token);
        var index = await Task.Run(() => new LibraryIndex(catalog));
        if (row != LibraryServer.SelectedItem) return;
        ApplyLibraryCatalog(row, index, scope, selected, clearFilters);
    }

    private (bool, bool, bool, bool, bool, bool, bool, bool, bool)? appliedFeatures;
    private (string Device, string Nickname)[] appliedMembers = [];

    // A new HTTP response has new arrays and dictionaries even when every field is unchanged.
    // Revision alone does not cover counters, contacts or rights.
    private static bool SameItem(LibraryItem left, LibraryItem right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left with { Editors = right.Editors, Versions = right.Versions, Tags = right.Tags, Contacts = right.Contacts } != right ||
            !left.Editors.AsSpan().SequenceEqual(right.Editors) || !left.Versions.AsSpan().SequenceEqual(right.Versions) ||
            !left.Tags.AsSpan().SequenceEqual(right.Tags)) return false;
        if (ReferenceEquals(left.Contacts, right.Contacts)) return true;
        if (left.Contacts == null || right.Contacts == null || left.Contacts.Count != right.Contacts.Count) return false;
        foreach (var (id, contact) in left.Contacts)
            if (!right.Contacts.TryGetValue(id, out var other) || other != contact) return false;
        return true;
    }

    private static bool SameFolders(LibraryFolder[] left, LibraryFolder[] right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            var a = left[i];
            var b = right[i];
            // No project member list and an explicitly empty one have different add permissions.
            if (a with { ProjectMembers = b.ProjectMembers } != b ||
                (a.ProjectMembers == null) != (b.ProjectMembers == null) ||
                !a.ProjectMembers.AsSpan().SequenceEqual(b.ProjectMembers)) return false;
        }
        return true;
    }

    internal void ApplyLibraryCatalog(ServerTabRow row, LibraryIndex index, string? scope, string? selected, bool clearFilters)
    {
        var previous = libraryIndex.Catalog;
        var next = index.Catalog;
        var sameServer = libraryTreeServer == row && appliedFeatures == row.LibraryFeatures;
        var sameScope = sameServer && !clearFilters && scope == libraryScope &&
            (scope == null || scope.Length == 0 || index.Folders.ContainsKey(scope));
        var sameTree = sameScope && previous.Collaboration == next.Collaboration && SameFolders(previous.Folders, next.Folders);
        var members = row.Members.Select(m => (m.DeviceId, m.Nickname)).ToArray();
        var sameItems = sameServer && cards.Length == next.Items.Length;
        for (var i = 0; sameItems && i < cards.Length; ++i)
            sameItems = SameItem(cards[i].Item, next.Items[i]);

        lastLibraryLoad = Environment.TickCount64;
        if (sameTree && sameItems && (selected == null || selected == SelectedLibrary?.Id) &&
            previous.References.AsSpan().SequenceEqual(next.References) && appliedMembers.AsSpan().SequenceEqual(members) &&
            LibraryList.ItemsSource != null && !gitProjects) return;

        appliedFeatures = row.LibraryFeatures;
        appliedMembers = members;
        libraryIndex = index;
        if (scope != null || !row.SupportsLibraryFolders) myLibrary = false;
        libraryScope = row.SupportsLibraryFolders && scope != null && (scope == "" || index.Folders.ContainsKey(scope)) ? scope : null;
        if (string.IsNullOrEmpty(libraryScope)) choosingReference = false;
        if (!sameItems)
        {
            var existing = sameServer ? cards.ToDictionary(c => c.Item.Id) : [];
            cards = next.Items.Select(item =>
            {
                if (existing.TryGetValue(item.Id, out var card) && card.Item.Revision == item.Revision &&
                    card.Item.HasCover == item.HasCover && card.Item.Owner == item.Owner)
                {
                    if (!SameItem(card.Item, item)) card.ReplaceItem(item);
                    return card;
                }
                return new LibraryCard(item);
            }).ToArray();
        }
        if (!sameTree || !sameItems && !previous.Items.SelectMany(i => i.Tags ?? []).ToHashSet(StringComparer.Ordinal)
                .SetEquals(next.Items.SelectMany(i => i.Tags ?? [])))
            RefreshLibraryNavigation(row, clearFilters);
        ShowLibrary(selected ?? (sameScope ? SelectedLibrary?.Id : null), preservePosition: sameScope);
    }

    private void ResetLibraryFilters(bool skillsHub = false)
    {
        LibraryQuery.Clear();
        if (skillsHub) LibraryFilter.SelectedItem = LibrarySkill.Category;
        else LibraryFilter.SelectedIndex = 0;
        LibraryTagFilter.SelectedIndex = 0;
    }

    private Wpf.TreeViewItem NavigationNode(string? id, string name, string glyph)
    {
        var header = new Wpf.StackPanel { Orientation = Wpf.Orientation.Horizontal };
        var title = new Wpf.TextBlock { Text = name };
        if (id?.StartsWith(ProjectPrefix, StringComparison.Ordinal) == true)
        {
            var icon = new System.Windows.Shapes.Path
            {
                Data = System.Windows.Media.Geometry.Parse("M1,2 L6,2 L8,4 L15,4 15,13 1,13 Z"),
                StrokeThickness = 1.25, StrokeLineJoin = System.Windows.Media.PenLineJoin.Round,
                Margin = new Thickness(0, 0, 7, 1), VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                new System.Windows.Data.Binding(nameof(title.Foreground)) { Source = title });
            header.Children.Add(icon);
        }
        else header.Children.Add(new Wpf.TextBlock
        {
            Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0)
        });
        header.Children.Add(title);
        var node = new Wpf.TreeViewItem { Header = header, Tag = id,
            ToolTip = id != null && id.StartsWith(ProjectPrefix, StringComparison.Ordinal) ? ProjectCaption(id[ProjectPrefix.Length..]) :
                id == GitProjectsKey ? "管理 Git 项目与本机工程" : id == SkillsHubKey ? "查看所有独立 Skill" : id == null ? name : libraryIndex.PathOf(id) };
        return node;
    }

    private void RefreshLibraryNavigation(ServerTabRow row, bool clearFilters, bool keepSkillsHub = false)
    {
        changingLibraryFilters = true;
        try
        {
            var supported = row.SupportsLibraryFolders;
            var category = LibraryFilter.SelectedItem as string;
            LibraryFilter.ItemsSource = AvailableLibraryCategories(row).Prepend("全部分类").ToArray();
            LibraryFilter.SelectedItem = category;
            if (LibraryFilter.SelectedIndex < 0) LibraryFilter.SelectedIndex = 0;
            LibraryInbox.Visibility = libraryIndex.Catalog.Collaboration ? Visibility.Visible : Visibility.Collapsed;
            LibraryGrip.Visibility = LibraryNavigation.Visibility = LibraryScopeBar.Visibility = LibraryTagFilter.Visibility =
                supported ? Visibility.Visible : Visibility.Collapsed;
            var tag = LibraryTagFilter.SelectedIndex > 0 ? LibraryTagFilter.SelectedItem as string : null;
            var tags = libraryIndex.Catalog.Items.SelectMany(i => i.Tags ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
            LibraryTagFilter.ItemsSource = new[] { "全部标签" }.Concat(tags).ToArray();
            LibraryTagFilter.SelectedIndex = 1 + tags.FindIndex(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
            if (clearFilters) ResetLibraryFilters(keepSkillsHub);

            // Rebuilding the same server's directory must not pull the view back to the
            // selected row when the user has scrolled away to browse other folders.
            var sameServer = libraryTreeServer == row;
            var preserve = sameServer && LibraryTree.SelectedItem is Wpf.TreeViewItem previous &&
                Equals(previous.Tag, NavigationKey);
            var scroll = LibraryTree.Template?.FindName("TreeScroll", LibraryTree) as Wpf.ScrollViewer;
            var offset = preserve && scroll != null ? new System.Windows.Point(scroll.HorizontalOffset, scroll.VerticalOffset) : default;
            if (scroll != null) smoothScrollTargets.Remove(scroll);
            libraryTreeServer = row;
            if (!sameServer) projectDirectories = [];
            var collapsedProjects = projectNodes.Where(e => sameServer && e.Value.HasItems && !e.Value.IsExpanded)
                .Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            projectNodes.Clear();
            var collapsed = libraryNodes.Where(n => sameServer && n.Value.HasItems && !n.Value.IsExpanded).Select(n => n.Key).ToHashSet();
            libraryNodes.Clear();
            LibraryTree.Items.Clear();
            if (!supported) return;
            var children = libraryIndex.Catalog.Folders.ToLookup(f => f.ParentId);
            Wpf.TreeViewItem? selected = null;
            void Add(Wpf.ItemCollection items, string? id, string name, string glyph)
            {
                var node = NavigationNode(id, name, glyph);
                items.Add(node);
                if (NavigationKey == id) selected = node;
                if (id == GitProjectsKey)
                {
                    BuildProjectGroups(node, collapsedProjects);
                    if (gitProjects) selected = projectNodes.GetValueOrDefault(ProjectKey(gitScope), node);
                    return;
                }
                if (string.IsNullOrEmpty(id) || id is SkillsHubKey or MineKey) return;
                libraryNodes[id] = node;
                node.IsExpanded = !collapsed.Contains(id) || libraryScope != null && libraryIndex.Includes(id, libraryScope);
                foreach (var child in children[id]) Add(node.Items, child.Id, child.Name, "\uE8B7");
            }
            Add(LibraryTree.Items, null, "全部资源", "\uE80A");
            Add(LibraryTree.Items, MineKey, "我的资源", "\uE77B");
            if (row.SupportsLibrarySkills) Add(LibraryTree.Items, SkillsHubKey, "SkillsHub", "\uE734");
            Add(LibraryTree.Items, GitProjectsKey, "项目", "\uE8F1");
            Add(LibraryTree.Items, "", LibraryCatalog.GlobalName, "\uE774");
            foreach (var project in children[""]) Add(LibraryTree.Items, project.Id, project.Name, "\uE821");
            if (selected != null)
            {
                selected.IsSelected = true;
                if (scroll != null && preserve)
                {
                    scroll.ScrollToHorizontalOffset(offset.X);
                    scroll.ScrollToVerticalOffset(offset.Y);
                }
                else
                {
                    if (selected.Tag == null) scroll?.ScrollToHome();
                    else selected.BringIntoView(new Rect(0, 0, 1, 34));
                }
            }
        }
        finally { changingLibraryFilters = false; }
    }

    private void LibraryFolderSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (changingLibraryFilters || e.NewValue is not Wpf.TreeViewItem node || NavigationKey == node.Tag as string) return;
        if (node.Tag is string key && IsProjectKey(key))
        {
            choosingReference = myLibrary = false;
            libraryScope = null;
            gitScope = key == GitProjectsKey ? null : key[ProjectPrefix.Length..];
            if (!gitProjects) SetProjectMode(true);
            else
            {
                LibraryQuery.Clear();
                Projects.SelectDirectory(gitScope);
            }
            return;
        }
        if (gitProjects) SetProjectMode(false);
        bool hub = node.Tag is SkillsHubKey;
        myLibrary = node.Tag is MineKey;
        libraryScope = hub || myLibrary ? null : node.Tag as string;
        SwitchReferenceMode(false, hub);
    }

    private void UpdateLibraryScopeBar()
    {
        bool project = !string.IsNullOrEmpty(libraryScope);
        LibraryFolderActions.Visibility = project && !choosingReference ? Visibility.Visible : Visibility.Collapsed;
        LibraryManageFolder.Visibility = project && libraryIndex.CanManage(libraryScope!, LibraryDevice)
            ? Visibility.Visible : Visibility.Collapsed;
        LibraryPickGlobal.Visibility = project ? Visibility.Visible : Visibility.Collapsed;
        LibraryPickGlobal.Content = choosingReference ? "取消选择" : "引用全局资源";
        LibraryAddProject.IsEnabled = !choosingReference;
        var canAdd = !project || libraryIndex.CanAdd(libraryScope!, LibraryDevice);
        LibraryNew.IsEnabled = !choosingReference && canAdd;
        LibraryAddFolder.IsEnabled = LibraryPickGlobal.IsEnabled = canAdd;
        var root = project ? libraryIndex.Project(libraryScope!) : null;
        LibraryProjectAccess.Visibility = libraryIndex.Catalog.Collaboration && root?.Owner == LibraryDevice && !choosingReference
            ? Visibility.Visible : Visibility.Collapsed;
        LibraryOpenTrash.Visibility = !choosingReference && LibraryServer.SelectedItem is ServerTabRow { SupportsLibraryTrash: true }
            ? Visibility.Visible : Visibility.Collapsed;
        if (libraryScope == null && LibraryTree.Items.Count > 0)
        {
            var shortcut = LibraryTree.Items.OfType<Wpf.TreeViewItem>().FirstOrDefault(n => n.Tag as string == NavigationKey);
            if (shortcut != null) shortcut.IsSelected = true;
        }
        var path = myLibrary ? "我的资源" : InSkillsHub ? "SkillsHub" : libraryScope == null ? "全部资源" : libraryIndex.PathOf(libraryScope).Replace("/", " / ");
        LibraryPathTitle.ToolTip = LibraryPathTitle.Text = choosingReference ? $"为「{path}」选择全局资源" : path;
    }

    private void SwitchReferenceMode(bool picking, bool skillsHub = false)
    {
        choosingReference = picking;
        changingLibraryFilters = true;
        try { ResetLibraryFilters(skillsHub); }
        finally { changingLibraryFilters = false; }
        LibraryFeedback.Clear();
        ShowLibrary(null);
    }

    private void PickGlobalLibrary(object sender, RoutedEventArgs e) => SwitchReferenceMode(!choosingReference);

    private void ConfirmLibraryReference(object sender, RoutedEventArgs e)
    {
        if (choosingReference && !string.IsNullOrEmpty(libraryScope) && SelectedLibrary is { FolderId: "" } item)
            ChangeLibraryReference(libraryScope, item.Id, true);
    }

    private void ChangeLibraryReference(string folder, string item, bool add) => RunLibrary(async row =>
    {
        await workspaceClient!.SetLibraryReferenceAsync(row.Binding, row.Session!, folder, item, add, default);
        choosingReference = false;
        await LoadLibraryCatalog(row, libraryScope, item, clearFilters: add);
        LibraryFeedback.Text = add ? "已引用全局资源，后续更新会同步到这里。" : "已移除引用，全局资源及其他引用均已保留。";
    });

    private void DisplayLibraryLocation(LibraryItem item, ServerTabRow row)
    {
        LibraryOrigin.Visibility = row.SupportsLibraryFolders ? Visibility.Visible : Visibility.Collapsed;
        bool linked = !choosingReference && !string.IsNullOrEmpty(libraryScope) && item.FolderId == "";
        LibraryModify.Content = linked ? "修改原资源" : "修改";
        LibraryConfirmReference.Visibility = choosingReference ? Visibility.Visible : Visibility.Collapsed;
        LibraryDownload.Visibility = choosingReference ? Visibility.Collapsed : Visibility.Visible;
        LibraryTagChips.Children.Clear();
        LibraryReferenceList.Children.Clear();
        if (!row.SupportsLibraryFolders) return;
        LibraryOrigin.Text = linked ? "来自全局资源 · 跟随最新版本" : libraryIndex.PathOf(item.FolderId).Replace("/", " / ");
        foreach (var tag in item.Tags ?? [])
        {
            var chip = new Wpf.Button
            {
                Content = new Wpf.TextBlock { Text = "#" + tag, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = "筛选标签 #" + tag, Height = 28, MaxWidth = 208, Margin = new Thickness(0, 7, 6, 0),
                Padding = new Thickness(8, 0, 8, 0), Style = (Style)FindResource("SecondaryButton")
            };
            chip.Click += (_, _) => LibraryTagFilter.SelectedIndex = LibraryTagFilter.Items.Cast<string>()
                .Skip(1).TakeWhile(t => !t.Equals(tag, StringComparison.OrdinalIgnoreCase)).Count() + 1;
            LibraryTagChips.Children.Add(chip);
        }
        if (choosingReference) return;
        var device = LibraryDevice;
        foreach (var link in libraryIndex.References(item.Id).Where(r => !linked || libraryIndex.Includes(libraryScope, r.FolderId)))
        {
            var line = new Wpf.DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (device == link.Creator || libraryIndex.CanManage(link.FolderId, device) || libraryIndex.CanWork(link.FolderId, device))
            {
                var remove = new Wpf.Button
                {
                    Content = "移除引用", Tag = link.FolderId, ToolTip = "仅从这个目录移除引用，保留原资源",
                    Height = 30, Padding = new Thickness(6, 0, 6, 0), Style = (Style)FindResource("QuietButton")
                };
                Wpf.DockPanel.SetDock(remove, Wpf.Dock.Right);
                remove.Click += (_, _) => ChangeLibraryReference(link.FolderId, item.Id, false);
                line.Children.Add(remove);
            }
            line.Children.Add(new Wpf.TextBlock
            {
                Text = "引用于 " + libraryIndex.PathOf(link.FolderId), TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            LibraryReferenceList.Children.Add(line);
        }
    }

    private void FillLibraryLocationEditor(ServerTabRow row, LibraryItem? item)
    {
        LibraryOrganizationFields.Visibility = row.SupportsLibraryFolders ? Visibility.Visible : Visibility.Collapsed;
        if (!row.SupportsLibraryFolders) return;
        LibraryTags.Text = string.Join(" ", item?.Tags ?? []);
        var choices = libraryIndex.Catalog.Folders.Where(f => f.Id == item?.FolderId ||
            (item == null || !libraryIndex.Catalog.Collaboration || item.Owner == LibraryDevice ||
                libraryIndex.Project(f.Id)?.Id == libraryIndex.Project(item.FolderId)?.Id) && libraryIndex.CanAdd(f.Id, LibraryDevice)).Select(f => new LibraryFolderChoice(f.Id, libraryIndex.PathOf(f.Id)))
            .OrderBy(f => f.Label, StringComparer.CurrentCultureIgnoreCase)
            .Prepend(new("", LibraryCatalog.GlobalName))
            .Where(c => c.Id != "" || !libraryIndex.Catalog.Collaboration || item == null || item.FolderId == "" || item.Owner == LibraryDevice).ToArray();
        LibraryTargetFolder.ItemsSource = choices;
        LibraryTargetFolder.SelectedItem = choices.FirstOrDefault(f => f.Id == (item?.FolderId ?? libraryScope ?? ""));
        var inUse = item != null && libraryIndex.References(item.Id).Any();
        LibraryTargetFolder.IsEnabled = !inUse && (item == null || item.CanEdit(LibraryDevice));
        LibraryMoveWarning.Visibility = inUse ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BeginLibraryFolder(object sender, RoutedEventArgs e)
    {
        if (libraryBusy || libraryNaming || choosingReference) return;
        var action = (string)((FrameworkElement)sender).Tag;
        var current = libraryIndex.Folders.GetValueOrDefault(libraryScope ?? "");
        if (action != "project" && current == null) return;
        var type = current?.ParentId == "" ? "项目" : "目录";
        LibraryFolderTitle.Text = action switch
        {
            "project" => "新建项目资源目录", "child" => "新建子目录", "rename" => "重命名" + type, _ => "删除" + type
        };
        LibraryFolderParent.Text = action switch
        {
            "project" => "项目名称", "child" => "上级目录 · " + libraryIndex.PathOf(current!.Id),
            "rename" => libraryIndex.PathOf(current!.Id),
            _ => $"确定删除「{libraryIndex.PathOf(current!.Id)}」？只能删除空目录。"
        };
        LibraryFolderName.Text = action == "rename" ? current!.Name : "";
        LibraryFolderName.Visibility = action == "delete" ? Visibility.Collapsed : Visibility.Visible;
        LibrarySaveFolder.Content = action switch { "delete" => "删除", "rename" => "保存", _ => "创建" };
        LibrarySaveFolder.Tag = action;
        LibraryFeedback.Clear();
        LibraryFolderError.Text = "";
        CancelLibraryRefresh();
        libraryNaming = true;
        LibraryBrowse.IsEnabled = false;
        LibraryFolderForm.Visibility = Visibility.Visible;
        if (action != "delete")
        {
            LibraryFolderName.Focus();
            LibraryFolderName.SelectAll();
        }
        else LibraryCancelFolder.Focus();
    }

    private void CloseLibraryFolder(object sender, RoutedEventArgs e)
    {
        libraryNaming = false;
        LibraryFolderForm.Visibility = Visibility.Collapsed;
        LibraryBrowse.IsEnabled = true;
        LibraryFeedback.Clear();
    }

    private void LibraryFolderKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) CloseLibraryFolder(sender, e);
        else if (e.Key == System.Windows.Input.Key.Enter && e.OriginalSource == LibraryFolderName) SaveLibraryFolder(sender, e);
        else return;
        e.Handled = true;
    }

    private void SaveLibraryFolder(object sender, RoutedEventArgs e)
    {
        if (!libraryNaming) return;
        RunLibrary(async row =>
        {
            string? next;
            var action = (string)LibrarySaveFolder.Tag;
            if (action == "delete")
            {
                var parent = libraryIndex.Folders[libraryScope!].ParentId;
                await workspaceClient!.DeleteLibraryFolderAsync(row.Binding, row.Session!, libraryScope!, default);
                next = parent == "" ? null : parent;
            }
            else
            {
                var name = LibraryCatalog.NormalizeFolderName(LibraryFolderName.Text);
                var saved = action == "rename"
                    ? await workspaceClient!.RenameLibraryFolderAsync(row.Binding, row.Session!, libraryScope!, name, default)
                    : await workspaceClient!.CreateLibraryFolderAsync(row.Binding, row.Session!,
                        new(name, action == "child" ? libraryScope! : ""), default);
                next = saved.Id;
            }
            CloseLibraryFolder(sender, e);
            await LoadLibraryCatalog(row, next, null, clearFilters: true);
        });
    }
}
