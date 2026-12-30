using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static void CheckTextOrigin(TextBox input, TextBlock hint)
    {
        input.Clear();
        var host = (FrameworkElement)input.Parent;
        var size = new Size(375, 40);
        void Layout()
        {
            host.Measure(size);
            host.Arrange(new Rect(size));
            host.UpdateLayout();
        }
        Layout();
        var pos = hint.TranslatePoint(new Point(), input);
        var center = pos.Y + hint.ActualHeight / 2;
        var initial = input.GetRectFromCharacterIndex(0);
        input.Text = "测试";
        Layout();
        var typed = input.GetRectFromCharacterIndex(0);
        Console.WriteLine($"origin {input.Name} hint {pos.X:F1},{center:F1} empty {initial.X:F1},{initial.Y + initial.Height / 2:F1} text {typed.X:F1},{typed.Y + typed.Height / 2:F1}");
        bool Aligned(Rect rect) => !rect.IsEmpty && Math.Abs(rect.X - pos.X) <= 1 &&
            Math.Abs(rect.Y + rect.Height / 2 - center) <= 1;
        Require(Aligned(initial) && Aligned(typed) && hint.Visibility == Visibility.Collapsed,
            input.Name + " placeholder follows caret origin and hides on input");
        input.SelectAll();
        Require(input.SelectionLength == 2, input.Name + " selection covers typed text");
        input.Clear();
        Layout();
        Require(hint.Visibility == Visibility.Visible && Aligned(input.GetRectFromCharacterIndex(0)),
            input.Name + " placeholder returns at the caret on clear");
        if (input.Template.FindName("InputBorder", input) is Border border)
        {
            var brush = border.BorderBrush;
            SetVisualState(input, UIElement.IsMouseOverProperty, true);
            SetVisualState(input, UIElement.IsKeyboardFocusedProperty, true);
            Require(border.Background is LinearGradientBrush && border.BorderBrush != brush,
                input.Name + " focus highlight on textured field");
            SetVisualState(input, UIElement.IsKeyboardFocusedProperty, false);
            SetVisualState(input, UIElement.IsMouseOverProperty, false);
            input.IsEnabled = false;
            Require(border.Opacity < 1, input.Name + " disabled field dims");
            input.IsEnabled = true;
            Require(border.Opacity == 1 && border.BorderBrush == brush,
                input.Name + " enabled and unfocused restores appearance");
        }
    }

    private static async Task CheckLibraryFilters(MainWindow window, MainWindow.ServerTabRow row)
    {
        window.Tabs.SelectedItem = window.LibraryTab;
        window.LibraryServer.SelectedItem = row;
        await Until(() => window.LibraryTab.IsEnabled);
        var page = (FrameworkElement)window.Content;
        DrawTool(page, "initial", 1260, 820, "filters-");
        CheckTextOrigin(window.LibraryQuery, window.LibraryHint);
        window.Projects.Visibility = Visibility.Visible;
        CheckTextOrigin(window.Projects.CommitText, window.Projects.CommitHint);
        window.Projects.Visibility = Visibility.Collapsed;
        window.Tabs.SelectedItem = window.WebsitesTab;
        await Dispatcher.Yield(DispatcherPriority.Background);
        CheckTextOrigin(window.Sites.Search, window.Sites.Hint);
        var dialog = new ServerDiagnosisWindow("", _ => (null, null));
        CheckTextOrigin(dialog.Endpoint, dialog.Placeholder);
        dialog.Close();
        Require(!window.IsVisible && !dialog.IsVisible, "all input checks remained offscreen");
    }
}
