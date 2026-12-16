using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;

namespace FuelPro.Core.Services;

public enum DsmShortageAnomalyKind
{
    StaleExcessOrBalancedShortageRow = 0,
    StaleShortageAmountMismatch = 1,
    DuplicateAutoShortageRows = 2,
    MissingAutoShortageRow = 3,
    SlaveEntryAutoShortageRow = 4,
    BlockedByChildRepayments = 5
}

public sealed class DsmShortageReconcileItem
{
    public int DsmEntryId { get; set; }
    public int ShiftId { get; set; }
    public DateTime ShiftDate { get; set; }
    public string ShiftType { get; set; } = string.Empty;
    public int PumpId { get; set; }
    public string DsmName { get; set; } = string.Empty;
    public DsmShortageAnomalyKind AnomalyKind { get; set; }
    public bool CanAutoRepair { get; set; }
    public bool IsSelected { get; set; }

    public decimal StoredHeaderGrossSales { get; set; }
    public decimal StoredHeaderTotalCollection { get; set; }
    public decimal StoredHeaderMismatch { get; set; }

    public decimal CanonicalGrossSales { get; set; }
    public decimal CanonicalTotalCollection { get; set; }
    public decimal CanonicalMismatch { get; set; }

    public bool ShouldUpdateEntryHeader { get; set; }
    public decimal TargetHeaderGrossSales { get; set; }
    public decimal TargetHeaderTotalCollection { get; set; }
    public decimal TargetHeaderMismatch { get; set; }

    public double EffectiveTargetShortage { get; set; }
    public List<int> ExistingPersonalDebtorIds { get; set; } = new();
    public double ExistingPersonalDebtorTotal { get; set; }
    public int? SurvivorPersonalDebtorId { get; set; }
    public List<int> DuplicateIdsToDelete { get; set; } = new();
    public int LinkedRepaymentCount { get; set; }
    public string Reason { get; set; } = string.Empty;

    public string ShiftLabel => $"{ShiftDate:dd-MMM-yyyy} ({ShiftType})";
    public string ExistingIdsDisplay => ExistingPersonalDebtorIds.Count > 0
        ? string.Join(", ", ExistingPersonalDebtorIds)
        : "None";
    public string AnomalyLabel => AnomalyKind switch
    {
        DsmShortageAnomalyKind.StaleExcessOrBalancedShortageRow => "Stale Row (No Shortage)",
        DsmShortageAnomalyKind.StaleShortageAmountMismatch => "Stale Shortage Amount",
        DsmShortageAnomalyKind.DuplicateAutoShortageRows => "Duplicate Shortage Rows",
        DsmShortageAnomalyKind.MissingAutoShortageRow => "Missing Shortage Row",
        DsmShortageAnomalyKind.SlaveEntryAutoShortageRow => "Attached to Slave Entry",
        DsmShortageAnomalyKind.BlockedByChildRepayments => "Blocked (Has Repayments)",
        _ => AnomalyKind.ToString()
    };
}

public sealed class DsmShortageReconcileScanResult
{
    public int TotalPrimaryEntriesScanned { get; set; }
    public List<DsmShortageReconcileItem> Items { get; set; } = new();
    public int SafeAutoCount { get; set; }
    public int ManualReviewCount { get; set; }
    public double TotalStaleDelta { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
}

public sealed class DsmShortageReconcileApplyResult
{
    public string? BackupFilePath { get; set; }
    public int HeadersUpdatedCount { get; set; }
    public int RowsUpdatedCount { get; set; }
    public int RowsDeletedCount { get; set; }
    public int RowsCreatedCount { get; set; }
    public int DuplicateRowsRemovedCount { get; set; }
    public int SkippedCount { get; set; }
    public bool AlreadyApplied { get; set; }
    public string SummaryMessage { get; set; } = string.Empty;
}

public interface IDsmPersonalDebtorReconciler
{
    Task<Result<DsmShortageReconcileScanResult>> ScanAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken ct = default);

    Task<Result<DsmShortageReconcileApplyResult>> ApplyAsync(
        IEnumerable<DsmShortageReconcileItem>? selectedItems = null,
        bool createBackup = true,
        CancellationToken ct = default);
}
