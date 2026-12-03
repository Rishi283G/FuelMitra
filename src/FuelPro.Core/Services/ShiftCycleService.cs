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
