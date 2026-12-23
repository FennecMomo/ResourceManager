using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ResourceManager.Core;
using TabControl = System.Windows.Controls.TabControl;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;

namespace ResourceManager.App;

public partial class MainWindow
{
    private int displayedPage = -1;
    private CancellationTokenSource? pendingClose;
    private readonly DispatcherTimer badgeTimeout = new() { Interval = TimeSpan.FromSeconds(2) };

    private bool CanAnimate => IsLoaded && IsVisible && WindowState != WindowState.Minimized
        && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private void AnimatePageChange(int page)
    {
        var previous = displayedPage;
        displayedPage = page;
        if (page < 0 || page >= NavList.Items.Count || page == previous) return;
        NavList.ScrollIntoView(NavList.Items[page]);
        if (previous < 0 || !CanAnimate) return;

        // Start after the new page has been measured. Heavy pages should not
        // spend their animation time building their initial list of items.
        var generation = ++transitionGeneration;
        Tabs.BeginAnimation(OpacityProperty, null);
        Tabs.Opacity = 0;
        Dispatcher.InvokeAsync(() =>
        {
            if (generation != transitionGeneration) return;
            Tabs.Opacity = 1;
            if (!CanAnimate || NavList.SelectedIndex != page) return;
            CreatePageTransition(Tabs, page > previous).Begin(Tabs);
            if (NavList.Items[page] is ListBoxItem item &&
                item.Template?.FindName("NavMarker", item) is Border marker)
            {
                var slide = new TranslateTransform();
                marker.RenderTransform = slide;
                var distance = (previous - page) * (item.ActualHeight + item.Margin.Bottom);
                slide.BeginAnimation(TranslateTransform.YProperty, Move(distance, 0, 300));
            }
        }, DispatcherPriority.Loaded);
    }

    private int transitionGeneration;

    private static DoubleAnimation Move(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    internal static Storyboard CreatePageTransition(TabControl tabs, bool forward)
    {
        tabs.RenderTransformOrigin = new Point(.5, .5);
        tabs.RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
        var timeline = new Storyboard();
        // Hold the initial offset through the first part of the fade, so the
        // directional travel is visible even on a slow first render.
        var slide = new DoubleAnimation(forward ? 96 : -96, 0, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop
        };
        AddTransform(timeline, slide, 1, TranslateTransform.YProperty);
        AddTransform(timeline, Move(.955, 1, 380), 0, ScaleTransform.ScaleXProperty);
        AddTransform(timeline, Move(.955, 1, 380), 0, ScaleTransform.ScaleYProperty);
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(245)) { FillBehavior = FillBehavior.Stop };
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
        timeline.Children.Add(fade);
        return timeline;
    }

    private static void AddTransform(Storyboard timeline, Timeline animation, int index, DependencyProperty property)
    {
        Storyboard.SetTargetProperty(animation, new PropertyPath($"(0).(1)[{index}].(2)",
            RenderTransformProperty, TransformGroup.ChildrenProperty, property));
        timeline.Children.Add(animation);
    }

