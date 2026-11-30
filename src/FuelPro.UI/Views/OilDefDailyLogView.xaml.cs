using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FuelPro.UI.Views;

public partial class OilDefDailyLogView : UserControl
{
    public OilDefDailyLogView()
    {
        InitializeComponent();
    }

    private void NumberValidationTextBox(object sender, TextCompositionEventArgs e)
    {
        Regex regex = new Regex("[^0-9.]+");
        e.Handled = regex.IsMatch(e.Text);
    }

    private void DataGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not DependencyObject dep) return;

        var innerScrollViewer = FindDescendant<ScrollViewer>(dep);
        if (innerScrollViewer != null && innerScrollViewer.ScrollableHeight > 0)
        {
            bool scrollingUp = e.Delta > 0;
            bool atTop = innerScrollViewer.VerticalOffset <= 0;
            bool atBottom = innerScrollViewer.VerticalOffset >= innerScrollViewer.ScrollableHeight;
            if ((scrollingUp && !atTop) || (!scrollingUp && !atBottom))
            {
                return;
            }
        }

        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        PageScrollViewer.RaiseEvent(forwarded);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }
}
