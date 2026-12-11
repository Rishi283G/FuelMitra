using System;
using System.Threading.Tasks;
using FuelPro.Core.Common;

namespace FuelPro.Core.Services;

public enum ComputerRole
{
    Primary = 0,
    Secondary = 1,
    Tertiary = 2
}

public static class ComputerRoleExtensions
{
    public static ComputerRole Parse(string? value, ComputerRole fallback = ComputerRole.Secondary)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "PRIMARY" => ComputerRole.Primary,
            "SECONDARY" => ComputerRole.Secondary,
            "TERTIARY" => ComputerRole.Tertiary,
            _ => fallback
        };
    }

    public static bool TryParse(string? value, out ComputerRole role)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            role = ComputerRole.Secondary;
            return false;
        }

        switch (value.Trim().ToUpperInvariant())
        {
            case "PRIMARY":
                role = ComputerRole.Primary;
                return true;
            case "SECONDARY":
                role = ComputerRole.Secondary;
                return true;
            case "TERTIARY":
                role = ComputerRole.Tertiary;
                return true;
            default:
                role = ComputerRole.Secondary;
                return false;
        }
    }

    public static string ToRoleString(this ComputerRole role) => role switch
    {
        ComputerRole.Primary => "Primary",
        ComputerRole.Secondary => "Secondary",
        ComputerRole.Tertiary => "Tertiary",
        _ => "Secondary"
    };
}

/// <summary>
/// Centralized runtime authorization authority combining computer role
/// (Primary / Secondary / Tertiary), cloud authorization/revocation status,
/// and signed-in desktop user role (Manager / Owner / Developer).
/// </summary>
public interface IComputerCapabilityService
{
    ComputerRole CurrentComputerRole { get; }
    string CurrentComputerRoleDisplay { get; }
    bool IsPrimaryComputer { get; }
    bool IsSecondaryComputer { get; }
    bool IsTertiaryComputer { get; }
    bool IsAuthorizedDevice { get; }
    string? RevocationReason { get; }
    bool IsReadOnlyWorkstation { get; }

    bool CanModifyOperationalData { get; }
    bool CanApproveDsmSubmissions { get; }
    bool CanManageDsmAccounts { get; }
    bool CanPushCloudSync { get; }
    bool CanManagePairing { get; }
    bool CanManageStationDevices { get; }

    string CapabilityBannerMessage { get; }

    event Action? CapabilityChanged;

    void UpdateDeviceState(ComputerRole role, bool isAuthorized = true, string? revocationReason = null);
    Task RefreshAsync();

    Result EnsureCanModifyOperationalData(string? actionDescription = null);
    Result EnsureCanApproveDsmSubmissions(string? actionDescription = null);
    Result EnsureCanManageDsmAccounts(string? actionDescription = null);
    Result EnsureCanPushCloudSync();
    Result EnsureCanManagePairing();
}
