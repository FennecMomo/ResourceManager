using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static class Program
{
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if ((args.Contains("--chat-only") || args.Contains("--server-only") || args.Contains("--git-projects") || args.Contains("--software-updates")) && !args.Contains("--generate-assets"))
        {
            Console.Error.WriteLine("Chapter filters require --generate-assets.");
            return 2;
        }
        NodeDefaults.UseDataDirectory(Path.GetFullPath(Path.Combine("dist", "help-checks", "data-" + Guid.NewGuid().ToString("N"))));
        if (args.Contains("--generate-assets"))
        {
            var demoStore = new NodeStore();
            var settings = demoStore.GetSettings();
            demoStore.SaveSettings("示例用户", null, settings.ListenPort, settings.CloseToTray, settings.AutoUpdate);
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var result = 0;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var services = new SettingsEditorServices(() => args.Contains("--generate-assets"),
                    _ => throw new InvalidOperationException("unexpected registry write"),
                    (_, _) => throw new InvalidOperationException("unexpected network restart"),
                    _ => SettingsLeaveChoice.KeepEditing,
                    (message, error) => throw new Exception(message, error));
                var main = new MainWindow(false, services, false, () => Task.CompletedTask);
                var root = (FrameworkElement)main.Content;
                Require(root is Border outline && outline.BorderThickness == new Thickness(1) && outline.BorderBrush != null, "normal main window has a visible outline");
                root.Measure(new Size(1010, 670));
                root.Arrange(new Rect(0, 0, 1010, 670));
                root.UpdateLayout();

                if (args.Contains("--generate-assets"))
                {
                    ScreenshotGenerator.Generate(main, root, args.Contains("--software-updates") ? ["13"] : args.Contains("--git-projects") ? ["12"] : args.Contains("--websites-toolbox") ? ["10", "11"] : args.Contains("--chat-only") ? ["03"] : args.Contains("--server-only") ? ["01", "08"] : []);
                    main.Close();
                    return;
                }

                var button = (Button)main.FindName("HelpButton");
                var identity = (TextBlock)main.FindName("IdentityText");
                var actionPanel = (StackPanel)VisualTreeHelper.GetParent(button);
                var header = (Grid)VisualTreeHelper.GetParent(actionPanel);
                var identityPanel = (StackPanel)VisualTreeHelper.GetParent(identity);
                Require(Grid.GetColumn(identityPanel) == 1 && Grid.GetColumn(actionPanel) == 2, "help and AI buttons follow local identity in header");
                var identityRight = identityPanel.TranslatePoint(new Point(identityPanel.ActualWidth, 0), header).X;
                var buttonLeft = button.TranslatePoint(new Point(0, 0), header).X;
                Require(button.ActualWidth >= 70 && identityRight + 10 <= buttonLeft, "help button and local identity do not overlap at minimum window size");
                var aiButton = (Button)main.FindName("AiRequestsButton");
                Require(aiButton.TranslatePoint(new Point(aiButton.ActualWidth, 0), header).X <= buttonLeft &&
                    button.TranslatePoint(new Point(button.ActualWidth, 0), header).X <= header.ActualWidth + 0.5,
                    "AI request and help buttons fit within header without overlap");
                if (args.Contains("--ai-setup-only"))
                {
                    await CheckAiSetupAsync(main, root, header);
                    Console.WriteLine($"AI setup checks passed: {checks}");
                    main.Close();
                    return;
                }

                var navigation = (ListBox)main.FindName("NavList");
                var tabs = (TabControl)main.FindName("Tabs");
                Require(navigation.Items.Count == 12 && tabs.Items.Count == 12, "twelve pages including websites");
                var sidebarOrder = new[] { "设备", "我的发布", "资源库", "网站", "聊天", "收藏", "下载", "反馈", "设置", "工具箱", "服务器", "更新历程" };
                for (var index = 0; index < sidebarOrder.Length; index++)
                {
                    navigation.SelectedIndex = index;
                    Require(((TabItem)tabs.SelectedItem).Header.ToString() == sidebarOrder[index],
                        $"sidebar position {index + 1} opens {sidebarOrder[index]}");
                }
                navigation.SelectedIndex = 2;
                Require(tabs.SelectedItem == main.LibraryTab && ((TextBlock)main.FindName("PageTitleText")).Text == "资源库",
                    "third sidebar item opens library directly below publications");
                navigation.SelectedValue = "8";
                root.UpdateLayout();
                Require(tabs.SelectedIndex == 8 && ((TextBlock)main.FindName("PageTitleText")).Text == "更新历程",
                    "history navigation selects its page without shifting existing modules");
                Require(((TabItem)tabs.Items[6]).Header.ToString() == "设置" && ((TabItem)tabs.Items[7]).Header.ToString() == "服务器",
                    "settings and server navigation indexes stay consistent");
                var history = (ReleaseHistoryView)main.FindName("ReleaseHistory");
                var versions = history.Entries.Select(e => Version.Parse(e.Version)).ToArray();
                Require(versions.Length == versions.Distinct().Count() && versions.SequenceEqual(versions.OrderDescending()) &&
                    history.Entries[0].Version == history.CurrentVersion,
                    "embedded history is unique, newest first and includes the built client version");
                Require(history.Entries.All(e => DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", out _) && e.Changes.Length > 0 &&
                    e.Changes.All(c => !string.IsNullOrWhiteSpace(c.Text) && c.Kind is "新增" or "改进" or "修复")),
                    "history contains dated feature changes with readable categories");
                var historySearch = (TextBox)history.FindName("HistorySearch");
                historySearch.Text = "MCP";
                Require(history.VisibleEntries.Count > 0 && history.VisibleEntries.All(e =>
                    e.Entry.Title.Contains("MCP") || e.Entry.Changes.Any(c => c.Text.Contains("MCP"))),
                    "feature search finds relevant versions without a network request");
                historySearch.Text = "0.6.8";
                Require(history.VisibleEntries.Count == 1 && history.VisibleEntries[0].Entry.Version == "0.6.8" &&
                    history.VisibleEntries[0].TopLineVisibility == Visibility.Collapsed && history.VisibleEntries[0].BottomLineVisibility == Visibility.Collapsed,
                    "version search produces a standalone timeline card");
                historySearch.Text = "no-matching-history-fixture";
                Require(history.VisibleEntries.Count == 0 && ((FrameworkElement)history.FindName("HistoryEmpty")).Visibility == Visibility.Visible,
                    "unmatched history search shows an empty state");
                historySearch.Text = "";
                Require(history.VisibleEntries.Count == history.Entries.Count && history.VisibleEntries[0].CurrentVisibility == Visibility.Visible,
                    "clearing search restores the timeline and current-version badge");
                identity.Text = "示例电脑";
                ((TextBlock)main.FindName("AddressText")).Text = "192.168.1.10 : 37642";
                foreach (var size in new[] { new Size(1010, 670), new Size(1260, 820) })
                {
                    root.Measure(size);
                    root.Arrange(new Rect(size));
                    root.UpdateLayout();
                    navigation.ScrollIntoView(navigation.SelectedItem);
                    Require(history.ActualWidth > 500 && history.ActualHeight > 300 &&
                        !main.IsVisible && ((ListBox)history.FindName("HistoryList")).ActualHeight > 250,
                        "history lays out at minimum and normal sizes without showing a window");
                    if (args.Contains("--render-preview")) SavePreview(root, size,
                        Path.Combine("dist", "help-checks", $"history-{(int)size.Width}.png"));
                }
                navigation.SelectedIndex = 0;

                CheckPagesAndMotion(main, root, args.Contains("--render-preview"));
                await CheckCloseSequenceAsync(main);
                var help = new HelpWindow();
                var expected = new[] { "设备", "我的发布", "聊天", "收藏", "下载", "反馈", "设置", "服务器", "MCP 与 AI", "网站", "工具箱", "资源库", "软件更新" };
                Require(help.Chapters.Select(c => c.Title).SequenceEqual(expected), "all modules and MCP have matching help chapters");
                Require(help.Chapters.All(c => c.Steps.Count == 3 && c.Steps.All(s => !string.IsNullOrWhiteSpace(s.Screenshot)) && !string.IsNullOrWhiteSpace(c.Tip)),
                    "every chapter includes three screenshot steps and a note");
                CheckMcpTools(help);
                var aiChapter = help.Chapters.Single(c => c.AiSetupPrompt != null);
                Require(aiChapter.AiSetupPrompt?.Contains("resource-manager/SKILL.md") == true &&
                    aiChapter.AiSetupPrompt.Contains("resource-library/SKILL.md") && aiChapter.AiSetupPrompt.Contains("resource_manager_library_fetch") &&
                    aiChapter.AiSetupPrompt.Contains("--mcp") && aiChapter.AiSetupPrompt.Contains("resource_manager_status"),
                    "MCP chapter includes an AI setup prompt and the embedded skill");
                var installedPath = @"C:\Program Files\ResourceManager\ResourceManager.exe";
                Require(HelpWindow.CreateAiSetupPrompt(installedPath).Contains(installedPath),
                    "AI setup prompt includes the current executable path");
                Require(help.FindName("CopyPromptStatus") is TextBlock,
                    "MCP chapter has copy feedback without a dialog");
                foreach (var chapter in help.Chapters)
                foreach (var step in chapter.Steps)
                {
                    var resource = Application.GetResourceStream(new Uri(step.Screenshot, UriKind.Relative));
                    Require(resource is not null, $"embedded screenshot exists: {step.Screenshot}");
                    using var stream = resource!.Stream;
                    var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                    Require(frame.PixelWidth == 1260 && frame.PixelHeight == 820,
                        $"screenshot has expected dimensions: {step.Screenshot}");
                }
                var zoomImage = new BitmapImage(new Uri($"pack://application:,,,{help.Chapters[0].Steps[0].Screenshot}", UriKind.Absolute));
                Require(zoomImage.PixelWidth == 1260, "full-size preview can resolve the embedded image");
                var helpRoot = (FrameworkElement)help.Content;
                helpRoot.Measure(new Size(800, 580));
                helpRoot.Arrange(new Rect(0, 0, 800, 580));
                helpRoot.UpdateLayout();
                if (args.Contains("--render-preview"))
                {
                    helpRoot.Measure(new Size(1020, 760));
                    helpRoot.Arrange(new Rect(0, 0, 1020, 760));
                    helpRoot.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(1020, 760, 96, 96, PixelFormats.Pbgra32);
                    var background = new DrawingVisual();
                    using (var dc = background.RenderOpen())
                        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, 1020, 760));
                    bitmap.Render(background);
                    bitmap.Render(helpRoot);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    var previewPath = Path.GetFullPath(Path.Combine("dist", "help-checks", "help-preview.png"));
                    Directory.CreateDirectory(Path.GetDirectoryName(previewPath)!);
                    using var preview = File.Create(previewPath);
                    encoder.Save(preview);
                    Console.WriteLine($"Offscreen help preview: {previewPath}");
                }
                var list = (ListBox)help.FindName("ChapterList");
                var title = (TextBlock)help.FindName("ChapterTitle");
                Console.WriteLine($"Selected chapter: {list.SelectedIndex}; rendered title: {title.Text ?? "<null>"}");
                Require(list.SelectedIndex == 0 && title.Text == "设备", "help opens at the first chapter");
                foreach (var chapter in help.Chapters.Where(c => c.AiSetupPrompt != null || c.Title is "网站" or "工具箱"))
                {
                    list.SelectedItem = chapter;
                    helpRoot.UpdateLayout();
                    Require(title.Text == chapter.Title, $"selecting {chapter.Title} changes displayed content");
                }
                Require(!main.IsVisible && !help.IsVisible, "layout checks never show a window");
                Console.WriteLine($"Help checks passed: {checks}");
                help.Close();
                main.Close();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                result = 1;
            }
            finally { app.Shutdown(); }
        });
        app.Run();
        return result;
    }

    private static void CheckMcpTools(HelpWindow help)
    {
        var implemented = typeof(ResourceManagerMcpTools).GetMethods()
            .SelectMany(method => method.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false))
            .Cast<ModelContextProtocol.Server.McpServerToolAttribute>().Select(tool => tool.Name).Order().ToArray();
        var chapter = help.Chapters.Single(c => c.AiSetupPrompt != null);
        Require(implemented.SequenceEqual(chapter.Tools!.Select(t => t.Name).Order()), "MCP chapter matches all runtime tool names");
        Require(implemented.All(t => t!.StartsWith("resource_manager_") &&
            ResourceManager.Core.LocalAiBridge.SupportsCommand(t["resource_manager_".Length..])),
            "every advertised MCP command is accepted by the local bridge");
        Require(implemented.Where(t => t!.StartsWith("resource_manager_library_")).All(t => chapter.AiSetupPrompt!.Contains(t!)),
            "embedded skill covers each library tool");
        Require(chapter.AiSetupPrompt!.Contains("resource_manager_get_skill") &&
            chapter.AiSetupPrompt.Contains("supportsGitProjects") && chapter.AiSetupPrompt.Contains("resource_manager_project_list") &&
            chapter.AiSetupPrompt.Contains("supportsWebsites") && chapter.AiSetupPrompt.Contains("自动更新") &&
            chapter.AiSetupPrompt.Contains("自定义") && chapter.AiSetupPrompt.Contains(ClientSkills.Manager.Content) &&
            chapter.AiSetupPrompt.Contains(ClientSkills.Library.Content), "prompt uses the synchronized templates and explains automatic updates");
        Require(chapter.AiSetupPrompt!.Contains($"Windows {typeof(HelpWindow).Assembly.GetName().Version!.ToString(3)} 提供 {implemented.Length} 个工具") &&
            chapter.AiSetupPrompt.Contains($"资源库 {implemented.Count(t => t!.StartsWith("resource_manager_library_"))} 个") &&
            chapter.AiSetupPrompt.Contains("resource_manager_get_capabilities") && chapter.AiSetupPrompt.Contains("supportsLibraryTrash"),
            "shared prompt has the actual tool count and versioned trash capability probe");
    }

    private static async Task CheckAiSetupAsync(MainWindow main, FrameworkElement root, Grid header)
    {
        var button = main.CopyAiSetupButton;
        var initialLabel = main.AiSetupLabel.Text;
        var identity = main.IdentityText;
        var profile = (FrameworkElement)VisualTreeHelper.GetParent(identity);
        var path = @"D:\协作 软件\资源管理器 便携版.exe";
        var sample = HelpWindow.CreateAiSetupPrompt(path);
        var config = sample.Split("```json")[1].Split("```")[0];
        using var parsed = System.Text.Json.JsonDocument.Parse(config);
        var mcp = parsed.RootElement.GetProperty("mcpServers").GetProperty("resource-manager");
        Require(mcp.GetProperty("command").GetString() == path && mcp.GetProperty("args").GetArrayLength() == 1 &&
            mcp.GetProperty("args")[0].GetString() == "--mcp", "portable paths with spaces and Unicode survive JSON parsing");
        Require(initialLabel == "复制 AI 接入提示词" && main.ReleaseHistory.Entries[0].Version == main.ReleaseHistory.CurrentVersion,
            "top action and current release entry present");
        void Render(int width, string state)
        {
            root.Measure(new Size(width, 720));
            root.Arrange(new Rect(0, 0, width, 720));
            root.UpdateLayout();
            var left = button.TranslatePoint(new Point(), header).X;
            Require(profile.TranslatePoint(new Point(profile.ActualWidth, 0), header).X + 8 <= left &&
                left + button.ActualWidth < main.AiRequestsButton.TranslatePoint(new Point(), header).X &&
                main.HelpButton.TranslatePoint(new Point(main.HelpButton.ActualWidth, 0), header).X <= header.ActualWidth + 0.5 &&
                main.AiSetupLabel.TranslatePoint(new Point(main.AiSetupLabel.ActualWidth, 0), button).X < button.ActualWidth,
                $"header fits at {width} in {state} state");
            var image = new RenderTargetBitmap(width, 116, 96, 96, PixelFormats.Pbgra32);
            image.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine("dist", "help-checks", $"ai-{width}-{state}.png"));
            png.Save(file);
        }
        identity.Text = "示例用户";
        main.AddressText.Text = "192.168.1.20 : 37642";
        Render(1260, "normal");
        identity.Text = new string('例', 38);
        main.AddressText.Text = "192.168.100.100 / 172.16.100.100 / 10.0.0.23 : 37642";
        Render(1010, "normal");
        string? copy = null;
        main.AiSetupClipboard = value => copy = value;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var help = new HelpWindow();
        CheckMcpTools(help);
        Require(copy != null && copy == help.Chapters.Single(c => c.AiSetupPrompt != null).AiSetupPrompt && copy.Contains("resource-manager/SKILL.md") &&
            copy.Contains("resource-library/SKILL.md") && copy.Contains("resource_manager_status") && copy.Contains("resource_manager_list_servers") &&
            copy.Contains("resource_manager_library_search") && main.AiSetupLabel.Text.StartsWith("已复制"),
            "one click copies the same prompt as Help with both skills and read-only verification");
        Require(copy!.Contains("supportsLibrarySkills") && copy.Contains("category=\"Skill\"") &&
            copy.Contains("SkillsHub") && copy.Contains("不要自动安装或运行库里的 Skill"),
            "SkillsHub setup uses a read-only category lookup and never runs downloaded skills");
        Render(1010, "copied");
        main.AiSetupClipboard = _ => throw new ExternalException("clipboard busy in isolated check");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(main.AiSetupLabel.Text.Contains("复制失败") && main.StatusText.Text.Contains("手动复制"), "copy failure offers manual fallback");
        await Task.Delay(3200);
        Require(main.AiSetupLabel.Text == initialLabel && !main.IsVisible && !help.IsVisible, "feedback resets without opening any window");
        help.Close();
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(nint handle, out System.Drawing.Rectangle region);

    private static async Task CheckCloseSequenceAsync(MainWindow main)
    {
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(main);
        Require(chrome is { UseAeroCaptionButtons: false } && chrome.GlassFrameThickness == new Thickness(0) &&
            System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(main.CloseButton) &&
            main.CloseButton.ActualWidth > 40, "custom close button replaces native caption controls");
        // Create a hidden handle only. No Show, activation, input or desktop capture.
        var handle = new WindowInteropHelper(main).EnsureHandle();
        var initial = GetWindowRgnBox(handle, out var original);
        Require(initial != 1, "original window region is not empty");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using (new TrayTransition.OwnerMask(handle))
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                Require(!main.IsVisible && GetWindowRgnBox(handle, out _) == 1,
                    "owner can be masked without an earlier minimize");
            }
            Require(!main.IsVisible && GetWindowRgnBox(handle, out var restored) == initial && restored == original,
                "owner mask restores original region before another close");
        }
        var events = new List<string>();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Close() => main.CloseAfterMotionAsync(true, async token =>
        {
            events.Add("start");
            await end.Task.WaitAsync(token);
            events.Add("finish");
        }, () => events.Add("hide"), () => events.Add("release"));
        var first = Close();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Require(!await Close() && events.SequenceEqual(["start"]), "double close waits for the first playback");
        main.CancelWindowClose();
        Require(!await first && events.SequenceEqual(["start", "release"]), "reopen cancels a pending hide and releases the surface");
        events.Clear();
        var next = Close();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Require(events.SequenceEqual(["start"]), "second close plays again without a minimize cycle");
        end.SetResult();
        Require(await next && events.SequenceEqual(["start", "finish", "hide", "release"]),
            "hide occurs once after the final frame, before releasing the mask");

        var timing = new TrayTimeline();
        double fraction = 0;
        Require(!timing.Advance(TimeSpan.Zero, out _) &&
            timing.Advance(TimeSpan.FromMilliseconds(420), out fraction) && fraction is > 0 and < .07 &&
            !timing.Advance(TimeSpan.FromMilliseconds(420), out _), "a stalled first frame and duplicate ticks do not skip the animation");
        for (var n = 1; n <= 35; n++)
            timing.Advance(TimeSpan.FromMilliseconds(420 + n * 16), out fraction);
        Require(fraction == 1, "close timeline completes after advancing frames");
    }

    private static void CheckPagesAndMotion(MainWindow main, FrameworkElement root, bool preview)
    {
        ScreenshotGenerator.SeedDemonstrationRows(main);
        ScreenshotGenerator.SeedChatDemonstration(main);
        var active = main.Downloads[0].Job;
        Require(MainWindow.DownloadProgressText([active]) == "40%" &&
                MainWindow.DownloadProgressText([active, active with { TotalBytes = 6000 }]) == "20%" &&
                MainWindow.DownloadProgressText([active, null]) == "…", "badge uses total bytes and handles unknown sizes");

        var layout = new Size(1010, 630);
        foreach (var (page, controls) in new (int, FrameworkElement[])[]
        {
            (0, [main.PeerNoteButton, main.RefreshPeersButton, main.RemoteFavoriteButton, main.RemoteDownloadButton]),
            (1, [main.PublishButton, main.GroupPermissionButton, main.PublishToServerButton]),
            (2, [main.ChatMuteButton, main.ChatClearButton, main.ChatInput, main.ChatSendButton]),
            (3, [main.FavoriteCheckButton, main.FavoriteDownloadButton, main.RemoveFavoriteButton]),
            (5, [main.FeedbackTargetBox]), (6, [main.SaveSettingsButton]), (7, [main.ServerUploadButton, main.ServerAddButton]),
            (4, [main.RemoveDownloadButton, main.ResumeDownloadButton, main.OpenDownloadFolderButton])
        })
        {
            main.NavList.SelectedValue = page.ToString();
            root.Measure(layout);
            root.Arrange(new Rect(layout));
            root.UpdateLayout();
            foreach (var control in controls)
            {
                var area = control.TransformToAncestor(root).TransformBounds(new Rect(control.RenderSize));
                Require(area.Width > 1 && area.Height > 1 && area.Left >= 224 && area.Right <= layout.Width &&
                    area.Top >= 80 && area.Bottom <= layout.Height - 40, $"page {page} fits {control.Name} at minimum size {area}");
            }
            if (preview) SavePreview(root, layout, Path.Combine("dist", "help-checks", $"page-{page}.png"));
        }

        var list = main.DownloadsGrid;
        var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var second = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
        Require(first.ActualHeight >= second.ActualHeight + 15, "active task reserves a separate row for progress");
        var tabs = main.Tabs;
        var down = MainWindow.CreatePageTransition(tabs, true);
        down.Begin(tabs, true);
        down.SeekAlignedToLastTick(tabs, TimeSpan.Zero, TimeSeekOrigin.BeginTime);
        Require(tabs.Opacity >= .75 && tabs.RenderTransform.Value.M11 == 1 && tabs.RenderTransform.Value.M22 == 1,
            "first frame remains readable at native scale");
        down.SeekAlignedToLastTick(tabs, TimeSpan.FromMilliseconds(40), TimeSeekOrigin.BeginTime);
        Require(tabs.RenderTransform.Value.OffsetY is > 12 and < 30 && tabs.Opacity is > .8 and < 1,
            "forward transition travels visibly before settling");
        var up = MainWindow.CreatePageTransition(tabs, false);
        up.Begin(tabs, true);
        up.SeekAlignedToLastTick(tabs, TimeSpan.FromMilliseconds(40), TimeSeekOrigin.BeginTime);
        Require(tabs.RenderTransform.Value.OffsetY is < -12 and > -30, "reversing midway replaces the previous transition");
        up.SeekAlignedToLastTick(tabs, TimeSpan.FromMilliseconds(190), TimeSeekOrigin.BeginTime);
        Require(tabs.RenderTransform.Value.IsIdentity && tabs.Opacity == 1, "pages settle fully opaque at their own position");
        up.Remove(tabs);
        down.Remove(tabs);
        main.DownloadBadgeText.Text = MainWindow.DownloadProgressText([active]);
        main.DownloadBadge.Visibility = Visibility.Visible;
        root.UpdateLayout();
        var target = main.DownloadAnchor.TranslatePoint(new Point(9, main.DownloadAnchor.ActualHeight / 2), main.MotionLayer);
        var bubble = MainWindow.CreateDownloadBubble(new Point(914, 526), target, out var flight);
        main.MotionLayer.Children.Add(bubble);
        root.UpdateLayout();
        flight.Begin(bubble, true);
        flight.SeekAlignedToLastTick(bubble, TimeSpan.FromMilliseconds(310), TimeSeekOrigin.BeginTime);
        root.UpdateLayout();
        var middlePoint = bubble.TranslatePoint(new Point(22, 22), main.MotionLayer);
        Require(middlePoint.X > target.X && middlePoint.X < 914 && bubble.Opacity == 1, "bubble travels across content");
        if (preview) SavePreview(root, layout, Path.Combine("dist", "help-checks", "download-flight.png"));
        flight.SeekAlignedToLastTick(bubble, TimeSpan.FromMilliseconds(620), TimeSeekOrigin.BeginTime);
        root.UpdateLayout();
        Require((bubble.TranslatePoint(new Point(22, 22), main.MotionLayer) - target).Length < 1 &&
            bubble.Opacity == 0 && !main.MotionLayer.IsHitTestVisible, "flight reaches sidebar without intercepting input");
        if (preview) SaveMotionPreview(main, root, layout, flight, bubble);
        flight.Remove(bubble);
        main.MotionLayer.Children.Clear();
        var frame = TrayTransition.Snapshot(root);
        var scene = new TrayScene(layout, new Rect(layout), new Point(950, 605), frame);
        scene.Measure(layout);
        scene.Arrange(new Rect(layout));
        scene.UpdateLayout();
        int CountPixels(double t)
        {
            scene.Seek(t);
            scene.UpdateLayout();
            var result = new RenderTargetBitmap(1010, 630, 96, 96, PixelFormats.Pbgra32);
            result.Render(scene);
            var pixels = new int[1010 * 630];
            result.CopyPixels(pixels, 1010 * 4, 0);
            return pixels.Count(pixel => (pixel & 0xff000000) != 0);
        }
        var start = CountPixels(0);
        var middle = CountPixels(.5);
        if (preview) SavePreview(scene, layout, Path.Combine("dist", "help-checks", "tray-midpoint.png"));
        Require(start > 600000 && middle > 10000 && middle < start && CountPixels(1) == 0,
            $"tray animation contracts and clears the frame ({start} to {middle})");
        Require(!main.IsVisible, "motion checks never show a desktop window");
    }

    private static void SaveMotionPreview(MainWindow main, FrameworkElement root, Size size, Storyboard flight, Border bubble)
    {
        var encoder = new GifBitmapEncoder();
        var delays = new List<byte>();
        void Capture(FrameworkElement element, int delay)
        {
            element.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen())
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(228, 235, 247)), null, new Rect(size));
            bitmap.Render(background);
            bitmap.Render(element);
            delays.Add((byte)delay);
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
        }
        main.DownloadBadge.Visibility = Visibility.Collapsed;
        foreach (var page in new[] { 2, 3, 4 })
        {
            main.NavList.SelectedValue = page.ToString();
            root.UpdateLayout();
            var tabs = main.Tabs;
            var transition = MainWindow.CreatePageTransition(tabs, true);
            transition.Begin(tabs, true);
            for (var i = 1; i <= 13; i++)
            {
                transition.SeekAlignedToLastTick(tabs, TimeSpan.FromMilliseconds(i * 30), TimeSeekOrigin.BeginTime);
                Capture(root, i == 13 ? 55 : 3);
            }
            transition.Remove(tabs);
        }
        main.DownloadBadge.Visibility = Visibility.Visible;
        for (int i = 0; i <= 16; i++)
        {
            flight.SeekAlignedToLastTick(bubble, TimeSpan.FromMilliseconds(620 * i / 16d), TimeSeekOrigin.BeginTime);
            Capture(root, i is 0 or 16 ? 55 : 4);
        }
        var scene = new TrayScene(size, new Rect(size), new Point(950, 605), TrayTransition.Snapshot(root));
        scene.Measure(size);
        scene.Arrange(new Rect(size));
        for (int i = 1; i <= 26; i++)
        {
            scene.Seek(i / 26d);
            Capture(scene, i == 26 ? 30 : 2);
        }
        // WPF writes a zero-delay graphics control extension for every frame,
        // ignoring frame metadata. Apply timings to this encoder's output.
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var data = stream.ToArray();
        ReadOnlySpan<byte> frameHeader = [0x21, 0xf9, 4, 1, 0, 0];
        var remaining = data.AsSpan(13);
        foreach (var delay in delays)
        {
            var index = remaining.IndexOf(frameHeader);
            if (index < 0 || remaining[index + 8] != 0x2c) throw new InvalidDataException("Expected a GIF frame marker");
            remaining[index + 4] = delay;
            remaining = remaining[(index + frameHeader.Length)..];
        }
        using var output = File.Create(Path.Combine("dist", "help-checks", "motion.gif"));
        output.Write(data, 0, 13);
        if ((data[10] & 0x80) == 0)
        {
            output.Write([0x21, 0xff, 11]);
            output.Write("NETSCAPE2.0"u8);
            output.Write([3, 1, 0, 0, 0]);
        }
        output.Write(data.AsSpan(13));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        checks++;
    }

    private static void SavePreview(FrameworkElement root, Size size, string path)
    {
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(size));
        bitmap.Render(background);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        encoder.Save(file);
        Console.WriteLine($"Offscreen preview: {Path.GetFullPath(path)}");
    }
}
