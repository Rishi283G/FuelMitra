using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;

namespace FuelPro.Core.Services;

public enum HistoricalIntegrityCategory
{
    ForeignNozzleReadingsAttached = 0,
    DuplicateNozzleRowsInEntry = 1,
    StaleConnectedPumpMetadata = 2,
    SelfReferencingSlave = 3,
    MismatchedOrDuplicateSlaveLink = 4,
    ZeroGrossSalesHeaderWithChildReadings = 5,
    SummaryVsStoredHeaderDiscrepancy = 6,
    FaultyAutoConnectedPump = 7
}

public enum HistoricalIntegritySeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum HistoricalRepairConfidence
{
    Ambiguous = 0,
    Medium = 1,
    High = 2
}

public enum HistoricalRepairAction
{
    NoneManualReview = 0,
    DeleteForeignNozzleReadingsAndClearStaleConnectedPump = 1,
    DeleteForeignNozzleReadings = 2,
    DeduplicateIdenticalNozzleRows = 3,
    ClearStaleConnectedPumpMetadata = 4,
    RelinkSelfReferencingSlave = 5,
    RecalculateStoredFinancialHeader = 6,
    RelinkSlaveToVerifiedPrimary = 7,
    UnlinkSlaveToStandalone = 8,
    DeleteVerifiedSlaveEntry = 9,
    ReplaceOrEditVerifiedNozzleReadings = 10,
    DetachConnectedPumpAndRecalculate = 11
}

public enum ManualReviewStatus
{
    PendingReview = 0,
    ReviewedRepairApproved = 1,
    ReviewedNoChange = 2,
    NeedsMoreEvidence = 3,
    RepairApplied = 4
}

public sealed class HistoricalNozzleOwnershipItem
{
    public int NozzleReadingId { get; set; }
    public int NozzleNumber { get; set; }
    public int PhysicalPumpId { get; set; }
    public string FuelType { get; set; } = string.Empty;
    public double OpeningReading { get; set; }
    public double ClosingReading { get; set; }
    public double SaleLitres { get; set; }
    public double Rate { get; set; }
    public double Amount { get; set; }
    public string? RemoteGuid { get; set; }
    public bool IsInEntryPumpScope { get; set; }
    public bool IsDuplicateNozzleNumber { get; set; }
    public string OwnershipNote { get; set; } = string.Empty;
}

public sealed class HistoricalCandidateParentOption
{
    public int DsmEntryId { get; set; }
    public string? RemoteGuid { get; set; }
    public int ShiftId { get; set; }
    public DateTime ShiftDate { get; set; }
    public string ShiftType { get; set; } = string.Empty;
    public int PumpId { get; set; }
    public int? ConnectedPumpId { get; set; }
    public string? ConnectedPumpIdsJson { get; set; }
    public string DsmName { get; set; } = string.Empty;
    public decimal StoredGrossSales { get; set; }
    public decimal TotalCollection { get; set; }
    public bool SameShift { get; set; }
    public bool SameDsmName { get; set; }
    public bool PumpConfiguredOnPrimary { get; set; }
    public string MatchReason { get; set; } = string.Empty;

    public string ShiftLabel => $"{ShiftDate:dd-MMM-yyyy} ({ShiftType})";
    public string DisplayLabel =>
        $"#{DsmEntryId} | Pump {PumpId} | {DsmName} | {ShiftLabel} | Gross ₹{StoredGrossSales:N2} ({MatchReason})";
}

public sealed class HistoricalNozzleContinuityLine
{
    public int NozzleNumber { get; set; }
    public int PhysicalPumpId { get; set; }
    public string FuelType { get; set; } = string.Empty;
    public int? PreviousShiftEntryId { get; set; }
    public string PreviousShiftLabel { get; set; } = string.Empty;
    public double? PreviousClosingReading { get; set; }
    public double CurrentOpeningReading { get; set; }
    public double CurrentClosingReading { get; set; }
    public double CurrentRate { get; set; }
    public double CurrentAmount { get; set; }
    public int? NextShiftEntryId { get; set; }
    public string NextShiftLabel { get; set; } = string.Empty;
    public double? NextOpeningReading { get; set; }
    public string ContinuityNote { get; set; } = string.Empty;
}

