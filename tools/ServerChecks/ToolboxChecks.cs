using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private sealed class ToolboxTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current = now;
        public override DateTimeOffset GetUtcNow() => Current.ToUniversalTime();
    }

    private static void DrawTool(FrameworkElement view, string name, int width, int height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        if (view.Parent is Window host && host.Background != null)
        {
            var background = new DrawingVisual();
            using (var context = background.RenderOpen()) context.DrawRectangle(host.Background, null, new Rect(0, 0, width, height));
            image.Render(background);
        }
        image.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(Output, "toolbox-" + name + ".png"));
        encoder.Save(output);
    }

    private static async Task CheckToolbox(MainWindow window, NodeStore store)
    {
        var clock = new ToolboxTime(new DateTimeOffset(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Local)));
        var dialogs = new List<ReminderWindow>();
        var bars = new List<MemoBar>();
        var tools = window.Tools;
        var root = (FrameworkElement)window.Content;
        tools.Start(store, dialogs.Add, bars.Add, clock, false);
        window.NavList.SelectedValue = "10";
        Require(window.Tabs.SelectedItem == window.ToolboxTab && window.NavList.SelectedIndex == 8 &&
            window.PageTitleText.Text == "工具箱", "toolbox follows settings, stable page id");
        void Click(Button button)
        {
            if (!button.IsEnabled || button.Visibility != Visibility.Visible) throw new Exception("unavailable " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            root.UpdateLayout();
        }
        void Step(TimeSpan span) { clock.Current += span; tools.Tick(); }
        void Toggle(CheckBox check)
        {
            var box = (Border)check.Template.FindName("Box", check);
            var normal = box.BorderBrush;
            SetVisualState(check, UIElement.IsMouseOverProperty, true);
            Require(normal != box.BorderBrush && box.Background is GradientBrush, check.Name + " hover");
            SetVisualState(check, ButtonBase.IsPressedProperty, true);
            Require(box.Opacity < 1, check.Name + " pressed");
            SetVisualState(check, ButtonBase.IsPressedProperty, false);
            SetVisualState(check, UIElement.IsMouseOverProperty, false);
            check.IsChecked = true;
            Require(box.Opacity == 1 && box.BorderBrush == normal && ((FrameworkElement)check.Template.FindName("Mark", check)).Visibility == Visibility.Visible,
                check.Name + " checked and released");
        }
        DrawTool(root, "new", 1010, 670);
        await Dispatcher.Yield(DispatcherPriority.Background);
        var active = (ListBoxItem)window.NavList.SelectedItem;
        var faceNav = (Border)active.Template.FindName("NavBorder", active);
        var marker = (Border)active.Template.FindName("NavMarker", active);
        Require(faceNav.Background == window.FindResource("SelectionSurface") && marker.Visibility == Visibility.Visible,
            "selected navigation uses its own highlight and marker");
        window.NavList.SelectedValue = "6";
        root.UpdateLayout();
        var idle = faceNav.Background;
        SetVisualState(active, UIElement.IsMouseOverProperty, true);
        Require(faceNav.Background == window.FindResource("SoftSurface") && marker.Visibility == Visibility.Collapsed,
            "hover cannot look like the current page");
        SetVisualState(active, UIElement.IsMouseOverProperty, false);
        active.IsEnabled = false;
        Require(faceNav.Background == idle && faceNav.Opacity < 1, "pointer leave and disable");
        active.IsEnabled = true;
        window.NavList.SelectedValue = "10";
        root.UpdateLayout();
        Require(faceNav.Opacity == 1 && marker.Visibility == Visibility.Visible, "navigation restores after reenable");
        Require(tools.Body.Background is LinearGradientBrush { MappingMode: BrushMappingMode.Absolute } inset &&
            inset.EndPoint.Y <= 4 && tools.TitleText.Background == inset, "large and small inputs have equal shallow inset");
        CheckActionStates(tools.Save);
        CheckActionStates(tools.NewEntry);
        CheckActionStates(tools.Reset);
        CheckActionStates(tools.Soon);
        CheckActionStates(tools.Memos);
        Click(tools.Save);
        Require(store.PersonalReminders().Length == 0 && tools.Feedback.Visibility == Visibility.Visible, "empty plan rejected");
        Require(!tools.HasDrafts, "blank editor will not block client update");
        tools.TitleText.Text = "未保存的标题";
        Click(tools.Memos);
        var blocked = await window.HandleLocalControlAsync(new(1, "shutdown", Environment.ProcessId), default);
        Require(!blocked.Success && blocked.Error == "unsaved_settings" && blocked.AfterResponse == null &&
            (string?)typeof(MainWindow).GetMethod("AgentExitBlocker", Private)!.Invoke(window, null) == "unsaved_settings",
            "unsaved hidden draft prevents control and MCP shutdown");
        tools.Body.Text = "未保存备忘";
        Click(tools.Reminders);
        Require(tools.TitleText.Text == "未保存的标题" && tools.HasDrafts, "reminder draft survives tool switching");
        Click(tools.Reset);
        Click(tools.Memos);
        Require(tools.Body.Text == "未保存备忘", "memo draft restored independently");
        Click(tools.Reset);
        Click(tools.Reminders);
        Require(!tools.HasDrafts, "reset clears draft guard");
        tools.TitleText.Text = "整理试装记录";
        tools.Body.Text = "汇总工站的装配问题，记录调整结果。";
        Toggle(tools.Repeat);
        Toggle(tools.Delay);
        tools.Limit.Text = "3";
        tools.DelayMinutes.Text = "10";
        tools.At.Text = "09:00:05";
        Click(tools.Save);
        var first = store.PersonalReminders().Single();
        Require(first.Daily && first.SnoozeMinutes == 10 && first.Limit == 3 && dialogs.Count == 0, "daily schedule waits until due");
        DrawTool(root, "plan", 1010, 670);
        Require(tools.Save.ActualWidth > 60 && tools.Limit.IsEnabled && tools.DelayMinutes.IsEnabled, "plan inputs accessible");
        CheckActionStates(tools.Pause);
        CheckActionStates(tools.Delete);
        Require(tools.Editor.ScrollableHeight == 0, "all schedule fields fit in compact window");
        Step(TimeSpan.FromSeconds(5));
        tools.Tick();
        Require(dialogs.Count == 1 && dialogs[0].SentText.Text.Contains("本机时间 2026-12-20 09:00:05") && !dialogs[0].ShowActivated &&
            dialogs[0].Topmost, "one nonactivating local reminder at the exact second");
        DrawTool((FrameworkElement)dialogs[0].Content, "notice", 480, 320);
        CheckActionStates(dialogs[0].SnoozeButton);
        CheckActionStates(dialogs[0].DismissButton);
        Click(dialogs[0].SnoozeButton);
        await Dispatcher.Yield(DispatcherPriority.Background);
        var snoozed = new NodeStore(store.DataDirectory).PersonalReminders().Single();
        Require(snoozed.SnoozedUntil == clock.Current.AddMinutes(10) && snoozed.Confirmed == 0 &&
            snoozed.Due(clock.Current.AddMinutes(9)) == null, "snooze survives reopening and does not confirm");
        Step(TimeSpan.FromMinutes(10));
        Require(dialogs.Count == 2, "snooze returns on time");
        Click(dialogs.Last().DismissButton);
        Require(store.PersonalReminders().Single().Confirmed == 1, "dismiss confirms one occurrence");
        Step(TimeSpan.FromDays(3));
        Click(dialogs.Last().DismissButton);
        tools.Tick();
        Click(dialogs.Last().DismissButton);
        tools.Tick();
        Require(store.PersonalReminders().Single().Completed && dialogs.Count == 4, "offline catch-up stops at the daily limit");
        Click(tools.NewEntry);
        tools.TitleText.Text = "确认装配尺寸";
        tools.Body.Text = "检查安装支架和底板孔距";
        Click(tools.Save);
        Click(tools.Pause);
        Step(TimeSpan.FromHours(2));
        Require(dialogs.Count == 4 && store.PersonalReminders().Count(x => x.Stopped) == 1, "stopped notice not shown");
        Click(tools.Pause);
        Require(tools.Feedback.Text.Contains("时间") && store.PersonalReminders().Any(x => x.Stopped), "resume requires new future time");
        Click(tools.Soon);
        Click(tools.Pause);
        Step(TimeSpan.FromMinutes(5));
        Require(dialogs.Count == 5 && dialogs.Last().SnoozeButton.Visibility == Visibility.Collapsed, "one-off reenabled without snooze");
        Click(tools.Memos);
        tools.Body.Text = "核对机器人底座定位孔\n坐标和工装图一致";
        DrawTool(root, "editing", 1260, 820);
        Require(!tools.Locked.IsEnabled && tools.Locked.Opacity < 1, "position lock disabled until pinned");
        Toggle(tools.Pinned);
        Click(tools.Save);
        var memo = store.DesktopMemos().Single();
        var bar = bars.Single();
        DrawTool((FrameworkElement)bar.Content, "green", 458, 44);
        var green = ((SolidColorBrush)bar.Signal.Background).Color;
        Require(bar.Topmost && !bar.ShowActivated && !bar.Message.Text.Contains('\n') && memo.Pinned &&
            green.G > green.R && bar.Plate.Background is LinearGradientBrush, "pinned memo is a green single-line strip");
        void Move(MemoBar moving)
        {
            moving.MoveArea.RaiseEvent(new DragDeltaEventArgs(-80, 60) { RoutedEvent = Thumb.DragDeltaEvent });
            moving.MoveArea.RaiseEvent(new DragCompletedEventArgs(-80, 60, false) { RoutedEvent = Thumb.DragCompletedEvent });
        }
        var original = bar.Top;
        Move(bar);
        var moved = store.DesktopMemos().Single();
        Require(moved.Top == bar.Top && moved.Top != original && moved.Left == bar.Left, "drag saves final coordinates");
        var face = (Border)bar.LockButton.Template.FindName("Face", bar.LockButton);
        var border = face.BorderBrush;
        SetVisualState(bar.LockButton, UIElement.IsMouseOverProperty, true);
        Require(face.BorderBrush != border, "lock hover");
        SetVisualState(bar.LockButton, ButtonBase.IsPressedProperty, true);
        Require(face.Opacity < 1, "lock pressed");
        SetVisualState(bar.LockButton, ButtonBase.IsPressedProperty, false);
        SetVisualState(bar.LockButton, UIElement.IsMouseOverProperty, false);
        Require(face.Opacity == 1 && face.BorderBrush == border, "lock released");
        Click(bar.LockButton);
        Move(bar);
        Require(bar.Top == moved.Top && bar.Left == moved.Left && tools.Locked.IsChecked == true, "locked memo resists drag");
        Step(TimeSpan.FromMinutes(30));
        DrawTool((FrameworkElement)bar.Content, "amber", 458, 44);
        var amber = ((SolidColorBrush)bar.Signal.Background).Color;
        Require(amber.R > 200 && amber.G > 140, "midpoint amber");
        Step(TimeSpan.FromMinutes(30));
        DrawTool((FrameworkElement)bar.Content, "red", 458, 44);
        var red = ((SolidColorBrush)bar.Signal.Background).Color;
        Require(red.R > 200 && red.G < 90 && bar.Time.Text.Contains("已到期"), "deadline red");
        Click(tools.NewEntry);
        tools.Body.Text = "复查仿真导出清单";
        tools.Pinned.IsChecked = true;
        Click(tools.Save);
        Require(bars.Count == 2 && bars[1].Top != bars[0].Top, "separate memo placement");
        DrawTool(root, "memos", 1010, 670);
        Toggle(tools.Locked);
        Click(tools.Save);
        var lockedFromEditor = store.DesktopMemos().First();
        Require(lockedFromEditor.Locked && lockedFromEditor.Top == bars[1].Top && lockedFromEditor.Left == bars[1].Left,
            "lock in editor saves exact position");
        tools.Body.Text += "（待保存）";
        Click(tools.Reminders);
        Click(bars[1].Unpin);
        Click(tools.Memos);
        Require(tools.Pinned.IsChecked == false && tools.Body.Text.EndsWith("（待保存）"), "unpin merges with hidden draft");
        Click(tools.Reset);
        Require(bars[1].Retired && store.DesktopMemos().Length == 2 && !store.DesktopMemos().First().Pinned, "unpin retains note");
        Click(tools.Delete);
        CheckActionStates(tools.ConfirmDelete);
        CheckActionStates(tools.Keep);
        Click(tools.Keep);
        Require(store.DesktopMemos().Length == 2, "delete confirmation can be canceled");
        Click(tools.Delete);
        Click(tools.ConfirmDelete);
        Require(store.DesktopMemos().Single().Id == memo.Id, "confirmed removal only deletes selected note");
        tools.Stop();
        Require(!tools.HasDrafts, "completed edits no longer block update");
        Require(bar.Retired && store.PersonalReminders().Count(r => r.Confirmed == 0) == 1, "exit closes strips and does not confirm pending alerts");
        var restarted = new ToolboxView();
        restarted.Start(new NodeStore(store.DataDirectory), dialogs.Add, bars.Add, clock, false);
        Require(bars.Count == 3 && bars.Last().Memo.Locked && bars.Last().Top == moved.Top && dialogs.Count == 6,
            "client restart restores locked memo position and outstanding reminder");
        Click(dialogs.Last().DismissButton);
        restarted.Stop();
        Require(!window.IsVisible && dialogs.All(w => !w.IsVisible) && bars.All(w => !w.IsVisible), "no desktop window or focus in isolated test");
    }
}
