using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace ResourceManager.App;

// Keep the user's draft separate from the committed value. Partial input filters
// both the open choices and the gallery. Selecting a choice restores exact matching.
public sealed class LibraryPicker : ComboBox
{
    private TextBox? input;
    private string[] options = [];
    private string? committed;
    private bool changing;
    private bool composing;
    private int editVersion;
    private HashSet<string>? candidates;

    public bool IncludeAll { get; set; } = true;
    public string Query { get; private set; } = "";
    public string? Value => Query.Length == 0 && SelectedItem is string { Length: > 0 } value ? value : null;
    public bool HasFilter => Value != null || Query.Length > 0;
    public event RoutedEventHandler? FilterChanged;

    public LibraryPicker()
    {
        IsEditable = true;
        IsTextSearchEnabled = false;
        StaysOpenOnEdit = true;
        IsSynchronizedWithCurrentItem = false;
        AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(CompositionStarted), true);
        AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, new TextCompositionEventHandler(CompositionStarted), true);
        AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(CompositionCompleted), true);
    }

    public override void OnApplyTemplate()
    {
        if (input != null) input.TextChanged -= InputChanged;
        base.OnApplyTemplate();
        input = GetTemplateChild("PART_EditableTextBox") as TextBox;
        if (input != null) input.TextChanged += InputChanged;
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is ComboBoxItem choice) choice.Tag = Tag;
    }

    internal void SetOptions(IEnumerable<string> values, bool reset = false)
    {
        var next = values.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase);
        options = (IncludeAll ? next.Prepend("") : next).ToArray();
        if (!reset && Query.Length != 0)
        {
            Filter(Query, false);
            return;
        }
        SelectValue(reset ? null : Value);
    }

    internal void SelectValue(string? value, bool selectedByControl = false)
    {
        var selected = options.FirstOrDefault(s => s.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? options.FirstOrDefault();
        var notify = selectedByControl || Query.Length != 0 || !Equals(selected, SelectedItem);
        changing = true;
        try
        {
            ++editVersion;
            Query = "";
            candidates = null;
            committed = selected;
            if (!ReferenceEquals(ItemsSource, options)) ItemsSource = options;
            SelectedItem = selected;
            Text = selected ?? "";
        }
        finally { changing = false; }
        if (notify) NotifyFilter();
    }

    private void NotifyFilter() => FilterChanged?.Invoke(this, new RoutedEventArgs());

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (changing) { base.OnSelectionChanged(e); return; }
        var current = SelectedItem as string;
        changing = true;
        try { base.OnSelectionChanged(e); }
        finally { changing = false; }
        if (current == null) return;
        SelectValue(current, selectedByControl: true);
    }

    private void CompositionStarted(object sender, TextCompositionEventArgs e) => composing = true;
    private void CompositionCompleted(object sender, TextCompositionEventArgs e)
    {
        if (!composing) return;
        composing = false;
        var version = editVersion;
        Dispatcher.InvokeAsync(() =>
        {
            if (version == editVersion && !composing && input != null) ApplyText();
        }, DispatcherPriority.Background);
    }

    private void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (!changing && !composing) ApplyText();
    }

    private void ApplyText()
    {
        if (input == null || changing || input.Text == Query && SelectedItem == null) return;
        if (SelectedItem is string value && value == input.Text && Query.Length == 0) return;
        Filter(input.Text, true);
    }

    private void Filter(string text, bool open)
    {
        if (string.IsNullOrWhiteSpace(text)) text = "";
        var version = ++editVersion;
        var caret = input?.CaretIndex ?? text.Length;
        var search = new ChineseSearch(text.Trim().TrimStart('#', '＃'));
        var filtered = text.Length == 0 ? options :
            options.Where(s => s.Length == 0 || search.Matches(s)).ToArray();
        changing = true;
        try
        {
            Query = text;
            candidates = text.Length == 0 ? null : filtered.ToHashSet(StringComparer.OrdinalIgnoreCase);
            SelectedIndex = -1;
            ItemsSource = filtered;
            if (text.Length == 0 && IncludeAll) SelectedIndex = 0;
            Text = text;
            if (input != null)
            {
                if (input.Text != text) input.Text = text;
                input.CaretIndex = Math.Min(caret, text.Length);
            }
        }
        finally { changing = false; }
        if (open && IsLoaded && IsKeyboardFocusWithin && !IsDropDownOpen)
        {
            IsDropDownOpen = true;
            Dispatcher.InvokeAsync(() =>
            {
                if (input != null && version == editVersion && !composing && input.Text == text)
                    input.Select(Math.Min(caret, text.Length), 0);
            }, DispatcherPriority.Input);
        }
        NotifyFilter();
    }

    internal bool Includes(string value) => candidates?.Contains(value) ??
        (Value == null || value.Equals(Value, StringComparison.OrdinalIgnoreCase));

    internal bool IncludesAny(string[]? values) => !HasFilter || values != null && values.Any(Includes);

    internal bool AcceptText()
    {
        if (Query.Length == 0) return false;
        var choices = Items.Cast<string>().Where(s => s.Length != 0);
        // Respect explicit keyboard navigation before falling back to an exact or first match.
        var target = choices.FirstOrDefault(s => ItemContainerGenerator.ContainerFromItem(s) is ComboBoxItem { IsHighlighted: true })
            ?? choices.FirstOrDefault(s => s.Equals(Query.Trim(), StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
        if (target == null) return false;
        SelectValue(target);
        IsDropDownOpen = false;
        return true;
    }

    internal bool HandleFilterKey(Key key)
    {
        if (composing || Query.Length == 0) return false;
        if (key == Key.Enter) return AcceptText();
        if (key != Key.Escape) return false;
        SelectValue(committed);
        IsDropDownOpen = false;
        return true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (HandleFilterKey(e.Key)) e.Handled = true;
        else base.OnPreviewKeyDown(e);
    }
}
