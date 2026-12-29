using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.App;
using ResourceManager.Core;

internal static class ScreenshotGenerator
{
    private const int Width = 1260;
    private const int Height = 820;
    private static readonly string Output = Path.GetFullPath(Path.Combine("ResourceManager.App", "Assets", "Help"));

    private sealed record Shot(string Chapter, string Step, int Page, string Target, string Label,
        string? Scroll = null, double? FocusHeight = null);

    private static readonly Shot[] Shots =
    [
        new("01", "01", 0, "RefreshPeersButton", "刷新设备"),
        new("01", "02", 0, "PeersGrid", "选择设备", FocusHeight: 75),
        new("01", "03", 0, "RemoteGrid", "浏览资源", FocusHeight: 88),
        new("02", "01", 1, "PublishButton", "发布文件或文件夹"),
        new("02", "02", 1, "LocalGrid", "管理资源树", FocusHeight: 112),
        new("02", "03", 1, "GroupPermissionButton", "设置分组权限"),
        new("03", "01", 2, "ChatConversationList", "选择会话", FocusHeight: 78),
        new("03", "02", 2, "ChatInput", "发送文字 · Ctrl+V 粘贴图片"),
        new("03", "03", 2, "ChatResourceButton", "其他文件或文件夹：发送资源"),
        new("04", "01", 0, "RemoteFavoriteButton", "加入收藏"),
        new("04", "02", 3, "FavoriteCheckButton", "检查状态"),
        new("04", "03", 3, "FavoriteDownloadButton", "下载收藏"),
        new("05", "01", 0, "RemoteDownloadButton", "开始下载"),
        new("05", "02", 4, "ResumeDownloadButton", "继续任务"),
        new("05", "03", 4, "OpenDownloadFolderButton", "打开保存位置"),
        new("06", "01", 5, "FeedbackTargetBox", "选择反馈目标", "FeedbackScrollViewer"),
        new("06", "02", 5, "FeedbackBodyBox", "填写反馈正文", "FeedbackScrollViewer"),
        new("06", "03", 5, "FeedbackHistoryList", "查看提交历史", "FeedbackScrollViewer", 96),
        new("07", "01", 6, "NicknameBox", "修改个人资料", "SettingsScrollViewer"),
        new("07", "02", 6, "StoragePathText", "查看存储位置", "SettingsScrollViewer"),
        new("07", "03", 6, "CheckUpdateButton", "检查更新", "SettingsScrollViewer"),
        new("08", "01", 7, "ServerAddButton", "添加服务器"),
        new("08", "02", 7, "ServerInspector", "检查连接状态"),
        new("08", "03", 7, "ServerUploadButton", "上传资源"),
        new("09", "01", 0, "StatusText", "客户端保持运行"),
        new("10", "01", 11, "Search", "搜索网站和发布者"),
        new("10", "02", 11, "AddressFields", "核对网址"),
        new("10", "03", 11, "PackageFields", "选择网站包"),
        new("11", "01", 10, "Clock", "分别选择时、分、秒"),
        new("11", "02", 10, "HasDeadline", "不勾选时没有截止时间"),
        new("11", "03", 10, "Transparency", "为这条备忘设置透明度"),
        new("12", "01", 9, "LibraryNew", "新建 Git 项目"),
        new("12", "02", 9, "CommitPush", "提交并推送所选改动"),
        new("12", "03", 9, "Pull", "拉取服务器更新"),
        new("13", "01", 4, "SoftwareEntry", "查看软件更新"),
        new("13", "02", 4, "Download", "查看已下载大小和进度"),
        new("13", "03", 4, "Policy", "按安装目录设置更新方式")
    ];

