using System;
using System.Collections.Generic;

namespace FuelPro.Core.Services;

/// <summary>
/// Station operational shift ordering mode.
/// </summary>
public enum ShiftCycleMode
{
    MitaliThreeShiftBca,
    StandardThreeShiftAbc,
    StandardTwoShiftAb
}

/// <summary>
/// Implements the definitive 3-shift operational cycle for PyroSync / Mitali Service Station.
/// Calendar day grouping: Shift A -> Shift B -> Shift C.
/// Predecessors: Prev(A,D) = (D-1,C), Prev(B,D) = (D,A), Prev(C,D) = (D,B).
/// Successors:   Next(A,D) = (D,B),   Next(B,D) = (D,C), Next(C,D) = (D+1,A).
/// Opening shift of Date D: Shift A. Closing shift of Date D: Shift C.
/// </summary>
public class ShiftCycleService : IShiftCycleService
{
    private static readonly string[] ThreeShifts = { "A", "B", "C" };
    private static readonly string[] DisplayShifts = { "A", "B", "C" };
    private static readonly string[] ShiftAAliases = { "A", "a", "I", "i", "Shift A", "SHIFT A", "Shift I", "1" };
    private static readonly string[] ShiftBAliases = { "B", "b", "II", "ii", "Shift B", "SHIFT B", "Shift II", "2" };
    private static readonly string[] ShiftCAliases = { "C", "c", "III", "iii", "Shift C", "SHIFT C", "Shift III", "3" };

    public static ShiftCycleMode DetermineCycleMode(string? stationName, bool hasShiftC)
    {
        if (string.IsNullOrWhiteSpace(stationName) ||
            stationName.Contains("Mitali", StringComparison.OrdinalIgnoreCase))
        {
            return ShiftCycleMode.StandardThreeShiftAbc;
        }

        return hasShiftC
            ? ShiftCycleMode.StandardThreeShiftAbc
            : ShiftCycleMode.StandardTwoShiftAb;
    }

    public static IReadOnlyList<string> GetShiftTypeAliases(string canonicalShiftType)
    {
        return canonicalShiftType switch
        {
            "A" => ShiftAAliases,
            "B" => ShiftBAliases,
            "C" => ShiftCAliases,
            _ => new[] { canonicalShiftType }
        };
    }

    public (DateTime Date, string ShiftType) GetPreviousShift(DateTime date, string shiftType)
    {
        return GetPreviousShift(date, shiftType, ShiftCycleMode.StandardThreeShiftAbc);
    }

    public static (DateTime Date, string ShiftType) GetPreviousShift(DateTime date, string shiftType, ShiftCycleMode mode)
    {
        var norm = NormalizeShiftTypeStatic(shiftType);
        return mode switch
        {
            ShiftCycleMode.StandardTwoShiftAb => norm switch
            {
                "A" => (date.Date.AddDays(-1), "B"),
                "B" => (date.Date, "A"),
                "C" => (date.Date, "B"),
                _ => (date.Date.AddDays(-1), "B")
            },
            ShiftCycleMode.MitaliThreeShiftBca => norm switch
            {
                "B" => (date.Date.AddDays(-1), "A"),
                "C" => (date.Date, "B"),
                "A" => (date.Date, "C"),
                _ => (date.Date.AddDays(-1), "A")
            },
            _ => norm switch
            {
                "A" => (date.Date.AddDays(-1), "C"),
                "B" => (date.Date, "A"),
                "C" => (date.Date, "B"),
                _ => (date.Date.AddDays(-1), "C")
            }
        };
    }

    public IReadOnlyList<string> GetShiftsForDate(DateTime date)
    {
        return ThreeShifts;
    }

    public IReadOnlyList<string> GetDisplayShifts()
    {
        return DisplayShifts;
    }

    public (DateTime Date, string ShiftType) GetNextShift(DateTime date, string shiftType)
    {
        var norm = NormalizeShiftType(shiftType);
        return norm switch
        {
            "A" => (date.Date, "B"),
            "B" => (date.Date, "C"),
            "C" => (date.Date.AddDays(1), "A"),
            _ => (date.Date, "B")
        };
    }