    private void Button_PressMotion(object sender, MouseButtonEventArgs e)
    {
        if (!CanAnimate || sender is not Button button ||
            button.Template?.FindName("ButtonBorder", button) is not Border border) return;
        var scale = new ScaleTransform();
        border.RenderTransformOrigin = new Point(.5, .5);
        border.RenderTransform = scale;
        var press = new DoubleAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.Stop,
            KeyFrames = { new LinearDoubleKeyFrame(.93, TimeSpan.FromMilliseconds(75)),
                new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(235), new BackEase { Amplitude = .7, EasingMode = EasingMode.EaseOut }) }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, press);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, press);
    }

    private void ListItem_SelectedMotion(object sender, RoutedEventArgs e)
    {
        // Refreshes also rebuild selected rows. Only animate direct selections.
        if (!CanAnimate || sender is not ListBoxItem item || item != e.OriginalSource ||
            !(item.IsKeyboardFocusWithin || item.IsMouseOver) || !item.IsVisible) return;
        var slide = new TranslateTransform();
        item.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.XProperty, Move(-12, 0, 235));
        item.BeginAnimation(OpacityProperty, Move(.52, 1, 235));
    }

    private void AnimateConversationWidth(double before, bool collapsed)
    {
        var column = ChatConversationsColumn;
        column.BeginAnimation(ColumnDefinition.MinWidthProperty, null);
        column.BeginAnimation(ColumnDefinition.MaxWidthProperty, null);
        if (!CanAnimate || !ChatPanes.IsVisible || before <= 0) return;
        var after = collapsed ? 48 : Math.Clamp((ChatPanes.ActualWidth - 20) * .30, 224, 300);
        var resize = Move(before, after, 280);
        column.BeginAnimation(ColumnDefinition.MinWidthProperty, resize);
        column.BeginAnimation(ColumnDefinition.MaxWidthProperty, resize);
        if (!collapsed) ChatConversationList.BeginAnimation(OpacityProperty, Move(0, 1, 320));
    }

    private void AnimateNewMessage(ChatMessageRow row)
    {
        if (!CanAnimate || !ChatMessageList.IsVisible) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!CanAnimate || !ChatMessageList.IsVisible || ChatMessages.LastOrDefault() != row ||
                ChatMessageList.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item) return;
            var slide = new TranslateTransform();
            item.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.XProperty, Move(row.Message.Outgoing ? 32 : -32, 0, 280));
            slide.BeginAnimation(TranslateTransform.YProperty, Move(18, 0, 280));
            item.BeginAnimation(OpacityProperty, Move(.12, 1, 260));
        }, DispatcherPriority.Loaded);
    }

    private void PulseFavorite()
    {
        if (!CanAnimate) return;
        FavoriteAnchor.RenderTransformOrigin = new Point(.3, .5);
        var scale = new ScaleTransform();
        FavoriteAnchor.RenderTransform = scale;
        var pulse = new DoubleAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.Stop,
            KeyFrames = { new LinearDoubleKeyFrame(1.55, TimeSpan.FromMilliseconds(140)),
                new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(490), new BackEase { EasingMode = EasingMode.EaseOut }) }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        FavoriteAnchor.BeginAnimation(TextBlock.ForegroundProperty, new ObjectAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.Stop, Duration = TimeSpan.FromMilliseconds(700),
            KeyFrames = { new DiscreteObjectKeyFrame(Brushes.DarkOrange, TimeSpan.Zero) }
        });
    }

    private void ShowDownloadActivity(bool animate)
    {
        badgeTimeout.Stop();
        RefreshDownloadBadge();
        if (!animate || !CanAnimate || !DownloadAnchor.IsVisible) return;
        NavList.UpdateLayout();
        var target = DownloadAnchor.TranslatePoint(new Point(9, DownloadAnchor.ActualHeight / 2), MotionLayer);
        var start = IsMouseOver ? Mouse.GetPosition(MotionLayer) : new Point(MotionLayer.ActualWidth - 96, MotionLayer.ActualHeight - 104);
        var bubble = CreateDownloadBubble(start, target, out var flight);
        // A burst of jobs shares a single flight. The badge includes every active job.
        MotionLayer.Children.Clear();
        MotionLayer.Children.Add(bubble);
        flight.Completed += (_, _) => MotionLayer.Children.Remove(bubble);
        flight.Begin(bubble);
    }

    internal static Border CreateDownloadBubble(Point start, Point target, out Storyboard flight)
    {
        var scale = new ScaleTransform();
        var position = new TranslateTransform();
        var bubble = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromRgb(40, 103, 217)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(208, 227, 255)), BorderThickness = new Thickness(3),
            RenderTransformOrigin = new Point(.5, .5),
            RenderTransform = new TransformGroup { Children = { scale, position } },
            Child = new TextBlock
            {
                Text = "\uE896", FontSize = 20, FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var route = new PathGeometry();
        var arc = new PathFigure { StartPoint = start - new Vector(22, 22) };
        arc.Segments.Add(new QuadraticBezierSegment(
            new Point(start.X * .52 + target.X * .48, Math.Min(start.Y, target.Y) - 190),
            target - new Vector(22, 22), true));
        route.Figures.Add(arc);
        var duration = TimeSpan.FromMilliseconds(620);
        DoubleAnimationUsingPath Flight(PathAnimationSource axis) => new()
        {
            PathGeometry = route, Source = axis, Duration = duration, AccelerationRatio = .2, DecelerationRatio = .32
        };
        var timeline = new Storyboard();
        AddTransform(timeline, Flight(PathAnimationSource.X), 1, TranslateTransform.XProperty);
        AddTransform(timeline, Flight(PathAnimationSource.Y), 1, TranslateTransform.YProperty);
        var pulse = new DoubleAnimationUsingKeyFrames
        {
            KeyFrames = { new LinearDoubleKeyFrame(.4, TimeSpan.Zero),
                new LinearDoubleKeyFrame(1.1, TimeSpan.FromMilliseconds(125)),
                new LinearDoubleKeyFrame(.95, TimeSpan.FromMilliseconds(410)),
                new LinearDoubleKeyFrame(.3, duration) }
        };
        AddTransform(timeline, pulse, 0, ScaleTransform.ScaleXProperty);
        AddTransform(timeline, pulse.Clone(), 0, ScaleTransform.ScaleYProperty);
        var fade = new DoubleAnimationUsingKeyFrames
        {
            KeyFrames = { new LinearDoubleKeyFrame(0, TimeSpan.Zero),
                new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(75)),
                new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(500)),
                new LinearDoubleKeyFrame(0, duration) }
        };
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
        timeline.Children.Add(fade);
        flight = timeline;
        return bubble;
    }

    private void DownloadFloat_Click(object sender, RoutedEventArgs e)
    {
        var first = activeDownloads.Values.Where(a => a.Running).MinBy(a => a.Order)?.Progress;
        Tabs.SelectedIndex = 4;
        if (Tabs.SelectedIndex != 4 || first == null) return;
        var row = Downloads.FirstOrDefault(r => r.Job.Id == first.Id);
        if (row == null) return;
        DownloadsGrid.SelectedItem = row;
        DownloadsGrid.ScrollIntoView(row);
    }

    private void RefreshDownloadFloat()
    {
        var running = activeDownloads.Values.Where(a => a.Running).OrderBy(a => a.Order).ToArray();
        if (running.FirstOrDefault()?.Progress is not { } job)
        {
            DownloadFloat.Visibility = Visibility.Collapsed;
            StatusText.Margin = new Thickness(24, 0, 24, 0);
            LibraryFeedback.Margin = new Thickness(0);
            return;
        }
        var waiting = activeDownloads.Count - running.Length;
        var ratio = job.TotalBytes > 0 ? Math.Clamp((double)job.DownloadedBytes / job.TotalBytes, 0, 1) : 0;
        DownloadFloatPercent.Text = job.TotalBytes == 0 ? "…" : $"{Math.Floor(100 * ratio)}%";
        // WPF dash lengths are measured in stroke widths. Diameter 56, stroke 4.
        DownloadFloatRing.StrokeDashArray = new DoubleCollection { 13 * Math.PI * ratio, 48 };
        DownloadFloatName.Text = job.Library is { } lib ? $"{lib.Name} v{lib.Version}" : job.ResourceName;
        DownloadFloatQueue.Text = $"{running.Length} 项下载中  ·  {waiting} 项排队";
        DownloadFloat.ToolTip = $"{DownloadFloatName.Text}\n{SizeText(job.DownloadedBytes)} / {SizeText(job.TotalBytes)}\n点击查看下载任务";
        StatusText.Margin = new Thickness(24, 0, 300, 0);
        LibraryFeedback.Margin = new Thickness(0, 0, 275, 0);
        DownloadFloat.Visibility = Visibility.Visible;
    }

    private void RefreshDownloadBadge(string? lastStatus = null)
    {
        RefreshDownloadFloat();
        if (activeDownloads.Count > 0)
        {
            DownloadBadge.Background = (Brush)FindResource("Accent");
            DownloadBadgeText.Text = DownloadProgressText(activeDownloads.Values.Select(a => a.Progress));
            DownloadBadge.ToolTip = DownloadFloatQueue.Text;
        }
        else if (lastStatus is "已完成" or "已中断")
        {
            DownloadBadge.Background = new SolidColorBrush(lastStatus == "已完成"
                ? Color.FromRgb(24, 118, 84) : Color.FromRgb(183, 70, 80));
            DownloadBadgeText.Text = lastStatus == "已完成" ? "完成" : "中断";
            DownloadBadge.ToolTip = lastStatus;
            badgeTimeout.Start();
        }
        else { HideBadge(null, EventArgs.Empty); return; }
        DownloadBadge.Visibility = Visibility.Visible;
    }

    internal static string DownloadProgressText(IEnumerable<DownloadJob?> jobs)
    {
        double total = 0, received = 0;
        foreach (var job in jobs)
        {
            if (job is null || job.TotalBytes <= 0) return "…";
            total += job.TotalBytes;
            received += job.DownloadedBytes;
        }
        return total > 0 ? $"{Math.Clamp(Math.Floor(100 * received / total), 0, 100)}%" : "…";
    }

    private void HideBadge(object? sender, EventArgs e)
    {
        badgeTimeout.Stop();
        DownloadBadge.Visibility = Visibility.Collapsed;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestWindowClose();

    private async void RequestWindowClose()
    {
        TrayTransition? playback = null;
        try
        {
            var toTray = store.GetSettings().CloseToTray;
            var closed = await CloseAfterMotionAsync(toTray, async token =>
            {
                if (!CanAnimate) return;
                playback = new TrayTransition(this, ShellRoot, tray);
                await playback.PlayAsync(token);
            }, Hide, () => playback?.Dispose());
            if (!closed) return;
            if (toTray)
                tray.ShowBalloonTip(1500, "资源管理器仍在运行", "从托盘菜单选择“退出并停止共享”可完全退出。", System.Windows.Forms.ToolTipIcon.Info);
            else await FinishExitAsync();
        }
        catch (Exception ex) { AppLog.Write("关闭窗口失败", ex); }
    }

    internal void CancelWindowClose() => pendingClose?.Cancel();

    internal async Task<bool> CloseAfterMotionAsync(bool toTray, Func<CancellationToken, Task> play,
        Action hide, Action release)
    {
        if (pendingClose != null || exiting) return false;
        using var request = new CancellationTokenSource();
        pendingClose = request;
        try
        {
            // Leave the native Closing callback before any hide/exit operation.
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (request.IsCancellationRequested || (!toTray && !await CanStartExitAsync())) return false;
            if (request.IsCancellationRequested || exiting) return false;

            try { await play(request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
            catch (Exception ex) { AppLog.Write("关闭动画不可用", ex); }

            if (request.IsCancellationRequested || exiting) return false;
            hide();
            return true;
        }
        finally
        {
            pendingClose = null;
            release();
        }
    }
}
