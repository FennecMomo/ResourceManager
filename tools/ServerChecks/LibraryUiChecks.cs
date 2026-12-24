using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static void CheckActionStates(Button button)
    {
        button.ApplyTemplate();
        var border = (Border)button.Template.FindName("ButtonBorder", button);
        var enabled = button.IsEnabled;
        button.IsEnabled = true;
        bool ok = border.Opacity == 1 && border.Background is GradientBrush;
        SetVisualState(button, UIElement.IsMouseOverProperty, true);
        ok &= border.Opacity == .88;
        SetVisualState(button, ButtonBase.IsPressedProperty, true);
        ok &= border.Opacity == .74;
        SetVisualState(button, ButtonBase.IsPressedProperty, false);
        ok &= border.Opacity == .88;
        SetVisualState(button, UIElement.IsMouseOverProperty, false);
        ok &= border.Opacity == 1;
        button.IsEnabled = false;
        ok &= border.Opacity == .42;
        button.IsEnabled = true;
        ok &= border.Opacity == 1;
        button.IsEnabled = enabled;
        Require(ok, $"{button.Content} gradient, hover, press, release, leave, disable and reenable");
    }

    private static async Task CheckCollaborationUi(MainWindow window, WorkspaceClient client, MainWindow.ServerTabRow row,
        string file, WorkspaceClient other, ServerBinding b, WorkspaceSession session)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        Button Button(string name) => Control<Button>(name);
        void Click(string name)
        {
            var button = Button(name);
            Require(button.IsEnabled && button.Visibility == Visibility.Visible, $"{name} available");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        }
        var tab = Control<TabItem>("LibraryTab");
        var list = Control<ListBox>("LibraryList");
        var tree = Control<TreeView>("LibraryTree");
        void Select(string? id) => tree.Items.OfType<TreeViewItem>().Single(n => (string?)n.Tag == id).IsSelected = true;
        async Task Ready()
        {
            await Until(() => tab.IsEnabled);
            ((FrameworkElement)window.Content).UpdateLayout();
        }
        var project = await client.CreateLibraryFolderAsync(row.Binding, row.Session!, new("配套资料"), default);
        var owned = await client.PublishLibraryAsync(row.Binding, () => row.Session, null, "装配工站", "模型", "", file, null, default);
        var theirs = await other.PublishLibraryAsync(b, () => session, null, "机械臂", "模型", "", file, null, default);
        await other.ProposeLibraryChangeAsync(b, session, owned.Id, new(true, "补充设计资料"), default);
        await other.ProposeLibraryChangeAsync(b, session, owned.Id, new(false, "建议完善说明"), default);
        Control<TabControl>("Tabs").SelectedItem = tab;
        await Ready();
        Control<ComboBox>("LibraryServer").SelectedItem = row;
        await Ready();
        RenderLibrary(window, "collaboration");
        var grip = Control<Thumb>("LibraryGrip");
        var nav = Control<Border>("LibraryNavigation");
        var bar = (Border)grip.Template.FindName("Grip", grip);
        var normal = bar.Background;
        SetVisualState(grip, UIElement.IsMouseOverProperty, true);
        Require(bar.Background != normal, "split handle hover");
        SetVisualState(grip, Thumb.IsDraggingProperty, true);
        Require(bar.Height == 88, "split handle drag");
        SetVisualState(grip, Thumb.IsDraggingProperty, false);
        SetVisualState(grip, UIElement.IsMouseOverProperty, false);
        grip.IsEnabled = false;
        Require(bar.Opacity < 1, "split handle disabled");
        grip.IsEnabled = true;
        Require(bar.Opacity == 1 && bar.Height == 58 && normal == bar.Background && nav.Width == 232, "split handle restored");
        void Drag(double dx) => grip.RaiseEvent(new DragDeltaEventArgs(dx, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        Drag(76);
        Require(nav.Width == 308, "navigation widens");
        RenderLibrary(window, "collaboration-small", 1010, 670);
        Require(nav.ActualWidth >= 176 && list.ActualWidth >= 200, "navigation constrained in compact layout");
        Drag(-1000);
        Require(nav.Width == 176, "minimum width retained");
        Drag(56);
        Select(":mine");
        Require(list.Items.Count == 1 && Control<TextBlock>("LibraryTitle").Text == owned.Name, "mine by uploader");
        Control<TextBox>("LibraryQuery").Text = theirs.Name;
        Require(list.Items.Count == 0, "mine and query intersect");
        Control<TextBox>("LibraryQuery").Clear();
        CheckActionStates(Button("LibraryToggleVisibility"));
        Click("LibraryToggleVisibility");
        await Ready();
        Require((await other.LibraryAsync(b, session, default)).Length == 1 && list.Items.Count == 1, "owner still sees hidden item");
        Click("LibraryToggleVisibility");
        await Ready();
        Select(null);
        list.SelectedIndex = 0;
        Require(Control<TextBlock>("LibraryTitle").Text == theirs.Name, "other uploader shown");
        CheckActionStates(Button("LibraryAsk"));
        Click("LibraryAsk");
        Control<TextBox>("LibraryMessage").Text = "提交修改申请";
        Click("LibrarySendProposal");
        await Ready();
        Click("LibrarySuggest");
        Control<TextBox>("LibraryMessage").Text = "建议补充版本说明";
        Click("LibrarySendProposal");
        await Ready();
        CheckActionStates(Button("LibraryInbox"));
        Click("LibraryInbox");
        await Ready();
        RenderLibrary(window, "reviews", 1010, 670);
        var requests = Control<ListBox>("LibraryRequests");
        Require(requests.Items.Count == 2 && !Button("LibraryApprove").IsEnabled, "two pending requests, decision disabled until selection");
        Click("LibrarySelectAll");
        CheckActionStates(Button("LibraryApprove"));
        Click("LibraryApprove");
        await Ready();
        Require(requests.Items.Count == 0 && !Button("LibraryApprove").IsEnabled, "batch decision clears pending selection");
        Click("LibrarySent");
        Require(requests.Items.Count == 2, "submitted requests kept separate");
        Click("LibraryHandled");
        Require(requests.Items.Count == 2, "handled items retained");
        Click("LibraryBack");
        Select(project.Id);
        Click("LibraryProjectAccess");
        Click("LibraryGrantProject");
        await Ready();
        RenderLibrary(window, "members");
        var members = Control<ItemsControl>("LibraryProjectMembers");
        Require(members.Items.Count == 1 && !Button("LibraryGrantProject").IsEnabled, "grant refreshes member list");
        var content = (ContentPresenter)members.ItemContainerGenerator.ContainerFromIndex(0);
        var container = (Border)VisualTreeHelper.GetChild(content, 0);
        var revoke = (Button)((DockPanel)container.Child).Children[0];
        CheckActionStates(revoke);
        revoke.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Ready();
        Require(members.Items.Count == 0 && Button("LibraryGrantProject").IsEnabled, "project revoke restores candidate");
        Click("LibraryBack");
        Require(!window.IsVisible && row.SupportsLibraryCollaboration, "isolated screens never activated");
    }
}
