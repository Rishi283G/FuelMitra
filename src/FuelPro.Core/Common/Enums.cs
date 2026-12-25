namespace FuelPro.Core.Common;

public enum ShiftType
{
    A, // Morning
    B, // Afternoon
    C  // Night
}

public enum FuelType
{
    HSD,    // High Speed Diesel
    MS_I,   // Motor Spirit Tank 1
    MS_II,  // Motor Spirit Tank 2
    CNG     // Compressed Natural Gas
}

public enum CashType
{
    Cash1, // Bank Deposit Cash
    Cash2  // Cash in Hand
}

public enum UserRole
{
    Unknown = 0,
    Manager = 1,
    Owner = 2,
    Developer = 3
}

public static class UserRoleExtensions
{
    public static string ToDisplayName(this UserRole role) => role switch
    {
        UserRole.Unknown => "Unknown",
        UserRole.Manager => "Manager",
        UserRole.Owner => "Owner",
        UserRole.Developer => "Developer",
        _ => role.ToString()
    };

    /// <summary>
    /// Attempts to parse a stored or user-supplied role string into a known <see cref="UserRole"/>.
    /// Legacy "Admin" and "Operator" values map to <see cref="UserRole.Manager"/>.
    /// Null, empty, whitespace, or unrecognized values fail closed with <see cref="UserRole.Unknown"/>.
    /// </summary>
    public static bool TryParseRole(string? role, out UserRole parsedRole)
    {
        parsedRole = UserRole.Unknown;
        if (string.IsNullOrWhiteSpace(role))
            return false;

        var trimmed = role.Trim();
        if (string.Equals(trimmed, "Admin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Manager", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Operator", StringComparison.OrdinalIgnoreCase))
        {
            parsedRole = UserRole.Manager;
            return true;
        }

        if (string.Equals(trimmed, "Owner", StringComparison.OrdinalIgnoreCase))
        {
            parsedRole = UserRole.Owner;
            return true;
        }

        if (string.Equals(trimmed, "Developer", StringComparison.OrdinalIgnoreCase))
        {
            parsedRole = UserRole.Developer;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Parses a role string into a <see cref="UserRole"/>, failing closed to <see cref="UserRole.Unknown"/>
    /// for null, empty, or unrecognized values.
    /// </summary>
    public static UserRole ParseRole(string? role) =>
        TryParseRole(role, out var parsedRole) ? parsedRole : UserRole.Unknown;
}

public static class ShiftTypeExtensions
{
    public static string ToDisplayName(this ShiftType shift) => shift switch
    {
        ShiftType.A => "A — Morning (07:00 AM – 02:30 PM)",
        ShiftType.B => "B — Afternoon (02:30 PM – 11:00 PM)",
        ShiftType.C => "C — Night",
        _ => shift.ToString()
    };

    public static string ToShortName(this ShiftType shift) => shift switch
    {
        ShiftType.A => "Morning",
        ShiftType.B => "Afternoon",
        ShiftType.C => "Night",
        _ => shift.ToString()
    };
}

public static class FuelTypeExtensions
{
    /// <summary>
    /// Returns the canonical internal name used in DB storage and filtering (e.g. "MS-I", "MS-II", "HSD", "CNG").
    /// Do NOT change these values — they are stored in the NozzleReadings table.
    /// </summary>
    public static string ToDisplayName(this FuelType fuelType) => fuelType switch
    {
        FuelType.HSD => "HSD",
        FuelType.MS_I => "MS-I",
        FuelType.MS_II => "MS-II",
        FuelType.CNG => "CNG",
        _ => fuelType.ToString()
    };

    /// <summary>
    /// Returns the user-friendly label for UI display (e.g. "Petrol", "Diesel", "CNG").
    /// </summary>
    public static string ToFriendlyLabel(this FuelType fuelType) => fuelType switch
    {
        FuelType.HSD => "Diesel",
        FuelType.MS_I => "Petrol",
        FuelType.MS_II => "Diesel",
        FuelType.CNG => "CNG",
        _ => fuelType.ToString()
    };

    /// <summary>
    /// Converts a canonical display name (e.g. "MS-II") to its friendly label (e.g. "Diesel").
    /// </summary>
    public static string ToFriendlyLabel(string canonicalName) => canonicalName switch
    {
        "HSD" => "Diesel",
        "MS-I" => "Petrol",
        "MS-II" => "Diesel",
        "CNG" => "CNG",
        _ => canonicalName
    };

    /// <summary>
    /// Returns the tank name display for the trip sheet (e.g. "MS - 20KL", "HSD - 20KL", "HSD - 20KL II").
    /// </summary>
    public static string ToTankName(this FuelType fuelType) => fuelType switch
    {
        FuelType.HSD => "HSD - 20KL",
        FuelType.MS_I => "MS - 20KL",
        FuelType.MS_II => "HSD - 20KL II",
        FuelType.CNG => "CNG Line",
        _ => fuelType.ToString()
    };

    /// <summary>
    /// Converts a canonical name string to its specific tank name display.
    /// </summary>
    public static string ToTankName(string canonicalName) => canonicalName switch
    {
        "HSD" => "HSD - 20KL",
        "MS-I" => "MS - 20KL",
        "MS-II" => "HSD - 20KL II",
        "CNG" => "CNG Line",
        "CNG Line" => "CNG Line",
        _ => canonicalName
    };

    /// <summary>
    /// Returns the unit label for this fuel type (L for liquids, Kg for CNG).
    /// </summary>
    public static string GetUnitLabel(this FuelType fuelType) => fuelType switch
    {
        FuelType.CNG => "Kg",
        _ => "L"
    };

    /// <summary>
    /// Returns the unit label based on canonical fuel name string.
    /// </summary>
    public static string GetUnitLabel(string canonicalName) => canonicalName switch
    {
        "CNG" => "Kg",
        _ => "L"
    };
}
