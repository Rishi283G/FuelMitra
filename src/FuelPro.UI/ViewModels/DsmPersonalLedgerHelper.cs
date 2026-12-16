using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Data;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.UI.ViewModels;

public sealed class DsmPersonalLedgerBuildResult
{
    public List<DsmPersonalDebtorLedgerRow> Rows { get; init; } = new();
    public double OpeningBalance { get; init; }
    public double TotalBorrowed { get; init; }
    public double TotalRepaid { get; init; }
    public double ClosingOutstanding { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public int TransactionCount { get; init; }
}

/// <summary>
/// Shared query, normalization, chronological running-balance, and footer reconciliation
/// logic for both Admin (<see cref="DsmPersonalDebtorViewModel"/>) and Owner
/// (<see cref="DsmPerformanceViewModel"/>) DSM Loss &amp; Ledger screens.
/// </summary>
public static class DsmPersonalLedgerHelper
{
    public static string NormalizeDsmName(string? name) =>
        (name ?? string.Empty).Trim();

    /// <summary>
    /// Formats genuine repayment metadata from the repayment entity itself.
    /// Never copies the parent debtor's Remarks and never fabricates descriptions.
    /// </summary>
    public static string FormatRepaymentDescription(DsmPersonalDebtorRepayment repayment)
    {
        string tidBatchInfo = string.Empty;
        if (string.Equals(repayment.PaymentMethod, "Cheque", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(repayment.CardTid))
            {
                tidBatchInfo = $" (Cheque No: {repayment.CardTid.Trim()})";
            }
        }
        else if (!string.IsNullOrWhiteSpace(repayment.CardTid) || !string.IsNullOrWhiteSpace(repayment.CardBatch))
        {
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(repayment.CardTid)) details.Add($"TID: {repayment.CardTid.Trim()}");
            if (!string.IsNullOrWhiteSpace(repayment.CardBatch)) details.Add($"Batch: {repayment.CardBatch.Trim()}");
            tidBatchInfo = $" ({string.Join(", ", details)})";
        }

        return $"Repayment via {repayment.PaymentMethod}{tidBatchInfo}";
    }

    /// <summary>
    /// Returns only genuine repayment-specific remarks/source metadata present on the repayment row.
    /// </summary>
    public static string? GetRepaymentRemarks(DsmPersonalDebtorRepayment repayment) =>
        string.IsNullOrWhiteSpace(repayment.Source) ? null : repayment.Source.Trim();

