using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace ResourceManager.App;

public partial class ToolboxView : System.Windows.Controls.UserControl
{
    private sealed record Entry(string Id, string Label, string Status, string Detail, Brush Tint);
    private readonly Dictionary<string, PersonalReminder> reminders = [];
    private readonly Dictionary<string, DesktopMemo> memos = [];
    private readonly Dictionary<string, ReminderWindow> openReminders = [];
    private readonly Dictionary<string, MemoBar> bars = [];
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private NodeStore? store;
    private TimeProvider clock = TimeProvider.System;
    private Action<ReminderWindow> showReminder = null!;
    private Action<MemoBar> showBar = null!;
    private bool memoMode, selecting, stopped;
    private string? selected;
    private DateTime nextListUpdate;
    private DateTimeOffset Now => clock.GetLocalNow();
    private sealed record Form(string Title, string Text, DateTime? Date, string Time, bool Daily, string Times,
        bool Delay, string Minutes, bool Pin, bool Lock, bool Timed, int Transparency);
    private readonly Dictionary<(bool Memo, string? Id), Form> drafts = [];
    private readonly Dictionary<bool, string?> previousEntry = [];
    private Form? saved;
    private Form ReadForm() => new(TitleText.Text, Body.Text, Day.SelectedDate, At.Text, Repeat.IsChecked == true,
        Limit.Text, Delay.IsChecked == true, DelayMinutes.Text, Pinned.IsChecked == true, Locked.IsChecked == true,
        HasDeadline.IsChecked == true, (int)Transparency.Value);
    internal bool HasDrafts => drafts.Count > 0 || saved != null && ReadForm() != saved;
    private void KeepDraft()
    {
        if (saved == null) return;
        var form = ReadForm();
        if (form != saved) drafts[(memoMode, selected)] = form;
        previousEntry[memoMode] = selected;
    }

    public ToolboxView()
    {
        InitializeComponent();
        Transparency.ValueChanged += (_, _) => PreviewBar();
        timer.Tick += (_, _) => Tick();
        SizeChanged += (_, _) => FitBody();
        IsVisibleChanged += (_, _) =>
        {
            if (store == null) return;
            PreviewBar(!IsVisible);
            if (!IsVisible) return;
            if (selected == null && saved == ReadForm()) LoadEditor(null);
            RefreshEntries();
        };
    }

    private void PreviewBar(bool reset = false)
    {
        if (selected != null && bars.TryGetValue(selected, out var bar))
            bar.PreviewTransparency(reset ? bar.Memo.Transparency : (int)Transparency.Value);
    }

    internal void Start(NodeStore data, Action<ReminderWindow> display, Action<MemoBar> displayBar, TimeProvider time,
        bool automatic = true)
    {
        if (store != null) return;
        showReminder = display;
        showBar = displayBar;
        clock = time;
        try
        {
            foreach (var reminder in data.PersonalReminders()) reminders.Add(reminder.Id, reminder);
            foreach (var memo in data.DesktopMemos()) memos.Add(memo.Id, memo);
            store = data;
        }
        catch (Exception ex)
        {
            AppLog.Write("工具箱读取失败", ex);
            Status("无法读取本机工具箱，请检查资料目录。");
            IsEnabled = false;
            return;
        }
        LoadEditor(null);
        RefreshEntries();
        foreach (var memo in memos.Values.Where(m => m.Pinned).OrderByDescending(m => m.Left != null && m.Top != null))
        {
            try { SyncBar(memo); }
            catch (Exception ex) { AppLog.Write("恢复桌面备忘失败", ex); Status("部分桌面备忘未显示，可重新保存以恢复置顶。"); }
        }
        Tick();
        if (automatic) timer.Start();
    }

    internal void Stop()
    {
        stopped = true;
        timer.Stop();
        foreach (var window in openReminders.Values.ToArray()) window.Close();
        openReminders.Clear();
        foreach (var bar in bars.Values) bar.Retire();
        bars.Clear();
    }

