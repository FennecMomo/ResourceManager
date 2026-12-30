using System.IO;
using System.Text.Json;
using System.Windows;
using ModelContextProtocol;
using static ResourceManager.App.ResourceManagerMcpTools;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static void CheckTextOrigin(TextBox input, TextBlock hint)
    {
        input.Clear();
        var host = (FrameworkElement)input.Parent;
        var size = new Size(375, 40);
        void Layout()
        {
            host.Measure(size);
            host.Arrange(new Rect(size));
            host.UpdateLayout();
        }
        Layout();
        var pos = hint.TranslatePoint(new Point(), input);
        var center = pos.Y + hint.ActualHeight / 2;
        var initial = input.GetRectFromCharacterIndex(0);
        input.Text = "测试";
        Layout();
        var typed = input.GetRectFromCharacterIndex(0);
        Console.WriteLine($"origin {input.Name} hint {pos.X:F1},{center:F1} empty {initial.X:F1},{initial.Y + initial.Height / 2:F1} text {typed.X:F1},{typed.Y + typed.Height / 2:F1}");
        bool Aligned(Rect rect) => !rect.IsEmpty && Math.Abs(rect.X - pos.X) <= 1 &&
            Math.Abs(rect.Y + rect.Height / 2 - center) <= 1;
        Require(Aligned(initial) && Aligned(typed) && hint.Visibility == Visibility.Collapsed,
            input.Name + " placeholder follows caret origin and hides on input");
        input.SelectAll();
        Require(input.SelectionLength == 2, input.Name + " selection covers typed text");
        input.Clear();
        Layout();
        Require(hint.Visibility == Visibility.Visible && Aligned(input.GetRectFromCharacterIndex(0)),
            input.Name + " placeholder returns at the caret on clear");
        if (input.Template.FindName("InputBorder", input) is Border border)
        {
            var brush = border.BorderBrush;
            SetVisualState(input, UIElement.IsMouseOverProperty, true);
            SetVisualState(input, UIElement.IsKeyboardFocusedProperty, true);
            Require(border.Background is LinearGradientBrush && border.BorderBrush != brush,
                input.Name + " focus highlight on textured field");
            SetVisualState(input, UIElement.IsKeyboardFocusedProperty, false);
            SetVisualState(input, UIElement.IsMouseOverProperty, false);
            input.IsEnabled = false;
            Require(border.Opacity < 1, input.Name + " disabled field dims");
            input.IsEnabled = true;
            Require(border.Opacity == 1 && border.BorderBrush == brush,
                input.Name + " enabled and unfocused restores appearance");
        }
    }

    private static async Task CheckLibraryFilters(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string root)
    {
        static JsonElement Parse(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        var server = row.Binding.Id;
        var file = Path.Combine(root, "sample.txt");
        File.WriteAllText(file, "only for fixture");
        await using var pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
        var previous = Environment.GetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID");
        Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", Environment.ProcessId.ToString());
        try
        {
            Require(row.SupportsSoftwareCategories && Parse(await ListServers()).GetProperty("servers").EnumerateArray()
                .Single(s => s.GetProperty("id").GetString() == server).GetProperty("supportsSoftwareCategories").GetBoolean(),
                "MCP and UI advertise application categories");
            var created = Parse(await LibraryPublish(server, file, "机器人标定工具", LibraryItem.Software,
                tags: ["标定", "自动化"])).GetProperty("item");
            var id = created.GetProperty("id").GetString()!;
            var changed = Parse(await LibraryEdit(server, id, created.GetProperty("revision").GetInt32(),
                category: LibraryItem.Plugin)).GetProperty("item");
            Require(changed.GetProperty("id").GetString() == id &&
                changed.GetProperty("versions").GetRawText() == created.GetProperty("versions").GetRawText() &&
                changed.GetProperty("category").GetString() == "插件", "reclassifying preserves identity and file history");
            await LibraryPublish(server, file, "视觉工作站", LibraryItem.Software, tags: ["视觉", "机器人"]);
            Require(Parse(await LibrarySearch(server, category: "软件")).GetProperty("total").GetInt32() == 1 &&
                Parse(await LibrarySearch(server, category: "插件")).GetProperty("total").GetInt32() == 1,
                "exact software and plugin filters");
            row.SupportsSoftwareCategories = false;
            var oldUploads = store.GetUploads().Count;
            try
            {
                await LibraryPublish(server, file, "不可上传", LibraryItem.Software);
                throw new Exception("legacy server accepted a new category");
            }
            catch (McpException ex)
            {
                Require(ex.Message.Contains("0.14.2") && store.GetUploads().Count == oldUploads,
                    "legacy server rejected before creating a task");
            }
            row.SupportsSoftwareCategories = true;
        }
        finally { Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", previous); }
        window.Tabs.SelectedItem = window.LibraryTab;
        window.LibraryServer.SelectedItem = row;
        await Until(() => window.LibraryTab.IsEnabled);
        var page = (FrameworkElement)window.Content;
        DrawTool(page, "initial", 1260, 820, "filters-");
        CheckTextOrigin(window.LibraryQuery, window.LibraryHint);
        window.LibraryFilter.SelectedItem = "插件";
        Require(window.LibraryList.Items.Count == 1 && window.LibraryTitle.Text == "机器人标定工具", "UI selects plugins");
        window.LibraryNew.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require((string)window.LibraryCategory.SelectedItem == "插件" && window.LibrarySave.IsEnabled, "new entry inherits active category");
        row.SupportsSoftwareCategories = false;
        window.LibraryCategory.SelectedItem = "软件";
        Require(!window.LibrarySave.IsEnabled && window.LibraryFeedback.Text.Contains("0.14.2"), "old server explains unavailable category");
        window.LibraryCategory.SelectedItem = "模型";
        Require(window.LibrarySave.IsEnabled, "switching to a supported category restores save");
        row.SupportsSoftwareCategories = true;
        typeof(MainWindow).GetMethod("EndEditing", Private)!.Invoke(window, null);
        window.LibraryFilter.SelectedIndex = 0;
        window.Projects.Visibility = Visibility.Visible;
        CheckTextOrigin(window.Projects.CommitText, window.Projects.CommitHint);
        window.Projects.Visibility = Visibility.Collapsed;
        window.Tabs.SelectedItem = window.WebsitesTab;
        await Dispatcher.Yield(DispatcherPriority.Background);
        CheckTextOrigin(window.Sites.Search, window.Sites.Hint);
        var dialog = new ServerDiagnosisWindow("", _ => (null, null));
        CheckTextOrigin(dialog.Endpoint, dialog.Placeholder);
        dialog.Close();
        Require(!window.IsVisible && !dialog.IsVisible, "all input checks remained offscreen");
    }
}
