using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
    private TrayTransition? trayTransition;
    private readonly DispatcherTimer badgeTimeout = new() { Interval = TimeSpan.FromSeconds(2) };

    private bool CanAnimate => IsLoaded && IsVisible && WindowState != WindowState.Minimized
        && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private void AnimatePageChange(int page)
    {
        var previous = displayedPage;
        displayedPage = page;
        if (previous < 0 || page == previous || !CanAnimate) return;

        PlayPageTransition(Tabs, page > previous);
    }

    internal static void PlayPageTransition(TabControl tabs, bool forward)
    {
        var offset = new TranslateTransform();
        tabs.RenderTransform = offset;
        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(
            forward ? 14 : -14, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        tabs.BeginAnimation(OpacityProperty, new DoubleAnimation(.48, 1, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void ShowDownloadActivity()
    {
        badgeTimeout.Stop();
        RefreshDownloadBadge();
        if (!CanAnimate || !DownloadAnchor.IsVisible) return;
        var target = DownloadAnchor.TranslatePoint(new Point(9, DownloadAnchor.ActualHeight / 2), MotionLayer);
        var start = new Point(MotionLayer.ActualWidth - 96, MotionLayer.ActualHeight - 104);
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
        void AddTransform(Timeline animation, int index, DependencyProperty property)
        {
            Storyboard.SetTargetProperty(animation, new PropertyPath($"(0).(1)[{index}].(2)",
                RenderTransformProperty, TransformGroup.ChildrenProperty, property));
            timeline.Children.Add(animation);
        }
        AddTransform(Flight(PathAnimationSource.X), 1, TranslateTransform.XProperty);
        AddTransform(Flight(PathAnimationSource.Y), 1, TranslateTransform.YProperty);
        var pulse = new DoubleAnimationUsingKeyFrames
        {
            KeyFrames = { new LinearDoubleKeyFrame(.4, TimeSpan.Zero),
                new LinearDoubleKeyFrame(1.1, TimeSpan.FromMilliseconds(125)),
                new LinearDoubleKeyFrame(.95, TimeSpan.FromMilliseconds(410)),
                new LinearDoubleKeyFrame(.3, duration) }
        };
        AddTransform(pulse, 0, ScaleTransform.ScaleXProperty);
        AddTransform(pulse.Clone(), 0, ScaleTransform.ScaleYProperty);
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

    private void RefreshDownloadBadge(string? lastStatus = null)
    {
        if (activeDownloads.Count > 0)
        {
            DownloadBadge.Background = (Brush)FindResource("Accent");
            DownloadBadgeText.Text = DownloadProgressText(activeDownloads.Values.Select(a => a.Progress));
            DownloadBadge.ToolTip = $"{activeDownloads.Count} 个下载任务正在进行";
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

    private void HideToTray()
    {
        if (CanAnimate && RenderCapability.Tier >= 0x10000 && !SystemParameters.IsRemoteSession)
        {
            try
            {
                trayTransition = new TrayTransition(ShellRoot, tray);
                trayTransition.Closed += (_, _) => trayTransition = null;
                trayTransition.Show();
            }
            catch (Exception ex)
            {
                AppLog.Write("托盘动画不可用", ex);
                trayTransition?.Close();
            }
        }
        Hide();
    }
}