    internal void Tick()
    {
        if (stopped || store == null) return;
        var now = Now;
        try
        {
            foreach (var bar in bars.Values) bar.RefreshTime(now.LocalDateTime);
            if (IsVisible && now.LocalDateTime >= nextListUpdate) RefreshEntries();
            if (openReminders.Count >= 2) return;
            var due = reminders.Values.Select(r => r.Due(now)).OfType<ScheduledNotice>()
                .Where(n => !openReminders.ContainsKey(n.Id)).OrderBy(n => n.ScheduledLocal).Take(2 - openReminders.Count).ToArray();
            foreach (var notice in due) Deliver(notice);
        }
        catch (Exception e) { AppLog.Write("本机提醒检查失败", e); }
    }

    private void Deliver(ScheduledNotice notice)
    {
        var window = new ReminderWindow("工具箱 · 仅本机", notice,
            _ => Task.FromResult(Respond(notice, true)), personal: true);
        openReminders.Add(notice.Id, window);
        window.Closing += (_, args) =>
        {
            if (stopped || window.Snoozed || !openReminders.ContainsKey(notice.Id)) return;
            if (!Respond(notice, false))
            {
                args.Cancel = true;
                window.ShowLibraryError("无法保存本机确认，请检查资料目录。");
            }
        };
        window.Closed += (_, _) => openReminders.Remove(notice.Id);
        try { showReminder(window); }
        catch { openReminders.Remove(notice.Id); throw; }
    }

    private bool Respond(ScheduledNotice notice, bool snooze)
    {
        if (!reminders.TryGetValue(notice.Id, out var current) || current.Due(Now) != notice) return !snooze;
        return TrySave(() =>
        {
            var next = current.Respond(notice, Now, snooze);
            store!.SaveReminder(next);
            reminders[notice.Id] = next;
            RefreshEntries();
            if (!memoMode && selected == notice.Id) UpdatePause(next);
        });
    }

    private void CloseDelivery(string id)
    {
        if (openReminders.Remove(id, out var popup)) popup.Close();
    }

    private void SyncBar(DesktopMemo memo)
    {
        if (!memo.Pinned)
        {
            if (bars.Remove(memo.Id, out var previous)) previous.Retire();
            return;
        }
        if (bars.TryGetValue(memo.Id, out var active))
        {
            active.UpdateMemo(memo, Now.LocalDateTime);
            return;
        }
        var bar = new MemoBar(memo, SaveBar, Now.LocalDateTime);
        if (memo.Left == null || memo.Top == null)
        {
            var area = SystemParameters.WorkArea;
            var rows = Math.Max(1, (int)((area.Height - 32) / 48));
            var cols = Math.Max(1, (int)((area.Width - 32) / (bar.Width + 8)));
            for (int n = 0; n < rows * cols; n++)
            {
                bar.Place(area.Right - 16 - bar.Width - (n / rows) * (bar.Width + 8), area.Top + 16 + n % rows * 48);
                if (!bars.Values.Any(b => Math.Abs(b.Top - bar.Top) < bar.Height && Math.Abs(b.Left - bar.Left) < bar.Width)) break;
            }
        }
        bars.Add(memo.Id, bar);
        try { showBar(bar); }
        catch { bars.Remove(memo.Id); bar.Retire(); throw; }
    }

    private void SaveBar(DesktopMemo memo)
    {
        if (stopped || !memos.TryGetValue(memo.Id, out var previous)) return;
        TrySave(() =>
        {
            store!.SaveMemo(memo);
            memos[memo.Id] = memo;
            SyncBar(memo);
            // A drag should never discard text or pin changes being edited in a form.
            if (memo.Locked != previous.Locked || memo.Pinned != previous.Pinned)
            {
                Form Update(Form form) => form with
                {
                    Pin = memo.Pinned == previous.Pinned ? form.Pin : memo.Pinned,
                    Lock = memo.Locked == previous.Locked ? form.Lock : memo.Locked
                };
                if (memoMode && selected == memo.Id && saved != null)
                {
                    var current = Update(ReadForm());
                    Pinned.IsChecked = current.Pin;
                    Locked.IsChecked = current.Lock;
                    saved = Update(saved);
                }
                if (drafts.TryGetValue((true, memo.Id), out var draft)) drafts[(true, memo.Id)] = Update(draft);
            }
            if (memoMode) { PreviewBar(); RefreshEntries(); }
        });
    }

    private bool TrySave(Action action)
    {
        try { action(); return true; }
        catch (Exception ex)
        {
            if (ex is not ArgumentException) AppLog.Write("工具箱保存失败", ex);
            Status(ex is ArgumentException ? ex.Message : "未能保存，请检查本机资料目录。");
            return false;
        }
    }

