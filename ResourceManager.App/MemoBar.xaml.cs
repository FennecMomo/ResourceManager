using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ResourceManager.Core;
using Color = System.Windows.Media.Color;

namespace ResourceManager.App;

internal static class MemoColors
{
    public static Color For(DesktopMemo memo, DateTime now) =>
        memo.Deadline == null ? Color.FromRgb(66, 115, 189) : Tint(memo.Urgency(now));

    public static Color Tint(double urgency)
    {
        var green = Color.FromRgb(28, 158, 112);
        var amber = Color.FromRgb(238, 167, 17);
        var red = Color.FromRgb(223, 54, 61);
        return urgency <= .5 ? Blend(green, amber, urgency * 2) : Blend(amber, red, urgency * 2 - 1);
    }

    private static Color Blend(Color a, Color b, double t)
    {
        byte Channel(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromRgb(Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    public static LinearGradientBrush Surface(Color color) => new(Blend(color, Colors.White, .75),
        Blend(color, Colors.White, .87), 0);
}

public partial class MemoBar : Window
{
    private readonly Action<DesktopMemo> save;
    private Color? last;
    private int transparency;

    internal void PreviewTransparency(int value)
    {
        transparency = Math.Clamp(value, 0, 80);
        Plate.Opacity = IsMouseOver ? 1 : 1 - transparency / 100.0;
    }
    internal DesktopMemo Memo { get; private set; }
    internal bool Retired { get; private set; }

    internal MemoBar(DesktopMemo item, Action<DesktopMemo> save, DateTime now)
    {
        this.save = save;
        Memo = item;
        InitializeComponent();
        MouseEnter += (_, _) => Plate.Opacity = 1;
        MouseLeave += (_, _) => PreviewTransparency(transparency);
        UpdateMemo(item, now);
        Closing += (_, args) =>
        {
            if (Retired) return;
            args.Cancel = true;
            // Closing from the system menu unpins without deleting the note.
            Dispatcher.InvokeAsync(() => { if (!Retired) RemovePin(this, new()); });
        };
    }

    internal void Retire()
    {
        if (Retired) return;
        Retired = true;
        Close();
    }

    internal void UpdateMemo(DesktopMemo item, DateTime now)
    {
        Memo = item;
        Message.Text = item.Line;
        PreviewTransparency(item.Transparency);
        MoveArea.ToolTip = item.Deadline is { } end ? $"{item.Text}\n截止 {end:yyyy-MM-dd HH:mm:ss}" : item.Text;
        MoveArea.Cursor = item.Locked ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeAll;
        LockButton.Content = item.Locked ? "解锁" : "锁定";
        LockButton.ToolTip = item.Locked ? "允许拖动" : "锁定当前位置";
        if (!MoveArea.IsDragging && item.Left.HasValue && item.Top.HasValue) Place(item.Left.Value, item.Top.Value);
        RefreshTime(now);
    }

    internal void RefreshTime(DateTime now)
    {
        var tint = MemoColors.For(Memo, now);
        Time.Visibility = Memo.Deadline == null ? Visibility.Collapsed : Visibility.Visible;
        Time.Text = Memo.Deadline is { } end ? (now >= end ? "已到期 " : "") + end.ToString("MM-dd HH:mm") : "";
        if (last == tint) return;
        last = tint;
        Plate.Background = MemoColors.Surface(tint);
        Plate.BorderBrush = Signal.Background = new SolidColorBrush(tint);
    }

    internal void Place(double x, double y)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var areas = System.Windows.Forms.Screen.AllScreens.Select(s =>
            new Rect(s.WorkingArea.X / dpi.DpiScaleX, s.WorkingArea.Y / dpi.DpiScaleY,
                s.WorkingArea.Width / dpi.DpiScaleX, s.WorkingArea.Height / dpi.DpiScaleY));
        var area = areas.MaxBy(a =>
        {
            var overlap = Rect.Intersect(a, new Rect(x, y, Width, Height));
            return overlap.IsEmpty ? 0 : overlap.Width * overlap.Height;
        });
        if (!area.IntersectsWith(new Rect(x, y, Width, Height))) area = SystemParameters.WorkArea;
        Left = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - Width));
        Top = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - Height));
    }

    private void MoveBar(object sender, DragDeltaEventArgs e)
    {
        if (!Memo.Locked) Place(Left + e.HorizontalChange, Top + e.VerticalChange);
    }

    private void FinishMove(object sender, DragCompletedEventArgs e)
    {
        if (!Memo.Locked && !e.Canceled) SavePosition(Memo);
        else if (Memo.Left is double x && Memo.Top is double y) Place(x, y);
    }

    private void SavePosition(DesktopMemo item) => save(item with { Left = Left, Top = Top });
    private void ToggleLock(object sender, RoutedEventArgs e) => SavePosition(Memo with { Locked = !Memo.Locked });
    private void RemovePin(object sender, RoutedEventArgs e) => SavePosition(Memo with { Pinned = false });
}
