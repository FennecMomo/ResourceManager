using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    // Existing client page, disconnected binding and temporary NodeDefaults, no desktop integration.
    private static async Task<MainWindow> CheckGallery(string directory, string? output)
    {
        var data = new NodeStore();
        data.SaveServerBinding(new("sample", "离线快照", "http://127.0.0.1:37644",
            Guid.NewGuid().ToString("N"), "", "未连接", null, null));
        var services = new SettingsEditorServices(() => false, _ => throw new InvalidOperationException(),
            (_, _) => Task.FromResult(true), _ => SettingsLeaveChoice.KeepEditing,
            (message, error) => throw new Exception(message, error));
        var timer = Stopwatch.StartNew();
        var window = new MainWindow(false, services, desktopIntegration: false);
        var content = (FrameworkElement)window.Content;
        void Layout()
        {
            content.Measure(new Size(1260,820));
            content.Arrange(new Rect(0,0,1260,820));
            content.UpdateLayout();
        }
        Layout();
        await Dispatcher.Yield(DispatcherPriority.Background);
        var row = window.Servers.Single();
        row.SupportsLibrary = row.SupportsLibraryFolders = row.SupportsLibrarySkills = true;
        window.Tabs.SelectedItem = window.LibraryTab;
        window.LibraryServer.SelectedItem = row;
        var frame = new RenderTargetBitmap(1260,820,96,96,PixelFormats.Pbgra32);
        var setup = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var options = new JsonSerializerOptions(WorkspaceProtocol.Json);
        options.Converters.Add(new JsonStringEnumConverter());
        var catalog = JsonSerializer.Deserialize<LibraryCatalog>(File.ReadAllBytes(Path.Combine(directory,"library.json")),options)!;
        var index = new LibraryIndex(catalog);
        var parse = timer.Elapsed.TotalMilliseconds;
        window.ApplyLibraryCatalog(row,index,null,null,false);
        Layout();
        var covers = 0;
        var watch = Stopwatch.StartNew();
        foreach (var card in window.LibraryList.Items)
        {
            var item = (LibraryItem)card.GetType().GetProperty("Item")!.GetValue(card)!;
            if (!Guid.TryParseExact(item.Id,"N",out _)) throw new InvalidDataException();
            var path = Path.Combine(directory,item.Id+".img");
            if (!File.Exists(path)) continue;
            var bitmap = LibraryArtwork.Decode(File.ReadAllBytes(path),320);
            card.GetType().GetMethod("SetPicture")!.Invoke(card,[bitmap]);
            covers++;
        }
        var decode = watch.Elapsed.TotalMilliseconds;
        void Draw() { Layout(); frame.Clear(); frame.Render(content); }
        Draw();
        if (output != null)
        {
            if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new IOException("Use a new directory for reference pages.");
            Directory.CreateDirectory(output);
            // Reuse the client's vector illustrations rather than maintaining a fork of each icon.
            var artwork = Directory.CreateDirectory(Path.Combine(output, "artwork")).FullName;
            foreach (var category in new[] { "模型", "代码模块", "图像", "音频", "软件", "插件", "Skill", "其他" })
            {
                var image = new DrawingVisual();
                using (var dc = image.RenderOpen())
                    dc.DrawImage(LibraryArtwork.Default(category), new Rect(0, 0, 320, 200));
                var pixels = new RenderTargetBitmap(320, 200, 96, 96, PixelFormats.Pbgra32);
                pixels.Render(image);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(pixels));
                using var file = File.Create(Path.Combine(artwork, category + ".png"));
                encoder.Save(file);
            }
            typeof(MainWindow).GetMethod("DisplayLibrary", Private)!.Invoke(window,null);
            foreach(var (page, file) in new[]{(9,"library"),(0,"devices"),(4,"downloads"),(7,"servers"),(1,"publish"),(11,"sites"),(2,"chat"),(3,"favorites"),(5,"feedback"),(6,"settings"),(10,"toolbox"),(8,"history")})
            {
                window.Tabs.SelectedIndex=page;
                await Dispatcher.Yield(DispatcherPriority.Background);
                if(window.IsVisible || window.IsLoaded) throw new InvalidOperationException("Reference must be offscreen");
                Draw();
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(frame));
                using var stream = File.Create(Path.Combine(output, file + ".png"));
                png.Save(stream);
                var sizes=new List<object>();
                void Collect(DependencyObject root)
                {
                    if(root is FrameworkElement fe && !string.IsNullOrEmpty(fe.Name) && fe.ActualWidth > 0)
                    {
                        var pt=fe.TranslatePoint(new Point(),content);
                        sizes.Add(new {key=fe.Name,x=pt.X,y=pt.Y,w=fe.ActualWidth,h=fe.ActualHeight});
                    }
                    for(int j=0;j<VisualTreeHelper.GetChildrenCount(root);j++) Collect(VisualTreeHelper.GetChild(root,j));
                }
                Collect(content);
                File.WriteAllText(Path.Combine(output,file+".json"),JsonSerializer.Serialize(sizes));
            }
            Console.WriteLine("Reference pages saved");
            return window;
        }
        var first = timer.Elapsed.TotalMilliseconds;
        if (window.IsVisible || window.IsLoaded || window.LibraryList.Items.Count != catalog.Items.Length)
            throw new InvalidOperationException("Unexpected window state or count");
        var panel = (LibraryTilePanel)typeof(MainWindow).GetField("libraryPanel",Private)!.GetValue(window)!;
        var input = new[]{"机器人","","视觉","","模型",""};
        void Search(int i) { window.LibraryQuery.Text = input[i%input.Length]; Draw(); }
        var counts = new List<int>();
        var matches = new List<string[]>();
        for (int i=0;i<input.Length;i++)
        {
            Search(i);
            counts.Add(window.LibraryList.Items.Count);
            if (input[i].Length>0)
                matches.Add(window.LibraryList.Items.Cast<object>()
                    .Select(card => ((LibraryItem)card.GetType().GetProperty("Item")!.GetValue(card)!).Id)
                    .Order(StringComparer.Ordinal).ToArray());
        }
        double Median(int n, Action<int> action)
        {
            var times = new List<double>();
            for (int i=0;i<n;i++) { watch.Restart(); action(i); times.Add(watch.Elapsed.TotalMilliseconds); }
            return times.Order().ElementAt(n/2);
        }
        var search = Median(18,Search);
        var scroll = Median(15,i=> { panel.SetVerticalOffset((i+1)*230); Draw(); });
        if(panel.VerticalOffset < 230) throw new InvalidOperationException("No scrolling");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new {setup,parse,decode,first,counts,matches,covers,search,scroll,
            ws=process.WorkingSet64/1048576.0,commit=process.PrivateMemorySize64/1048576.0}));
        return window;
    }
}
