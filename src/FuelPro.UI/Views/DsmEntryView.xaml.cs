using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Text.RegularExpressions;

namespace FuelPro.UI.Views;

public partial class DsmEntryView : UserControl
{
    private static readonly Regex DecimalInputRegex = new(@"^-?\d*([.,]\d*)?$");
    private static readonly Regex IntegerInputRegex  = new(@"^\d*$");

    public DsmEntryView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ViewModels.DsmEntryViewModel oldVm && oldVm.FlushPendingUiEditsAction != null)
                oldVm.FlushPendingUiEditsAction = null;
            if (e.NewValue is ViewModels.DsmEntryViewModel newVm)
                newVm.FlushPendingUiEditsAction = FlushFocusedControlBindings;
        };
    }

    // ── Decimal TextBox handlers ──────────────────────────────────────────

    private void DecimalTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsReadOnly) return;
        bool allowed = IsValidDecimalText(GetProposedText(textBox, e.Text));
        e.Handled = !allowed;
        if (allowed && DataContext is ViewModels.DsmEntryViewModel vm)
            vm.MarkPendingUiInput();
    }

    private void DecimalTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsReadOnly) return;
        if (!e.SourceDataObject.GetDataPresent(DataFormats.Text)) { e.CancelCommand(); return; }
        var pastedText = e.SourceDataObject.GetData(DataFormats.Text) as string ?? string.Empty;
        if (!IsValidDecimalText(GetProposedText(textBox, pastedText))) { e.CancelCommand(); return; }
        if (DataContext is ViewModels.DsmEntryViewModel vm)
            vm.MarkPendingUiInput();
    }

    private void DecimalTextBox_GotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsReadOnly) return;
        if (textBox.Text == "0.00" || textBox.Text == "0") textBox.Clear();
    }

    private void DecimalTextBox_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsReadOnly) return;
        if (string.IsNullOrWhiteSpace(textBox.Text)) { textBox.Text = "0.00"; return; }
        if (double.TryParse(textBox.Text, NumberStyles.Any, CultureInfo.CurrentCulture, out var value) ||
            double.TryParse(textBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out value))
        { textBox.Text = value.ToString("0.00", CultureInfo.InvariantCulture); return; }
        textBox.Text = "0.00";
    }

    // ── Integer TextBox handlers (for denomination Qty inputs) ────────────

    private void IntegerTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox textBox) return;
        bool allowed = IntegerInputRegex.IsMatch(GetProposedText(textBox, e.Text));
        e.Handled = !allowed;
        if (allowed && DataContext is ViewModels.DsmEntryViewModel vm)
            vm.MarkPendingUiInput();
    }

    private void IntegerTextBox_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox textBox) return;
        if (string.IsNullOrWhiteSpace(textBox.Text)) { textBox.Text = "0"; return; }
        if (int.TryParse(textBox.Text, out var i)) { textBox.Text = i.ToString(); return; }
        textBox.Text = "0";
    }

    // ── Shared helpers ────────────────────────────────────────────────────

    private static string GetProposedText(TextBox textBox, string input)
    {
        var selectedLength = textBox.SelectionLength;
        var selectionStart = textBox.SelectionStart;
        var currentText = textBox.Text ?? string.Empty;

        return currentText.Remove(selectionStart, selectedLength).Insert(selectionStart, input);
    }

    private static bool IsValidDecimalText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        return DecimalInputRegex.IsMatch(text);
    }

    /// <summary>
    /// Bubble mouse-wheel events from DataGrid to the parent ScrollViewer
    /// so that the page scrolls instead of the DataGrid trapping the event.
    /// </summary>
    private void DataGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DataGrid dataGrid) return;

        // Find the parent ScrollViewer and forward the event
        var parent = dataGrid.Parent as UIElement;
        while (parent != null && parent is not ScrollViewer)
        {
            parent = System.Windows.Media.VisualTreeHelper.GetParent(parent) as UIElement;
        }

        if (parent is ScrollViewer scrollViewer)
        {
            var eventArg = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent,
                Source = sender
            };
            scrollViewer.RaiseEvent(eventArg);
            e.Handled = true;
        }
    }

    /// <summary>
    /// When the user presses Enter on any input, move focus to the next focusable element.
    /// This enables keyboard-only navigation through the entire DSM Entry form.
    /// </summary>
    private void UserControl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var element = Keyboard.FocusedElement as UIElement;
            if (element != null)
            {
                // Update binding on current textbox before moving
                if (element is TextBox tb)
                {
                    var binding = tb.GetBindingExpression(TextBox.TextProperty);
                    binding?.UpdateSource();
                }

                element.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
            }
        }
    }

    /// <summary>
    /// When the user presses Enter inside the Testing DataGrid, move focus to the next
    /// editable TextBox cell (Litres → Rate → next-row Litres, etc.).
    /// </summary>
    private void TestingDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (Keyboard.FocusedElement is not TextBox currentTb) return;

        // Update the current textbox's binding before leaving
        var binding = currentTb.GetBindingExpression(TextBox.TextProperty);
        binding?.UpdateSource();

        bool isLitres = binding?.ParentBinding?.Path?.Path == "Litres";

        // Move to the next focusable element (usually Rate)
        currentTb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));

        // If we were in Litres and just moved to Rate, skip Rate and go to next row's Litres
        if (isLitres && Keyboard.FocusedElement is TextBox nextTb)
        {
            var nextBinding = nextTb.GetBindingExpression(TextBox.TextProperty);
            if (nextBinding?.ParentBinding?.Path?.Path == "Rate")
            {
                nextTb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
        }

        e.Handled = true;
    }

    /// <summary>
    /// Handles Tab, Shift+Tab, and Enter navigation inside the NozzleReadings DataGrid so focus
    /// transfers directly to the next editable TextBox (receiving real keyboard focus for immediate typing)
    /// and exits cleanly at grid boundaries without looping.
    /// </summary>
    internal void NozzleReadingsDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        if (e.Key != Key.Tab && e.Key != Key.Enter) return;

        bool reverse = e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        var currentTb = Keyboard.FocusedElement as TextBox ?? FindVisualParent<TextBox>(e.OriginalSource as DependencyObject);

        if (currentTb != null)
        {
            var binding = currentTb.GetBindingExpression(TextBox.TextProperty);
            binding?.UpdateSource();
        }

        if (TryMoveNozzleReadingFocus(grid, currentTb, reverse))
        {
            e.Handled = true;
            return;
        }

        // At grid boundary: exit cleanly to the next/previous control outside the DataGrid without looping.
        MoveFocusOutsideGrid(grid, reverse ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next);
        e.Handled = true;
    }

    private void NozzleReadingsDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid) return;
        var source = e.OriginalSource as DependencyObject;
        if (source == null || FindVisualParent<TextBox>(source) != null) return;

        var cell = FindVisualParent<DataGridCell>(source);
        if (cell == null) return;

        var innerTb = FindEditableTextBoxes(cell).FirstOrDefault();
        if (innerTb != null)
        {
            FocusTextBoxForTyping(innerTb, selectAll: false);
            e.Handled = true;
        }
    }

    internal static bool TryMoveNozzleReadingFocus(DataGrid grid, TextBox? currentTb, bool reverse)
    {
        var editableBoxes = GetOrderedEditableNozzleTextBoxes(grid);
        if (editableBoxes.Count == 0) return false;

        int targetIdx;
        if (currentTb == null)
        {
            targetIdx = reverse ? editableBoxes.Count - 1 : 0;
        }
        else
        {
            int currentIdx = editableBoxes.IndexOf(currentTb);
            if (currentIdx < 0)
            {
                targetIdx = reverse ? editableBoxes.Count - 1 : 0;
            }
            else
            {
                targetIdx = reverse ? currentIdx - 1 : currentIdx + 1;
            }
        }

        if (targetIdx < 0 || targetIdx >= editableBoxes.Count)
        {
            return false;
        }

        FocusTextBoxForTyping(editableBoxes[targetIdx], selectAll: true);
        return true;
    }

    internal static List<TextBox> GetOrderedEditableNozzleTextBoxes(DataGrid grid)
    {
        var result = new List<TextBox>();
        grid.UpdateLayout();

        for (int i = 0; i < grid.Items.Count; i++)
        {
            var row = grid.ItemContainerGenerator.ContainerFromIndex(i) as DataGridRow;
            if (row == null)
            {
                grid.ScrollIntoView(grid.Items[i]);
                grid.UpdateLayout();
                row = grid.ItemContainerGenerator.ContainerFromIndex(i) as DataGridRow;
            }

            if (row != null)
            {
                result.AddRange(FindEditableTextBoxes(row));
            }
        }

        return result;
    }

    private static IEnumerable<TextBox> FindEditableTextBoxes(DependencyObject root)
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb)
            {
                if (tb.Focusable && tb.IsEnabled && !tb.IsReadOnly && tb.Visibility == Visibility.Visible)
                {
                    yield return tb;
                }
                continue;
            }

            foreach (var nested in FindEditableTextBoxes(child))
            {
                yield return nested;
            }
        }
    }

    private static void FocusTextBoxForTyping(TextBox textBox, bool selectAll)
    {
        textBox.BringIntoView();
        textBox.Focus();
        Keyboard.Focus(textBox);
        if (selectAll && !string.IsNullOrEmpty(textBox.Text))
        {
            textBox.SelectAll();
        }
    }

    private static void MoveFocusOutsideGrid(DataGrid grid, FocusNavigationDirection direction)
    {
        var orderedBoxes = GetOrderedEditableNozzleTextBoxes(grid);
        DependencyObject anchor = direction == FocusNavigationDirection.Next
            ? (DependencyObject?)orderedBoxes.LastOrDefault() ?? grid
            : (DependencyObject?)orderedBoxes.FirstOrDefault() ?? grid;

        if (anchor is FrameworkElement fe)
        {
            KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Once);
            fe.MoveFocus(new TraversalRequest(direction));
            KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Continue);
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        var current = child;
        while (current != null)
        {
            if (current is T typed) return typed;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void DsmComboBox_DropDownOpened(object sender, EventArgs e)
    {
        if (DataContext is ViewModels.DsmEntryViewModel vm)
        {
            _ = vm.LoadSuggestionsAsync();
        }
    }

    private void ConnectPumpComboBoxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ComboBoxItem item &&
            item.DataContext is FuelPro.Core.Common.PumpDisplayItem clickedPump &&
            DataContext is ViewModels.DsmEntryViewModel vm &&
            vm.SelectedConnectedPump != null &&
            vm.SelectedConnectedPump.PumpId == clickedPump.PumpId)
        {
            vm.ToggleOrClearConnectedPump(clickedPump);
            ConnectPumpComboBox.IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    private void SaveEntryButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => FlushFocusedControlBindings();

    public void FlushFocusedControlBindings()
    {
        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            var dataGrid = FindVisualParent<DataGrid>(focused);
            if (dataGrid != null)
            {
                try
                {
                    dataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                    dataGrid.CommitEdit(DataGridEditingUnit.Row, true);
                }
                catch { }
            }

            if (focused is TextBox tb)
            {
                System.Windows.Data.BindingOperations.GetBindingExpression(tb, TextBox.TextProperty)?.UpdateSource();
            }
            else if (focused is ComboBox cb)
            {
                System.Windows.Data.BindingOperations.GetBindingExpression(cb, ComboBox.TextProperty)?.UpdateSource();
                System.Windows.Data.BindingOperations.GetBindingExpression(cb, System.Windows.Controls.Primitives.Selector.SelectedItemProperty)?.UpdateSource();
            }
            else if (focused is DatePicker dp)
            {
                System.Windows.Data.BindingOperations.GetBindingExpression(dp, DatePicker.SelectedDateProperty)?.UpdateSource();
            }
        }
    }
}
