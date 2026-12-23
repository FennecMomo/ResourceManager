using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckLibraryUpdates(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string root,
        WorkspaceClient client, WorkspaceClient other, ServerBinding otherBinding, WorkspaceSession session, LibraryItem item, string source,
        string editor)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var popups = new List<ReminderWindow>();
        window.LibraryUpdatePresenter = popups.Add;
        var target = Directory.CreateDirectory(Path.Combine(root, "本地项目")).FullName;
        var tabs = Control<TabControl>("Tabs");
        tabs.SelectedIndex = 4;
        var server = row.Binding.Id;
        var identity = row.Binding.ServerId;
        await using var pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
        var mcp = new LocalAiBridgeClient(Environment.ProcessId);
        Task<JsonElement> Fetch(int version) => mcp.CallAsync("library_fetch", new { serverId = server, itemId = item.Id, version, targetDirectory = target });
        Task<JsonElement> Check() => mcp.CallAsync("library_check_updates", new { serverId = server });
        var result = await Fetch(1);
        var copy = result.GetProperty("path").GetString()!;
        File.WriteAllText(copy, "用户修改");
        var secondCopy = (await Fetch(1)).GetProperty("path").GetString()!;
        var localJob = store.GetDownloads().First();
        item = await client.EditLibraryAsync(row.Binding, row.Session!, item.Id,
            new("机械臂运动控制模块", item.Category, "示例", item.Revision, Tags: ["Unity"]), default);
        await window.CheckLibraryUpdatesAsync(manual: false);
        Require(popups.Count == 0 && (await Check()).GetProperty("updates").GetArrayLength() == 0,
            "multiple copies and metadata-only changes do not produce an update");
        item = await client.SetEditorAsync(row.Binding, row.Session!, item.Id, new(editor, true), default);
        async Task<LibraryItem> Commit(string content, string note)
        {
            File.WriteAllText(source, content);
            return await other.PublishLibraryAsync(otherBinding, () => session, item, item.Name, item.Category, note, source, null, default);
        }
        item = await Commit("v2", "增加关节限位，修正轴向。");
        var interrupted = store.CreateLibraryDownload(row.Binding, item, item.Versions[0], target);
        store.SaveDownload(interrupted with { Status = "已中断", Error = "网络中断" });
        var remote = await Check();
        var suggestion = remote.GetProperty("updates").EnumerateArray().Single();
        Require(popups.Count == 0 && remote.GetProperty("checkedCount").GetInt32() == 1 &&
            suggestion.GetProperty("localVersion").GetInt32() == 1 && suggestion.GetProperty("latestVersion").GetInt32() == 2 &&
            suggestion.GetProperty("note").GetString() == item.Versions[0].Note &&
            suggestion.GetProperty("localPath").GetString() == secondCopy, "read-only MCP groups successful copies and ignores interrupted upgrades");
        Require(store.CompareLibraryVersions(window.Servers.Single(s => s != row).Binding.ServerId, [item]).Checked == 0 &&
            store.CompareLibraryVersions(identity, [item with { Versions = [item.Versions[0]] }]).Unavailable.Single() == item.Id,
            "no matches across server identities or unrelated version histories");
        store.RemoveDownload(interrupted.Id);
        await window.CheckLibraryUpdatesAsync(manual: false);
        await window.CheckLibraryUpdatesAsync(manual: true);
        var notice = popups.Single();
        Require(!notice.ShowActivated && notice.Topmost && !notice.IsVisible && notice.ResourceMetaText.Text.Contains("v1") &&
            notice.ResourceMetaText.Text.Contains("v2") && notice.NoteText.Text == item.Versions[0].Note &&
            notice.DownloadButton.Content.ToString() == "下载新版" && notice.ResourceNameText.Text == item.Name,
            "one non-activating notification with exact version pair, title, notes and download action");
        var content = (FrameworkElement)notice.Content;
        content.Measure(new Size(notice.Width, double.PositiveInfinity));
        RenderDownloads(content, "version-notice", (int)notice.Width, (int)Math.Ceiling(content.DesiredSize.Height));
        RenderDownloads((FrameworkElement)window.Content, "version-list");
        Require(window.Downloads.Single(d => d.UpdateText.Length > 0).Job.Id == localJob.Id && !window.IsVisible,
            "one actionable version on newest matching copy in downloads");
        Click(notice.IgnoreLibraryButton);
        await window.CheckLibraryUpdatesAsync(manual: false);
        var reopened = new NodeStore(store.DataDirectory);
        Require(popups.Count == 1 && reopened.CompareLibraryVersions(identity, [item]).Updates.Single().Ignored &&
            (await Check()).GetProperty("updates")[0].GetProperty("ignored").GetBoolean(),
            "ignore survives reopening database and stays visible to read-only MCP");
        item = await Commit("v3", "兼容新模型。");
        await window.CheckLibraryUpdatesAsync(manual: false);
        Require(popups.Count == 2 && popups.Last().ResourceMetaText.Text.Contains("v3") &&
            !store.CompareLibraryVersions(identity, [item]).Updates.Single().Ignored, "newer version is never suppressed by old ignore");
        Control<TextBox>("LibraryQuery").Text = "不匹配";
        Click(popups.Last().ViewLibraryButton);
        await Until(() => Control<TabItem>("LibraryTab").IsEnabled && Control<ComboBox>("LibraryHistory").Items.Count == 3);
        Require(tabs.SelectedItem == Control<TabItem>("LibraryTab") && Control<ComboBox>("LibraryServer").SelectedItem == row &&
            Control<TextBlock>("LibraryTitle").Text == item.Name && Control<TextBox>("LibraryQuery").Text == "" &&
            Control<ComboBox>("LibraryHistory").SelectedItem is LibraryVersion { Number: 3 },
            "explicit view selects correct server, asset and version even with an old filter");
        await window.CheckLibraryUpdatesAsync(manual: false);
        Require(popups.Count == 2, "seen version does not interrupt user again on each poll");
        tabs.SelectedIndex = 4;
        var current = window.Downloads.Single(d => d.UpdateText.Length > 0);
        typeof(MainWindow).GetMethod("ReviewLibraryUpdate_Click", Private)!.Invoke(window, [new Button { DataContext = current }, new RoutedEventArgs()]);
        Require(popups.Count == 3, "download list can explicitly reopen the update");
        Click(popups.Last().DownloadButton);
        await Until(() => window.Downloads.Any(d => d.Job.Library?.Version == 3 && d.Status == "已完成"));
        var upgraded = store.GetDownloads().First();
        Require(Path.GetDirectoryName(upgraded.TargetPath) == target && File.ReadAllText(upgraded.TargetPath) == "v3" &&
            File.ReadAllText(copy) == "用户修改" && File.ReadAllText(secondCopy) == "Shared through server" &&
            window.Downloads.All(d => d.UpdateText == ""), "download new version beside originals without replacing local edits");
        await Fetch(1);
        await window.CheckLibraryUpdatesAsync(manual: true);
        Require(popups.Count == 3 && (await Check()).GetProperty("updates").GetArrayLength() == 0,
            "fetching a historical copy does not regress highest completed version");
        item = await Commit("v4", "第四版");
        foreach (var download in store.GetDownloads()) store.RemoveDownload(download.Id);
        await window.CheckLibraryUpdatesAsync(manual: true);
        Require(popups.Count == 3 && (await Check()).GetProperty("checkedCount").GetInt32() == 0 &&
            File.ReadAllText(copy) == "用户修改", "removing last download record ends tracking and retains files");
    }
}
