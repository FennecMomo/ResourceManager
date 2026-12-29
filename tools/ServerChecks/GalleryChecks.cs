using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    // Drive the real template triggers in an isolated visual tree. Never send
    // desktop input or move the user's pointer to a hidden test window.
    private static void SetVisualState(UIElement control, DependencyProperty property, bool value)
    {
        var key = (DependencyPropertyKey)property.OwnerType.GetField(property.Name + "PropertyKey",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        if (value) control.SetValue(key, true);
        else control.ClearValue(key);
        control.UpdateLayout();
    }

    private static async Task CheckGallery(MainWindow window, MainWindow.ServerTabRow row, WorkspaceClient client, LibraryItem item)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        var tabs = Control<TabControl>("Tabs");
        var tab = Control<TabItem>("LibraryTab");
        var list = Control<ListBox>("LibraryList");
        var host = (FrameworkElement)window.Content;
        void Layout(int width = 1260)
        {
            host.Measure(new Size(width, 820));
            host.Arrange(new Rect(0, 0, width, 820));
            host.UpdateLayout();
        }
        var artwork = LibraryArtwork.Encode(Path.GetFullPath("ResourceManager.App/Assets/ResourceManager.png"));
        var covered = await client.EditLibraryAsync(row.Binding, row.Session!, item.Id,
            new(item.Name, item.Category, "", item.Revision, artwork), default);
        tabs.SelectedItem = tab;
        await Until(() => tab.IsEnabled);
        Control<ComboBox>("LibraryServer").SelectedItem = row;
        await Until(() => tab.IsEnabled);
        Layout();
        await Until(() => Control<Image>("LibraryPicture").Source is BitmapSource { IsFrozen: true });
        Require(true, "visible cover decoded and ready for cross-thread use");
        var original = LibraryArtwork.Decode(artwork);
        var reduced = LibraryArtwork.Decode(artwork, 320);
        Require(reduced.PixelWidth <= 320 && reduced.PixelHeight <= 200 && reduced.PixelWidth <= original.PixelWidth &&
            reduced.IsFrozen && reduced is WriteableBitmap, "bounded, detached gallery pixels");
        var reload = (Task)typeof(MainWindow).GetMethod("RefreshWarmLibraryAsync", Private)!.Invoke(window, [row])!;
        var searchWhileLoading = Control<TextBox>("LibraryQuery");
        searchWhileLoading.Text = "此内容不存在";
        Require(tab.IsEnabled && list.Items.Count == 0 && !reload.IsCompleted, "warm refresh keeps the search field active");
        await reload;
        Require(searchWhileLoading.Text == "此内容不存在" && list.Items.Count == 0, "response respects the newer search");
        searchWhileLoading.Clear();
        Layout();
        var warm = list.ItemsSource;
        await (Task)typeof(MainWindow).GetMethod("RefreshWarmLibraryAsync", Private)!.Invoke(window, [row])!;
        Require(ReferenceEquals(warm, list.ItemsSource), "fresh server response reuses unchanged gallery");
        var batch = Enumerable.Range(1, 299).Select(i => item with { Name = $"部件 {i:D3}", Id = $"unit{i:D3}" });
        window.ApplyLibraryCatalog(row, new(new([covered, ..batch], [], [])), null, null, true);
        Layout();
        LibraryTilePanel Panel() => (LibraryTilePanel)typeof(MainWindow).GetField("libraryPanel", Private)!.GetValue(window)!;
        var panel = Panel();
        Require(list.Items.Count == 300 && panel.Children.Count is > 0 and < 25 &&
            list.ItemContainerGenerator.ContainerFromIndex(299) == null,
            $"300 resources, {panel.Children.Count} card containers on first layout");
        panel.SetVerticalOffset(2600);
        Layout();
        Require(panel.First > 0 && list.ItemContainerGenerator.ContainerFromIndex(0) == null, "offscreen cards recycled");
        list.SelectedIndex = 299;
        list.ScrollIntoView(list.SelectedItem);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Layout();
        Require(panel.End == 300 && list.ItemContainerGenerator.ContainerFromIndex(299) is ListBoxItem { IsSelected: true } &&
            Control<TextBlock>("LibraryTitle").Text == "部件 299", "scroll to last card retains selection and details");
        Layout(1010);
        list.ScrollIntoView(list.SelectedItem);
        Layout(1010);
        Require(panel.End == 300 && panel.Children.Count < 25, "compact window reaches end");
        var search = Control<TextBox>("LibraryQuery");
        void VerifyCards(string reason)
        {
            Layout();
            Require(panel.Children.Count == panel.End - panel.First && Enumerable.Range(panel.First, panel.Children.Count)
                .All(i => list.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container &&
                    ReferenceEquals(container.Content, list.Items[i]) && ReferenceEquals(container.DataContext, list.Items[i]) &&
                    container.IsSelected == (i == list.SelectedIndex)), reason);
        }
        var beforeTyping = list.ItemsSource;
        SetVisualState(search, UIElement.IsFocusedProperty, true);
        search.Text = "部件 1";
        search.Text = "部件 2";
        search.Text = "部件 29";
        Require(ReferenceEquals(beforeTyping, list.ItemsSource) && list.Items.Count == 300, "rapid text input avoids intermediate list rebuilds");
        await Until(() => list.Items.Count == 10);
        Require(Control<TextBlock>("LibraryTitle").Text.StartsWith("部件 29"), "latest search wins while typing");
        VerifyCards("filtered cards keep the correct item, template context and selection");
        SetVisualState(search, UIElement.IsFocusedProperty, false);
        search.Text = "部件 296";
        Layout();
        Require(list.Items.Count == 1 && panel.VerticalOffset == 0 && panel.Children.Count == 1, "filter resets offset and containers");
        search.Clear();
        VerifyCards("clearing a filter restores the right visible rows");
        search.Text = "部件 29";
        VerifyCards("replacing the visible result set rebinds every card");
        search.Clear();
        VerifyCards("second clear leaves no recycled selection or old content");
        var items = list.ItemsSource;
        for (int i = 0; i < 5; i++) { tabs.SelectedIndex = 0; tabs.SelectedItem = tab; Layout(); }
        Require(ReferenceEquals(items, list.ItemsSource) && list.Items.Count == 300 && Panel().Children.Count < 25,
            "rapid reentry keeps the warm catalog and bounds layout work");
        var firstCard = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var tile = (Border)firstCard.Template.FindName("Tile", firstCard);
        var border = tile.BorderBrush;
        SetVisualState(firstCard, UIElement.IsMouseOverProperty, true);
        Require(tile.BorderBrush != border, "hover highlights the card");
        SetVisualState(firstCard, UIElement.IsMouseOverProperty, false);
        Require(tile.BorderBrush == border, "pointer leave restores the card");
        firstCard.IsEnabled = false;
        Require(tile.Opacity < 1, "disabled card dims");
        firstCard.IsEnabled = true;
        Require(tile.Opacity == 1, "reenabled card restores appearance");
        firstCard.IsSelected = true;
        Layout();
        Require(tile.Background is LinearGradientBrush && tile.BorderBrush != border, "selection highlights a recycled card");
        firstCard.IsSelected = false;
        Layout();
        Require(tile.Background is LinearGradientBrush && tile.BorderBrush == border, "deselect clears the highlight");
        tabs.SelectedIndex = 0;
        await Task.Delay(100);
        Require(((CancellationTokenSource)typeof(MainWindow).GetField("coverLoad", Private)!.GetValue(window)!).IsCancellationRequested,
            "leaving the tab cancels pending cover requests");
    }
}
