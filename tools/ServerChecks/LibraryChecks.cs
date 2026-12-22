using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckLibraryFolders(MainWindow window, MainWindow.ServerTabRow row,
        WorkspaceClient client, WorkspaceClient other, ServerBinding binding, WorkspaceSession session, string id, string file)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Ready()
        {
            await Until(() => Control<TabItem>("LibraryTab").IsEnabled);
            ((FrameworkElement)window.Content).UpdateLayout();
        }
        void Layout(string name, int width = 1260, int height = 820)
        {
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var drawing = background.RenderOpen())
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, width, height));
            bitmap.Render(background);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(Output, $"library-{name}.png"));
            encoder.Save(output);
        }
        async Task Rejected(Func<Task> operation, HttpStatusCode code, string label)
        {
            try { await operation(); throw new Exception("expected rejection: " + label); }
            catch (WorkspaceException ex) when (ex.Code == code) { Require(true, label); }
        }
        async Task<LibraryIndex> Read() => new(await client.LibraryCatalogAsync(row.Binding, row.Session!, default));
        var tree = Control<TreeView>("LibraryTree");
        var list = Control<ListBox>("LibraryList");
        var feedback = Control<TextBox>("LibraryFeedback");
        async Task<string> NameFolder(string button, string name)
        {
            Click(button);
            Control<TextBox>("LibraryFolderName").Text = name;
            Click("LibrarySaveFolder");
            await Ready();
            if (Control<Grid>("LibraryFolderForm").Visibility == Visibility.Visible)
                throw new Exception("folder operation failed: " + feedback.Text);
            return (string)((TreeViewItem)tree.SelectedItem).Tag;
        }
        void Select(string? folder)
        {
            TreeViewItem? Find(ItemCollection items)
            {
                foreach (TreeViewItem node in items)
                    if ((string?)node.Tag == folder) return node;
                    else if (Find(node.Items) is { } match) return match;
                return null;
            }
            Find(tree.Items)!.IsSelected = true;
        }
        var legacy = JsonSerializer.Deserialize<LibraryItem>(
            """{"id":"original","name":"旧数据","category":"其他","owner":"owner","editors":[],"versions":[]}""", WorkspaceProtocol.Json)!;
        Require(legacy.FolderId == "" && (legacy.Tags?.Length ?? 0) == 0, "pre-0.8 records default to global with no tags");
        Require(tree.Items.Count == 2 && Control<Border>("LibraryNavigation").Visibility == Visibility.Visible,
            "new server enables the full library navigation");
        Control<TextBox>("LibraryQuery").Clear();
        Click("LibraryModify");
        Control<TextBox>("LibraryTags").Text = " #Unity，组件 unity、工具;组件";
        Click("LibrarySave");
        await Ready();
        var source = (await Read()).Catalog.Items.Single();
        Require(source.Id == id && source.FolderId == "" && source.Tags!.SequenceEqual(["Unity", "组件", "工具"]) &&
            source.Versions.Length == 2 && source.HasCover, "tag edit normalizes duplicates without a file revision or cover loss");
        Control<TextBox>("LibraryQuery").Text = "#组件";
        Require(list.Items.Count == 1, "tag text search works");
        var project = await NameFolder("LibraryAddProject", "训练平台");
        var child = await NameFolder("LibraryAddFolder", "脚本");
        Require(Control<TextBlock>("LibraryPathTitle").Text == "训练平台 / 脚本" && list.Items.Count == 0,
            "empty project child is selected, global resources stay separate");
        Click("LibraryNew");
        Require(Control<ComboBox>("LibraryTargetFolder").Text == "训练平台/脚本", "new item defaults to selected folder");
        typeof(MainWindow).GetMethod("CloseLibraryEditor", Private)!.Invoke(window, [window, new RoutedEventArgs()]);
        Click("LibraryPickGlobal");
        Require(list.Items.Count == 1 && Control<Button>("LibraryConfirmReference").Visibility == Visibility.Visible &&
            Control<Button>("LibraryModify").Visibility == Visibility.Collapsed, "global picker offers source without editing it");
        Click("LibraryConfirmReference");
        await Ready();
        Require(list.Items.Count == 1 && Control<TextBlock>("LibraryOrigin").Text.Contains("来自全局资源"),
            "reference returns to target with original item selected");
        Click("LibraryPickGlobal");
        Require(list.Items.Count == 0, "picker omits existing link in same folder");
        Click("LibraryPickGlobal");
        Click("LibraryDeleteFolder");
        Click("LibrarySaveFolder");
        await Ready();
        Require(Control<TextBlock>("LibraryFolderError").Text.Contains("空目录"), "server explains non-empty folder protection");
        Click("LibraryCancelFolder");
        var renamed = await NameFolder("LibraryRenameFolder", "通用模块");
        Require(renamed == child && (await Read()).ResolveScope("训练平台/通用模块") == child,
            "renaming preserves folder identity and reference");
        var forbidden = HttpStatusCode.Forbidden;
        var conflict = HttpStatusCode.Conflict;
        Task<bool> OtherLink(string folder, string item, bool add) =>
            other.SetLibraryReferenceAsync(binding, session, folder, item, add, default);
        await Rejected(() => other.RenameLibraryFolderAsync(binding, session, project, "禁止改名", default), forbidden, "peer cannot rename project");
        await Rejected(() => OtherLink(child, id, false), forbidden, "peer cannot remove someone else's reference");
        await Rejected(() => other.CreateLibraryFolderAsync(binding, session, new("训练平台"), default), conflict, "duplicate project rejected");
        await Rejected(() => other.CreateLibraryFolderAsync(binding, session, new("bad/name"), default), HttpStatusCode.BadRequest, "path separator rejected");
        await Rejected(() => other.CreateLibraryFolderAsync(binding, session, new("孤儿", "invalid"), default), conflict, "missing parent rejected");
        await Rejected(() => client.DeleteLibraryFolderAsync(row.Binding, row.Session!, project, default), conflict, "folder with children protected");
        Task<LibraryItem> SaveEdit(LibraryEdit edit) => client.EditLibraryAsync(row.Binding, row.Session!, id, edit, default);
        var previous = new LibraryEdit(source.Name, source.Category, source.Description, source.Revision);
        await Rejected(() => SaveEdit(previous with { FolderId = child }), conflict, "in-use global source cannot be moved");
        await Rejected(() => SaveEdit(previous with { Tags = [new string('长', 33)] }), HttpStatusCode.BadRequest, "oversize tag rejected");
        var preserved = await SaveEdit(previous);
        Require(preserved.Tags!.SequenceEqual(source.Tags!) && preserved.Versions.Length == 2, "legacy metadata edit preserves tags");

        var secondProject = await other.CreateLibraryFolderAsync(binding, session, new("装配演示"), default);
        var nested = await other.CreateLibraryFolderAsync(binding, session, new("运行时", child), default);
        await OtherLink(secondProject.Id, id, true);
        await OtherLink(nested.Id, id, true);
        await OtherLink(nested.Id, id, true);
        await Rejected(() => other.EditLibraryAsync(binding, session, id, previous with { Revision = preserved.Revision }, default),
            forbidden, "creating a link grants no edit access");
        var latest = await client.PublishLibraryAsync(row.Binding, () => row.Session, preserved, preserved.Name, preserved.Category,
            "第三版", file, null, default);
        var item = await client.PublishLibraryAsync(row.Binding, () => row.Session, null, "机械臂底座", "模型", "初版", file, null, default,
            new("机械臂底座", "模型", "项目内资源", 0, Tags: ["机械臂", "训练"], FolderId: child));
        await Rejected(() => OtherLink(secondProject.Id, item.Id, true), conflict, "project resource cannot be referenced as global");
        var edited = await client.EditLibraryAsync(row.Binding, row.Session!, item.Id,
            new(item.Name, item.Category, item.Description, item.Revision), default);
        Require(edited.FolderId == child && edited.Tags!.Length == 2, "legacy client preserves both folder and tags");
        var index = await Read();
        Require(index.Catalog.Items.Length == 2 && index.References(id).Count() == 3 && latest.Versions.Length == 3 &&
            index.Matches(latest, nested.Id, "", "unity") && index.Matches(latest, secondProject.Id, "", "#组件") &&
            !index.Matches(edited, "", "", null), "distinct project links share a single current version and history");
        async Task<JsonElement> Search(string folder, string tag)
        {
            var result = await window.HandleAiBridgeAsync(new(1, "library_search", Environment.ProcessId,
                JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, folder, tag })), default);
            Require(result.Success, "AI search scoped to " + folder);
            return JsonSerializer.SerializeToElement(result.Data);
        }
        var filtered = await Search("训练平台/通用模块", "#Unity");
        Require(filtered.GetProperty("total").GetInt32() == 1 &&
            filtered.GetProperty("locations")[0].GetProperty("path").GetString() == "全局资源" &&
            filtered.GetProperty("locations")[0].GetProperty("references").GetArrayLength() == 3 &&
            filtered.GetProperty("items")[0].GetProperty("Versions").GetArrayLength() == 3, "AI sees one original and every placement");
        Require((await Search(project, "")).GetProperty("total").GetInt32() == 2 &&
            (await Search("全局资源", "机械臂")).GetProperty("total").GetInt32() == 0, "AI project recursion and global isolation");

        typeof(MainWindow).GetMethod("ReloadLibrary", Private)!.Invoke(window, null);
        await Ready();
        Select(project);
        Require(list.Items.Count == 2, "project recursively includes child resources, deduplicating references");
        Select(child);
        list.SelectedIndex = 1;
        Layout("wide");
        Layout("compact", 1010, 670);
        Require(Control<Border>("LibraryDetails").ActualWidth >= 280 && list.ActualWidth >= 200 &&
            Control<TextBox>("LibraryQuery").ActualWidth >= 115, "tree, cards, inspector and search fit minimum width");
        Click("LibraryModify");
        Require(!Control<ComboBox>("LibraryTargetFolder").IsEnabled && Control<TextBox>("LibraryTags").Text == "Unity 组件 工具",
            "editing through a link preserves original location and shows tags");
        Layout("edit");
        Require(Control<TextBox>("LibraryTags").TranslatePoint(new Point(), (FrameworkElement)window.Content).Y < 500,
            "directory and tags are visible without scrolling at the default window size");
        typeof(MainWindow).GetMethod("CloseLibraryEditor", Private)!.Invoke(window, [window, new RoutedEventArgs()]);
        var chips = Control<WrapPanel>("LibraryTagChips");
        ((Button)chips.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(list.Items.Count == 1 && Control<ComboBox>("LibraryTagFilter").Text == "Unity", "clicking tag filters gallery");
        Select(nested.Id);
        var line = (DockPanel)Control<StackPanel>("LibraryReferenceList").Children[0];
        ((Button)line.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Ready();
        Require(list.Items.Count == 0 && (await Read()).References(id).Count() == 2,
            "project owner removes nested link, retaining original and other project links");
        Click("LibraryDeleteFolder");
        Click("LibrarySaveFolder");
        await Ready();
        Require((string)((TreeViewItem)tree.SelectedItem).Tag == child && !(await Read()).Folders.ContainsKey(nested.Id),
            "delete empty child returns to parent");
        await OtherLink(secondProject.Id, id, false);
        var moved = await client.EditLibraryAsync(row.Binding, row.Session!, item.Id,
            new(item.Name, item.Category, item.Description, edited.Revision, Tags: [], FolderId: ""), default);
        Require(moved.Id == item.Id && moved.FolderId == "" && moved.Tags!.Length == 0 && moved.Versions.Length == 1,
            "clearing tags and moving to global preserves file identity and history");
        var capability = typeof(MainWindow.ServerTabRow).GetField("SupportsLibraryFolders", Private)!;
        capability.SetValue(row, false);
        typeof(MainWindow).GetMethod("ReloadLibrary", Private)!.Invoke(window, null);
        await Ready();
        Require(Control<Border>("LibraryNavigation").Visibility == Visibility.Collapsed &&
            Control<ComboBox>("LibraryTagFilter").Visibility == Visibility.Collapsed && list.Items.Count == 2,
            "legacy server still shows original flat gallery");
        var unsupported = await window.HandleAiBridgeAsync(new(1, "library_search", Environment.ProcessId,
            JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, tag = "Unity" })), default);
        Require(!unsupported.Success, "legacy server never silently broadens AI filters");
        capability.SetValue(row, true);
    }
}
