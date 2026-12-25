using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FuelPro.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace FuelPro.UI.Views;

public partial class DeveloperMainWindow : Window
{
    public DeveloperMainWindow()
    {
        InitializeComponent();
        var vm = App.Services.GetRequiredService<DeveloperMainWindowViewModel>();
        DataContext = vm;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DeveloperMainWindowViewModel.OperatorEnrollmentPin) &&
                string.IsNullOrEmpty(vm.OperatorEnrollmentPin) &&
                OperatorEnrollmentPinBox != null)
            {
                OperatorEnrollmentPinBox.Clear();
            }
            if (args.PropertyName == nameof(DeveloperMainWindowViewModel.DeveloperCloudPassword) &&
                string.IsNullOrEmpty(vm.DeveloperCloudPassword) &&
                DeveloperCloudPasswordBox != null)
            {
                DeveloperCloudPasswordBox.Clear();
            }
        };
    }

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv && !e.Handled)
        {
            sv.ScrollToVerticalOffset(sv.VerticalOffset - (e.Delta / 2.0));
            e.Handled = true;
        }
    }

    private void DeveloperCloudPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is DeveloperMainWindowViewModel vm && sender is PasswordBox pb)
        {
            vm.DeveloperCloudPassword = pb.Password;
        }
    }

    private void OperatorEnrollmentPinBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is DeveloperMainWindowViewModel vm && sender is PasswordBox pb)
        {
            vm.OperatorEnrollmentPin = pb.Password;
        }
    }
}

