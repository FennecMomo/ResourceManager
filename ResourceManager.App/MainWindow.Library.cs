using System.IO;
using System.Collections.ObjectModel;
using System.Windows.Media;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private LibraryIndex libraryIndex = new(new([], [], []));
    private bool libraryBusy;
    private bool reloadSelectedLibrary;
    private LibraryItem? SelectedLibrary => (LibraryList.SelectedItem as LibraryCard)?.Item;
    private LibraryItem? editingItem;
    private byte[]? pendingCover;
    private string? pendingSource;
    private bool libraryEditing;
    private sealed class LibraryCard(LibraryItem item) : INotifyPropertyChanged
    {
        public LibraryItem Item => item;
        public void ReplaceItem(LibraryItem updated)
        {
            item = item.Versions.AsSpan().SequenceEqual(updated.Versions) ? updated with { Versions = item.Versions } : updated;
            PropertyChanged?.Invoke(this, new(null));
        }
        public void UpdateAccess(LibraryItem updated) =>
            item = item with { Editors = updated.Editors, Contacts = updated.Contacts };
        public string CountLabel => item.Downloads is long count ? $"下载 {count:N0}" : "";
        public string Availability => item.AdminHidden ? "管理端已关闭" : item.Hidden ? "已关闭" : "";
        public string TypeVersion => $"{item.Category}   v{item.Versions.Length}";
        public string TagLine => string.Join("  ", (item.Tags ?? []).Select(t => "#" + t));
        private Visibility referenceBadge = Visibility.Collapsed;
        public Visibility ReferenceBadge
        {
            get => referenceBadge;
            set
            {
                if (referenceBadge == value) return;
                referenceBadge = value;
                PropertyChanged?.Invoke(this, new(nameof(ReferenceBadge)));
            }
        }
        public string Size => LibrarySize(item.Versions[0].Bytes);
        private ImageSource? picture;
        public bool PictureLoaded => picture != null;
        public long LastWanted { get; set; }
        public ImageSource Picture => picture ?? LibraryArtwork.Default(item.Category);
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetPicture(ImageSource? image)
        {
            picture = image;
            PropertyChanged?.Invoke(this, new(nameof(Picture)));
        }
    }
    private LibraryCard[] cards = [];
    private CancellationTokenSource? coverLoad;
    private LibraryTilePanel? libraryPanel;
    private long? lastLibraryLoad;
    private bool showingLibrary;
    private static string LibrarySize(long size) => size switch
    {
        >= 1073741824 => $"{size/1073741824d:0.#} GB",
        >= 1048576 => $"{size/1048576d:0.#} MB",
        >= 1024 => $"{size/1024d:0.#} KB",
        _ => $"{size} B"
    };
    private string? libraryDevice;
    private string LibraryDevice => libraryDevice ??= store.DeviceId;
    private sealed record EditorChoice(string Id, string Label, LibraryContact? Contact = null);

    private async Task<AiBridgeResponse> LibraryBridge(string command, JsonElement args, CancellationToken token)
    {
        var row = RequiredOnlineServer(args);
        if (!row.SupportsLibrary) return new(false, "library_requires_server_0.4.0");
        if (command == "library_ignore_update")
        {
            var key = Required(args, "itemId", 64);
            var expected = RequiredInt(args, "version", 1, int.MaxValue);
            var report = await ReadLibraryUpdatesAsync(row, token);
            var update = report.Updates.FirstOrDefault(u => u.Item.Id == key && u.Latest.Number == expected);
            if (update == null) return new(false, "请重新检查已下载资源的新版本。");
            IgnoreLibraryUpdate(update);
            if (libraryUpdatePopup is { } popup && LibraryUpdateKey(popup.Update) == LibraryUpdateKey(update)) popup.Window.Close();
            return new(true, Data: new { itemId = key, ignoredVersion = expected });
        }
        if (command == "library_check_updates")
        {
            var report = await ReadLibraryUpdatesAsync(row, token);
            return new(true, Data: new
            {
                serverId = row.Binding.Id, serverIdentity = row.Binding.ServerId,
                checkedCount = report.Checked, unavailableItemIds = report.Unavailable,
                updates = report.Updates.Select(update => new
                {
                    itemId = update.Item.Id, update.Item.Name, jobId = update.Download.Id, localPath = update.Download.TargetPath,
                    localVersion = update.Local.Version, latestVersion = update.Latest.Number, update.Latest.FileName,
                    update.Latest.Bytes, update.Latest.Note, update.Latest.Created, update.Ignored
                }).ToArray()
            });
        }
        if (command == "library_search")
        {
            var query = Optional(args, "query", 200) ?? "";
            var start = OptionalLong(args, "offset") ?? 0;
            if (start is < 0 or > int.MaxValue) return new(false, "invalid_offset");
            var offset = (int)start;
            var tag = Optional(args, "tag", 34);
            var category = ReadLibraryCategory(row, Optional(args, "category", 16));
            var folder = Optional(args, "folder", 800);
            if (!row.SupportsLibraryFolders && (!string.IsNullOrEmpty(tag) || !string.IsNullOrEmpty(folder)))
                return new(false, "library_folders_require_server_0.8.0");
            var index = new LibraryIndex(await ReadLibraryCatalog(row, token));
            var scope = index.ResolveScope(folder);
            var mine = OptionalBool(args, "mine") == true;
            var search = new ChineseSearch(query);
            if (search.Alternate != null) await ChineseSearch.PrepareAsync().WaitAsync(token);
            var matches = index.Catalog.Items.Where(i => (!mine || i.Owner == LibraryDevice) &&
                index.Matches(i, scope, query, tag, category, search.Alternate)).ToArray();
            var page = matches.Skip(offset).Take(20).ToArray();
            return new(true, Data: new
            {
                total = matches.Length, items = page,
                locations = page.Select(i => new
                {
                    itemId = i.Id, path = index.PathOf(i.FolderId),
                    references = index.References(i.Id).Select(r => new { r.FolderId, path = index.PathOf(r.FolderId) })
                })
            });
        }
        if (command != "library_fetch") return await LibraryOperation(row, command, args, token);
        var items = await workspaceClient!.LibraryAsync(row.Binding, row.Session!, token);
        var id = Required(args, "itemId", 64);
        var number = OptionalLong(args, "version") ?? 0;
        var item = items.SingleOrDefault(i => i.Id == id);
        var version = item?.Versions.FirstOrDefault(v => number == 0 || v.Number == number);
        if (item == null || version == null) return new(false, "library_version_not_found");
        var directory = Optional(args, "targetDirectory", 32700);
        if (directory != null && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)))
            return new(false, "existing_absolute_target_directory_required");
        var job = store.CreateLibraryDownload(row.Binding, item, version, directory ?? Path.Combine(store.DataDirectory, "library-downloads"));
        var transfer = QueueDownload(job.Id, animate: false, token);
        if (transfer == null) return new(false, "download_not_queued");
        await transfer.Task;
        var saved = store.GetDownload(job.Id);
        if (saved?.Status != "已完成") return new(false, $"下载任务 {job.Id} {saved?.Status ?? "已移除"}。{saved?.Error}");
        return new(true, Data: new { id, jobId = job.Id, version.Number, version.Storage, path = saved.TargetPath, version.Bytes });
    }

    private void OpenLibrary()
    {
        _ = ChineseSearch.PrepareAsync();
        if (gitProjects)
        {
            if (Projects.Locked) return;
            if (libraryUpdateTarget == null && LibraryServer.SelectedItem is ServerTabRow row)
            {
                Projects.Open(row, libraryIndex.Catalog.Folders);
                return;
            }
            SetProjectMode(false);
        }
        QueueLibraryPictures();
        if (libraryBusy || libraryEditing || libraryNaming || libraryManaging || LibraryTrashPanel.Visibility == Visibility.Visible) return;
        if (Servers.Count == 0) DisplayLibrary();
        if (libraryUpdateTarget is { } target)
        {
            if (LibraryServer.SelectedItem != target.Server) LibraryServer.SelectedItem = target.Server;
            else ReloadLibrary();
            return;
        }
        if (LibraryServer.SelectedIndex < 0 && Servers.Count > 0)
            LibraryServer.SelectedItem = Servers.FirstOrDefault(s => s.SupportsLibrary) ?? Servers[0];
        else if (lastLibraryLoad == null) ReloadLibrary();
        else if (Environment.TickCount64 - lastLibraryLoad >= 5000 && LibraryServer.SelectedItem is ServerTabRow server)
            _ = RefreshWarmLibraryAsync(server);
    }

    private CancellationTokenSource? libraryRefresh;

    private void CancelLibraryRefresh()
    {
        var previous = libraryRefresh;
        libraryRefresh = null;
        previous?.Cancel();
    }

    // A return visit may refresh a warm catalog without disabling search, scrolling or navigation.
    // Writes and explicit loads supersede this request. Read the current filters only on completion.
    private async Task RefreshWarmLibraryAsync(ServerTabRow row)
    {
        if (libraryRefresh != null || !row.SupportsLibrary || row.Status != "在线" || row.Session is not { } session) return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
        libraryRefresh = refresh;
        var feedback = LibraryFeedback.Text;
        var features = row.LibraryFeatures;
        bool Current() => libraryRefresh == refresh && !refresh.IsCancellationRequested && !exiting &&
            ReferenceEquals(row.Session, session) && row.Status == "在线" && features == row.LibraryFeatures &&
            Tabs.SelectedItem == LibraryTab && LibraryServer.SelectedItem == row &&
            !gitProjects && !libraryBusy && !libraryEditing && !libraryNaming && !libraryManaging &&
            LibraryTrashPanel.Visibility != Visibility.Visible;
        try
        {
            var catalog = await ReadLibraryCatalog(row, refresh.Token);
            if (!Current()) return;
            var index = await Task.Run(() => new LibraryIndex(catalog), refresh.Token);
            if (!Current()) return;
            ApplyLibraryCatalog(row, index, libraryScope, SelectedLibrary?.Id, clearFilters: false);
            if (LibraryFeedback.Text == feedback && (feedback.StartsWith("目录刷新失败") || feedback == "尚无资源，可以新建资源。"))
                LibraryFeedback.Text = cards.Length == 0 ? "尚无资源，可以新建资源。" : "";
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current() && LibraryFeedback.Text == feedback) LibraryFeedback.Text = "目录刷新失败，显示上次目录。" + ex.Message;
        }
        finally { if (libraryRefresh == refresh) libraryRefresh = null; }
    }

    private async void RunLibrary(Func<ServerTabRow, Task> work)
    {
        if (libraryBusy) return;
        CancelLibraryRefresh();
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
        catch (Exception ex)
        {
            if (libraryNaming) { LibraryFeedback.Clear(); LibraryFolderError.Text = ex.Message; }
            else LibraryFeedback.Text = ex.Message;
        }
        finally
        {
            libraryBusy = false;
            LibraryTab.IsEnabled = true;
            if (reloadSelectedLibrary)
            {
                reloadSelectedLibrary = false;
                if (!exiting && LibraryServer.SelectedItem is ServerTabRow) ReloadLibrary();
            }
        }
    }

    private void LibraryServerChanged(object sender, RoutedEventArgs e)
    {
        if (LibraryList == null) return;
        if (gitProjects) SetProjectMode(false);
        CancelLibraryRefresh();
        coverLoad?.Cancel();
        lastLibraryLoad = null;
        appliedFeatures = null;
        appliedMembers = [];
        cards = [];
        libraryIndex = new(new([], [], []));
        libraryScope = null;
        myLibrary = false;
        CloseLibraryManagement();
        LibraryGrip.Visibility = LibraryInbox.Visibility = Visibility.Collapsed;
        choosingReference = false;
        LibraryNavigation.Visibility = LibraryScopeBar.Visibility = LibraryTagFilter.Visibility = Visibility.Collapsed;
        EndEditing();
        LibraryList.ItemsSource = null;
        DisplayLibrary();
        LibraryNote.Clear();
        if (libraryBusy) reloadSelectedLibrary = true;
        else ReloadLibrary();
    }

    private void RefreshLibrary(object sender, RoutedEventArgs e)
    {
        if (gitProjects && LibraryServer.SelectedItem is ServerTabRow row) Projects.Open(row, libraryIndex.Catalog.Folders);
        else ReloadLibrary();
    }
    private void ReloadLibrary() => RunLibrary(async row =>
    {
        if (LibraryTrashPanel.Visibility == Visibility.Visible)
        {
            await RefreshLibraryTrash(row);
            return;
        }
        if (libraryUpdateTarget is { } target && target.Server == row)
        {
            libraryUpdateTarget = null;
            myLibrary = false;
            await LoadLibraryCatalog(row, null, target.ItemId, clearFilters: true);
            if (SelectedLibrary?.Id != target.ItemId)
            {
                LibraryFeedback.Text = "这项资源已不可用。";
                return;
            }
            LibraryList.ScrollIntoView(LibraryList.SelectedItem);
            LibraryFeedback.Clear();
            return;
        }
        await LoadLibraryCatalog(row, libraryScope, SelectedLibrary?.Id);
        LibraryFeedback.Text = !row.SupportsLibraryFolders ? "标签、项目目录和全局引用需要服务端 0.8.0 或更高版本。" :
            cards.Length == 0 ? "尚无资源，可以新建资源。" : "";
    });

    private void LibraryRangeChanged(object sender, EventArgs args)
    {
        libraryPanel = (LibraryTilePanel)sender;
        QueueLibraryPictures();
    }

    private long coverGeneration;
    private WorkspaceSession? loadingCoversFor;

    private async void QueueLibraryPictures()
    {
        if (gitProjects || libraryManaging || Tabs.SelectedItem != LibraryTab || LibraryServer.SelectedItem is not ServerTabRow row ||
            row.Session is not { } session || exiting) return;
        ++coverGeneration;
        // Scrolls replace the pending range. Let the three requests already on the wire finish
        // for this session, then pick the newest viewport instead of restarting on every wheel tick.
        if (coverLoad is { IsCancellationRequested: false } && ReferenceEquals(loadingCoversFor, session)) return;
        coverLoad?.Cancel();
        coverLoad?.Dispose();
        coverLoad = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
        var token = coverLoad.Token;
        loadingCoversFor = session;
        try
        {
            while (!token.IsCancellationRequested && ReferenceEquals(row.Session, session))
            {
                await Task.Delay(55, token);
                var generation = coverGeneration;
                var wanted = new List<LibraryCard>();
                if (LibraryList.SelectedItem is LibraryCard selected) wanted.Add(selected);
                if (libraryPanel is { } panel)
                    for (int i = panel.First; i < Math.Min(panel.End, LibraryList.Items.Count); i++)
                        if (LibraryList.Items[i] is LibraryCard card && card != LibraryList.SelectedItem) wanted.Add(card);

                foreach (var card in wanted) card.LastWanted = generation;
                foreach (var stale in cards.Where(c => c.PictureLoaded && c.LastWanted != generation)
                             .OrderByDescending(c => c.LastWanted).Skip(12))
                    stale.SetPicture(null);
                var width = Math.Clamp((int)Math.Ceiling(320 * VisualTreeHelper.GetDpi(this).DpiScaleX), 320, 640);
                var pending = new Queue<LibraryCard>(wanted.Where(c => c.Item.HasCover && !c.PictureLoaded));
                await Task.WhenAll(LoadNext(), LoadNext(), LoadNext());
                if (generation == coverGeneration) break;

                async Task LoadNext()
                {
                    while (!token.IsCancellationRequested && generation == coverGeneration && pending.TryDequeue(out var card))
                    {
                        try
                        {
                            var result = await workspaceClient!.LibraryCoverAsync(row.Binding, session, card.Item.Id, token);
                            if (result.Bytes is not { Length: > 0 and <= 524288 } || !cards.Contains(card)) continue;
                            var image = await Task.Run(() => LibraryArtwork.Decode(result.Bytes, width), token);
                            if (token.IsCancellationRequested || !ReferenceEquals(row.Session, session) || exiting) return;
                            if (!cards.Contains(card)) continue;
                            card.SetPicture(image);
                            if (LibraryList.SelectedItem == card) LibraryPicture.Source = image;
                            if (editingItem?.Id == card.Item.Id && pendingCover == null) LibraryEditPicture.Source = image;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                        catch (Exception ex) { AppLog.Write("资源封面不可用", ex); }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (coverLoad?.Token == token) loadingCoversFor = null; }
    }

    private System.Windows.Threading.DispatcherTimer? pendingLibrarySearch;
    private void FilterLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryList == null || changingLibraryFilters) return;
        if (sender == LibraryQuery && LibraryQuery.IsFocused && LibraryQuery.Text.Length != 0)
        {
            // Apply the latest text at most once per short typing burst. Do not delay clear,
            // category changes, keyboard navigation or programmatic filters.
            pendingLibrarySearch ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(75),
                System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
                {
                    pendingLibrarySearch?.Stop();
                    pendingLibrarySearch = null;
                    if (!exiting && !changingLibraryFilters) ShowLibrary(SelectedLibrary?.Id);
                }, Dispatcher);
            return;
        }
        ShowLibrary(SelectedLibrary?.Id);
    }

    private void ShowLibrary(string? id, bool preservePosition = false)
    {
        pendingLibrarySearch?.Stop();
        pendingLibrarySearch = null;
        if (gitProjects)
        {
            Projects.Filter(LibraryQuery.Text);
            UpdateProjectControls();
            return;
        }
        var scope = choosingReference ? "" : libraryScope;
        var query = LibraryQuery.Text;
        var search = new ChineseSearch(query);
        var list = cards.Where(c => (!myLibrary || c.Item.Owner == LibraryDevice) &&
            LibraryFilter.Includes(c.Item.Category) && LibraryTagFilter.IncludesAny(c.Item.Tags) &&
            libraryIndex.Matches(c.Item, scope, query, null, alternate: search.Alternate) &&
            (!choosingReference || !libraryIndex.References(c.Item.Id).Any(r => r.FolderId == libraryScope)))
            .OrderByDescending(c => c.Item.Downloads ?? 0).ToArray();
        foreach (var card in list)
            card.ReferenceBadge = !string.IsNullOrEmpty(scope) && card.Item.FolderId == "" ? Visibility.Visible : Visibility.Collapsed;
        UpdateLibraryScopeBar();
        showingLibrary = true;
        try
        {
            var offset = preservePosition ? libraryPanel?.VerticalOffset ?? 0 : 0;
            var current = LibraryList.ItemsSource as ObservableCollection<LibraryCard>;
            var changed = current == null || !current.SequenceEqual(list);
            if (changed)
            {
                // Replace items in the visible slots in place. Resetting ItemsSource discards WPF's
                // recycled containers. For very large changes prefer a single reset to a long event stream.
                if (current == null || Math.Max(list.Length, current.Count) > 512)
                    LibraryList.ItemsSource = new ObservableCollection<LibraryCard>(list);
                else
                {
                    ReconcileRows(current, list);
                    if (!preservePosition) libraryPanel?.SetVerticalOffset(0);
                }
            }
            LibraryList.SelectedItem = list.FirstOrDefault(c => c.Item.Id == id) ?? list.FirstOrDefault();
            if (changed && offset > 0) libraryPanel?.SetVerticalOffset(offset);
        }
        finally { showingLibrary = false; }
        LibraryEmpty.Visibility = list.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryEmpty.Text = choosingReference ? "没有可引用的全局资源" :
            !string.IsNullOrEmpty(libraryScope) && LibraryQuery.Text.Length == 0 && !LibraryFilter.HasFilter && !LibraryTagFilter.HasFilter
            ? "此目录还没有资源" : "没有匹配的资源";
        DisplayLibrary();
        QueueLibraryPictures();
    }

    private void LibrarySelectionChanged(object sender, RoutedEventArgs e)
    {
        if (showingLibrary) return;
        DisplayLibrary();
        QueueLibraryPictures();
    }
    private void DisplayLibrary()
    {
        var item = SelectedLibrary;
        LibraryDetails.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        if (item == null || LibraryServer.SelectedItem is not ServerTabRow row)
        {
            LibraryPicture.Source = null;
            LibraryHistory.ItemsSource = null;
            return;
        }
        LibraryPicture.Source = ((LibraryCard)LibraryList.SelectedItem).Picture;
        LibraryTitle.Text = item.Name;
        var owner = item.Owner == LibraryDevice ? "我" : row.Members.FirstOrDefault(m => m.DeviceId == item.Owner)?.Nickname ?? item.Owner;
        LibraryOwner.Text = $"{item.Category}   ·   发布者 {owner}";
        LibrarySummary.Text = item.Description;
        LibrarySummary.Visibility = item.Description.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        LibraryModify.Visibility = !choosingReference && libraryIndex.CanEdit(item, LibraryDevice) ? Visibility.Visible : Visibility.Collapsed;
        LibraryDeleteButton.Visibility = row.SupportsLibraryTrash && (item.Owner == LibraryDevice || libraryIndex.CanWork(item.FolderId, LibraryDevice)) && !choosingReference &&
            (string.IsNullOrEmpty(libraryScope) || item.FolderId != "") ? Visibility.Visible : Visibility.Collapsed;
        DisplayLibraryCollaboration(item);
        DisplayLibraryLocation(item, row);
        if (!ReferenceEquals(LibraryHistory.ItemsSource, item.Versions))
        {
            LibraryHistory.ItemsSource = item.Versions;
            LibraryHistory.SelectedIndex = 0;
        }
        else if (LibraryHistory.SelectedItem is LibraryVersion version) DisplayVersion(row, version);
    }

    private void LibraryVersionChanged(object sender, RoutedEventArgs e)
    {
        if (LibraryHistory.SelectedItem is LibraryVersion v && LibraryServer.SelectedItem is ServerTabRow row)
            DisplayVersion(row, v);
    }

    private void DisplayVersion(ServerTabRow row, LibraryVersion v)
    {
        var author = row.Members.FirstOrDefault(m => m.DeviceId == v.Author)?.Nickname ?? v.Author;
        LibraryDescription.Text = $"{v.FileName}   ·   {LibrarySize(v.Bytes)}\n{author}   ·   {v.Created.LocalDateTime:yyyy-MM-dd HH:mm}\n{v.Note}";
    }

    private void NewLibraryItem(object sender, RoutedEventArgs e)
    {
        if (gitProjects) Projects.Create();
        else BeginEditing(null);
    }
    private void EditLibraryItem(object sender, RoutedEventArgs e)
    {
        if (SelectedLibrary is { } item) BeginEditing(item);
    }
    private void BeginEditing(LibraryItem? item)
    {
        if (LibraryServer.SelectedItem is not ServerTabRow { Status: "在线" } row)
        { LibraryFeedback.Text = "请先连接服务器。"; return; }
        editingItem = item;
        CancelLibraryRefresh();
        libraryEditing = true;
        LibraryBrowse.Visibility = Visibility.Collapsed;
        LibraryEditor.Visibility = Visibility.Visible;
        LibraryEditorScroll.ScrollToTop();
        LibraryEditTitle.Text = item == null ? "新建资源" : "修改资源";
        LibraryName.Text = item?.Name ?? "";
        LibraryIntro.Text = item?.Description ?? "";
        FillLibraryLocationEditor(row, item);
        LibraryCategory.SetOptions(AvailableLibraryCategories(row), reset: true);
        LibraryCategory.SelectValue(item?.Category ?? LibraryFilter.Value);
        LibraryNote.Clear();
        pendingCover = null;
        pendingSource = null;
        LibraryEditPicture.Source = item == null ? LibraryArtwork.Default((string)LibraryCategory.SelectedItem) : LibraryPicture.Source;
        LibraryFeedback.Clear();
        LibraryAccess.Visibility = item?.Owner == LibraryDevice ? Visibility.Visible : Visibility.Collapsed;
        LibraryName.IsEnabled = LibraryCategory.IsEnabled = item == null || row.SupportsLibraryEditing;
        LibraryIntro.IsEnabled = LibraryCoverButtons.IsEnabled = row.SupportsLibraryEditing;
        if (!row.SupportsLibraryEditing) LibraryFeedback.Text = "当前服务器仅支持文件提交。编辑封面与资料需要服务端 0.6.0。";
        UpdateSource();
        FillEditors();
    }
    private void EndEditing()
    {
        libraryEditing = false;
        editingItem = null;
        pendingCover = null;
        pendingSource = null;
        LibraryEditor.Visibility = Visibility.Collapsed;
        LibraryBrowse.Visibility = Visibility.Visible;
    }
    private void CloseLibraryEditor(object sender, RoutedEventArgs e)
    {
        EndEditing();
        LibraryFeedback.Clear();
    }

    private void LibraryCategoryChanged(object sender, RoutedEventArgs e)
    {
        if (libraryEditing) UpdateSource();
        if (LibraryCategory.SelectedItem is string category && (pendingCover is { Length: 0 } ||
            pendingCover == null && editingItem?.HasCover != true)) LibraryEditPicture.Source = LibraryArtwork.Default(category);
    }
    private void SetCover(string path)
    {
        try
        {
            var bytes = LibraryArtwork.Encode(path);
            LibraryEditPicture.Source = LibraryArtwork.Decode(bytes);
            pendingCover = bytes;
        }
        catch (Exception ex) { LibraryFeedback.Text = "无法加载图片。" + ex.Message; }
    }
    private void PickLibraryCover(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.webp" };
        if (picker.ShowDialog(this) == true) SetCover(picker.FileName);
    }
    private void ResetLibraryCover(object sender, RoutedEventArgs e)
    {
        pendingCover = [];
        LibraryCategoryChanged(sender, e);
    }

    private const string CategoryUnsupported = "保存软件或插件需要服务端 0.14.2 及以上版本，请升级服务端后再发布。";
    private void UpdateSource()
    {
        var category = LibraryCategory.SelectedItem as string;
        var unavailable = LibraryItem.IsSoftwareCategory(category) &&
            LibraryServer.SelectedItem is not ServerTabRow { SupportsSoftwareCategories: true };
        LibrarySave.IsEnabled = category != null && !unavailable;
        if (unavailable) LibraryFeedback.Text = CategoryUnsupported;
        else if (LibraryFeedback.Text == CategoryUnsupported) LibraryFeedback.Clear();
        var prompt = LibraryCategory.SelectedItem is LibrarySkill.Category
            ? "选择独立 Skill 文件夹（含 SKILL.md）或单文件 SKILL.md" : "选择要发布的文件或文件夹";
        LibrarySource.Text = pendingSource ?? (editingItem == null ? prompt :
            $"当前 v{editingItem.Versions.Length} · {editingItem.Versions[0].FileName}\n不选新文件将保留当前版本。");
        LibraryClearSource.Visibility = pendingSource == null ? Visibility.Collapsed : Visibility.Visible;
        LibraryVersionFields.Visibility = pendingSource != null || editingItem == null ? Visibility.Visible : Visibility.Collapsed;
        LibrarySave.Content = editingItem == null ? "发布资源" : pendingSource == null ? "保存修改" : $"提交 v{editingItem.Versions.Length+1}";
    }
    private void ClearLibrarySource(object sender, RoutedEventArgs e)
    {
        pendingSource = null;
        UpdateSource();
    }
    private void ChooseLibrarySource(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is "folder")
        {
            var picker = new Microsoft.Win32.OpenFolderDialog();
            if (picker.ShowDialog(this) != true) return;
            pendingSource = picker.FolderName;
        }
        else
        {
            var picker = new Microsoft.Win32.OpenFileDialog();
            if (picker.ShowDialog(this) != true) return;
            pendingSource = picker.FileName;
            if (LibraryCategory.SelectedItem is not LibrarySkill.Category && LibraryCoverButtons.IsEnabled && pendingCover == null && editingItem?.HasCover != true &&
                Path.GetExtension(pendingSource).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp")
            {
                if (editingItem == null) LibraryCategory.SelectedItem = "图像";
                SetCover(pendingSource);
            }
        }
        if (string.IsNullOrWhiteSpace(LibraryName.Text))
            LibraryName.Text = Directory.Exists(pendingSource) ? Path.GetFileName(pendingSource) : Path.GetFileNameWithoutExtension(pendingSource);
        UpdateSource();
    }

    private void SaveLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryCategory.SelectedItem is not string selected) { LibraryFeedback.Text = "请选择资源分类。"; return; }
        if (LibraryItem.IsSoftwareCategory(selected) && LibraryServer.SelectedItem is not ServerTabRow { SupportsSoftwareCategories: true })
        { LibraryFeedback.Text = CategoryUnsupported; return; }
        var name = LibraryName.Text.Trim();
        if (name.Length == 0) { LibraryFeedback.Text = "请输入资源名称。"; return; }
        if (pendingSource == null && editingItem == null) { LibraryFeedback.Text = "请选择文件或文件夹。"; return; }
        RunLibrary(async row =>
        {
            var category = (string)LibraryCategory.SelectedItem;
            if (category == LibrarySkill.Category && !row.SupportsLibrarySkills)
                throw new IOException("Skill 分类需要服务端 0.9.2 或更高版本。");
            var organized = row.SupportsLibraryFolders && LibraryOrganizationFields.Visibility == Visibility.Visible;
            var tags = organized ? LibraryCatalog.NormalizeTags([LibraryTags.Text]) : null;
            var folder = organized ? (LibraryTargetFolder.SelectedItem as LibraryFolderChoice)?.Id
                ?? throw new IOException("请选择资源所属目录。") : null;
            var details = row.SupportsLibraryEditing ? new LibraryEdit(name, category, LibraryIntro.Text,
                editingItem?.Revision ?? 0, pendingCover, tags, folder) : null;
            LibraryItem saved;
            if (pendingSource != null)
            {
                var progress = new Progress<UploadJob>(j => { if (libraryBusy) LibraryFeedback.Text = $"{j.Status}  {j.Sent:N0} / {j.Total:N0} B"; });
                saved = await workspaceClient!.PublishLibraryAsync(row.Binding, () => row.Session, editingItem, name, category,
                    LibraryNote.Text, pendingSource, progress, default, details);
            }
            else
            {
                if (details == null) throw new IOException("请升级服务端或选择新版本文件。");
                saved = await workspaceClient!.EditLibraryAsync(row.Binding, row.Session!, editingItem!.Id, details, default);
            }
            var card = new LibraryCard(saved);
            if (saved.HasCover && LibraryEditPicture.Source is ImageSource image &&
                (pendingCover is { Length: > 0 } || LibraryList.SelectedItem is LibraryCard { PictureLoaded: true }))
                card.SetPicture(image);
            cards = [card, .. cards.Where(c => c.Item.Id != saved.Id)];
            libraryIndex = new(libraryIndex.Catalog with { Items = cards.Select(c => c.Item).ToArray() });
            EndEditing();
            if (!libraryIndex.Matches(saved, libraryScope, "", null)) libraryScope = saved.FolderId;
            RefreshLibraryNavigation(row, clearFilters: true, keepSkillsHub: InSkillsHub && saved.Category == LibrarySkill.Category);
            ShowLibrary(saved.Id);
            LibraryList.ScrollIntoView(card);
            LibraryFeedback.Text = $"已保存 {saved.Label}";
        });
    }

    private IEnumerable<EditorChoice> OnlineChoices(ServerTabRow row, LibraryItem? item = null)
    {
        var known = new HashSet<string>((item ?? editingItem)?.Editors ?? []) { LibraryDevice };
        var registered = store.GetPeers().Select(p => p.DeviceId).ToHashSet();
        foreach (var peer in Peers.Where(p => p.Status == "在线" && registered.Contains(p.Peer.DeviceId)))
        {
            if (!known.Add(peer.Peer.DeviceId)) continue;
            yield return new(peer.Peer.DeviceId, $"{peer.Title}   ·   {peer.Ip}", new(peer.Nickname, peer.Ip));
        }
        foreach (var m in row.Binding.Cached?.Members ?? [])
            if (m.Online && known.Add(m.Profile.DeviceId))
                yield return new(m.Profile.DeviceId, $"{m.Profile.Nickname}   ·   {m.Ip ?? "工作区在线"}");
    }
    private void RefreshEditors(object sender, EventArgs e) => FillEditors();
    private void FillEditors()
    {
        if (editingItem == null || LibraryServer.SelectedItem is not ServerTabRow row) return;
        var current = (LibraryMember.SelectedItem as EditorChoice)?.Id;
        var choices = OnlineChoices(row).ToArray();
        LibraryMember.ItemsSource = choices;
        LibraryMember.SelectedItem = choices.FirstOrDefault(c => c.Id == current);
        LibraryNobody.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryEditors.ItemsSource = editingItem.Editors.Select(id =>
        {
            var contact = editingItem.Contacts?.GetValueOrDefault(id);
            var name = contact?.Name ?? row.Members.FirstOrDefault(m => m.DeviceId == id)?.Nickname ?? id;
            return new EditorChoice(id, contact == null ? name : $"{name}   ·   {contact.Ip}");
        }).ToArray();
    }
    private void GrantLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryMember.SelectedItem is not EditorChoice selected || LibraryServer.SelectedItem is not ServerTabRow row ||
            OnlineChoices(row).FirstOrDefault(c => c.Id == selected.Id) is not { } choice)
        { FillEditors(); LibraryFeedback.Text = "请先选择在线人员。"; return; }
        UpdateGrant(new(choice.Id, true, choice.Contact));
    }
    private void RevokeLibrary(object sender, RoutedEventArgs e) => UpdateGrant(new((string)((FrameworkElement)sender).Tag, false));
    private void UpdateGrant(LibraryGrant grant)
    {
        if (editingItem == null) return;
        RunLibrary(async row =>
        {
            var saved = await workspaceClient!.SetEditorAsync(row.Binding, row.Session!, editingItem.Id, grant, default);
            editingItem = editingItem! with { Editors = saved.Editors, Contacts = saved.Contacts };
            if (LibraryList.SelectedItem is LibraryCard selected) selected.UpdateAccess(saved);
            FillEditors();
            LibraryFeedback.Text = grant.Allow ? "授权已生效。" : "已撤销编辑权限。";
        });
    }

    private void FetchLibrary(object sender, RoutedEventArgs e)
    {
        if (LibraryHistory.SelectedItem is not LibraryVersion version || SelectedLibrary is not { } item ||
            LibraryServer.SelectedItem is not ServerTabRow row) return;
        try
        {
            var destination = ChooseDownloadDestination(new(version.Storage, version.FileName, version.Kind,
                PublishMode.Copy, version.Bytes, version.Created, true, version.Note, ServerStored: true), false);
            if (destination == null) return;
            if (row.Status != "在线" || row.Session == null) throw new IOException("请先连接资源库服务器。");
            var job = store.CreateLibraryDownload(row.Binding, item, version, destination.Directory);
            QueueDownload(job.Id);
            LibraryFeedback.Text = $"已加入下载 · {item.Name} v{version.Number}";
        }
        catch (Exception ex) { LibraryFeedback.Text = "创建下载失败。" + ex.Message; }
    }
}
