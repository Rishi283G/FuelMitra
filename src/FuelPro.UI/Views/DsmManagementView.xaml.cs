using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using FuelPro.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace FuelPro.UI.Views;

public partial class DsmManagementView : UserControl
{
    private DsmManagementViewModel? _boundVm;

    public DsmManagementView()
    {
        InitializeComponent();
        Loaded += DsmManagementView_Loaded;
        Unloaded += DsmManagementView_Unloaded;
        DataContextChanged += DsmManagementView_DataContextChanged;
    }

    private void DsmManagementView_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DsmManagementViewModel)
        {
            DataContext = App.Services?.GetService<DsmManagementViewModel>();
        }
        AttachVm(DataContext as DsmManagementViewModel);
    }

    private void DsmManagementView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachVm(e.NewValue as DsmManagementViewModel);
    }

    private void DsmManagementView_Unloaded(object sender, RoutedEventArgs e)
    {
        ClearPinBoxes();
        AttachVm(null);
    }

    private void AttachVm(DsmManagementViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm)) return;
        if (_boundVm != null) _boundVm.PropertyChanged -= Vm_PropertyChanged;
        _boundVm = vm;
        if (_boundVm != null) _boundVm.PropertyChanged += Vm_PropertyChanged;
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm == null) return;
        if (e.PropertyName == nameof(DsmManagementViewModel.AdminUnlockPin) && string.IsNullOrEmpty(_boundVm.AdminUnlockPin))
        {
            if (EditUnlockPinBox != null && !string.IsNullOrEmpty(EditUnlockPinBox.Password))
                EditUnlockPinBox.Clear();
        }
    }

    private void ClearPinBoxes()
    {
        EditUnlockPinBox?.Clear();
    }

    private void EditUnlockPinBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is DsmManagementViewModel vm && sender is PasswordBox pb && vm.AdminUnlockPin != pb.Password)
        {
            vm.AdminUnlockPin = pb.Password;
        }
    }
}
