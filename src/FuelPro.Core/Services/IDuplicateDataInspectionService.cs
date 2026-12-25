using FuelPro.Core.Models;

namespace FuelPro.Core.Services;

// ── DTOs returned by the inspection service ─────────────────────────────────

public class DsmEntryDuplicateGroup
{
    public DsmEntry OriginalRecord { get; set; } = null!;
    public List<DsmEntry> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public string Reason { get; set; } = string.Empty;
    public bool IsAmbiguousConflict { get; set; }
    public string AmbiguityReason { get; set; } = string.Empty;
    public bool OriginalHasNonEmptyPayment { get; set; }
    public decimal OriginalTotalCollection { get; set; }
    public int OriginalNozzleCount { get; set; }
    public bool DuplicateHasNonEmptyPayment { get; set; }
    public decimal DuplicateTotalCollection { get; set; }
    public string BusinessKey => $"Shift {OriginalRecord.ShiftId} | DSM: {OriginalRecord.DsmName} | Pump: {OriginalRecord.PumpId}";
}

public class ChildDuplicateRowDetail
{
    public string TableName { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public int? DsmEntryId { get; set; }
    public string PrimaryLabel { get; set; } = string.Empty;
    public string SecondaryLabel { get; set; } = string.Empty;
    public double Amount { get; set; }
    public string SyncGuid { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string MachineId { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public bool IsPossibleLegitimateRepeat { get; set; }
    public string DisplaySummary =>
        $"#{EntityId} | {PrimaryLabel} | ₹{Amount:N2} | GUID={SyncGuid} | Created={CreatedAt:dd-MMM HH:mm:ss} | Machine={MachineId}";
}

public class DebtorDuplicateSummaryItem
{
    public string DebtorName { get; set; } = string.Empty;
    public int GroupCount { get; set; }
    public int DuplicateRowCount { get; set; }
    public double TotalExtraAmount { get; set; }
}

public class CashDenomDuplicateGroup
{
    public int DsmEntryId { get; set; }
    public string CashType { get; set; } = string.Empty;
    public CashDenomination OriginalRecord { get; set; } = null!;
    public List<CashDenomination> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public double TotalExtraAmount => DuplicateRecords.Sum(d => d.TotalAmount);
    public string Reason { get; set; } = string.Empty;
    public ChildDuplicateRowDetail? OriginalDetails { get; set; }
    public List<ChildDuplicateRowDetail> DuplicateDetails { get; set; } = new();
}

public class PaymentCollectionDuplicateGroup
{
    public int DsmEntryId { get; set; }
    public PaymentCollection OriginalRecord { get; set; } = null!;
    public List<PaymentCollection> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public double TotalExtraAmount => DuplicateRecords.Sum(p => p.TotalDigitalPayments + p.CashDeposit + p.Others - p.CollectionReduction);
    public string Reason { get; set; } = string.Empty;
    public ChildDuplicateRowDetail? OriginalDetails { get; set; }
    public List<ChildDuplicateRowDetail> DuplicateDetails { get; set; } = new();
}

public class PersonalDebtorDuplicateGroup
{
    public int? DsmEntryId { get; set; }
    public string DsmName { get; set; } = string.Empty;
    public DsmPersonalDebtor OriginalRecord { get; set; } = null!;
    public List<DsmPersonalDebtor> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public double TotalExtraAmount => DuplicateRecords.Sum(p => p.Amount);
    public string Reason { get; set; } = string.Empty;
    public ChildDuplicateRowDetail? OriginalDetails { get; set; }
    public List<ChildDuplicateRowDetail> DuplicateDetails { get; set; } = new();
}

public class ChildDuplicateScanResult
{
    public DateTime ScannedAt { get; set; }
    public List<DebtorDuplicateSummaryItem> DebtorSummaries { get; set; } = new();
    public List<DebitEntryDuplicateGroup> DebitGroups { get; set; } = new();
    public List<CashDenomDuplicateGroup> CashDenomGroups { get; set; } = new();
    public List<PaymentCollectionDuplicateGroup> PaymentCollectionGroups { get; set; } = new();
    public List<ExpenseDuplicateGroup> ExpenseGroups { get; set; } = new();
    public List<PersonalDebtorDuplicateGroup> PersonalDebtorGroups { get; set; } = new();
    public int TotalDuplicateRows =>
        DebitGroups.Sum(g => g.DuplicateCount) +
        CashDenomGroups.Sum(g => g.DuplicateCount) +
        PaymentCollectionGroups.Sum(g => g.DuplicateCount) +
        ExpenseGroups.Sum(g => g.DuplicateCount) +
        PersonalDebtorGroups.Sum(g => g.DuplicateCount);
}

public class DebitEntryDuplicateGroup
{
    public DebitEntry OriginalRecord { get; set; } = null!;
    public List<DebitEntry> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public double TotalExtraAmount => DuplicateRecords.Sum(d => d.Amount);
    public string Reason { get; set; } = string.Empty;
    public ChildDuplicateRowDetail? OriginalDetails { get; set; }
    public List<ChildDuplicateRowDetail> DuplicateDetails { get; set; } = new();
}

public class ExpenseDuplicateGroup
{
    public Expense OriginalRecord { get; set; } = null!;
    public List<Expense> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public double TotalExtraAmount => DuplicateRecords.Sum(e => e.Amount);
    public string Reason { get; set; } = string.Empty;
    public bool IsPossibleLegitimateRepeat { get; set; }
    public ChildDuplicateRowDetail? OriginalDetails { get; set; }
    public List<ChildDuplicateRowDetail> DuplicateDetails { get; set; } = new();
}

public class RepaymentDuplicateGroup
{
    public CreditorRepayment OriginalRecord { get; set; } = null!;
    public List<CreditorRepayment> DuplicateRecords { get; set; } = new();
    public int DuplicateCount => DuplicateRecords.Count;
    public string Reason { get; set; } = string.Empty;
}

public class OrphanRecord
{
    public string EntityType { get; set; } = string.Empty;
    public int EntityId { get; set; }
    public string Description { get; set; } = string.Empty;
}

public class SlavePrimaryMismatchReportItem
{
    public int SlaveDsmEntryId { get; set; }
    public int SlaveShiftId { get; set; }
    public DateTime? ShiftDate { get; set; }
    public string ShiftType { get; set; } = string.Empty;
    public int SlavePumpId { get; set; }
    public string SlaveDsmName { get; set; } = string.Empty;
    public int? ReconciledToPumpId { get; set; }
    public int? PrimaryShiftId { get; set; }
    public int? PrimaryPumpId { get; set; }
    public string PrimaryDsmName { get; set; } = string.Empty;
    public double SlaveGrossSales { get; set; }
    public string MismatchReason { get; set; } = string.Empty;
}

public class DuplicateShiftDsmGroupReportItem
{
    public int ShiftId { get; set; }
    public DateTime? ShiftDate { get; set; }
    public string ShiftType { get; set; } = string.Empty;
    public int PumpId { get; set; }
    public string DsmName { get; set; } = string.Empty;
    public int EntryCount { get; set; }
    public List<int> EntryIds { get; set; } = new();
    public string EntryIdsDisplay => string.Join(", ", EntryIds.Select(id => $"#{id}"));
    public bool ReadingsDiffer { get; set; }
    public string RoleSummary { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
}

public class DataIntegrityReport
{
    public int DuplicateDsmEntries { get; set; }
    public int DuplicateDebitEntries { get; set; }
    public int DuplicateExpenses { get; set; }
    public int DuplicateRepayments { get; set; }
    public int OrphanRecords { get; set; }
    public int BrokenForeignKeys { get; set; }
    public bool HasIssues =>
        DuplicateDsmEntries > 0 ||
        DuplicateDebitEntries > 0 ||
        DuplicateExpenses > 0 ||
        DuplicateRepayments > 0 ||
        OrphanRecords > 0 ||
        BrokenForeignKeys > 0;
    public DateTime ScannedAt { get; set; }
    public List<DsmEntryDuplicateGroup> DsmEntryGroups { get; set; } = new();
    public List<DebitEntryDuplicateGroup> DebitEntryGroups { get; set; } = new();
    public List<ExpenseDuplicateGroup> ExpenseGroups { get; set; } = new();
    public List<RepaymentDuplicateGroup> RepaymentGroups { get; set; } = new();
    public List<OrphanRecord> Orphans { get; set; } = new();
    public List<SlavePrimaryMismatchReportItem> MismatchedSlavePrimaries { get; set; } = new();
    public List<DuplicateShiftDsmGroupReportItem> DuplicateShiftDsmGroups { get; set; } = new();
}

// ── Interface ────────────────────────────────────────────────────────────────

public interface IDuplicateDataInspectionService
{
    /// <summary>
    /// Runs a complete integrity scan and returns the report.
    /// </summary>
    Task<DataIntegrityReport> RunFullScanAsync();

    /// <summary>
    /// Returns duplicate DsmEntry groups (same ShiftId + PumpId + DsmName).
    /// </summary>
    Task<List<DsmEntryDuplicateGroup>> FindDuplicateDsmEntriesAsync();

    /// <summary>
    /// Returns duplicate DebitEntry groups within the same DsmEntry.
    /// </summary>
    Task<List<DebitEntryDuplicateGroup>> FindDuplicateDebitEntriesAsync();

    /// <summary>
    /// Returns duplicate Expense groups within the same DsmEntry.
    /// </summary>
    Task<List<ExpenseDuplicateGroup>> FindDuplicateExpensesAsync();

    /// <summary>
    /// Returns duplicate CreditorRepayment groups (same creditor, date, amount, mode).
    /// </summary>
    Task<List<RepaymentDuplicateGroup>> FindDuplicateRepaymentsAsync();

    /// <summary>
    /// Returns orphan child records whose parent DsmEntry no longer exists.
    /// </summary>
    Task<List<OrphanRecord>> FindOrphanRecordsAsync();

    /// <summary>
    /// Returns the most recent scan result without re-scanning.
    /// </summary>
    DataIntegrityReport? GetCachedReport();

    /// <summary>
    /// Read-only report of connected slave DsmEntries whose linked primary differs in DsmName or ShiftId,
    /// is missing, self-references, or is itself a slave.
    /// </summary>
    Task<List<SlavePrimaryMismatchReportItem>> FindMismatchedSlavePrimariesAsync();

    /// <summary>
    /// Read-only report of all (ShiftId, DsmName, PumpId) groups having more than 1 DsmEntry row,
    /// including groups whose nozzle readings differ.
    /// </summary>
    Task<List<DuplicateShiftDsmGroupReportItem>> FindDuplicateShiftDsmGroupsAsync();

    /// <summary>
    /// Scans all debtors and child tables (DebitEntries, CashDenominations, PaymentCollections,
    /// Expenses explicitly flagged when possible legitimate repeat, and DsmPersonalDebtors)
    /// returning SyncGuid, CreatedAt, machine_id lineage and per-debtor extra amounts.
    /// </summary>
    Task<ChildDuplicateScanResult> FindDuplicateChildRowsAsync();
}
