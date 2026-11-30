using System.Windows;
using System.Windows.Controls;
using FuelPro.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace FuelPro.UI.Views;

public partial class DsmManagementView : UserControl
{
    public DsmManagementView()
    {
        InitializeComponent();
        Loaded += DsmManagementView_Loaded;
    }

    private void DsmManagementView_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DsmManagementViewModel)
        {
            DataContext = App.Services?.GetService<DsmManagementViewModel>();
        }
    }
}
