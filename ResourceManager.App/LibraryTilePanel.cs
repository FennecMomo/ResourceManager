using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Size = System.Windows.Size;

namespace ResourceManager.App;

// Pixel scrolling with one row of overscan. Keep individual items in the ListBox
// so selection, keyboard navigation and ScrollIntoView use the actual catalog.
public sealed class LibraryTilePanel : VirtualizingPanel, IScrollInfo
{
    private const double RowHeight = 224;
    private int columns = 1, first, end;
    private double tileWidth;
    public event EventHandler? RangeChanged;
    public int First => first;
    public int End => end;

    private (int First, int End) Range(int count) => (
        Math.Max(0, (int)(VerticalOffset / RowHeight) - 1) * columns,
        Math.Min(count, ((int)Math.Ceiling((VerticalOffset + ViewportHeight) / RowHeight) + 1) * columns));

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null) return default;
        var width = double.IsFinite(available.Width) ? available.Width : 270;
        var height = double.IsFinite(available.Height) ? available.Height : RowHeight;
        var count = owner.Items.Count;
        columns = Math.Max(1, (int)(width / 178));
        tileWidth = Math.Min(270, Math.Floor(width / columns));
        var extent = Math.Ceiling((double)count / columns) * RowHeight;
        if (extent != ExtentHeight || width != ViewportWidth || height != ViewportHeight)
        {
            ExtentHeight = extent;
            ViewportWidth = width;
            ViewportHeight = height;
            VerticalOffset = Math.Clamp(VerticalOffset, 0, Math.Max(0, extent - height));
            ScrollOwner?.InvalidateScrollInfo();
        }

        var (start, stop) = Range(count);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(pos);
            if (index >= start && index < stop) continue;
            if (generator is IRecyclingItemContainerGenerator recycling) recycling.Recycle(pos, 1);
            else generator.Remove(pos, 1);
            RemoveInternalChildRange(i, 1);
        }
        if (start < stop)
        {
            var position = generator.GeneratorPositionFromIndex(start);
            using var scope = generator.StartAt(position, GeneratorDirection.Forward, true);
            for (int index = start; index < stop; index++)
            {
                var child = (UIElement)generator.GenerateNext(out var created);
                if (created || index - start >= children.Count || children[index - start] != child)
                {
                    InsertInternalChild(index - start, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(tileWidth, RowHeight));
            }
        }
        if (first != start || end != stop)
        {
            first = start;
            end = stop;
            RangeChanged?.Invoke(this, EventArgs.Empty);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = first + i;
            InternalChildren[i].Arrange(new Rect(index % columns * tileWidth,
                index / columns * RowHeight - VerticalOffset, tileWidth, RowHeight));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            first = end = 0;
            SetVerticalOffset(0);
        }
        else if (args.ItemUICount > 0 && args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
        {
            var position = args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move
                ? args.OldPosition : args.Position;
            RemoveInternalChildRange(position.Index, args.ItemUICount);
        }
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        var top = index / columns * RowHeight;
        if (top < VerticalOffset) SetVerticalOffset(top);
        else if (top + RowHeight > VerticalOffset + ViewportHeight)
            SetVerticalOffset(top + RowHeight - ViewportHeight);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null || ItemsControl.ContainerFromElement(owner, visual) is not { } child) return Rect.Empty;
        BringIndexIntoView(owner.ItemContainerGenerator.IndexFromContainer(child));
        return rectangle;
    }

    public void SetVerticalOffset(double value)
    {
        value = Math.Clamp(value, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (VerticalOffset == value || double.IsNaN(value)) return;
        VerticalOffset = value;
        ScrollOwner?.InvalidateScrollInfo();
        if (IsMeasureValid && ItemsControl.GetItemsOwner(this) is { } owner && Range(owner.Items.Count) == (first, end))
            InvalidateArrange();
        else InvalidateMeasure();
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double VerticalOffset { get; private set; }
    public double HorizontalOffset => 0;
    public void LineUp() => SetVerticalOffset(VerticalOffset - 32);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 32);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 96);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 96);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void SetHorizontalOffset(double value) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}
