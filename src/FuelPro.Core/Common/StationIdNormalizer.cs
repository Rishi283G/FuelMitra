using System;

namespace FuelPro.Core.Common;

/// <summary>
/// Canonical StationId normalization and case-insensitive comparison helpers.
/// Used to standardize newly generated StationIds without altering legacy persisted StationIds.
/// </summary>
public static class StationIdNormalizer
{
    /// <summary>
    /// Normalizes a StationId by converting null to empty string, trimming surrounding whitespace,
    /// and converting characters to uppercase using invariant culture.
    /// </summary>
    public static string Normalize(string? stationId)
    {
        if (string.IsNullOrEmpty(stationId))
        {
            return string.Empty;
        }

        return stationId.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Compares two StationId values after trimming surrounding whitespace using ordinal case-insensitive comparison.
    /// Null and empty/whitespace values are treated as equivalent empty identifiers.
    /// </summary>
    public static bool AreEquivalent(string? first, string? second)
    {
        var left = (first ?? string.Empty).Trim();
        var right = (second ?? string.Empty).Trim();
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