public sealed class HistoricalContinuityContext
{
    public string PreviousShiftSummary { get; set; } = "No previous same-pump shift entry found.";
    public string NextShiftSummary { get; set; } = "No next same-pump shift entry found.";
    public bool HasContinuityGap { get; set; }
    public string ContinuitySummary { get; set; } = string.Empty;
    public List<HistoricalNozzleContinuityLine> Lines { get; set; } = new();
}

public sealed class VerifiedNozzleReplacementSpec
{
    public int NozzleReadingId { get; set; }
    public int NozzleNumber { get; set; }
    public double OpeningReading { get; set; }
    public double ClosingReading { get; set; }
    public double Rate { get; set; }

    public double ComputedSaleLitres => Math.Max(0, Math.Round(ClosingReading - OpeningReading, 4));
    public double ComputedAmount => Math.Round(ComputedSaleLitres * Rate, 4);
}

public sealed class ManualRepairOverrideSpec
{
    public HistoricalRepairAction ApprovedAction { get; set; } = HistoricalRepairAction.NoneManualReview;
    public int? VerifiedParentEntryId { get; set; }
    public string? VerifiedParentRemoteGuid { get; set; }
    public List<int> VerifiedNozzleReadingIdsToDelete { get; set; } = new();
    public List<VerifiedNozzleReplacementSpec> VerifiedNozzleReplacements { get; set; } = new();
    public bool UpdateConnectedPumpMetadata { get; set; }
    public int? VerifiedConnectedPumpId { get; set; }
    public string? VerifiedConnectedPumpIdsJson { get; set; }
    public decimal? VerifiedHeaderGrossSales { get; set; }
    public decimal? VerifiedHeaderMismatch { get; set; }
    public bool SecondaryFinancialConfirmation { get; set; }
    public string ProposedSummary { get; set; } = string.Empty;
}

public sealed class ManualReviewRecord
{
    public string FindingId { get; set; } = string.Empty;
    public int DsmEntryId { get; set; }
    public string? RemoteGuid { get; set; }
    public ManualReviewStatus ReviewStatus { get; set; } = ManualReviewStatus.PendingReview;
    public bool IsMarkedReviewed { get; set; }
    public HistoricalRepairAction? ApprovedAction { get; set; }
    public ManualRepairOverrideSpec? OverrideSpec { get; set; }
    public string ReviewedBy { get; set; } = string.Empty;
    public DateTime? ReviewedAtUtc { get; set; }
    public string ReviewReason { get; set; } = string.Empty;
    public string EvidenceReference { get; set; } = string.Empty;
    public string StateFingerprintAtReview { get; set; } = string.Empty;
    public string? StaleInvalidationNote { get; set; }
}

public sealed class HistoricalIntegrityFinding
{
    public string FindingId { get; set; } = string.Empty;
    public HistoricalIntegrityCategory Category { get; set; }
    public HistoricalIntegritySeverity Severity { get; set; }
    public HistoricalRepairConfidence Confidence { get; set; }
    public bool IsSafeForAutoRepair { get; set; }
    public HistoricalRepairAction ProposedAction { get; set; }

    public int DsmEntryId { get; set; }
    public string? RemoteGuid { get; set; }
    public string? StationId { get; set; }
    public int ShiftId { get; set; }
    public DateTime ShiftDate { get; set; }
    public string ShiftType { get; set; } = string.Empty;
    public string DsmName { get; set; } = string.Empty;

    public int PrimaryPumpId { get; set; }
    public int? StoredConnectedPumpId { get; set; }
    public string? StoredConnectedPumpIdsJson { get; set; }
    public int? ReconciledToPumpId { get; set; }
    public string? ReconciledToPumpGuid { get; set; }
    public int LinkedSlaveCount { get; set; }
    public List<string> LinkedSlaveSummaries { get; set; } = new();

    public decimal StoredHeaderGrossSales { get; set; }
    public decimal StoredHeaderTotalCollection { get; set; }
    public decimal StoredHeaderMismatch { get; set; }

    /// <summary>
    /// What legacy unscoped summary aggregation (including all child nozzles) computed.
    /// </summary>
    public decimal UnscopedSummaryGrossSales { get; set; }
    public decimal UnscopedSummaryMismatch { get; set; }

