using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Size = System.Windows.Size;

namespace ResourceManager.App;

// The real window hides immediately. This short-lived, click-through surface
// renders only our WPF content and never takes focus or captures the desktop.
internal sealed class TrayTransition : Window
{
    private readonly TrayScene scene;
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new(DispatcherPriority.Render)
        { Interval = TimeSpan.FromMilliseconds(16) };

    internal TrayTransition(FrameworkElement root, WinForms.NotifyIcon icon)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = ShowInTaskbar = IsHitTestVisible = Focusable = false;
        var dpi = VisualTreeHelper.GetDpi(root);
        var screen = root.PointToScreen(new Point());
        var origin = new Point(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY);
        var source = new Rect(origin, root.RenderSize);
        var target = NotificationPoint(icon, dpi);
        var bounds = Rect.Union(source, new Rect(target.X - 42, target.Y - 42, 84, 84));
        // Bound the transparent surface on wide multi-monitor desktops.
        if (bounds.Width * bounds.Height * dpi.DpiScaleX * dpi.DpiScaleY > 10_000_000)
        {
            bounds = source;
            target = new Point(bounds.Right - 32, bounds.Bottom - 32);
        }
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
        source.Offset(-Left, -Top);
        scene = new TrayScene(bounds.Size, source, target - new Vector(Left, Top), Snapshot(root));
        Content = scene;
        timer.Tick += Advance;
        Loaded += (_, _) => { clock.Start(); timer.Start(); };
        Closed += (_, _) => { timer.Stop(); timer.Tick -= Advance; };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int exStyle = -20, transparent = 0x20, noActivate = 0x08000000, toolWindow = 0x80;
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, exStyle, GetWindowLong(handle, exStyle) | transparent | noActivate | toolWindow);
    }

    private void Advance(object? sender, EventArgs e)
    {
        var fraction = clock.Elapsed.TotalMilliseconds / 480;
        if (fraction >= 1) Close();
        else scene.Seek(fraction);
    }

    internal static BitmapSource Snapshot(FrameworkElement root)
    {
        var scale = Math.Min(1, 1440 / root.ActualWidth);
        var frame = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale),
            (int)Math.Ceiling(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var content = new DrawingVisual();
        using (var dc = content.RenderOpen())
        {
            var rect = new Rect(root.RenderSize);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, rect);
            dc.DrawRectangle(new VisualBrush(root), null, rect);
        }
        frame.Render(content);
        frame.Freeze();
        return frame;
    }

    private static Point NotificationPoint(WinForms.NotifyIcon icon, DpiScale dpi)
    {
        // WinForms does not expose the native icon identity. If the runtime
        // changes or Explorer hides the icon, use the notification area.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(WinForms.NotifyIcon);
        if (type.GetField("_window", flags)?.GetValue(icon) is WinForms.NativeWindow window &&
            type.GetField("_id", flags)?.GetValue(icon) is uint id && window.Handle != 0)
        {
            var key = new IconIdentifier { Size = Marshal.SizeOf<IconIdentifier>(), Handle = window.Handle, Id = id };
            if (Shell_NotifyIconGetRect(ref key, out var rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
                return new Point((rect.Left + rect.Right) / (2 * dpi.DpiScaleX), (rect.Top + rect.Bottom) / (2 * dpi.DpiScaleY));
        }
        var taskBar = FindWindow("Shell_TrayWnd", null);
        if (taskBar != 0 && GetWindowRect(FindWindowEx(taskBar, 0, "TrayNotifyWnd", null), out var area))
            return new Point((area.Left + area.Right) / (2 * dpi.DpiScaleX), (area.Top + area.Bottom) / (2 * dpi.DpiScaleY));
        var work = SystemParameters.WorkArea;
        return new Point(work.Right - 120, work.Bottom - 8);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier { public int Size; public nint Handle; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier key, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string name, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string name, string? title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint handle, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint handle, int index, int value);
}

internal sealed class TrayScene : Grid
{
    private const int Columns = 30, Rows = 20;
    private readonly MeshGeometry3D mesh = new();
    private readonly (Vector Offset, double Distance)[] points = new (Vector, double)[(Columns + 1) * (Rows + 1)];
    private readonly Point sink;
    private readonly Viewport3D surface = new();
    private readonly Border halo;
    private readonly ScaleTransform haloScale = new();

    internal TrayScene(Size size, Rect source, Point target, BitmapSource frame)
    {
        Width = size.Width;
        Height = size.Height;
        sink = target;
        surface.Camera = new OrthographicCamera(new Point3D(Width / 2, Height / 2, 1),
            new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), Width);
        var radius = Math.Max(1, new[] { source.TopLeft, source.BottomLeft, source.TopRight, source.BottomRight }
            .Max(p => (p - target).Length));
        for (int y = 0, i = 0; y <= Rows; y++)
        for (int x = 0; x <= Columns; x++, i++)
        {
            double u = (double)x / Columns, v = (double)y / Rows;
            var delta = new Point(source.Left + source.Width * u, source.Top + source.Height * v) - target;
            points[i] = (delta, delta.Length / radius);
            mesh.TextureCoordinates.Add(new Point(u, v));
            if (x == 0 || y == 0) continue;
            var above = i - Columns - 1;
            mesh.TriangleIndices.Add(above - 1); mesh.TriangleIndices.Add(i - 1); mesh.TriangleIndices.Add(i);
            mesh.TriangleIndices.Add(above - 1); mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(above);
        }
        surface.Children.Add(new ModelVisual3D { Content = new AmbientLight(Colors.White) });
        var material = new DiffuseMaterial(new ImageBrush(frame));
        surface.Children.Add(new ModelVisual3D { Content = new GeometryModel3D(mesh, material) { BackMaterial = material } });
        Children.Add(surface);
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(Color.FromRgb(11, 24, 65), .24));
        glow.GradientStops.Add(new GradientStop(Color.FromRgb(117, 208, 255), .34));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(180, 40, 103, 217), .46));
        glow.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        halo = new Border
        {
            Width = 76, Height = 76, Background = glow,
            RenderTransformOrigin = new Point(.5, .5), RenderTransform = haloScale
        };
        Canvas.SetLeft(halo, sink.X - 38);
        Canvas.SetTop(halo, sink.Y - 38);
        Children.Add(new Canvas { Children = { halo } });
        Seek(0);
    }

    internal void Seek(double progress)
    {
        // Near corners curl in first. Far corners follow, so the silhouette
        // narrows progressively instead of scaling a rigid rectangle.
        var positions = new Point3DCollection(points.Length);
        foreach (var (offset, distance) in points)
        {
            var t = Math.Clamp((progress - .25 * distance) / .75, 0, 1);
            var pull = t * t * (3 - 2 * t);
            // Keep the twist within the overlay, including on maximized windows.
            var margin = offset.Y < 0 ? Width - sink.X : sink.X;
            var room = Math.Max(0, margin - offset.X * (1 - pull));
            var twist = pull * pull * Math.Abs(offset.Y) * (1 - pull);
            var turn = pull * pull * room / Math.Max(1, room + twist);
            var (sin, cos) = Math.SinCos(turn);
            positions.Add(new Point3D(sink.X + (offset.X * cos - offset.Y * sin) * (1 - pull),
                Height - sink.Y - (offset.X * sin + offset.Y * cos) * (1 - pull), 0));
        }
        mesh.Positions = positions;
        surface.Opacity = Math.Clamp((1 - progress) * 5, 0, 1);
        halo.Opacity = Math.Clamp(Math.Min(progress, 1 - progress) * 6, 0, 1);
        haloScale.ScaleX = haloScale.ScaleY = Math.Sin(progress * Math.PI);
    }
}
