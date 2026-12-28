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

    private static void DrawTool(FrameworkElement view, string name, int width, int height, string prefix = "toolbox-")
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
        using var output = File.Create(Path.Combine(Output, prefix + name + ".png"));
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
        Require(window.Tabs.SelectedItem == window.ToolboxTab && window.NavList.SelectedIndex == 9 &&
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
        CheckActionStates(tools.PickTime);
        tools.At.Text = "08:34:57";
        Click(tools.PickTime);
        await Dispatcher.Yield(DispatcherPriority.Background);
        DrawTool(root, "clock", 1010, 670);
        foreach (var list in new[] { tools.Hours, tools.Minutes, tools.Seconds })
        {
            var choice = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex);
            var box = (Border)choice.Template.FindName("Number", choice);
            var y = choice.TranslatePoint(new Point(), list).Y;
            Require(y >= -1 && y + choice.ActualHeight <= list.ActualHeight + 1 && box.Background == window.FindResource("BlueSurface"),
                "clock selection is visible when opening " + list.Name);
            var index = list.SelectedIndex;
            list.SelectedIndex = -1;
            SetVisualState(choice, UIElement.IsMouseOverProperty, true);
            Require(box.Background == window.FindResource("SoftSurface"), "clock hover " + list.Name);
            SetVisualState(choice, UIElement.IsMouseOverProperty, false);
            choice.IsEnabled = false;
            Require(box.Opacity < 1 && box.Background != window.FindResource("SoftSurface"), "clock leave and disable " + list.Name);
            choice.IsEnabled = true;
            list.SelectedIndex = index;
            Require(box.Opacity == 1 && box.Background == window.FindResource("BlueSurface"), "clock restored " + list.Name);
        }
        Require(tools.Clock.Visibility == Visibility.Visible && tools.EditPanel.Visibility == Visibility.Collapsed &&
            tools.Hours.SelectedIndex == 8 && tools.Minutes.SelectedIndex == 34 && tools.Seconds.SelectedIndex == 57,
            "time picker follows keyboard input");
        CheckActionStates(tools.ApplyClock);
        CheckActionStates(tools.CancelClock);
        tools.Seconds.SelectedIndex = 0;
        Click(tools.CancelClock);
        Require(tools.At.Text == "08:34:57", "cancel does not edit time");
        Click(tools.PickTime);
        tools.Hours.SelectedIndex = 9;
        tools.Minutes.SelectedIndex = 0;
        tools.Seconds.SelectedIndex = 5;
        Click(tools.ApplyClock);
        Require(tools.At.Text == "09:00:05" && tools.Clock.Visibility == Visibility.Collapsed, "picker applies all three components");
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
        Require(tools.HasDeadline.IsChecked == false && tools.TimeFields.Visibility == Visibility.Collapsed &&
            !tools.Transparency.IsEnabled, "default memo is untimed without pin opacity controls enabled");
        Toggle(tools.HasDeadline);
        root.UpdateLayout();
        Click(tools.PickTime);
        Click(tools.ApplyClock);
        Toggle(tools.Pinned);
        root.UpdateLayout();
        var track = (Track)tools.Transparency.Template.FindName("PART_Track", tools.Transparency);
        var handle = track.Thumb;
        var dot = (Border)handle.Template.FindName("Dot", handle);
        var background = dot.Background;
        SetVisualState(handle, UIElement.IsMouseOverProperty, true);
        Require(dot.Background != background, "slider responds to hover");
        SetVisualState(handle, Thumb.IsDraggingProperty, true);
        Require(dot.Background == window.FindResource("BlueSurface"), "slider responds to drag");
        SetVisualState(handle, Thumb.IsDraggingProperty, false);
        SetVisualState(handle, UIElement.IsMouseOverProperty, false);
        tools.Pinned.IsChecked = false;
        Require(dot.Background == background && track.Opacity < 1, "slider disabled when not pinned");
        tools.Pinned.IsChecked = true;
        Require(track.Opacity == 1 && track.Maximum == 80, "slider reenabled");
        tools.Transparency.Value = 35;
        Click(tools.Save);
        var memo = store.DesktopMemos().Single();
        var bar = bars.Single();
        DrawTool((FrameworkElement)bar.Content, "green", 458, 44);
        Require(memo.Transparency == 35 && bar.Plate.Opacity == .65, "transparency applies to pinned strip");
        tools.Transparency.Value = 60;
        Require(bar.Plate.Opacity == .4 && store.DesktopMemos().Single().Transparency == 35, "preview does not overwrite saved setting");
        Click(tools.Reset);
        Require(bar.Plate.Opacity == .65, "reset restores saved opacity");
        bar.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
        Require(bar.Plate.Opacity == 1, "hover makes translucent memo readable");
        bar.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
        Require(bar.Plate.Opacity == .65, "leaving restores translucency");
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
        tools.At.Text = "bad";
        tools.Transparency.Value = 50;
        tools.Pinned.IsChecked = true;
        Click(tools.Save);
        Require(bars.Count == 2 && bars[1].Top != bars[0].Top, "separate memo placement");
        Require(bars[1].Memo.Deadline == null && bars[1].Time.Visibility == Visibility.Collapsed &&
            bars[1].Plate.Opacity == .5 && bars[0].Plate.Opacity == .65, "no date required and opacity is per entry");
        bars[1].RefreshTime(clock.Current.LocalDateTime.AddYears(5));
        Require(bars[1].Time.Text.Length == 0 && ((SolidColorBrush)bars[1].Signal.Background).Color.B > 155, "undated memo never expires");
        DrawTool(root, "memos", 1010, 670);
        tools.HasDeadline.IsChecked = true;
        Click(tools.Soon);
        Click(tools.Save);
        DrawTool(root, "timed", 1010, 670);
        Require(bars[1].Memo.Deadline.HasValue && tools.Editor.ScrollableHeight == 0, "optional deadline fits compact editor");
        tools.HasDeadline.IsChecked = false;
        Click(tools.Save);
        Require(store.DesktopMemos().First().Deadline == null, "removing deadline persists");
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
        Require(bars.Count == 3 && bars.Last().Memo.Locked && bars.Last().Top == moved.Top && bars.Last().Plate.Opacity == .65 && dialogs.Count == 6,
            "client restart restores locked memo position and outstanding reminder");
        Click(dialogs.Last().DismissButton);
        restarted.Stop();
        Require(!window.IsVisible && dialogs.All(w => !w.IsVisible) && bars.All(w => !w.IsVisible), "no desktop window or focus in isolated test");
    }
}