    private void Status(string text = "")
    {
        Feedback.Text = text;
        Feedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshEntries()
    {
        var now = Now.LocalDateTime;
        nextListUpdate = now.AddSeconds(30);
        Entry Describe(PersonalReminder item)
        {
            var status = item.Stopped ? "已停用" : item.Completed ? "已完成" :
                item.Due(Now) != null ? "待确认" : item.SnoozedUntil != null ? "已延时" : "下次";
            var timing = item.Next is { } next ? $"{status}  {next:yyyy-MM-dd HH:mm:ss}" : status;
            var repeat = item.Daily ? "每天" : "单次";
            return new(item.Id, item.Title, timing,
                $"{repeat}  ·  已确认 {item.Confirmed} / {(item.Limit == 0 ? "不限" : item.Limit)}",
                new SolidColorBrush(item.Next == null ? Color.FromRgb(142, 159, 184) : Color.FromRgb(44, 102, 210)));
        }
        var items = memoMode ? memos.Values.OrderByDescending(m => m.Pinned).ThenBy(m => m.Deadline ?? DateTime.MaxValue)
            .Select(m => new Entry(m.Id, m.Line, m.Deadline is { } end ?
                $"{(end <= now ? "已到期" : "截止")}  {end:yyyy-MM-dd HH:mm}" : "无截止时间",
                m.Pinned ? m.Locked ? "桌面置顶  ·  已锁定" : "桌面置顶" : "未置顶",
                new SolidColorBrush(MemoColors.For(m, now)))).ToArray() :
            reminders.Values.OrderBy(r => r.Next ?? DateTime.MaxValue).Select(Describe).ToArray();
        selecting = true;
        try
        {
            Entries.ItemsSource = items;
            Entries.SelectedItem = items.FirstOrDefault(x => x.Id == selected);
            Empty.Text = memoMode ? "还没有备忘录" : "还没有定时提醒";
            Empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { selecting = false; }
    }

    private void ChooseTool(object sender, RoutedEventArgs args)
    {
        if (memoMode == (sender == Memos)) return;
        KeepDraft();
        memoMode = sender == Memos;
        Reminders.Style = (Style)FindResource(memoMode ? "SoftAction" : "BlueAction");
        Memos.Style = (Style)FindResource(memoMode ? "BlueAction" : "SoftAction");
        NewEntry.Content = memoMode ? "＋ 新建备忘" : "＋ 新建提醒";
        LoadEditor(previousEntry.GetValueOrDefault(memoMode));
        RefreshEntries();
    }

    private void ChooseEntry(object sender, SelectionChangedEventArgs e)
    {
        if (selecting || Entries.SelectedItem is not Entry item || item.Id == selected) return;
        KeepDraft();
        LoadEditor(item.Id);
    }

    private void CreateEntry(object sender, RoutedEventArgs args)
    {
        if (selected == null && saved != ReadForm()) { Status("当前是新记录，请先保存或重置。"); return; }
        KeepDraft();
        LoadEditor(null);
        Entries.UnselectAll();
    }

    private void ResetEntry(object sender, RoutedEventArgs args) => LoadEditor(selected);

    private void FitBody() => Body.Height = memoMode ? (ActualHeight < 505 ? 115 : 200) : (ActualHeight < 505 ? 62 : 112);

    private void LoadEditor(string? id)
    {
        PreviewBar(true);
        Clock.Visibility = Visibility.Collapsed;
        EditPanel.Visibility = Visibility.Visible;
        selected = id;
        var reminder = id == null ? null : reminders.GetValueOrDefault(id);
        var memo = id == null ? null : memos.GetValueOrDefault(id);
        var name = memoMode ? "备忘" : "提醒";
        Heading.Text = (id == null ? "新建" : "编辑") + name;
        Save.Content = "保存" + name;
        Delete.Visibility = id != null ? Visibility.Visible : Visibility.Collapsed;
        TitleField.Visibility = RepeatFields.Visibility = memoMode ? Visibility.Collapsed : Visibility.Visible;
        PinFields.Visibility = memoMode ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = reminder?.Title ?? "";
        BodyLabel.Text = memoMode ? "备忘内容" : "提醒内容";
        FitBody();
        Body.Text = memo?.Text ?? reminder?.Message ?? "";
        TimeLabel.Visibility = memoMode ? Visibility.Collapsed : Visibility.Visible;
        HasDeadline.Visibility = PinFields.Visibility;
        HasDeadline.IsChecked = !memoMode || memo?.Deadline != null;
        Transparency.Value = memo?.Transparency ?? 0;
        SetDate(memo?.Deadline ?? reminder?.Start ?? Now.LocalDateTime.AddMinutes(memoMode ? 60 : 5));
        Repeat.IsChecked = reminder?.Daily == true;
        Limit.Text = (reminder?.Limit ?? 1).ToString();
        Delay.IsChecked = reminder?.SnoozeMinutes > 0;
        DelayMinutes.Text = reminder?.SnoozeMinutes > 0 ? reminder.SnoozeMinutes.ToString() : "10";
        Pinned.IsChecked = memo?.Pinned == true;
        Locked.IsChecked = memo?.Locked == true;
        UpdatePause(reminder);
        Editor.ScrollToTop();
        Confirming(false);
        Status();
        saved = ReadForm();
        if (drafts.Remove((memoMode, id), out var draft))
        {
            TitleText.Text = draft.Title;
            Body.Text = draft.Text;
            Day.SelectedDate = draft.Date;
            At.Text = draft.Time;
            Repeat.IsChecked = draft.Daily;
            Limit.Text = draft.Times;
            Delay.IsChecked = draft.Delay;
            DelayMinutes.Text = draft.Minutes;
            Pinned.IsChecked = draft.Pin;
            Locked.IsChecked = draft.Lock;
            HasDeadline.IsChecked = draft.Timed;
            Transparency.Value = draft.Transparency;
            Status("已恢复本次会话中未保存的内容。");
        }
        PreviewBar();
    }

    private void UpdatePause(PersonalReminder? item)
    {
        Pause.Visibility = item != null && !item.Completed ? Visibility.Visible : Visibility.Collapsed;
        Pause.Content = item?.Stopped == true ? "重新启用" : "停用";
    }

    private void SetDate(DateTime when)
    {
        Day.SelectedDate = when.Date;
        At.Text = when.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private void SetSoon(object sender, RoutedEventArgs args) => SetDate(Now.LocalDateTime.AddMinutes(5));
    private void ChangeRepeat(object sender, RoutedEventArgs args)
    {
        if (Limit != null) Limit.Text = Repeat.IsChecked == true ? "0" : "1";
    }

    private bool TryTime(out TimeOnly time) => TimeOnly.TryParseExact(At.Text.Trim(),
        ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private void OpenClock(object sender, RoutedEventArgs args)
    {
        if (!TryTime(out var time)) time = TimeOnly.FromDateTime(Now.LocalDateTime);
        EditPanel.Visibility = Visibility.Collapsed;
        Clock.Visibility = Visibility.Visible;
        void SelectNumber(System.Windows.Controls.ListBox list, int count, int selectedNumber)
        {
            list.ItemsSource ??= Enumerable.Range(0, count).Select(n => n.ToString("00", CultureInfo.InvariantCulture)).ToArray();
            list.SelectedIndex = selectedNumber;
            list.ScrollIntoView(list.SelectedItem);
        }
        SelectNumber(Hours, 24, time.Hour);
        SelectNumber(Minutes, 60, time.Minute);
        SelectNumber(Seconds, 60, time.Second);
        Hours.Focus();
    }

    private void CloseClock(object sender, RoutedEventArgs args)
    {
        if (sender == ApplyClock)
        {
            if (Hours.SelectedIndex < 0 || Minutes.SelectedIndex < 0 || Seconds.SelectedIndex < 0) return;
            At.Text = $"{Hours.SelectedItem}:{Minutes.SelectedItem}:{Seconds.SelectedItem}";
        }
        Clock.Visibility = Visibility.Collapsed;
        EditPanel.Visibility = Visibility.Visible;
        PickTime.Focus();
    }

    private void ClockKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) CloseClock(CancelClock, e);
        else if (e.Key == System.Windows.Input.Key.Enter && e.OriginalSource is not System.Windows.Controls.Button)
            CloseClock(ApplyClock, e);
        else return;
        e.Handled = true;
    }

    private DateTime ReadDate()
    {
        if (Day.SelectedDate == null || !TryTime(out var time))
            throw new ArgumentException("请选择日期并填写时间，例如 09:30 或 09:30:00。");
        return DateTime.SpecifyKind(Day.SelectedDate.Value.Date + time.ToTimeSpan(), DateTimeKind.Unspecified);
    }

    private void SaveEntry(object sender, RoutedEventArgs args) => SaveEditor(false);

    private void PersistMemo(DesktopMemo memo)
    {
        store!.SaveMemo(memo);
        memos[memo.Id] = memo;
        SyncBar(memo);
        if (memo.Pinned && memo.Locked && memo.Left == null && bars.TryGetValue(memo.Id, out var lockedBar))
        {
            var positioned = memo with { Left = lockedBar.Left, Top = lockedBar.Top };
            store.SaveMemo(positioned);
            memos[memo.Id] = positioned;
            lockedBar.UpdateMemo(positioned, Now.LocalDateTime);
        }
    }

    private void PersistReminder(PersonalReminder plan)
    {
        store!.SaveReminder(plan);
        CloseDelivery(plan.Id);
        reminders[plan.Id] = plan;
    }

    private void RemoveTool(bool memo, string id)
    {
        store!.DeleteTool(id);
        drafts.Remove((memo, id));
        if (previousEntry.GetValueOrDefault(memo) == id) previousEntry.Remove(memo);
        reminders.Remove(id);
        memos.Remove(id);
        CloseDelivery(id);
        if (bars.Remove(id, out var bar)) bar.Retire();
    }

    private void SaveEditor(bool enable)
    {
        if (store == null) return;
        TrySave(() =>
        {
            var isNew = selected == null;
            if (memoMode)
            {
                var previous = selected == null ? null : memos[selected];
                var memo = DesktopMemo.Save(previous, Body.Text, HasDeadline.IsChecked == true ? ReadDate() : null,
                    Now.LocalDateTime, Pinned.IsChecked == true, Locked.IsChecked == true, (int)Transparency.Value);
                PersistMemo(memo);
                selected = memo.Id;
            }
            else
            {
                int limit = 1, delay = 0;
                if (Repeat.IsChecked == true && (!int.TryParse(Limit.Text, out limit) || limit < 0))
                    throw new ArgumentException("总次数请填写非负整数，0 表示不限次数。");
                if (Delay.IsChecked == true && (!int.TryParse(DelayMinutes.Text, out delay) || delay <= 0))
                    throw new ArgumentException("延时请填写正整数分钟。");
                var previous = selected == null ? null : reminders[selected];
                var plan = PersonalReminder.Schedule(previous, TitleText.Text, Body.Text, ReadDate(), Repeat.IsChecked == true,
                    limit, delay, Now, enable);
                PersistReminder(plan);
                selected = plan.Id;
            }
            if (isNew) drafts.Remove((memoMode, null));
            LoadEditor(selected);
            RefreshEntries();
            if (Entries.SelectedItem != null) Entries.ScrollIntoView(Entries.SelectedItem);
            Status(!memoMode && reminders[selected].Stopped ? "改动已保存，提醒仍处于停用状态。" : "已保存到本机。");
            Tick();
        });
    }

    private void ToggleReminder(object sender, RoutedEventArgs args)
    {
        if (selected == null || !reminders.TryGetValue(selected, out var reminder)) return;
        if (reminder.Stopped) { SaveEditor(true); return; }
        TrySave(() =>
        {
            reminder = reminder with { Stopped = true, SnoozedUntil = null };
            store!.SaveReminder(reminder);
            reminders[reminder.Id] = reminder;
            CloseDelivery(reminder.Id);
            UpdatePause(reminder);
            RefreshEntries();
            Status("提醒已停用。重新启用前请选择新的首次时间。");
        });
    }

    private void Confirming(bool value)
    {
        Editor.IsEnabled = Delete.IsEnabled = !value;
        DeleteConfirm.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
    }
    private void AskDelete(object sender, RoutedEventArgs e) => Confirming(true);
    private void CancelDelete(object sender, RoutedEventArgs e) => Confirming(false);
    private void DeleteEntry(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || DeleteConfirm.Visibility != Visibility.Visible) return;
        TrySave(() =>
        {
            RemoveTool(memoMode, id);
            LoadEditor(null);
            RefreshEntries();
            Status("已删除。");
        });
    }
}
