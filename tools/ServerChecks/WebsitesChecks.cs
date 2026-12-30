using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;
using SiteCard = ResourceManager.App.WebsitesView.Card;

internal static partial class Program
{
    private static async Task CheckWebsites(MainWindow window, MainWindow.ServerTabRow row, WorkspaceClient other,
        WorkspaceSession session, string root)
    {
        var view = window.Sites;
        var page = (FrameworkElement)window.Content;
        var second = window.Servers.Single(r => r != row);
        string? opened = null, copied = null;
        view.Launch = uri => opened = uri.AbsoluteUri;
        view.Copy = text => copied = text;
        var reachable = false;
        // Link checks must stay off the real network. Hosted cards exercise the actual HTTP probe.
        view.Probe = (site, server, token) => site.Address != null
            ? Task.FromResult(reachable ? "在线" : "无法连接") : site.ProbeAsync(server, token);
        void Click(Button button)
        {
            Require(button.IsEnabled && button.Visibility == Visibility.Visible, (button.Name.Length > 0 ? button.Name : button.Content) + " available");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            page.UpdateLayout();
        }
        SiteCard[] Cards() => view.Cards.Items.Cast<SiteCard>().ToArray();
        static IEnumerable<Button> Actions(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Button button) yield return button;
                else foreach (var nested in Actions(child)) yield return nested;
            }
        }
        Button Action(SiteCard card, string action)
        {
            page.UpdateLayout();
            return Actions(view.Cards).Single(b => b.DataContext == card && b.Content as string == action);
        }
        async Task Ready(int count)
        {
            await Until(() => !view.HasDraft && Cards().Length == count && Cards().All(c => c.Status != "检测中"));
            await Dispatcher.Yield(DispatcherPriority.Background);
            page.UpdateLayout();
        }
        void InputStates(Control field)
        {
            field.ApplyTemplate();
            var border = (Border)field.Template.FindName("InputBorder", field);
            var original = border.BorderBrush;
            Require(border.Background is GradientBrush, field.Name + " inset");
            if (field is ComboBox)
            {
                SetVisualState(field, UIElement.IsMouseOverProperty, true);
                Require(border.BorderBrush != original, field.Name + " hover");
                SetVisualState(field, UIElement.IsMouseOverProperty, false);
            }
            var focus = field is ComboBox ? UIElement.IsKeyboardFocusWithinProperty : UIElement.IsKeyboardFocusedProperty;
            SetVisualState(field, focus, true);
            Require(border.BorderBrush != original, field.Name + " focus");
            SetVisualState(field, focus, false);
            field.IsEnabled = false;
            Require(border.Opacity < 1, field.Name + " disabled");
            field.IsEnabled = true;
            Require(border.BorderBrush == original && border.Opacity == 1, field.Name + " restored");
        }

        window.NavList.SelectedValue = "11";
        view.Server.SelectedItem = row;
        DrawTool(page, "websites-empty", 1010, 670, "");
        await Until(() => view.Publish.IsEnabled && view.Empty.Text == "尚未发布网站");
        Require(window.Tabs.SelectedItem == window.WebsitesTab && window.NavList.SelectedIndex == 3 &&
            window.PageTitleText.Text == "网站" && row.SupportsWebsites && row.Features.Contains("网站"), "website navigation and feature negotiation");
        Require(window.NavList.Items.Cast<ListBoxItem>().Sum(item => item.ActualHeight + item.Margin.Bottom) <= window.NavList.ActualHeight,
            "all navigation entries fit at minimum height");
        CheckActionStates(view.Publish);
        CheckActionStates(view.Refresh);
        InputStates(view.Server);
        InputStates(view.Search);
        Click(view.Publish);
        Require(view.HasDraft && !view.Server.IsEnabled && view.Mode.SelectedIndex == 0, "server locked during editing");
        InputStates(view.Mode);
        var popup = (System.Windows.Controls.Primitives.Popup)view.Mode.Template.FindName("PART_Popup", view.Mode);
        Require(popup.Child is Border { Background: GradientBrush } && !popup.IsOpen, "drop-down paper surface without opening a desktop popup");
        var option = (ComboBoxItem)view.Mode.Items[1];
        option.ApplyTemplate();
        var face = (Border)option.Template.FindName("ItemBorder", option);
        var idle = face.Background;
        SetVisualState(option, ComboBoxItem.IsHighlightedProperty, true);
        Require(face.Background == window.FindResource("SoftSurface"), "publication mode hover");
        SetVisualState(option, ComboBoxItem.IsHighlightedProperty, false);
        option.IsEnabled = false;
        Require(face.Background == idle && face.Opacity < 1, "publication mode pointer leave and disable");
        option.IsEnabled = true;
        view.Mode.SelectedIndex = 1;
        Require(face.Opacity == 1 && face.Background == window.FindResource("SelectionSurface"), "publication mode selected");
        view.Mode.SelectedIndex = 0;
        Require(face.Background == idle, "publication mode unselected");
        InputStates(view.SiteName);
        InputStates(view.Address);
        InputStates(view.Description);
        CheckActionStates(view.LocalIp);
        CheckActionStates(view.Cancel);
        CheckActionStates(view.Save);
        var blocked = await window.HandleLocalControlAsync(new(1, "shutdown", Environment.ProcessId), default);
        Require(!blocked.Success && blocked.Error == "unsaved_settings", "control cannot throw away a site draft");
        view.SiteName.Text = "装配工艺看板";
        view.Description.Text = "查看工位进度、当班异常和待检数量。";
        view.Address.Text = "http://localhost:8081";
        Click(view.Save);
        Require(view.HasDraft && view.Message.Text.Contains("局域网"), "loopback not published");
        view.Address.Text = "http://192.0.2.20:8081/workshop";
        Click(view.Save);
        await Ready(1);
        var original = Cards().Single();
        Require(original.Site.Publisher == "" && original.Byline == "已有网站", "own link has no false credit or separator");
        Require(original.Status == "无法连接" && original.Manage == Visibility.Visible && original.Site.Revision == 1, "own link and unavailable state");
        foreach (var name in new[] { "管理", "打开网站", "复制地址" }) CheckActionStates(Action(original, name));
        Click(Action(original, "打开网站"));
        Click(Action(original, "复制地址"));
        Require(opened == view.Address.Text && copied == opened, "open and copy the validated address");
        Click(Action(original, "管理"));
        Require(!view.Mode.IsEnabled && view.SiteName.Text == original.Site.Name, "edit preserves type and values");
        view.SiteName.Text = "装配进度看板";
        Click(view.Save);
        await Until(() => Cards().FirstOrDefault()?.Site.Revision == 2);
        await Ready(1);

        var external = new WebsiteDraft("机器人资料中心", "查找机器人规格书、安装尺寸和调试手册。", "https://manuals.example.org/");
        await other.SaveWebsiteAsync(row.Binding, session, external, default);
        Click(view.Refresh);
        await Ready(2);
        var foreign = Cards().Single(c => c.Site.Name == external.Name);
        Require(foreign.Manage == Visibility.Collapsed && Action(foreign, "管理").Visibility == Visibility.Collapsed, "other device cannot manage");
        view.Search.Text = "另一台设备";
        Require(Cards().Length == 0 && foreign.Byline == foreign.Site.Kind, "link registrant is not a publisher");
        view.Search.Text = "jqrzlzx";
        Require(Cards().Single() == foreign, "website name initials in the real search field");
        view.Search.Text = "zhuangpeijdkb";
        Require(Cards().Single().Site.Name == "装配进度看板", "mixed syllables and initials find a website");
        view.Search.Text = "MANUALS";
        Require(Cards().Single() == foreign, "case insensitive address search");
        view.Search.Text = "无匹配";
        Require(Cards().Length == 0 && view.Empty.Text.Contains("没有匹配"), "empty search has a reason");
        view.Search.Clear();

        Click(view.Publish);
        view.Mode.SelectedIndex = 1;
        view.SiteName.Text = "视觉实验室";
        view.Description.Text = "相机标定与缺陷检测实验的课前说明和操作示例。";
        Require(view.AddressFields.Visibility == Visibility.Collapsed && view.PackageFields.Visibility == Visibility.Visible, "hosted mode");
        CheckActionStates(view.Browse);
        InputStates(view.Package);
        DrawTool(page, "websites-publish", 1010, 670, "");
        Click(view.Save);
        Require(view.HasDraft && view.Message.Text.Contains("ZIP"), "hosted site requires package");
        var package = Path.Combine(root, "site.zip");
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("index.html").Open());
            writer.Write("<h1>视觉实验室</h1>");
        }
        view.Package.Text = package;
        Click(view.Save);
        await Ready(3);
        var hosted = Cards().Single(c => c.Site.Address == null);
        Require(hosted.Status == "在线" && hosted.Link.Port is >= Website.FirstPort and <= Website.LastPort,
            "real HTTP probe sees hosted site");
        Require(!string.IsNullOrWhiteSpace(hosted.Site.Publisher) && hosted.Byline == $"静态托管  ·  {hosted.Site.Publisher}",
            "hosted card retains the verified publisher");
        view.Search.Text = hosted.Site.Publisher;
        Require(Cards().Single() == hosted, "publisher search excludes registered links");
        view.Search.Clear();
        DrawTool(page, "websites", 1260, 820, "");
        DrawTool(page, "websites-compact", 1010, 670, "");
        Require(view.Cards.Tag is 2 && Action(hosted, "打开网站").ActualWidth > 68, "two usable columns at minimum width");
        reachable = true;
        Click(view.Refresh);
        await Until(() => Cards().All(c => c.Status == "在线"));
        Click(Action(hosted, "管理"));
        CheckActionStates(view.Remove);
        Require(view.Package.Text.Length == 0 && view.PackageLabel.Text.Contains("留空"), "hosted metadata edit does not require ZIP");
        view.Description.Text = "修订版";
        Click(view.Save);
        await Until(() => Cards().Any(c => c.Site.Description == "修订版"));
        await Ready(3);
        var updated = Cards().Single(c => c.Site.Address == null);
        Require(updated.Link == hosted.Link && updated.Status == "在线", "unchanged hosting address after metadata edit");
        Click(Action(updated, "管理"));
        Click(view.Remove);
        Require(view.Confirm.Visibility == Visibility.Visible && !view.Fields.IsEnabled, "removal confirmation");
        Click(view.Cancel);
        Require(view.HasDraft && view.Fields.IsEnabled, "cancel removal returns to editor");
        Click(view.Remove);
        Click(view.Save);
        await Ready(2);
        Require(await updated.Site.ProbeAsync(row.Address, default) == "无法连接", "removed website listener stopped");

        view.Server.SelectedItem = second;
        await Until(() => Cards().Length == 0 && view.Empty.Text == "尚未发布网站");
        second.SupportsWebsites = false;
        second.Notify();
        Require(view.Empty.Text.Contains("0.12.0") && !view.Publish.IsEnabled && !view.Refresh.IsEnabled,
            "older server provides upgrade guidance");
        second.SupportsWebsites = true;
        second.Notify();
        await Until(() => view.Publish.IsEnabled && view.Empty.Text == "尚未发布网站");
        view.Server.SelectedItem = row;
        view.Server.SelectedItem = second;
        view.Server.SelectedItem = row;
        await Ready(2);
        Require(Cards().All(c => c.Site.Address != null) && view.Server.SelectedItem == row, "no stale cards during server switch");
        view.Stop();
    }
}
