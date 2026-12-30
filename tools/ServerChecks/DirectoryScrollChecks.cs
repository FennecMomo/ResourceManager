using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckLibraryScrolling(MainWindow window, MainWindow.ServerTabRow row)
    {
        var page = (FrameworkElement)window.Content;
        window.IdentityText.Text = "示例用户";
        window.AddressText.Text = "192.0.2.10 : 37642";
        window.Tabs.SelectedItem = window.LibraryTab;
        await Until(() => window.LibraryTab.IsEnabled);
        window.LibraryServer.SelectedItem = row;
        await Until(() => window.LibraryTab.IsEnabled);
        void Render(string name) => DrawTool(page, name, 1010, 670, "directory-");
        void Layout()
        {
            for (int i = 0; i < 4; i++) page.UpdateLayout();
        }
        var folders = new List<LibraryFolder> { new("top", "", "装配工程", "test") };
        for (int i = 0; i < 38; i++)
            folders.Add(new($"child-{i}", "top", $"第 {i+1:00} 工位 · 长名称目录用于检查水平方向末尾的图纸和装配工艺文件", "test"));
        var catalog = new LibraryIndex(new([], folders.ToArray(), [], true));
        void Apply() => window.ApplyLibraryCatalog(row, catalog, null, null, false);
        Apply();
        Render("top");
        var tree = window.LibraryTree;
        var view = (ScrollViewer)tree.Template.FindName("TreeScroll", tree);
        var bars = ProjectControls<ScrollBar>(view).ToArray();
        var v = bars.Single(b => b.Orientation == Orientation.Vertical);
        var h = bars.Single(b => b.Orientation == Orientation.Horizontal);
        var last = ((TreeViewItem)tree.Items[^1]).Items.OfType<TreeViewItem>().Last();
        void Trace(string when) => Console.WriteLine($"{when}: actual={view.ActualWidth}x{view.ActualHeight} extent={view.ExtentWidth}x{view.ExtentHeight} viewport={view.ViewportWidth}x{view.ViewportHeight} offset={view.HorizontalOffset},{view.VerticalOffset} last={last.TranslatePoint(new Point(), view)} max={h.Maximum},{v.Maximum}");
        await Dispatcher.Yield(DispatcherPriority.Background);
        Layout();
        Trace("initial");
        Require(view.HorizontalOffset == 0 && view.VerticalOffset == 0, "initial directory starts at top left");
        var targets = (Dictionary<ScrollViewer, double>)typeof(MainWindow).GetField("smoothScrollTargets", Private)!.GetValue(window)!;
        Require(window.ScrollWheel(tree.Items.OfType<TreeViewItem>().First(), -120, false) &&
            Math.Abs(targets[view] - 81.6) < 0.01, "one vertical wheel notch is a few rows");
        view.ScrollToVerticalOffset(targets[view]);
        Layout();
        Trace("one wheel notch");
        window.ScrollWheel(v, -120, false);
        window.ScrollWheel(v, 120, false);
        Require(targets[view] < 1, "wheel reversal starts from current offset");
        var thumb = ProjectControls<Thumb>(v).Single();
        thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        Require(!targets.ContainsKey(view), "dragging cancels wheel animation");
        Require(window.ScrollWheel(h, -120, false), "wheel over bottom bar scrolls horizontally");
        Layout();
        var x = view.HorizontalOffset;
        Require(x >= 81 && window.ScrollWheel(last, -120, true), "shift wheel on a tree row moves horizontally");
        Layout();
        Require(view.HorizontalOffset > x && Math.Abs(view.VerticalOffset - 81.6) < 1, "horizontal wheel does not change vertical position");
        view.ScrollToRightEnd();
        view.ScrollToBottom();
        Layout();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Render("end");
        Trace("end");
        Require(h.Visibility == Visibility.Visible && v.Visibility == Visibility.Visible, "both scroll bars shown");
        Require(view.ExtentHeight >= folders.Count * 34 && view.ViewportHeight > 100, "pixel scroll extent includes all child rows");
        var viewport = ProjectControls<ScrollContentPresenter>(view).First();
        Require(last.TranslatePoint(new Point(0, last.ActualHeight), viewport).Y <= viewport.ActualHeight + 0.1, "last child reachable with scroll bar");
        Require(Math.Abs(view.HorizontalOffset - view.ScrollableWidth) < 1, "end of longest name reachable");
        view.ScrollToHorizontalOffset(123);
        view.ScrollToVerticalOffset(414);
        Layout();
        Apply();
        Layout();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Layout();
        Require(Math.Abs(view.HorizontalOffset - 123) < 1 && Math.Abs(view.VerticalOffset - 414) < 1,
            $"refresh retains both offsets (found {view.HorizontalOffset},{view.VerticalOffset})");
        var parent = tree.Items.OfType<TreeViewItem>().Single(n => n.Tag as string == "top");
        parent.IsExpanded = false;
        Layout();
        Require(view.ScrollableHeight < 1 && view.ScrollableWidth < 1 && view.VerticalOffset == 0 && view.HorizontalOffset == 0,
            "collapsing a branch clamps both offsets");
        parent.IsExpanded = true;
        Layout();
        Require(view.ScrollableHeight > 1000 && view.ScrollableWidth > 100, "re-expanding restores full scroll range");
        var wide = parent.Items.OfType<TreeViewItem>().ElementAt(5);
        var nested = new TreeViewItem { Header = "嵌套子级" + new string('长', 70) };
        wide.Items.Add(nested);
        wide.IsExpanded = false;
        Layout();
        view.ScrollToHorizontalOffset(75);
        Layout();
        var beforeExpand = view.HorizontalOffset;
        var expander = (ToggleButton)wide.Template.FindName("Expander", wide);
        expander.IsChecked = true;
        Layout();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Layout();
        Require(wide.IsExpanded && Math.Abs(view.HorizontalOffset - beforeExpand) < 1,
            $"expanding a nested folder preserves the horizontal offset ({beforeExpand} -> {view.HorizontalOffset})");
        nested.IsSelected = true;
        var nestedHeader = (FrameworkElement)nested.Template.FindName("PART_Header", nested);
        nestedHeader.BringIntoView(new Rect(Math.Max(0, nestedHeader.ActualWidth - 1), 0, 1, nestedHeader.ActualHeight));
        Layout();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Layout();
        Require(Math.Abs(view.HorizontalOffset - beforeExpand) < 1,
            $"bringing a long header into view doesn't jump to its right end ({beforeExpand} -> {view.HorizontalOffset})");
        Require(nestedHeader.TranslatePoint(new Point(0, nestedHeader.ActualHeight), viewport).Y <= viewport.ActualHeight + 1,
            "vertical visibility still follows a newly selected child");
        Render("expanded");
        foreach (var directory in new[] { window.LocalGrid, window.RemoteGrid, window.ServerFilesTree })
        {
            directory.ApplyTemplate();
            var viewer = ProjectControls<ScrollViewer>(directory).First();
            Require(!viewer.CanContentScroll || VirtualizingPanel.GetScrollUnit(directory) == ScrollUnit.Pixel,
                directory.Name + " uses physical scrolling");
        }
        Require(!window.IsVisible, "directory checks remained offscreen");
    }
}
