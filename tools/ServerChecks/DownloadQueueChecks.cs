using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static void RenderDownloads(FrameworkElement panel, string name, int width = 1010, int height = 670)
    {
        panel.Measure(new Size(width, height));
        panel.Arrange(new Rect(0, 0, width, height));
        panel.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, width, height));
        image.Render(background);
        image.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(Output, "download-" + name + ".png"));
        encoder.Save(file);
    }

    private static async Task CheckDownloadQueue(MainWindow window, Host host, MainWindow.ServerTabRow row, NodeStore store,
        string root, WorkspaceClient client)
    {
        T Control<T>(string name) => (T)window.FindName(name);
        void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var downloads = Directory.CreateDirectory(Path.Combine(root, "下载")).FullName;
        var source = Path.Combine(root, "Robot.bin");
        var bytes = new byte[2 * 1024 * 1024];
        new Random(42).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var item = await client.PublishLibraryAsync(row.Binding, () => row.Session, null, "工业机械臂", "模型", "初版模型与贴图", source, null, default);
        var tabs = Control<TabControl>("Tabs");
        tabs.SelectedItem = Control<TabItem>("LibraryTab");
        await Until(() => Control<TabItem>("LibraryTab").IsEnabled);
        Control<ComboBox>("LibraryServer").SelectedItem = row;
        var gallery = Control<ListBox>("LibraryList");
        await Until(() => gallery.Items.Count == 1 && Control<TabItem>("LibraryTab").IsEnabled);
        gallery.SelectedIndex = 0;
        typeof(MainWindow).GetField("downloadDestinationPicker", Private)!.SetValue(window,
            new Func<RemoteResource, bool, DownloadDestination?>((_, _) => new(downloads)));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new ConcurrentQueue<long>();
        var blocked = 0;
        host.BeforeRead = async (request, token) =>
        {
            if (request.Operation != "chunk") return;
            reads.Enqueue(request.Offset);
            if (request.Offset == 3 * 256 * 1024) await Task.Delay(310, token);
            if (request.Offset >= bytes.Length / 2)
            {
                Interlocked.Increment(ref blocked);
                await gate.Task.WaitAsync(token);
            }
        };
        await using var pipe = new LocalAiBridge(window.HandleAiBridgeAsync);
        var mcp = new LocalAiBridgeClient(Environment.ProcessId);
        try
        {
            Click("LibraryDownload");
            var first = store.GetDownloads().Single();
            Click("LibraryDownload");
            var second = store.GetDownloads().First();
            var fetch = mcp.CallAsync("library_fetch", new { serverId = row.Binding.Id, itemId = item.Id, version = 1, targetDirectory = downloads });
            await Until(() => blocked >= 2 && window.Downloads.Count == 3 && window.Downloads[0].Job.DownloadedBytes > 0);
            var third = store.GetDownloads().First();
            Require(first.Id != second.Id && tabs.SelectedItem == Control<TabItem>("LibraryTab") && gallery.SelectedIndex == 0 &&
                Control<TabItem>("LibraryTab").IsEnabled && !window.IsVisible, "repeated downloads retain gallery, selection and focus");
            var progress = (await mcp.CallAsync("list_downloads")).GetProperty("downloads").EnumerateArray().ToArray();
            Require(progress.Count(j => j.GetProperty("running").GetBoolean()) == 2 &&
                progress.Single(j => j.GetProperty("queued").GetBoolean()).GetProperty("id").GetString() == third.Id &&
                progress.All(j => j.GetProperty("library").GetProperty("version").GetInt32() == 1),
                "MCP and desktop share two active transfers, one queued version and live progress");
            var bubble = Control<Button>("DownloadFloat");
            var queue = Control<TextBlock>("DownloadFloatQueue");
            Require(bubble.Visibility == Visibility.Visible && queue.Text.Contains("1 项排队") &&
                Control<TextBlock>("DownloadFloatName").Text == "工业机械臂 v1" && !bubble.Focusable,
                "floating control displays first task and accurate queue length without taking focus");
            RenderDownloads((FrameworkElement)window.Content, "gallery");
            var panel = (FrameworkElement)window.Content;
            var libraryButton = Control<Button>("LibraryDownload");
            Require(bubble.ActualHeight >= 64 && bubble.TranslatePoint(new Point(), panel).Y >
                libraryButton.TranslatePoint(new Point(0, libraryButton.ActualHeight), panel).Y, "compact float fits below the next download action");
            Click("DownloadFloat");
            var grid = Control<ListBox>("DownloadsGrid");
            Require(tabs.SelectedIndex == 4 && ((DownloadRow)grid.SelectedItem).Job.Id == first.Id &&
                Control<Button>("ResumeDownloadButton").Content.ToString() == "暂停任务", "explicit click opens and selects the active job");
            RenderDownloads((FrameworkElement)window.Content, "queue", 1260, 820);
            var pause = Control<Button>("ResumeDownloadButton");
            Require(bubble.TranslatePoint(new Point(), panel).Y > pause.TranslatePoint(new Point(0, pause.ActualHeight), panel).Y,
                "queue controls remain visible and clickable");
            Click("ResumeDownloadButton");
            await Until(() => store.GetDownload(first.Id)!.Status == "已暂停" && blocked >= 3);
            Require(queue.Text.Contains("0 项排队") && !File.Exists(first.TargetPath) && store.GetDownload(first.Id)!.DownloadedBytes == bytes.Length / 2,
                "pause persists exact progress, keeps unverified bytes hidden and advances the queue");
            await mcp.CallAsync("resume_download", new { jobId = first.Id });
            Require(store.GetDownload(first.Id)!.Status == "排队中", "resume joins the back of the queue");
            await mcp.CallAsync("pause_download", new { jobId = first.Id });
            Require(store.GetDownload(first.Id)!.Status == "已暂停", "pause before starting persists");
            File.WriteAllText(second.TargetPath, "保留外部修改");
            gate.TrySetResult();
            var result = await fetch.WaitAsync(TimeSpan.FromSeconds(15));
            await Until(() => store.GetDownload(second.Id)!.Status == "已完成" && bubble.Visibility == Visibility.Collapsed);
            Require(result.GetProperty("jobId").GetString() == third.Id && File.ReadAllBytes(result.GetProperty("path").GetString()!).SequenceEqual(bytes),
                "queued MCP fetch returns its own final verified path and task ID");
            Require(File.ReadAllText(second.TargetPath) == "保留外部修改" && store.GetDownload(second.Id)!.TargetPath != second.TargetPath &&
                File.ReadAllBytes(store.GetDownload(second.Id)!.TargetPath).SequenceEqual(bytes), "collision during download updates final path without overwriting");
            var reopened = new NodeStore(store.DataDirectory);
            var restored = reopened.GetDownload(first.Id)!;
            Require(restored.Library?.ItemId == item.Id && restored.Library.ServerIdentity == row.Binding.ServerId && restored.Status == "已暂停",
                "reopened database retains server identity, item, version and pause");
            reads.Clear();
            await mcp.CallAsync("resume_download", new { jobId = first.Id });
            await Until(() => store.GetDownload(first.Id)!.Status == "已完成" && bubble.Visibility == Visibility.Collapsed);
            Require(reads.TryPeek(out var offset) && offset == bytes.Length / 2 && File.ReadAllBytes(first.TargetPath).SequenceEqual(bytes),
                "resumes exact verified breakpoint without restarting at byte zero");
            Require(!Directory.EnumerateDirectories(downloads).Any() && Directory.GetFiles(downloads).Length == 4,
                "no version wrapper or cache directory after all completions");
            RenderDownloads((FrameworkElement)window.Content, "complete");
            var verifiedCopy = first.TargetPath;
            var manager = (DownloadManager)typeof(MainWindow).GetField("downloader", Private)!.GetValue(window)!;
            manager.RemoveJob(first.Id, false);
            Require(File.Exists(verifiedCopy) && store.GetDownload(first.Id) == null, "remove completed record preserves the user copy");

            host.BeforeRead = null;
            var ordinary = Path.Combine(root, "普通下载.txt");
            File.WriteAllText(ordinary, "server file");
            var uploads = new WorkspaceUploadManager(store, client);
            var upload = uploads.Create(row.Binding, ordinary, GroupAccess.Public, []);
            await uploads.RunAsync(upload.Id, row.Binding, () => row.Session, null, default);
            await Until(() => row.Catalogs.Any(c => c.Catalog.Resources.Any(r => r.Id == upload.Id)));
            tabs.SelectedIndex = 0;
            row.SelectedMember = row.Members.Single(m => m.DeviceId == store.GetSettings().Profile.DeviceId);
            row.SelectedResource = row.ResourceTree.SelectMany(n => n.Children).Single(n => n.RemoteRow?.Resource.Id == upload.Id);
            row.Notify();
            typeof(MainWindow).GetMethod("ServerDownload_Click", Private)!.Invoke(window, [new Button { DataContext = row }, new RoutedEventArgs()]);
            await Until(() => store.GetDownloads().Any(j => j.ResourceId == upload.Id && j.Status == "已完成"));
            Require(tabs.SelectedIndex == 0 && File.ReadAllText(Path.Combine(downloads, "普通下载.txt")) == "server file",
                "ordinary server downloads preserve device tab and save through the shared queue");

            foreach (var edit in new[] { false, true })
            {
                var job = store.CreateLibraryDownload(row.Binding, item, item.Versions[0], downloads);
                using var stop = new CancellationTokenSource();
                host.BeforeRead = (request, _) =>
                {
                    if (request.Operation == "chunk" && request.Offset > 0) stop.Cancel();
                    return Task.CompletedTask;
                };
                try
                {
                    await client.RunLibraryDownloadAsync(row.Binding, () => row.Session, job.Id, null, stop.Token);
                    throw new Exception("transfer not interrupted");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                var stage = Path.Combine(downloads, ".rm-library-" + job.Id);
                var partial = Directory.GetFiles(stage).Single();
                if (edit) File.AppendAllText(partial, "local edit");
                manager.RemoveJob(job.Id, true);
                Require(edit ? File.Exists(partial) : !Directory.Exists(stage),
                    edit ? "preserve user change in partial data" : "remove only verified cache on abandoned job");
            }
        }
        finally { gate.TrySetResult(); host.BeforeRead = null; }
    }
}
