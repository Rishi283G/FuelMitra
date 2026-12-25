using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Common;
using FuelPro.Core.Services;
using FuelPro.Sync;
using FuelPro.Sync.Security;
using Microsoft.Extensions.DependencyInjection;

namespace FuelPro.UI.ViewModels;

public partial class LoginViewModel : ObservableObject
{
    private readonly AuthService _authService;

    [ObservableProperty] private string _username = string.Empty;
    [ObservableProperty] private string _pin = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private bool _isLoading;

    public UserRole LoggedInRole { get; private set; }

    public event Action? LoginSucceeded;

    public LoginViewModel()
    {
        _authService = App.Services.GetRequiredService<AuthService>();
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        ErrorMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Pin))
        {
            ErrorMessage = "Please enter username and PIN";
            return;
        }

        IsLoading = true;
        try
        {
            var result = await _authService.LoginAsync(Username, Pin);
            if (result.Success && result.Data != null)
            {
                LoggedInRole = result.Data.ParsedRole;
                if (LoggedInRole == UserRole.Unknown)
                {
                    Pin = string.Empty;
                    ErrorMessage = "Account role is invalid or unrecognized. Access denied.";
                    return;
                }

                // Establish short-lived server-verified operator session in memory (offline-safe; failure does not block local login)
                if (LoggedInRole != UserRole.Developer)
                {
                    var syncCfg = App.Services.GetService<SyncConfigService>();
                    var operatorSessions = App.Services.GetService<IOperatorSessionService>() ?? syncCfg?.OperatorSessionService;
                    operatorSessions?.SetDesktopOperatorCredential(result.Data.Username, Pin, result.Data.Role);
                    await TryEstablishCloudOperatorSessionAsync(result.Data.Username, Pin);
                }

                Pin = string.Empty;
                LoginSucceeded?.Invoke();
            }
            else
            {
                ErrorMessage = result.Error;
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static async Task TryEstablishCloudOperatorSessionAsync(string username, string pin)
    {
        IOperatorSessionService? operatorSessions = null;
        try
        {
            var syncCfg = App.Services.GetService<SyncConfigService>();
            operatorSessions = App.Services.GetService<IOperatorSessionService>() ?? syncCfg?.OperatorSessionService;
            if (syncCfg == null || operatorSessions == null)
                return;

            var settings = await syncCfg.GetSettingsAsync();
            if (!settings.SyncEnabled)
            {
                operatorSessions.RecordOperatorAuthAttemptOutcome(false, "SYNC_DISABLED", "Cloud sync is disabled on this machine.");
                return;
            }

            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey) ||
                string.IsNullOrWhiteSpace(settings.StationId) ||
                string.IsNullOrWhiteSpace(settings.MachineId))
            {
                operatorSessions.RecordOperatorAuthAttemptOutcome(false, "UNCONFIGURED", "Cloud sync connection is not fully configured on this machine.");
                return;
            }

            var authRes = await operatorSessions.AuthenticateOperatorWithPinAsync(
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                settings.StationId,
                settings.MachineId,
                username,
                pin);

            if (!authRes.Success)
            {
                Serilog.Log.Warning(
                    "Operator cloud session was not established at desktop login for user {Username} (Station={StationId}, Code={Code}): {Error}",
                    username,
                    settings.StationId,
                    operatorSessions.LastOperatorAuthFailureCode ?? "UNKNOWN",
                    authRes.Error);
            }
        }
        catch (Exception ex)
        {
            operatorSessions?.RecordOperatorAuthAttemptOutcome(false, "NETWORK_UNAVAILABLE", ex.Message, wasNetworkFailure: true);
            Serilog.Log.Warning(ex, "Operator cloud session establishment deferred at desktop login for user {Username} due to connectivity/transport error.", username);
        }
    }
}