    /// <summary>
    /// What deterministic canonical scoped calculation (excluding unrelated foreign nozzles) computes.
    /// </summary>
    public decimal? ExpectedSummaryGrossSales { get; set; }
    public decimal? ExpectedSummaryNetSales { get; set; }
    public decimal? ExpectedTotalCollection { get; set; }
    public decimal? ExpectedSummaryMismatch { get; set; }

    public List<HistoricalNozzleOwnershipItem> ActualNozzles { get; set; } = new();
    public string ActualNozzlesSummary { get; set; } = string.Empty;
    public string AuditComparisonNote { get; set; } = string.Empty;
    public string ProposedChanges { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string AmbiguityExplanation { get; set; } = string.Empty;
    public string MissingEvidenceSummary { get; set; } = string.Empty;
    public List<HistoricalRepairAction> AvailableManualActions { get; set; } = new();
    public List<HistoricalCandidateParentOption> CandidateParentEntries { get; set; } = new();
    public HistoricalContinuityContext? ContinuityContext { get; set; }

    public List<int> TargetNozzleReadingIdsToDelete { get; set; } = new();
    public int? ProposedConnectedPumpId { get; set; }
    public string? ProposedConnectedPumpIdsJson { get; set; }
    public bool ShouldUpdateConnectedPumpMetadata { get; set; }
    public int? ProposedReconciledToPumpId { get; set; }
    public decimal? ProposedHeaderGrossSales { get; set; }
    public decimal? ProposedHeaderTotalCollection { get; set; }
    public decimal? ProposedHeaderMismatch { get; set; }

    public string StateFingerprint { get; set; } = string.Empty;
    public ManualReviewStatus ReviewStatus { get; set; } = ManualReviewStatus.PendingReview;
    public bool IsMarkedReviewed { get; set; }
    public ManualReviewRecord? ManualApproval { get; set; }
    public ManualRepairOverrideSpec? DirectUserOverride { get; set; }

    public bool IsManualReviewOnly => !IsSafeForAutoRepair || Confidence == HistoricalRepairConfidence.Ambiguous;
    public bool IsAutoRepairEligible => IsSafeForAutoRepair && !IsManualReviewOnly;
    public bool IsManuallyApproved =>
        ReviewStatus == ManualReviewStatus.ReviewedRepairApproved
        && ManualApproval != null
        && ManualApproval.ReviewStatus == ManualReviewStatus.ReviewedRepairApproved
        && ManualApproval.ApprovedAction.HasValue
        && ManualApproval.ApprovedAction.Value != HistoricalRepairAction.NoneManualReview
        && !string.IsNullOrWhiteSpace(ManualApproval.StateFingerprintAtReview)
        && string.Equals(ManualApproval.StateFingerprintAtReview, StateFingerprint, StringComparison.Ordinal);

    /// <summary>
    /// Any finding not yet applied can be directly selected by the administrator in the grid.
    /// </summary>
    public bool CanSelectForRepair => ReviewStatus != ManualReviewStatus.RepairApplied;

    public string SeverityLabel => Severity.ToString();
    public string ConfidenceLabel => Confidence.ToString();
    public string ShiftLabel => $"{ShiftDate:dd-MMM-yyyy} ({ShiftType})";
    public string PrimaryPumpLabel => $"Pump {PrimaryPumpId}";
    public string StoredConnectedLabel => StoredConnectedPumpId.HasValue
        ? $"Pump {StoredConnectedPumpId}" + (string.IsNullOrWhiteSpace(StoredConnectedPumpIdsJson) ? "" : $" ({StoredConnectedPumpIdsJson})")
        : (string.IsNullOrWhiteSpace(StoredConnectedPumpIdsJson) ? "None" : StoredConnectedPumpIdsJson!);
}

public sealed class HistoricalIntegrityScanResult
{
    public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    public string StationId { get; set; } = string.Empty;
    public DateTime? FilterFromDate { get; set; }
    public DateTime? FilterToDate { get; set; }
    public bool IsDryRun { get; set; } = true;

    public int TotalShiftsScanned { get; set; }
    public int TotalEntriesScanned { get; set; }
    public int TotalFindings => Findings.Count;
    public int SafeAutoRepairCount { get; set; }
    public int ManualReviewCount { get; set; }
    public int PendingManualReviewCount { get; set; }
    public int ManuallyApprovedCount { get; set; }
    public int AppliedRepairCount { get; set; }
    public int NoChangeRequiredCount { get; set; }
    public int NeedsMoreEvidenceCount { get; set; }
    public int UnresolvedCount { get; set; }
    public int CriticalCount { get; set; }
    public int WarningCount { get; set; }

