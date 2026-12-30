using System.IO;
using System.Text.Json;
using System.Windows;
using ModelContextProtocol;
using static ResourceManager.App.ResourceManagerMcpTools;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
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
        var started = System.Diagnostics.Stopwatch.StartNew();
        await ChineseSearch.PrepareAsync();
        foreach (var q in new[] { "shijue", "sjgzz", "sJ工作站", "视觉gz", "shi j gzz", "shiju", "工作站" })
            Require(new ChineseSearch(q).Matches("视觉工作站"), "matches " + q);
        Require(new ChineseSearch("cqyh").Matches("重庆银行") && new ChineseSearch("lvhj").Matches("铝合金") &&
            new ChineseSearch("unityjqr").Matches("Unity 机器人") && !new ChineseSearch("sjgzz").Matches("手机装配"),
            "phrase reading, ü, mixed English and contiguous matching");
        Console.WriteLine($"Cold spelling initialization {started.Elapsed.TotalMilliseconds:0.0} ms");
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
            Require(Parse(await LibrarySearch(server, query: "sjgzz")).GetProperty("total").GetInt32() == 1 &&
                Parse(await LibrarySearch(server, query: "jqrbd", category: "插件")).GetProperty("items")[0].GetProperty("id").GetString() == id &&
                Parse(await LibrarySearch(server, tag: "jqr")).GetProperty("total").GetInt32() == 0,
                "MCP accepts pinyin query without relaxing exact tag or category");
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
        window.LibraryServer.SelectedItem = window.Servers.Single(s => s != row);
        window.LibraryServer.SelectedItem = row;
        await Until(() => window.LibraryTab.IsEnabled);
        Require(window.LibraryList.Items.Count == 2 && window.LibraryServer.SelectedItem == row,
            "two rapid server switches load the latest server even if another request was pending");
        var page = (FrameworkElement)window.Content;
        DrawTool(page, "initial", 1260, 820, "filters-");
        CheckTextOrigin(window.LibraryQuery, window.LibraryHint);
        window.LibraryQuery.Text = "jqrbd";
        Console.WriteLine($"jqrbd at input {window.LibraryQuery.Text} focus {window.LibraryQuery.IsFocused} count={window.LibraryList.Items.Count} title={window.LibraryTitle.Text}");
        Require(window.LibraryList.Items.Count == 1 && window.LibraryTitle.Text == "机器人标定工具",
            $"initials narrow actual cards ({window.LibraryList.Items.Count}, {window.LibraryTitle.Text})");
        window.LibraryQuery.Clear();
        void CheckPicker(LibraryPicker picker)
        {
            picker.ApplyTemplate();
            var field = (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
            var arrow = (ToggleButton)picker.Template.FindName("Arrow", picker);
            var surface = (Border)picker.Template.FindName("InputBorder", picker);
            var prompt = (TextBlock)picker.Template.FindName("Prompt", picker);
            var origin = field.GetRectFromCharacterIndex(0);
            var pos = prompt.TranslatePoint(new Point(), field);
            Console.WriteLine($"picker {picker.Name} hint x={pos.X} caret x={origin.X}");
            if (picker.IncludeAll)
                Require(Math.Abs(origin.X-pos.X) <= 1 && Math.Abs(origin.Y + origin.Height / 2 - pos.Y - prompt.ActualHeight / 2) <= 1 &&
                    prompt.Visibility == Visibility.Visible, picker.Name + " caret aligns with prompt");
            var border = surface.BorderBrush;
            SetVisualState(picker, UIElement.IsMouseOverProperty, true);
            Require(surface.BorderBrush != border, picker.Name + " hover");
            SetVisualState(picker, UIElement.IsMouseOverProperty, false);
            SetVisualState(picker, UIElement.IsKeyboardFocusWithinProperty, true);
            Require(surface.BorderBrush != border && surface.Background is LinearGradientBrush, picker.Name + " focus");
            SetVisualState(picker, UIElement.IsKeyboardFocusWithinProperty, false);
            arrow.ApplyTemplate();
            var mark = (TextBlock)arrow.Template.FindName("Mark", arrow);
            SetVisualState(arrow, ButtonBase.IsPressedProperty, true);
            Require(mark.Opacity < 1, picker.Name + " pressed");
            SetVisualState(arrow, ButtonBase.IsPressedProperty, false);
            picker.IsEnabled = false;
            Require(surface.Opacity < 1, picker.Name + " disabled");
            picker.IsEnabled = true;
            Require(surface.BorderBrush == border && surface.Opacity == 1 && mark.Opacity == 1, picker.Name + " restored");
        }
        var labels = window.LibraryTagFilter;
        var types = window.LibraryFilter;
        CheckPicker(labels);
        CheckPicker(types);
        TextBox Editor(LibraryPicker picker) => (TextBox)picker.Template.FindName("PART_EditableTextBox", picker);
        var tag = Editor(labels);
        var type = Editor(types);
        foreach (char c in "jqr")
        {
            var position = tag.Text.Length;
            tag.BeginChange();
            tag.CaretIndex = position;
            tag.SelectedText = c.ToString();
            tag.CaretIndex = position + 1;
            tag.EndChange();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Require(tag.CaretIndex == position + 1 && tag.Text == "jqr"[..(position + 1)],
                $"input keeps caret at {position + 1} and preserves typed spelling");
        }
        Require(labels.Items.Count == 2 && labels.Items[1].Equals("机器人"), "three typed initials filter choices");
        var currentLabels = new[] { "标定", "视觉", "自动化", "机器人" };
        labels.SetOptions([.. currentLabels, "机器人仿真"]);
        Require(tag.Text == "jqr" && tag.CaretIndex == 3 && labels.Items.Count == 3,
            "refreshing available tags retains draft, caret and matching choices");
        labels.SetOptions(currentLabels);
        var popup = (Popup)labels.Template.FindName("PART_Popup", labels);
        var dropdown = (FrameworkElement)popup.Child;
        dropdown.Measure(new Size(245, 300));
        dropdown.Arrange(new Rect(0,0,245,Math.Min(300,dropdown.DesiredSize.Height)));
        dropdown.UpdateLayout();
        var rows = ProjectControls<ComboBoxItem>(dropdown).ToArray();
        Console.WriteLine($"popup WPF rows={rows.Length} height={dropdown.ActualHeight} label=" +
            string.Join(",",ProjectControls<TextBlock>(dropdown).Select(t=>t.Text)));
        Require(rows.Length == 2 && ProjectControls<TextBlock>(dropdown).Any(t=>t.Text == "全部标签") &&
            ProjectControls<TextBlock>(dropdown).Any(t=>t.Text == "机器人"), "dropdown renders the reset item and matching label");
        var choice = rows[1];
        var background = (Border)choice.Template.FindName("ItemBorder", choice);
        var surface0 = background.Background;
        SetVisualState(choice, ComboBoxItem.IsHighlightedProperty, true);
        Require(background.Background != surface0, "candidate highlights");
        SetVisualState(choice, ComboBoxItem.IsHighlightedProperty, false);
        Require(background.Background == surface0, "leaving a candidate restores its background");
        choice.IsSelected = true;
        Require(labels.Value == "机器人" && labels.Items.Count == 5, "selecting a real dropdown row commits the value");
        tag.Clear();
        var composition = new TextComposition(InputManager.Current, tag, "机");
        tag.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
            { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent, Handled = true });
        tag.Text = "ji";
        Require(!labels.HandleFilterKey(Key.Enter) && labels.Items.Count == 5, "IME confirmation is not consumed as option selection");
        tag.Text = "机";
        tag.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
            { RoutedEvent = TextCompositionManager.TextInputEvent, Handled = true });
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Require(labels.Items.Cast<string>().SequenceEqual(["", "机器人"]) && tag.Text == "机" && window.LibraryList.Items.Count == 1,
            "manual Chinese input filters tag choices and gallery");
        tag.Text = "ziD";
        Require(labels.Items.Cast<string>().SequenceEqual(["", "自动化"]) && window.LibraryTitle.Text == "机器人标定工具",
            "syllable prefix plus initial finds a tag");
        Require(labels.HandleFilterKey(Key.Enter) && labels.Text == "自动化" && labels.Items.Count == 5 &&
            labels.Value == "自动化", "accepting a tag restores all choices and commits the exact value");
        tag.Text = "missing";
        Require(labels.Items.Count == 1 && window.LibraryList.Items.Count == 0 && labels.Query == "missing", "unknown input does not match all");
        Require(labels.HandleFilterKey(Key.Escape) && labels.Value == "自动化" && window.LibraryList.Items.Count == 1, "escape restores committed tag");
        tag.Clear();
        Require(!labels.HasFilter && labels.SelectedIndex == 0 && labels.Items.Count == 5 &&
            window.LibraryList.Items.Count == 2, "clearing returns to all tags");
        type.Text = "rj";
        Require(types.Items.Cast<string>().SequenceEqual(["", "软件"]) && window.LibraryTitle.Text == "视觉工作站",
            "pinyin initials filter the category picker");
        tag.Text = "biaoD";
        Require(window.LibraryList.Items.Count == 0, "category and tag draft filters intersect");
        type.Text = "chaJ";
        Require(window.LibraryList.Items.Count == 1 && window.LibraryTitle.Text == "机器人标定工具",
            "mixed category entry respects tag selection");
        DrawTool(page, "mixed", 1010, 670, "filters-");
        type.Clear();
        tag.Clear();
        window.LibraryFilter.SelectedItem = "插件";
        Require(window.LibraryList.Items.Count == 1 && window.LibraryTitle.Text == "机器人标定工具", "UI selects plugins");
        window.LibraryNew.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        DrawTool(page, "edit", 1010, 670, "filters-");
        CheckPicker(window.LibraryCategory);
        Require((string)window.LibraryCategory.SelectedItem == "插件" && window.LibrarySave.IsEnabled, "new entry inherits active category");
        Editor(window.LibraryCategory).Text = "rj";
        Require(!window.LibrarySave.IsEnabled && window.LibraryCategory.Items.Count == 1 &&
            window.LibraryCategory.AcceptText() && window.LibraryCategory.Value == "软件" && window.LibrarySave.IsEnabled,
            "editor requires a real category and accepts its initials");
        window.LibraryCategory.SelectedItem = "插件";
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