    public string GetOpeningShiftForDate(DateTime date)
    {
        return "A";
    }

    public string GetClosingShiftForDate(DateTime date)
    {
        return "C";
    }

    public string NormalizeShiftType(string shiftType) => NormalizeShiftTypeStatic(shiftType);

    /// <summary>
    /// Returns the configured display start/end timings for a shift (AM/PM formatting) without affecting
    /// shift-cycle progression or nozzle continuity.
    /// Fallback defaults (used ONLY when neither entry timings nor station configuration supply hours):
    /// Shift A = 08:00 AM - 08:00 PM;
    /// Shift B = 08:00 PM - 08:00 AM (Next Day);
    /// Shift C = 10:00 PM - 06:00 AM (Next Day) (per 3-shift schedule; never reuses Shift B's timings).
    /// </summary>
    public static (string StartTime, string EndTime) ResolveShiftDisplayTimings(
        string? shiftType,
        string? storedStartTime = null,
        string? storedEndTime = null)
        => ResolveShiftDisplayTimings(shiftType, storedStartTime, storedEndTime, featureToggleService: null, configuredTimings: null);

    /// <summary>
    /// Resolves display start/end timings for Shift A, B, or C from explicit configured timings or
    /// <see cref="IFeatureToggleService"/> (<c>ShiftTiming_A</c>/<c>ShiftTiming_B</c>/<c>ShiftTiming_C</c>),
    /// preserving valid stored entry timings and falling back to documented defaults only when configuration is absent.
    /// </summary>
    public static (string StartTime, string EndTime) ResolveShiftDisplayTimings(
        string? shiftType,
        string? storedStartTime,
        string? storedEndTime,
        IFeatureToggleService? featureToggleService,
        IReadOnlyDictionary<string, (string StartTime, string EndTime)>? configuredTimings = null)
    {
        var norm = NormalizeShiftTypeStatic(shiftType ?? string.Empty);

        var (defaultStart, defaultEnd) = ResolveConfiguredOrFallbackTimings(norm, featureToggleService, configuredTimings);

        bool isLegacyHardcodedShiftADefault = norm != "A"
            && string.Equals(storedStartTime?.Trim(), "08:00 AM", StringComparison.OrdinalIgnoreCase)
            && string.Equals(storedEndTime?.Trim(), "08:00 PM", StringComparison.OrdinalIgnoreCase);

        if (isLegacyHardcodedShiftADefault)
        {
            return (defaultStart, defaultEnd);
        }

        var resolvedStart = string.IsNullOrWhiteSpace(storedStartTime) ? defaultStart : storedStartTime.Trim();
        var resolvedEnd = string.IsNullOrWhiteSpace(storedEndTime) ? defaultEnd : storedEndTime.Trim();
        return (
            NormalizeShiftDisplayTime(resolvedStart, norm, isStart: true),
            NormalizeShiftDisplayTime(resolvedEnd, norm, isStart: false));
    }

