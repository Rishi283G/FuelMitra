using System;
using System.Windows;
using FuelPro.Core.Common;
using FuelPro.UI.Helpers;
using FuelPro.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FuelPro.UI.Views;

public partial class LoginView : Window
{
    private readonly LoginViewModel _vm;

    public LoginView()
    {
        InitializeComponent();
        _vm = App.Services.GetRequiredService<LoginViewModel>();
        DataContext = _vm;

        _vm.LoginSucceeded += OnLoginSuccess;

        // PasswordBox doesn't support binding - wire manually
        PinBox.PasswordChanged += (_, _) => _vm.Pin = PinBox.Password;
    }

    private void OnLoginSuccess()
    {
        CompleteLoginTransition(CreateWindowForRole);
    }

    internal static Window CreateWindowForRole(UserRole role) => role switch
    {
        UserRole.Manager => new MainWindow(),
        UserRole.Owner => new OwnerMainWindow(),
        UserRole.Developer => new DeveloperMainWindow(),
        _ => throw new InvalidOperationException($"Unsupported or unrecognized user role: {role}")
    };

    internal bool CompleteLoginTransition(
        Func<UserRole, Window> windowFactory,
        Action<Window>? showWindow = null,
        Action<string, string, MessageBoxImage>? notifyUser = null)
    {
        Window? nextWindow = null;
        try
        {
            nextWindow = windowFactory(_vm.LoggedInRole);
            nextWindow.ApplyTemplate();

            if (showWindow != null)
                showWindow(nextWindow);
            else
                nextWindow.Show();

            if (Application.Current != null && Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.MainWindow = nextWindow;
            }

            _vm.ErrorMessage = string.Empty;
            _vm.Pin = string.Empty;
            PinBox.Clear();
            Close();
            return true;
        }
        catch (Exception ex)
        {
            if (nextWindow != null)
            {
                try { nextWindow.Close(); } catch { /* ignore cleanup errors */ }
            }

            if (Application.Current != null &&
                Application.Current.Dispatcher.CheckAccess() &&
                !ReferenceEquals(Application.Current.MainWindow, this))
            {
                Application.Current.MainWindow = this;
            }

            _vm.Pin = string.Empty;
            PinBox.Clear();
            _vm.ErrorMessage = $"Unable to open {_vm.LoggedInRole} workspace: {ex.GetBaseException().Message}";

            var details = UiExceptionDialogGuard.FormatFullExceptionDetails(ex);
            Log.Error(ex, "Failed to initialize {Role} window during login transition:\n{Details}",
                _vm.LoggedInRole, details);

            if (App.ExceptionDialogGuard.TryBeginManualDialog(ex, DateTime.UtcNow))
            {
                try
                {
                    var message = UiExceptionDialogGuard.BuildUserMessage(ex, UiExceptionSeverity.Fatal);
                    if (notifyUser != null)
                        notifyUser(message, "PyroSync — Workspace Initialization Error", MessageBoxImage.Error);
                    else
                        MessageBox.Show(message, "PyroSync — Workspace Initialization Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    App.ExceptionDialogGuard.EndDialog();
                }
            }

            return false;
        }
    }
}