    public static async Task<List<DsmPersonalDebtorSummaryRow>> LoadSummariesAsync(FuelProDbContext dbContext)
    {
        var dsmUsers = await dbContext.DsmUsers
            .AsNoTracking()
            .Select(u => u.FullName)
            .ToListAsync();

        var dsmProfiles = await dbContext.DsmProfiles
            .AsNoTracking()
            .Select(p => p.DsmName)
            .ToListAsync();

        var allDsms = dsmUsers.Concat(dsmProfiles)
            .Select(NormalizeDsmName)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var debtorsList = await dbContext.DsmPersonalDebtors
            .AsNoTracking()
            .ToListAsync();

        var repaymentsList = await dbContext.DsmPersonalDebtorRepayments
            .AsNoTracking()
            .ToListAsync();

        var activeDsmOpeningBalances = await dbContext.OpeningBalances
            .AsNoTracking()
            .Where(o => o.EntityType == "DsmLoss" && o.IsActive)
            .ToListAsync();

        var positiveExcessEntries = await dbContext.DsmEntries
            .AsNoTracking()
            .Where(e => !e.ReconciledToPumpId.HasValue && e.DsmName != null && e.Mismatch > 0.005m)
            .Select(e => new { e.DsmName, e.Mismatch })
            .ToListAsync();

        var excessByDsm = positiveExcessEntries
            .GroupBy(e => NormalizeDsmName(e.DsmName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => Math.Round((double)x.Mismatch, 4)), StringComparer.OrdinalIgnoreCase);

        var debtorsGrouped = debtorsList
            .GroupBy(d => NormalizeDsmName(d.DsmName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var openingBalancesByDsm = activeDsmOpeningBalances
            .GroupBy(o => NormalizeDsmName(o.EntityIdentifier), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var summaryList = new List<DsmPersonalDebtorSummaryRow>();
        var allKeys = allDsms
            .Concat(debtorsGrouped.Keys)
            .Concat(openingBalancesByDsm.Keys)
            .Concat(excessByDsm.Keys)
            .Select(NormalizeDsmName)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var dsm in allKeys)
        {
            double operationalBorrowed = 0;
            double openingBalance = 0;
            double totalRepaid = 0;

            bool hasOpeningAnchorInDebtors = false;

            if (debtorsGrouped.TryGetValue(dsm, out var debits))
            {
                operationalBorrowed = debits
                    .Where(d => d.EntryType != "OpeningBalance" && d.EntryType != "DeactivatedOpening")
                    .Sum(d => d.Amount);

                hasOpeningAnchorInDebtors = debits.Any(d =>
                    d.EntryType == "OpeningBalance" || d.EntryType == "DeactivatedOpening");

                openingBalance = debits
                    .Where(d => d.EntryType == "OpeningBalance")
                    .Sum(d => d.Amount);

                // Keep all repayments associated with any debtor record for this DSM,
                // including repayments linked to a now-deactivated opening balance anchor.
                var allDebtorIds = debits.Select(d => d.Id).ToHashSet();
                totalRepaid = repaymentsList
                    .Where(r => allDebtorIds.Contains(r.DsmPersonalDebtorId))
                    .Sum(r => r.Amount);
            }

            if (!hasOpeningAnchorInDebtors && openingBalancesByDsm.TryGetValue(dsm, out var obRows))
            {
                openingBalance = obRows.Sum(o => o.Amount);
            }

            if (excessByDsm.TryGetValue(dsm, out var excessCredit))
            {
                totalRepaid += excessCredit;
            }

            summaryList.Add(new DsmPersonalDebtorSummaryRow
            {
                DsmName = dsm,
                OpeningBalance = openingBalance,
                TotalBorrowed = operationalBorrowed,
                TotalRepaid = totalRepaid
            });
        }

        return summaryList
            .OrderBy(s => s.DsmName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static async Task<(DateTime StartDate, DateTime EndDate)> GetAllHistoryRangeAsync(
        FuelProDbContext dbContext,
        string? dsmName)
    {
        var normalizedName = NormalizeDsmName(dsmName);
        var today = DateTime.Today;
        var defaultStart = new DateTime(today.Year, today.Month, 1);

        if (string.IsNullOrEmpty(normalizedName))
        {
            return (defaultStart, today);
        }

        var debtorDates = await dbContext.DsmPersonalDebtors
            .AsNoTracking()
            .Where(d => d.DsmName != null &&
                        d.EntryType != "DeactivatedOpening" &&
                        EF.Functions.Collate(d.DsmName.Trim(), "NOCASE") == normalizedName)
            .Select(d => d.Date)
            .ToListAsync();

        var repaymentDates = await dbContext.DsmPersonalDebtorRepayments
            .AsNoTracking()
            .Include(r => r.DsmPersonalDebtor)
            .Where(r => r.DsmPersonalDebtor != null &&
                        r.DsmPersonalDebtor.DsmName != null &&
                        EF.Functions.Collate(r.DsmPersonalDebtor.DsmName.Trim(), "NOCASE") == normalizedName)
            .Select(r => r.Date)
            .ToListAsync();

        var obDates = await dbContext.OpeningBalances
            .AsNoTracking()
            .Where(o => o.EntityType == "DsmLoss" &&
                        o.IsActive &&
                        o.EntityIdentifier != null &&
                        EF.Functions.Collate(o.EntityIdentifier.Trim(), "NOCASE") == normalizedName)
            .Select(o => o.OpeningDate)
            .ToListAsync();

        var excessDates = await dbContext.DsmEntries
            .AsNoTracking()
            .Include(e => e.Shift)
            .Where(e => !e.ReconciledToPumpId.HasValue &&
                        e.DsmName != null &&
                        e.Mismatch > 0.005m &&
                        EF.Functions.Collate(e.DsmName.Trim(), "NOCASE") == normalizedName)
            .Select(e => e.Shift != null ? e.Shift.ShiftDate : e.CreatedAt.Date)
            .ToListAsync();

        var allDates = debtorDates
            .Concat(repaymentDates)
            .Concat(obDates)
            .Concat(excessDates)
            .Select(d => d.Date)
            .ToList();

        if (allDates.Count == 0)
        {
            return (defaultStart, today);
        }

        var minDate = allDates.Min();
        var maxDate = allDates.Max();
        return (minDate, maxDate > today ? maxDate : today);
    }

    public static async Task<DsmPersonalLedgerBuildResult> BuildLedgerAsync(
        FuelProDbContext dbContext,
        string? rawDsmName,
        DateTime startDate,
        DateTime endDate)
    {
        var normalizedName = NormalizeDsmName(rawDsmName);
        if (string.IsNullOrEmpty(normalizedName))
        {
            return new DsmPersonalLedgerBuildResult();
        }

        var start = startDate.Date;
        var end = endDate.Date;
        if (start > end)
        {
            return new DsmPersonalLedgerBuildResult
            {
                StatusMessage = "Start date cannot be after end date."
            };
        }

        // Load DSM-matching debtors & repayments server-side using SQLite NOCASE + TRIM.
        var allDsmDebtors = await dbContext.DsmPersonalDebtors
            .AsNoTracking()
            .Include(d => d.DsmEntry)
                .ThenInclude(e => e!.Shift)
            .Where(d => d.DsmName != null &&
                        EF.Functions.Collate(d.DsmName.Trim(), "NOCASE") == normalizedName)
            .ToListAsync();

        var allDsmRepayments = await dbContext.DsmPersonalDebtorRepayments
            .AsNoTracking()
            .Include(r => r.DsmPersonalDebtor)
            .Include(r => r.Shift)
            .Where(r => r.DsmPersonalDebtor != null &&
                        r.DsmPersonalDebtor.DsmName != null &&
                        EF.Functions.Collate(r.DsmPersonalDebtor.DsmName.Trim(), "NOCASE") == normalizedName)
            .ToListAsync();

        var allDsmExcessEntries = (await dbContext.DsmEntries
            .AsNoTracking()
            .Include(e => e.Shift)
            .Where(e => !e.ReconciledToPumpId.HasValue &&
                        e.DsmName != null &&
                        EF.Functions.Collate(e.DsmName.Trim(), "NOCASE") == normalizedName)
            .ToListAsync())
            .Where(e => e.Mismatch > 0.005m)
            .Select(e => (
                Entry: e,
                Date: (e.Shift?.ShiftDate ?? e.CreatedAt).Date,
                Amount: Math.Round((double)e.Mismatch, 4)))
            .ToList();

        bool hasAnchorRecordInDebtors = allDsmDebtors.Any(d =>
            d.EntryType == "OpeningBalance" || d.EntryType == "DeactivatedOpening");

        var fallbackOpeningBalances = hasAnchorRecordInDebtors
            ? new List<OpeningBalance>()
            : await dbContext.OpeningBalances
                .AsNoTracking()
                .Where(o => o.EntityType == "DsmLoss" &&
                            o.IsActive &&
                            o.EntityIdentifier != null &&
                            EF.Functions.Collate(o.EntityIdentifier.Trim(), "NOCASE") == normalizedName)
                .ToListAsync();

        // Active opening balance anchors (never double-count OpeningBalances with DsmPersonalDebtors anchor).
        var openingAnchors = allDsmDebtors
            .Where(d => d.EntryType == "OpeningBalance")
            .Select(d => (Id: d.Id, Date: d.Date, Amount: d.Amount, Remarks: d.Remarks, CreatedAt: d.CreatedAt))
            .Concat(fallbackOpeningBalances.Select(o => (
                Id: -o.OpeningBalanceId,
                Date: o.OpeningDate,
                Amount: o.Amount,
                Remarks: (string?)(string.IsNullOrWhiteSpace(o.Notes) ? "Historical Opening Balance" : o.Notes),
                CreatedAt: o.CreatedAt)))
            .ToList();

        var operationalDebtors = allDsmDebtors
            .Where(d => d.EntryType != "OpeningBalance" && d.EntryType != "DeactivatedOpening")
            .ToList();

        // Strictly before start date (< start): carry-forward opening balance.
        double priorOpeningAnchors = openingAnchors
            .Where(a => a.Date.Date < start)
            .Sum(a => a.Amount);

        double priorOperationalDebits = operationalDebtors
            .Where(d => d.Date.Date < start)
            .Sum(d => d.Amount);

        double priorRepayments = allDsmRepayments
            .Where(r => r.Date.Date < start)
            .Sum(r => r.Amount);

        double priorExcessCredits = allDsmExcessEntries
            .Where(x => x.Date < start)
            .Sum(x => x.Amount);

        double carryForwardOpening = priorOpeningAnchors + priorOperationalDebits - priorRepayments - priorExcessCredits;

        // Within selected range [start, end] inclusive.
        var inPeriodOpeningAnchors = openingAnchors
            .Where(a => a.Date.Date >= start && a.Date.Date <= end)
            .ToList();

        var inPeriodOperational = operationalDebtors
            .Where(d => d.Date.Date >= start && d.Date.Date <= end)
            .ToList();

        var inPeriodRepayments = allDsmRepayments
            .Where(r => r.Date.Date >= start && r.Date.Date <= end)
            .ToList();

        var inPeriodExcess = allDsmExcessEntries
            .Where(x => x.Date >= start && x.Date <= end)
            .ToList();

        var list = new List<DsmPersonalDebtorLedgerRow>();

        foreach (var a in inPeriodOpeningAnchors)
        {
            list.Add(new DsmPersonalDebtorLedgerRow
            {
                TransactionId = a.Id,
                TransactionType = "OpeningBalance",
                Date = a.Date,
                Shift = "—",
                Description = "Historical Opening Balance",
                Debit = a.Amount,
                Credit = 0,
                FuelProduct = "Opening Balance",
                Remarks = a.Remarks,
                Amount = a.Amount,
                CreatedAt = a.CreatedAt,
                CanEdit = false
            });
        }

        foreach (var d in inPeriodOperational)
        {
            string description;
            if (!string.IsNullOrWhiteSpace(d.FuelProduct))
            {
                description = $"Advance ({d.FuelProduct})";
            }
            else if (!string.IsNullOrWhiteSpace(d.Remarks) && d.Remarks.Contains("Shortage", StringComparison.OrdinalIgnoreCase))
            {
                description = "Shift Shortage (DSM Loss)";
            }
            else
            {
                description = "Borrowed / Advance";
            }

            list.Add(new DsmPersonalDebtorLedgerRow
            {
                TransactionId = d.Id,
                TransactionType = "Borrow",
                Date = d.Date,
                Shift = d.DsmEntry?.Shift?.ShiftType ?? "—",
                Description = description,
                Debit = d.Amount,
                Credit = 0,
                FuelProduct = d.FuelProduct,
                Remarks = d.Remarks,
                PaymentMethod = d.PaymentMethod,
                CardTid = d.CardTid,
                CardBatch = d.CardBatch,
                Amount = d.Amount,
                CreatedAt = d.CreatedAt,
                CanEdit = true
            });
        }

        foreach (var c in inPeriodRepayments)
        {
            list.Add(new DsmPersonalDebtorLedgerRow
            {
                TransactionId = c.Id,
                TransactionType = "Repayment",
                Date = c.Date,
                Shift = c.Shift != null && !string.IsNullOrWhiteSpace(c.Shift.ShiftType) ? c.Shift.ShiftType : "—",
                Description = FormatRepaymentDescription(c),
                Debit = 0,
                Credit = c.Amount,
                PaymentMethod = c.PaymentMethod,
                CardTid = c.CardTid,
                CardBatch = c.CardBatch,
                Amount = c.Amount,
                Remarks = GetRepaymentRemarks(c),
                CreatedAt = c.CreatedAt,
                CanEdit = false
            });
        }

        foreach (var ex in inPeriodExcess)
        {
            var shiftCode = ex.Entry.Shift?.ShiftType ?? string.Empty;
            list.Add(new DsmPersonalDebtorLedgerRow
            {
                TransactionId = -1000000 - ex.Entry.DsmEntryId,
                TransactionType = "Excess",
                Date = ex.Date,
                Shift = string.IsNullOrWhiteSpace(shiftCode) ? "—" : shiftCode,
                Description = "Shift Excess (Offset)",
                Debit = 0,
                Credit = ex.Amount,
                Remarks = $"Auto Shift Excess (Pump {ex.Entry.PumpId}, Shift {shiftCode})",
                Amount = ex.Amount,
                CreatedAt = ex.Entry.CreatedAt,
                CanEdit = false
            });
        }

        var sorted = list
            .OrderBy(x => x.Date.Date)
            .ThenBy(x => x.TransactionType switch
            {
                "OpeningBalance" => 0,
                "Borrow" => 1,
                "Excess" => 2,
                _ => 3
            })
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.TransactionId)
            .ToList();

        var finalRows = new List<DsmPersonalDebtorLedgerRow>();
        double running = carryForwardOpening;

        if (carryForwardOpening != 0 || priorOpeningAnchors > 0 || priorOperationalDebits > 0 || priorRepayments > 0 || priorExcessCredits > 0)
        {
            finalRows.Add(new DsmPersonalDebtorLedgerRow
            {
                TransactionId = 0,
                TransactionType = "OpeningBalance",
                Date = start,
                Shift = "—",
                Description = "Opening Balance",
                Debit = 0,
                Credit = 0,
                RunningBalance = carryForwardOpening,
                CanEdit = false
            });
        }

        foreach (var item in sorted)
        {
            running += item.Debit - item.Credit;
            item.RunningBalance = running;
            finalRows.Add(item);
        }

        double totalOpeningBalance = carryForwardOpening + inPeriodOpeningAnchors.Sum(a => a.Amount);
        double totalBorrowed = inPeriodOperational.Sum(d => d.Amount);
        double totalRepaid = inPeriodRepayments.Sum(r => r.Amount) + inPeriodExcess.Sum(x => x.Amount);
        double closingOutstanding = totalOpeningBalance + totalBorrowed - totalRepaid;

        return new DsmPersonalLedgerBuildResult
        {
            Rows = finalRows,
            OpeningBalance = totalOpeningBalance,
            TotalBorrowed = totalBorrowed,
            TotalRepaid = totalRepaid,
            ClosingOutstanding = closingOutstanding,
            TransactionCount = sorted.Count,
            StatusMessage = sorted.Count > 0 ? $"Loaded {sorted.Count} transactions." : "No transactions found in date range."
        };
    }
}