    public Dictionary<HistoricalIntegrityCategory, int> CountsByCategory { get; set; } = new();
    public List<HistoricalIntegrityFinding> Findings { get; set; } = new();
}

public sealed class HistoricalRepairExecutionItem
{
    public string FindingId { get; set; } = string.Empty;
    public int DsmEntryId { get; set; }
    public string? RemoteGuid { get; set; }
    public HistoricalIntegrityCategory Category { get; set; }
    public HistoricalRepairAction Action { get; set; }
    public bool WasManuallyVerified { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public string? ReviewReason { get; set; }
    public string? EvidenceReference { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<int> DeletedNozzleReadingIds { get; set; } = new();
    public List<string> DeletedNozzleRemoteGuids { get; set; } = new();
    public List<int> ModifiedNozzleReadingIds { get; set; } = new();
    public List<int> DeletedDsmEntryIds { get; set; } = new();
    public List<string> DeletedDsmEntryRemoteGuids { get; set; } = new();
    public decimal BeforeGrossSales { get; set; }
    public decimal AfterGrossSales { get; set; }
    public decimal BeforeTotalCollection { get; set; }
    public decimal AfterTotalCollection { get; set; }
    public decimal BeforeMismatch { get; set; }
    public decimal AfterMismatch { get; set; }
    public int? BeforeConnectedPumpId { get; set; }
    public int? AfterConnectedPumpId { get; set; }
    public int? BeforeReconciledToPumpId { get; set; }
    public int? AfterReconciledToPumpId { get; set; }
    public string? BeforeReconciledToPumpGuid { get; set; }
    public string? AfterReconciledToPumpGuid { get; set; }
}

public sealed class HistoricalIntegrityRepairResult
{
    public bool IsDryRun { get; set; }
    public DateTime ExecutedAtUtc { get; set; } = DateTime.UtcNow;
    public string StationId { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string? BackupFilePath { get; set; }
    public string? AuditLogFilePath { get; set; }
    public int AppliedCount { get; set; }
    public int AutomaticAppliedCount { get; set; }
    public int ManuallyApprovedAppliedCount { get; set; }
    public int SkippedOrAlreadyRepairedCount { get; set; }
    public int BlockedAmbiguousCount { get; set; }
    public int RejectedStaleApprovalCount { get; set; }
    public List<HistoricalRepairExecutionItem> AppliedItems { get; set; } = new();
    public List<string> SkippedReasons { get; set; } = new();
}

public interface IDsmHistoricalIntegrityService
{
    /// <summary>
    /// Scans all or date-filtered DSM entries in the station database in strictly read-only dry-run mode.
    /// Never modifies any records.
    /// </summary>
    Task<Result<HistoricalIntegrityScanResult>> ScanHistoricalEntriesAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and persists a local administrator manual review decision (PendingReview, NeedsMoreEvidence,
    /// ReviewedNoChange, or ReviewedRepairApproved with explicit verified override spec and live state fingerprint)
    /// into AppMeta. Never applies database repairs itself and never allows Mark Reviewed alone to authorize execution.
    /// </summary>
    Task<Result<ManualReviewRecord>> SaveManualReviewDecisionAsync(
        HistoricalIntegrityFinding finding,
        ManualReviewStatus targetStatus,
        string reviewedBy,
        string reviewReason,
        string evidenceReference,
        ManualRepairOverrideSpec? overrideSpec = null,
        bool markReviewedOnly = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies explicitly selected, safe/deterministic or persisted manually-verified historical repairs inside
    /// a database transaction after creating a SQLite backup, revalidating state fingerprints, emitting sync-safe
    /// SyncTombstones + SyncChangeLogs + AppMeta repair locks, and writing an immutable JSON repair audit log.
    /// </summary>
    Task<Result<HistoricalIntegrityRepairResult>> ApplyRepairsAsync(
        IEnumerable<HistoricalIntegrityFinding> selectedFindings,
        bool dryRun = true,
        bool simulateFailureBeforeCommit = false,
        CancellationToken cancellationToken = default);
}