    internal static void Generate(MainWindow window, FrameworkElement root, string[] chapters)
    {
        Directory.CreateDirectory(Output);
        ((TextBlock)window.FindName("IdentityText")).Text = "示例用户";
        ((TextBlock)window.FindName("AddressText")).Text = "192.0.2.10 : 37642";
        ((TextBlock)window.FindName("StoragePathText")).Text = @"D:\ResourceManager";
        ((TextBlock)window.FindName("FeedbackEnvironmentText")).Text = "提交时自动附送：示例用户 · ResourceManager 1.3.1 · Windows";
        ((TextBlock)window.FindName("StatusText")).Text = "演示资料已就绪，客户端正在运行";
        SeedDemonstrationRows(window);
        SeedChatDemonstration(window);
        var tabs = (TabControl)window.FindName("Tabs");
        var selectedShots = chapters.Length == 0 ? Shots : Shots.Where(shot => chapters.Contains(shot.Chapter)).ToArray();
        foreach (var shot in selectedShots)
        {
            tabs.SelectedIndex = shot.Page;
            var page = PrepareToolPage(window, shot);
            Layout(root);
            foreach (var scrollName in new[] { "FeedbackScrollViewer", "SettingsScrollViewer" })
                ((ScrollViewer)window.FindName(scrollName)).ScrollToTop();
            Layout(root);
            var target = (FrameworkElement?)page.FindName(shot.Target)
                ?? throw new InvalidOperationException($"Missing screenshot target {shot.Target}");
            if (shot.Scroll is not null)
            {
                var viewer = (ScrollViewer)window.FindName(shot.Scroll);
                var y = target.TranslatePoint(new Point(0, 0), viewer).Y;
                viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset + y - 45));
                Layout(root);
            }
            if (shot.Target == "Transparency") target = (FrameworkElement)VisualTreeHelper.GetParent(target);
            var bounds = target.TransformToAncestor(root).TransformBounds(new Rect(target.RenderSize));
            if (shot.FocusHeight is { } height) bounds.Height = Math.Min(bounds.Height, height);
            if (bounds.Width < 4 || bounds.Height < 4 || bounds.Bottom < 90 || bounds.Top > Height - 8)
                throw new InvalidOperationException($"Screenshot target outside visible page: {shot.Target} {bounds}");
            var screenshot = Capture(root);
            var atLeft = shot.Target is "Policy" or "AddressFields" or "PackageFields" or "Transparency";
            Save(Annotate(screenshot, bounds, shot.Label, atLeft, shot.Target is "LibraryNew" or "Pull" or "Download"), $"{shot.Chapter}-{shot.Step}.png");
            Console.WriteLine($"{shot.Chapter}-{shot.Step}: {shot.Target} {bounds}");
        }

        if (chapters.Length == 0)
        {
            Save(TerminalScreenshot("注册 MCP 服务", 2), "09-02.png");
            Save(TerminalScreenshot("核对注册结果", 5), "09-03.png");
        }
        Console.WriteLine($"Generated {selectedShots.Length + (chapters.Length == 0 ? 2 : 0)} annotated help screenshots in {Output}");
    }

    private static FrameworkElement PrepareToolPage(MainWindow window, Shot shot)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (shot.Chapter == "13")
        {
            if (shot.Step == "01") return window;
            if (shot.Step == "02")
            {
                var data = new NodeStore(Path.Combine(NodeDefaults.DataDirectory, "help"));
                void Add(string label, string name, string state, string current, string latest, string policy)
                {
                    var path = Path.Combine(@"D:\团队应用", label, name + ".exe");
                    data.SaveSoftwareUpdate(new SoftwareUpdate(SoftwareUpdate.IdFor(name, path), name, path, label, "demo",
                        name, label, current, policy, "")
                    {
                        State = state, LatestVersion = latest, TotalBytes = 109254947, DownloadedBytes = 68485120,
                        LastCheckedUtc = new DateTimeOffset(2026, 12, 29, 9, 30, 0, TimeSpan.FromHours(8)),
                        ReleaseNotes = "可在更新中心查看下载进度和安装结果。支持在软件关闭后完成更新。"
                    });
                }
                Add("标书填报客户端", "BidDesk", "downloading", "0.14.0.0", "0.15.0.0", "automatic");
                Add("检测工具", "Inspector", "available", "1.2.0.0", "1.2.1.0", "notify");
                Add("实训软件", "Trainer", "current", "2.0.0.0", "2.0.0.0", "download");
                var center = new SoftwareCenter(data, (_, _) => throw new InvalidOperationException(),
                    (_, _) => throw new InvalidOperationException());
                window.SoftwarePage.Initialize(center);
                Click(window.SoftwareEntry);
                window.SoftwarePage.Applications.SelectedIndex = center.All.ToList().FindIndex(r => r.AppId == "BidDesk");
            }
            return window.SoftwarePage;
        }
        if (shot.Chapter == "12") return PrepareProjectPage(window, shot);
        if (shot.Chapter == "10")
        {
            var view = window.Sites;
            // Populate only the isolated view. These documentation addresses are never contacted.
            if (shot.Step == "01")
            {
                view.SetActive(false);
                view.Server.SelectedItem = window.Servers.Single();
                view.Refresh.IsEnabled = view.Publish.IsEnabled = true;
                view.Empty.Visibility = Visibility.Collapsed;
                WebsitesView.Card Card(string title, string body, string? url, int port, bool backend, bool mine)
                {
                    var site = new Website(Guid.NewGuid().ToString("N"), title, body, mine ? "guide-self" : "guide-peer",
                        mine ? "示例用户" : "示例同事", 1, DateTimeOffset.UtcNow, url, port, backend);
                    var card = new WebsitesView.Card(site, site.Link("http://192.0.2.30"), mine);
                    card.ShowStatus("在线");
                    return card;
                }
                view.Cards.ItemsSource = new[] {
                    Card("装配进度看板", "查看工位进度、当班异常和待检数量。", null, 37800, true, true),
                    Card("机器人资料中心", "查找规格书、安装尺寸和调试手册。", "https://manuals.example.org/", 0, false, false),
                    Card("视觉实验室", "相机标定与缺陷检测实验的操作说明。", null, 37801, false, true)
                };
            }
            else if (shot.Step == "02")
            {
                Click(view.Publish);
                view.SiteName.Text = "产线日报";
                view.Description.Text = "各工位的产量和合格率。";
                view.Address.Text = "http://192.0.2.10:8080/report/";
            }
            else
            {
                view.Mode.SelectedIndex = 1;
                view.Package.Text = @"D:\网站\产线日报.zip";
            }
            return view;
        }
        if (shot.Chapter != "11") return window;
        var tools = window.Tools;
        if (shot.Step == "01")
        {
            tools.Start(new NodeStore(), _ => { }, _ => { }, TimeProvider.System, false);
            tools.TitleText.Text = "交接班";
            tools.Body.Text = "汇总当班设备运行情况。";
            tools.At.Text = "08:05:00";
            Click(tools.PickTime);
        }
        else if (shot.Step == "02")
        {
            Click(tools.CancelClock);
            Click(tools.Memos);
            tools.Body.Text = "试运行前核对工具和工件清单。";
            tools.HasDeadline.IsChecked = false;
        }
        else
        {
            tools.Pinned.IsChecked = true;
            tools.Transparency.Value = 45;
        }
        return tools;
    }

    private static FrameworkElement PrepareProjectPage(MainWindow window, Shot shot)
    {
        // Documentation data only. The sample binding has no session. Never fetch or modify a real project here.
        var v = window.Projects;
        if (shot.Step == "01")
        {
            var row = window.Servers.Single();
            row.SupportsLibraryFolders = row.SupportsLibrarySkills = row.SupportsGitProjects = true;
            row.ServerVersion = "0.13.3";
            row.SupportsProjectOrganization = true;
            window.LibraryServer.SelectedItem = row;
            var folder = new LibraryFolder("cell", "", "工站配套资源", "example");
            window.ApplyLibraryCatalog(row, new LibraryIndex(new([], [folder], [], true)), null, null, true);
            window.LibraryTree.Items.OfType<TreeViewItem>().Single(n => n.Tag is MainWindow.GitProjectsKey).IsSelected = true;
            window.ProjectDirectoriesChanged(["机器人", "机器人/装配", "视觉", "视觉/检测", ""], null);
            window.LibraryNew.IsEnabled = window.LibraryJoinGit.IsEnabled = true;
            window.LibraryFeedback.Clear();
            v.Notice.Visibility = v.Empty.Visibility = Visibility.Collapsed;
            ProjectsView.Card Card(string name, string role, string location, string summary) =>
                new(new GitProject("guide", name, "", "main", "cell", "example", [], 1, false,
                    DateTimeOffset.UnixEpoch), role, "main   ·   " + location, summary);
            v.Catalog.ItemsSource = new[]
            {
                Card("AssemblyStation", "所有者", "1 个本地目录   ·   工站配套资源", "2026-12-28 15:30   示例用户   更新夹具定位与装配工序") with
                    { DisplayName = "装配实训工作站", Location = "仓库名  AssemblyStation   ·   机器人 / 装配" },
                Card("视觉检测工具", "开发成员", "1 个本地目录", "2026-12-27 10:12   示例同事   支持导出检测结果") with { Location = "视觉 / 检测" },
                Card("设备调试手册", "只读成员", "未关联本机", "2026-12-26 14:00   示例同事   补充相机标定步骤")
            };
            v.Count.Text = "全部项目  ·  3";
            return window;
        }
        v.Overview.Visibility = v.NoPath.Visibility = v.Clean.Visibility = v.NoHistory.Visibility = Visibility.Collapsed;
        v.Detail.Visibility = v.Paths.Visibility = v.Unlink.Visibility = v.SyncBar.Visibility = Visibility.Visible;
        v.Title.Text = "装配实训工作站";
        v.Related.Content = "资源 · 工站配套资源";
        v.Description.Text = "仓库名  AssemblyStation   ·   机器人 / 装配   ·   工位装配、调试与实训项目";
        v.Paths.ItemsSource = new[] { new { Name = "装配工程", Full = @"D:\团队项目\装配工程" } };
        v.Paths.SelectedIndex = 0;
        v.Page.ItemsSource = new[] { "本地修改", "本机历史", "服务器历史" };
        var changes = shot.Step == "02";
        v.Page.SelectedIndex = changes ? 0 : 2;
        v.Changes.Visibility = changes ? Visibility.Visible : Visibility.Collapsed;
        v.History.Visibility = changes ? Visibility.Collapsed : Visibility.Visible;
        v.Branch.Text = changes ? "main   ·   4 项改动 · 提交一致" : "main   ·   落后 1 次提交";
        if (changes)
        {
            v.Files.ItemsSource = new[]
            {
                new ProjectsView.FileChoice(new("Assets/Models/定位夹具.fbx", "??")) { Selected = true },
                new ProjectsView.FileChoice(new("Assets/Models/定位夹具.fbx.meta", "??")) { Selected = true },
                new ProjectsView.FileChoice(new("Assets/Scenes/装配工站.unity", " M")) { Selected = true },
                new ProjectsView.FileChoice(new("Docs/培训记录.md", " M"))
            };
            v.CommitText.Text = "更新定位夹具模型和工站场景";
            v.Clean.Visibility = Visibility.Collapsed;
            v.ListTitle.Text = "已选 3 / 4";
            v.Commit.IsEnabled = v.CommitPush.IsEnabled = v.AllFiles.IsEnabled = true;
        }
        else
        {
            v.CommitText.Clear();
            v.ListTitle.Text = "main   ·   3 条提交";
            v.History.ItemsSource = new[]
            {
                new { Id = "31aa5108", ShortId = "31aa5108", Message = "补充工具清单与工序说明", Attribution = "示例同事   ·   2026-12-29 09:32" },
                new { Id = "2c14759a", ShortId = "2c14759a", Message = "更新定位夹具模型和工站场景", Attribution = "示例用户   ·   2026-12-29 09:10" },
                new { Id = "49a82136", ShortId = "49a82136", Message = "更新夹具定位与装配工序", Attribution = "示例用户   ·   2026-12-28 15:30" }
            };
        }
        v.Fetch.IsEnabled = !changes;
        v.Push.IsEnabled = false;
        v.Pull.IsEnabled = !changes;
        v.Organize.IsEnabled = v.Page.IsEnabled = v.Paths.IsEnabled = v.Members.IsEnabled = v.Related.IsEnabled = v.Back.IsEnabled =
            v.Attach.IsEnabled = v.Clone.IsEnabled = v.Unlink.IsEnabled = !changes;
        window.LibraryTree.IsEnabled = window.LibraryServer.IsEnabled = window.LibraryQuery.IsEnabled = !changes;
        window.LibraryNew.IsEnabled = window.LibraryJoinGit.IsEnabled = window.LibraryReload.IsEnabled = !changes;
        return v;
    }

    internal static void SeedChatDemonstration(MainWindow window)
    {
        // Only the generator's isolated store is used; no peer services or sending pump run.
        var store = new NodeStore();
        var peer = new PeerInfo("guide-peer", "192.0.2.20", 37642, "示例同事电脑", null, null);
        store.UpsertPeer(peer);
        store.SavePeerCapabilities(peer.DeviceId, [NodeDefaults.ChatCapability, NodeDefaults.PrivateResourceCapability]);
        var now = new DateTimeOffset(2026, 10, 21, 2, 30, 0, TimeSpan.Zero);
        store.AcceptChatMessage(new ChatMessageRequest(NodeDefaults.ChatCapability, "guide-chat-received", peer.DeviceId,
            store.GetSettings().Profile.DeviceId, now, "Text", "文字消息可以选择复制，也可以右键复制整段。"),
            peer.Nickname, null, now);
        store.QueueChatMessage(peer.DeviceId, "Text", "图片可直接拖入聊天区，或在输入框 Ctrl+V 粘贴。", null, null, now.AddMinutes(1));
        ((ListBox)window.FindName("ChatConversationList")).SelectedItem = window.ChatConversations[0];
        ((TextBlock)window.FindName("ChatPeerHint")).Text = "在线 · 离线时消息在本机排队";
        ((TextBox)window.FindName("ChatInput")).Text = "在这里输入文字，或 Ctrl+V 粘贴图片";
    }

    internal static void SeedDemonstrationRows(MainWindow window)
    {
        var now = new DateTimeOffset(2026, 9, 29, 4, 0, 0, TimeSpan.Zero);
        var peer = new PeerInfo("guide-peer", "192.0.2.20", 37642, "示例同事电脑", null, now);
        window.Peers.Add(new PeerRow(peer, "在线", null, "直连", ""));
        ((ListBox)window.FindName("PeersGrid")).SelectedItem = window.Peers[0];
        var remote = new RemoteResource("guide-resource", "项目资料", ResourceKind.Folder, PublishMode.Reference,
            2048, now, true, "演示资源");
        window.RemoteResources.Add(new ResourceRow(remote, remote.Name, "文件夹", "引用", "2 KB", "可下载", remote.Note));
        window.RemoteResourceTree.Add(new ResourceTreeNode
        {
            Key = remote.Id, Name = remote.Name, GroupId = NodeStore.DefaultResourceGroupId, IsFolder = true,
            RemoteRow = window.RemoteResources[0]
        });
        ((TextBlock)window.FindName("PeerHeading")).Text = "示例同事电脑的资源 · 在线";

        if (window.LocalResourceTree.FirstOrDefault() is { } group)
        {
            group.Children.Add(new ResourceTreeNode
            {
                Key = "guide-local", Name = "演示文档.pdf", GroupId = group.Key,
                Path = @"D:\ResourceManager\演示文档.pdf"
            });
            group.IsExpanded = true;
            group.IsSelected = true;
        }
        window.ChatConversations.Add(new ChatConversationRow("guide-peer", "示例同事电脑", "在线", 0));
        window.Favorites.Add(new FavoriteRow(new Favorite(peer.DeviceId, remote.Id, remote.Name, ResourceKind.Folder),
            remote.Name, peer.Nickname, "文件夹", "在线", "演示资源"));
        var job = new DownloadJob("guide-download", peer.DeviceId, remote.Id, remote.Name, ResourceKind.Folder,
            @"D:\Downloads\项目资料", "已完成", 2048, 2048, null);
        var current = job with { Id = "guide-active", ResourceName = "设计说明.pdf", Status = "下载中",
            TargetPath = @"D:\Downloads\设计说明.pdf", DownloadedBytes = 800, TotalBytes = 2000 };
        window.Downloads.Add(new DownloadRow(current, current.ResourceName, peer.Nickname, current.Status,
            "800 B / 2 KB", current.TargetPath, "", ""));
        window.Downloads.Add(new DownloadRow(job, remote.Name, peer.Nickname, "已完成", "2 KB / 2 KB",
            job.TargetPath, "", ""));
        window.FeedbackHistory.Add(new FeedbackHistoryRow(new FeedbackHistoryItem("guide-feedback", FeedbackTargetKind.LanServer,
            "演示反馈服务", FeedbackCategory.Suggestion, "改进资源搜索", "演示反馈内容", "", "demo-1", null,
            "Completed", now, now, null)));

        var binding = new ServerBinding("guide-server", "示例服务器", "https://example.com", "guide-server",
            "", "在线", null, null);
        var server = new MainWindow.ServerTabRow(binding, "guide-self");
        server.Update("在线", null);
        server.ServerVersion = "0.6.1";
        server.SupportsLibrary = server.SupportsNotices = true;
        server.SupportsResources = true;
        server.SupportsStorage = true;
        var member = new MainWindow.ServerMemberRow("guide-peer", peer.Nickname, "0.7.2", "在线", now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), null, 1);
        server.Members.Add(member);
        server.SelectedMember = member;
        server.ResourceTree.Add(new ResourceTreeNode
        {
            Key = "guide-stored", Name = "项目资料", GroupId = NodeStore.DefaultResourceGroupId,
            IsFolder = true
        });
        window.Servers.Add(server);
        window.ServerDirectory.Add(MainWindow.ServerTabRow.Candidate(new WorkspaceCapabilities(WorkspaceProtocol.Protocol,
            "training-server", "培训服务器", "0.6.1", "example", ["library-v1"]), "http://192.0.2.20:37644"));
        ((ListBox)window.FindName("ServerList")).SelectedItem = server;
    }

    private static void Layout(FrameworkElement root)
    {
        root.Measure(new Size(Width, Height));
        root.Arrange(new Rect(0, 0, Width, Height));
        root.UpdateLayout();
    }

    private static RenderTargetBitmap Capture(FrameworkElement root)
    {
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, Width, Height));
        bitmap.Render(background);
        bitmap.Render(root);
        return bitmap;
    }

    private static RenderTargetBitmap Annotate(BitmapSource screenshot, Rect bounds, string label, bool atLeft, bool below = false)
    {
        var highlight = new Rect(Math.Max(8, bounds.Left - 8), Math.Max(8, bounds.Top - 8),
            Math.Min(Width - Math.Max(8, bounds.Left - 8) - 8, bounds.Width + 16),
            Math.Min(Height - Math.Max(8, bounds.Top - 8) - 8, bounds.Height + 16));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(screenshot, new Rect(0, 0, Width, Height));
            dc.DrawRoundedRectangle(null, new Pen(Brushes.White, 9), highlight, 8, 8);
            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(230, 55, 57)), 5), highlight, 8, 8);
            var text = Text(label, 18, Brushes.White, bold: true);
            var top = !below && highlight.Top >= 46 ? highlight.Top - 39 : Math.Min(Height - 40, highlight.Bottom + 9);
            var left = Math.Clamp(highlight.Left, 10, Width - text.Width - 28);
            if (below && highlight.Width > text.Width + 40) left = highlight.Left + (highlight.Width - text.Width - 23) / 2;
            if (atLeft) { left = highlight.Left - text.Width - 36; top = highlight.Top + (highlight.Height - 31) / 2; }
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(230, 55, 57)), null,
                new Rect(left, top, text.Width + 23, 31), 6, 6);
            dc.DrawText(text, new Point(left + 11, top + 3));
        }
        var output = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        output.Render(visual);
        return output;
    }

    private static RenderTargetBitmap TerminalScreenshot(string label, int focusLine)
    {
        var lines = new[]
        {
            "Windows PowerShell · ResourceManager MCP",
            "",
            "PS> codex mcp add resource-manager -- \"C:\\Path\\To\\ResourceManager.exe\" --mcp",
            "Added global MCP server 'resource-manager'.",
            "",
            "PS> codex mcp get resource-manager",
            "resource-manager  |  enabled: true  |  transport: stdio",
            "command: C:\\Path\\To\\ResourceManager.exe",
            "args: --mcp"
        };
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, Width, Height));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(21, 30, 47)), null,
                new Rect(58, 85, 1144, 650), 14, 14);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(35, 47, 68)), null,
                new Rect(58, 85, 1144, 55), 14, 14);
            dc.DrawText(Text("MCP 命令示意 · 请替换为你的 EXE 实际路径", 18, Brushes.White, bold: true), new Point(85, 99));
            for (var i = 0; i < lines.Length; i++)
            {
                var y = 165 + i * 57;
                if (i == focusLine)
                {
                    var rect = new Rect(76, y - 8, 1108, 48);
                    dc.DrawRoundedRectangle(null, new Pen(Brushes.White, 8), rect, 6, 6);
                    dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(230, 55, 57)), 5), rect, 6, 6);
                }
                dc.DrawText(Text(lines[i], 18, i is 3 or 6 or 7 or 8 ? new SolidColorBrush(Color.FromRgb(142, 230, 177)) : Brushes.White),
                    new Point(91, y));
            }
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(230, 55, 57)), null,
                new Rect(83, 687, 180, 33), 6, 6);
            dc.DrawText(Text(label, 16, Brushes.White, bold: true), new Point(94, 691));
        }
        var output = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        output.Render(visual);
        return output;
    }

    private static FormattedText Text(string content, double size, Brush color, bool bold = false) =>
        new(content, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal,
                FontStretches.Normal), size, color, 1);

    private static void Save(BitmapSource image, string name)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(Output, name));
        encoder.Save(stream);
    }
}
