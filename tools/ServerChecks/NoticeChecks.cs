using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.App;
using ResourceManager.Core;
using ResourceManager.Server;

internal static partial class Program
{
    // Explicit --notices-only smoke exercises a full one-minute deferral without ever showing a window.
    private static async Task CheckScheduledReminders(MainWindow window, MainWindow.ServerTabRow row, string recipient)
    {
        using var admin = new HttpClient { BaseAddress = new Uri(row.Address) };
        const string route = "/admin/api/notices";
        var plan = new NoticePlan("项目组例会", "请在会议开始前准备好本周的进展和需要讨论的问题。", [recipient],
            DateTime.SpecifyKind(DateTime.Now.AddSeconds(-1), DateTimeKind.Unspecified), false, 1);
        using var created = await admin.PostAsJsonAsync(route, plan);
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var popups = new List<ReminderWindow>();
        Task Receive() => window.ReceiveNoticesAsync(row, row.Session!, popups.Add, default);
        async Task<JsonElement> TaskState() => (await admin.GetFromJsonAsync<JsonElement>(route)).GetProperty("tasks")[0];
        await Receive();
        var first = popups.Single();
        Require(!first.IsVisible && !first.ShowActivated && first.Topmost && first.SnoozeButton.Visibility == Visibility.Collapsed,
            "existing tasks have no snooze action");
        using var edited = await admin.PutAsJsonAsync(route + "/" + id, plan with { SnoozeMinutes = 1 });
        edited.EnsureSuccessStatusCode();
        await Receive();
        Require(popups.Count == 1 && first.SnoozeButton.Visibility == Visibility.Visible && first.SentText.Text.Contains("1 分钟"),
            "an already open scheduled popup picks up the server setting");
        var root = (FrameworkElement)first.Content;
        root.Measure(new Size(464, double.PositiveInfinity));
        root.Arrange(new Rect(new Point(), root.DesiredSize));
        root.UpdateLayout();
        var preview = new RenderTargetBitmap(464, (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom), 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen())
            drawing.DrawRectangle(first.Background, null, new Rect(0, 0, preview.Width, preview.Height));
        preview.Render(background);
        preview.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(preview));
        using (var stream = File.Create(Path.Combine(Output, "scheduled-snooze.png"))) encoder.Save(stream);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var timer = Stopwatch.StartNew();
        Click(first.SnoozeButton);
        await Until(() => first.Snoozed);
        await Receive();
        var delayed = await TaskState();
        Require(popups.Count == 1 && delayed.GetProperty("snoozedUntil").TryGetProperty(recipient, out _) &&
            delayed.GetProperty("confirmed").GetProperty(recipient).GetInt32() == 0, "snoozing hides without confirming");
        var failure = new ReminderWindow("测试服务器", new ScheduledNotice(id!, 1, plan.Title, plan.Message, plan.Start, 1),
            _ => Task.FromException<bool>(new HttpRequestException("isolated failure")));
        Click(failure.SnoozeButton);
        Require(!failure.Snoozed && failure.SnoozeButton.IsEnabled && failure.SnoozeError.Visibility == Visibility.Visible,
            "failed request leaves an actionable reminder");
        failure.Close();
        while (popups.Count == 1 && timer.Elapsed < TimeSpan.FromSeconds(72))
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            await Receive();
        }
        Require(popups.Count == 2 && timer.Elapsed >= TimeSpan.FromSeconds(60) && popups[1].SentText.Text.Contains("第 1 次"),
            "real minute expires and the same occurrence appears again");
        Click(popups[1].DismissButton);
        await Receive();
        Require((await TaskState()).GetProperty("confirmed").GetProperty(recipient).GetInt32() == 1 && popups.Count == 2,
            "manual close confirms once");
        Require(!window.IsVisible && popups.All(p => !p.IsVisible), "native desktop left untouched");
    }
}
