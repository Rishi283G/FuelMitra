using System;
using System.Collections.Generic;
using System.Linq;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;

namespace FuelPro.Core.Services;

/// <summary>
/// Provides shared reconciliation safeguards and breakdown filtering so the
/// Shift Total and Day Total UI views match their printed HTML reports identically.
/// </summary>
public static class ReportReconciliationHelper
{
    public const double ReconciliationTolerance = 0.01;

    /// <summary>
    /// Matches Pine Labs collection codes and display names (PINELAB* or PINE*CARD)
    /// using the same normalization rules as the Shift Total and Day Total print templates.
    /// </summary>
    public static bool IsPineLabCodeOrName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        var clean = value.Trim()
            .ToUpperInvariant()
            .Replace(" ", string.Empty)
            .Replace("_", string.Empty)
            .Replace("-", string.Empty);

        return clean.Contains("PINELAB", StringComparison.Ordinal)
            || (clean.Contains("PINE", StringComparison.Ordinal) && clean.Contains("CARD", StringComparison.Ordinal));
    }

    public static bool IsPineLabCollectionType(CollectionTypeMaster? type) =>
        type != null && (IsPineLabCodeOrName(type.Code) || IsPineLabCodeOrName(type.DisplayName));

    public static bool IsOilOrDefCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return false;
        return category.Contains("Oil", StringComparison.OrdinalIgnoreCase)
            || category.Contains("DEF", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Identifies informational debtor recovery rows (e.g. Bank / Cheque Recovery)
    /// excluded from both print reconciliation tables and UI collection lists.
    /// </summary>
    public static bool IsInformationalRecoveryRow(CollectionCategoryDto? item)
    {
        if (item == null || !item.IsInformational) return false;
        var cat = item.Category ?? string.Empty;
        return cat.Contains("Recovery", StringComparison.OrdinalIgnoreCase)
            || cat.Contains("Repayment", StringComparison.OrdinalIgnoreCase)
            || (Math.Abs(item.BaseAmount) < 0.0001 && item.RecoveryAmount > 0);
    }

    public static bool IsExcludedFromActualCollection(CollectionCategoryDto? item)
    {
        if (item == null) return true;
        var cat = item.Category ?? string.Empty;
        return string.Equals(cat, "DSM Short", StringComparison.Ordinal)
            || item.IsInformational
            || cat.EndsWith("Testing", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cat, "Others", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cat, "Other", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsManualInformationalOilOrDefRow(CollectionCategoryDto? item)
    {
        if (item == null) return false;
        var cat = (item.Category ?? string.Empty).Trim();
        return string.Equals(cat, "Oil Sale", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cat, "DEF Sale", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Computes authoritative Pine Labs total across DSM summary rows without double-counting
    /// rows represented in both <see cref="DsmSummaryRowDto.PineLabsCard"/> and <see cref="DsmSummaryRowDto.DynamicCollections"/>.
    /// </summary>
    public static double ComputeDsmPineLabTotal(IEnumerable<DsmSummaryRowDto>? dsmRows)
    {
        if (dsmRows == null) return 0;

        double total = 0;
        foreach (var row in dsmRows)
        {
            double scalarPine = row.PineLabsCard;
            double dynPine = 0;

            if (row.DynamicCollections != null)
            {
                foreach (var kv in row.DynamicCollections)
                {
                    if (IsPineLabCodeOrName(kv.Key))
                    {
                        dynPine += kv.Value;
                    }
                }
            }

            double rowPine = (scalarPine > 0 && dynPine > 0)
                ? Math.Max(scalarPine, dynPine)
                : (scalarPine > 0 ? scalarPine : dynPine);
            total += rowPine;
        }

        return total;
    }

    /// <summary>
    /// Ensures a ShiftReportDto applies the exact Pine Labs, Oil &amp; DEF, expected-sale,
    /// and ActualCollection/Difference reconciliation rules used by FinalCalculationPrintTemplate.
    /// </summary>
    public static void EnsureShiftReportReconciliationParity(ShiftReportDto? report)
    {
        if (report == null) return;

        report.DsmSummaryRows ??= new List<DsmSummaryRowDto>();
        report.CollectionBreakdown ??= new List<CollectionCategoryDto>();

        var result = ApplyReconciliationSafeguards(
            report.DsmSummaryRows,
            report.CollectionBreakdown,
            report.OilDefSales,
            report.OilDefSalesTotal,
            (report.DsrFuelSales != null && report.DsrFuelSales.Count > 0) || report.DsrTotalFuelAmount > 0,
            report.DsrTotalFuelAmount,
            report.TotalFuelAmount,
            report.IncludedDebtorRepaymentsTotal,
            report.ManualOilSaleTotal + report.ManualDefSaleTotal);

        report.ActualCollection = result.ActualCollection;
        report.GrandTotalSaleAmount = result.GrandTotalSaleAmount;
        report.ExpectedCollection = result.ExpectedCollection;
        report.Difference = result.Difference;
        report.IsBalanced = result.IsBalanced;
        report.BalancedStatus = result.BalancedStatus;
    }

    /// <summary>
    /// Ensures a DayReportDto applies the exact Pine Labs, Oil &amp; DEF, expected-sale,
    /// and ActualCollection/Difference reconciliation rules used by DayTotalPrintTemplate.
    /// </summary>
    public static void EnsureDayReportReconciliationParity(DayReportDto? report)
    {
        if (report == null) return;

        report.DsmSummaryRows ??= new List<DsmSummaryRowDto>();
        report.CollectionBreakdown ??= new List<CollectionCategoryDto>();

        var result = ApplyReconciliationSafeguards(
            report.DsmSummaryRows,
            report.CollectionBreakdown,
            report.OilDefSales,
            report.OilDefSalesTotal,
            (report.DsrFuelSales != null && report.DsrFuelSales.Count > 0) || report.DsrTotalFuelAmount > 0,
            report.DsrTotalFuelAmount,
            report.TotalFuelAmount,
            report.IncludedDebtorRepaymentsTotal,
            report.ManualOilSaleTotal + report.ManualDefSaleTotal);

        report.ActualCollection = result.ActualCollection;
        report.GrandTotalSaleAmount = result.GrandTotalSaleAmount;
        report.ExpectedCollection = result.ExpectedCollection;
        report.Difference = result.Difference;
        report.IsBalanced = result.IsBalanced;
        report.BalancedStatus = result.BalancedStatus;
    }

    private static (
        double ActualCollection,
        double GrandTotalSaleAmount,
        double ExpectedCollection,
        double Difference,
        bool IsBalanced,
        string BalancedStatus) ApplyReconciliationSafeguards(
        List<DsmSummaryRowDto> dsmRows,
        List<CollectionCategoryDto> breakdown,
        List<OilDefSaleDisplayRow>? oilDefRows,
        double oilDefSalesTotal,
        bool hasDsrFuelSales,
        double dsrTotalFuelAmount,
        double totalFuelAmount,
        double includedDebtorRepaymentsTotal = 0,
        double manualOilDefTotal = 0)
    {
        double oilDefTot = (oilDefRows != null && oilDefRows.Count > 0)
            ? oilDefRows.Sum(s => s.Total)
            : oilDefSalesTotal;

        bool hasOilInBreakdown = breakdown.Any(c => !IsManualInformationalOilOrDefRow(c) && IsOilOrDefCategory(c.Category));
        if (oilDefTot > 0 && !hasOilInBreakdown)
        {
            breakdown.Add(new CollectionCategoryDto
            {
                Category = "Oil & DEF Sales",
                DescriptionWithBreakdown = "Oil & DEF Sales",
                Amount = oilDefTot,
                BaseAmount = oilDefTot,
                RecoveryAmount = 0
            });
        }

        double dsmPineLabTotal = ComputeDsmPineLabTotal(dsmRows);
        var pineEntry = breakdown.FirstOrDefault(c =>
            IsPineLabCodeOrName(c.Category) || IsPineLabCodeOrName(c.DescriptionWithBreakdown));
        double currentBreakdownPineAmt = pineEntry?.Amount ?? 0;

        if (dsmPineLabTotal > 0 && currentBreakdownPineAmt < dsmPineLabTotal - ReconciliationTolerance)
        {
            if (pineEntry != null)
            {
                pineEntry.Amount = dsmPineLabTotal;
                pineEntry.BaseAmount = dsmPineLabTotal;
            }
            else
            {
                breakdown.Add(new CollectionCategoryDto
                {
                    Category = "PineLab Card",
                    DescriptionWithBreakdown = "PineLab Card",
                    Amount = dsmPineLabTotal,
                    BaseAmount = dsmPineLabTotal,
                    RecoveryAmount = 0
                });
            }
        }

        double pureFuel = hasDsrFuelSales ? dsrTotalFuelAmount : totalFuelAmount;
        double canonicalExpectedSale = pureFuel + oilDefTot;

        double updatedGrandTotal = canonicalExpectedSale;
        double updatedExpected = canonicalExpectedSale + Math.Max(0, manualOilDefTotal) + Math.Max(0, includedDebtorRepaymentsTotal);

        double actualCollection = breakdown
            .Where(c => !IsExcludedFromActualCollection(c))
            .Sum(c => c.Amount);

        double rawDiff = actualCollection - updatedExpected;
        double difference = Math.Abs(rawDiff) < 0.005 ? 0 : rawDiff;
        bool isBalanced = Math.Abs(difference) < ReconciliationTolerance;
        string balancedStatus = isBalanced ? "Balanced" : (difference < 0 ? "Short" : "Excess");

        return (actualCollection, updatedGrandTotal, updatedExpected, difference, isBalanced, balancedStatus);
    }
}