    private static string NormalizeShiftDisplayTime(string rawTime, string normalizedShift, bool isStart)
    {
        if (string.IsNullOrWhiteSpace(rawTime))
            return rawTime;

        var trimmed = rawTime.Trim();
        bool hasNextDaySuffix = trimmed.IndexOf("(Next Day)", StringComparison.OrdinalIgnoreCase) >= 0;
        var core = System.Text.RegularExpressions.Regex
            .Replace(trimmed, @"\s*\(Next Day\)", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Trim();

        bool hasExplicitMeridiem =
            System.Text.RegularExpressions.Regex.IsMatch(core, @"\b(AM|PM)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (hasExplicitMeridiem && DateTime.TryParseExact(
            core,
            new[] { "h:mm tt", "hh:mm tt", "h:m tt", "h tt", "hh tt" },
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var explicitParsed))
        {
            var formatted = explicitParsed.ToString("hh:mm tt", System.Globalization.CultureInfo.InvariantCulture);
            return hasNextDaySuffix ? $"{formatted} (Next Day)" : formatted;
        }

        // Handle 24-hour inputs (e.g. "08:00", "14:00", "20:00", "22:00") or ambiguous 12-hour strings lacking AM/PM.
        if (TimeSpan.TryParse(core, System.Globalization.CultureInfo.InvariantCulture, out var ts))
        {
            int hour = ts.Hours;
            int min = ts.Minutes;
            if (!hasExplicitMeridiem && hour >= 1 && hour <= 11)
            {
                // Morning shift (A): start = AM, day/evening end = PM.
                // Night shifts (B/C): start = PM, morning end = AM.
                bool shouldBePm = normalizedShift == "A" ? !isStart : isStart;
                if (shouldBePm)
                    hour += 12;
            }

            var dt = DateTime.Today.AddHours(hour).AddMinutes(min);
            var formatted = dt.ToString("hh:mm tt", System.Globalization.CultureInfo.InvariantCulture);
            if (!hasNextDaySuffix && normalizedShift != "A" && !isStart && hour < 12)
                hasNextDaySuffix = true;
            return hasNextDaySuffix ? $"{formatted} (Next Day)" : formatted;
        }

        return trimmed;
    }

    private static (string StartTime, string EndTime) ResolveConfiguredOrFallbackTimings(
        string normalizedShift,
        IFeatureToggleService? featureToggleService,
        IReadOnlyDictionary<string, (string StartTime, string EndTime)>? configuredTimings)
    {
        if (configuredTimings != null)
        {
            foreach (var kv in configuredTimings)
            {
                if (string.Equals(NormalizeShiftTypeStatic(kv.Key), normalizedShift, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(kv.Value.StartTime)
                    && !string.IsNullOrWhiteSpace(kv.Value.EndTime))
                {
                    return (kv.Value.StartTime.Trim(), kv.Value.EndTime.Trim());
                }
            }
        }

        var featureKey = $"ShiftTiming_{normalizedShift}";
        if (featureToggleService != null && featureToggleService.IsFeatureEnabled(featureKey, defaultIfMissing: false))
        {
            var rawConfigured = featureToggleService.GetFeatureDisplayName(featureKey, string.Empty);
            if (TryParseTimingRange(rawConfigured, out var cfgStart, out var cfgEnd))
            {
                return (cfgStart, cfgEnd);
            }
        }

        // Documented fallback when station configuration and stored entry timings are absent:
        // A/B reflect standard 12h station operation; C uses standard 3-shift night window (22:00-06:00 Next Day).
        return normalizedShift switch
        {
            "B" => ("08:00 PM", "08:00 AM (Next Day)"),
            "C" => ("10:00 PM", "06:00 AM (Next Day)"),
            _ => ("08:00 AM", "08:00 PM")
        };
    }

    private static bool TryParseTimingRange(string? raw, out string startTime, out string endTime)
    {
        startTime = string.Empty;
        endTime = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string[] separators = { "|", " - ", " – ", " to " };
        foreach (var sep in separators)
        {
            var idx = raw.IndexOf(sep, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                var s = raw.Substring(0, idx).Trim();
                var e = raw.Substring(idx + sep.Length).Trim();
                if (!string.IsNullOrWhiteSpace(s) && !string.IsNullOrWhiteSpace(e))
                {
                    startTime = s;
                    endTime = e;
                    return true;
                }
            }
        }

        return false;
    }

    private static string NormalizeShiftTypeStatic(string shiftType)
    {
        if (string.IsNullOrWhiteSpace(shiftType))
            return "A";

        var clean = shiftType.Trim().ToUpperInvariant();
        return clean switch
        {
            "A" or "SHIFT A" or "I" or "SHIFT I" or "1" => "A",
            "B" or "SHIFT B" or "II" or "SHIFT II" or "2" => "B",
            "C" or "SHIFT C" or "III" or "SHIFT III" or "3" => "C",
            _ when clean.EndsWith("A") || clean.StartsWith("A") => "A",
            _ when clean.EndsWith("B") || clean.StartsWith("B") => "B",
            _ when clean.EndsWith("C") || clean.StartsWith("C") => "C",
            _ => clean
        };
    }
}
