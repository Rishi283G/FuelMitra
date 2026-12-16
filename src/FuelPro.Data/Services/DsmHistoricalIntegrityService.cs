using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FuelPro.Data.Services;

/// <summary>
/// Admin-only historical DSM entry integrity scanner and repair utility.
/// Defaults to strictly read-only dry-run mode. Never modifies opening/closing readings,
/// collections, or ambiguous records automatically; manual-review findings require explicit
/// verified review, anti-staleness state fingerprint validation, and persisted approval.
/// </summary>
public class DsmHistoricalIntegrityService : IDsmHistoricalIntegrityService
{
    public const string ReviewMetaKeyPrefix = "HistoricalReview.State:";
    public const string RepairCompletedMetaPrefix = "HistoricalRepair.Completed:";
    public const string RepairedEntryIdMetaPrefix = "HistoricalIntegrityRepaired.DsmEntryId:";
    public const string RepairedEntryGuidMetaPrefix = "HistoricalIntegrityRepaired.DsmEntry:";

    private static readonly SemaphoreSlim _repairExecutionLock = new(1, 1);

    private readonly IServiceProvider _serviceProvider;
    private readonly IDsmCalculationService _dsmCalculationService;
    private readonly ICollectionTypeService? _collectionTypeService;
    private readonly IFeatureToggleService? _featureToggleService;
    private readonly ILogger _logger = Log.ForContext<DsmHistoricalIntegrityService>();

    private static readonly JsonSerializerOptions JsonPrettyOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions JsonCompactOptions = new()
    {
        WriteIndented = false
    };

    public DsmHistoricalIntegrityService(
        IServiceProvider serviceProvider,
        IDsmCalculationService? dsmCalculationService = null,
        ICollectionTypeService? collectionTypeService = null,
        IFeatureToggleService? featureToggleService = null)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _dsmCalculationService = dsmCalculationService ?? serviceProvider.GetService<IDsmCalculationService>() ?? new DsmCalculationService();
        _collectionTypeService = collectionTypeService ?? serviceProvider.GetService<ICollectionTypeService>();
        _featureToggleService = featureToggleService ?? serviceProvider.GetService<IFeatureToggleService>();
    }

    public async Task<Result<HistoricalIntegrityScanResult>> ScanHistoricalEntriesAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DbContext>();

            var ctx = await LoadScanContextAsync(db, cancellationToken);
            var fromBoundary = fromDate?.Date;
            var toBoundary = toDate?.Date;

            var scopedEntries = ctx.AllEntries
                .Where(e =>
                {
                    var d = (e.Shift?.ShiftDate ?? e.CreatedAt).Date;
                    if (fromBoundary.HasValue && d < fromBoundary.Value) return false;
                    if (toBoundary.HasValue && d > toBoundary.Value) return false;
                    return true;
                })
                .ToList();

            var findings = new List<HistoricalIntegrityFinding>();
            var shiftIdsScanned = scopedEntries.Select(e => e.ShiftId).Distinct().Count();

            foreach (var entry in scopedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var shiftDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
                var shiftType = entry.Shift?.ShiftType ?? string.Empty;
                var shiftEntries = ctx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var seList)
                    ? seList
                    : new List<DsmEntry>();

                ctx.DsmGuidByLocalId.TryGetValue(entry.DsmEntryId, out var entryRemoteGuid);
                ctx.AuditLookup.TryGetValue(entry.DsmEntryId, out var entryAudit);

                if (entry.ReconciledToPumpId.HasValue)
                {
                    InspectSlaveEntry(entry, entryRemoteGuid, shiftDate, shiftType, shiftEntries, ctx, findings);
                }
                else
                {
                    InspectPrimaryEntry(entry, entryRemoteGuid, shiftDate, shiftType, shiftEntries, entryAudit, ctx, findings);
                }
            }

            // Enrich all findings with continuity, state fingerprints, and persisted manual review / applied state
            foreach (var f in findings)
            {
                if (ctx.AllEntriesById.TryGetValue(f.DsmEntryId, out var entry))
                {
                    if (f.ContinuityContext == null)
                    {
                        f.ContinuityContext = BuildContinuityContext(entry, ctx);
                    }

                    f.StateFingerprint = ComputeFindingStateFingerprint(entry, ctx);
                }

                ApplyPersistedReviewAndCompletedState(f, ctx);
            }

            var orderedFindings = findings
                .OrderByDescending(f => (int)f.Severity)
                .ThenByDescending(f => f.ShiftDate)
                .ThenBy(f => f.DsmEntryId)
                .ThenBy(f => f.Category)
                .ToList();

            var scanResult = new HistoricalIntegrityScanResult
            {
                ScannedAtUtc = DateTime.UtcNow,
                StationId = ctx.StationId,
                FilterFromDate = fromBoundary,
                FilterToDate = toBoundary,
                IsDryRun = true,
                TotalShiftsScanned = shiftIdsScanned,
                TotalEntriesScanned = scopedEntries.Count,
                Findings = orderedFindings,
                SafeAutoRepairCount = orderedFindings.Count(f => f.IsAutoRepairEligible),
                ManualReviewCount = orderedFindings.Count(f => f.IsManualReviewOnly),
                PendingManualReviewCount = orderedFindings.Count(f => f.IsManualReviewOnly && f.ReviewStatus == ManualReviewStatus.PendingReview),
                ManuallyApprovedCount = orderedFindings.Count(f => f.IsManuallyApproved),
                AppliedRepairCount = orderedFindings.Count(f => f.ReviewStatus == ManualReviewStatus.RepairApplied),
                NoChangeRequiredCount = orderedFindings.Count(f => f.ReviewStatus == ManualReviewStatus.ReviewedNoChange),
                NeedsMoreEvidenceCount = orderedFindings.Count(f => f.ReviewStatus == ManualReviewStatus.NeedsMoreEvidence),
                UnresolvedCount = orderedFindings.Count(f => f.ReviewStatus != ManualReviewStatus.RepairApplied && f.ReviewStatus != ManualReviewStatus.ReviewedNoChange),
                CriticalCount = orderedFindings.Count(f => f.Severity == HistoricalIntegritySeverity.Critical),
                WarningCount = orderedFindings.Count(f => f.Severity == HistoricalIntegritySeverity.Warning),
                CountsByCategory = orderedFindings
                    .GroupBy(f => f.Category)
                    .ToDictionary(g => g.Key, g => g.Count())
            };

            return Result<HistoricalIntegrityScanResult>.Ok(scanResult);
        }
        catch (OperationCanceledException)
        {
            return Result<HistoricalIntegrityScanResult>.Fail("Historical integrity scan was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Historical DSM integrity scan failed");
            return Result<HistoricalIntegrityScanResult>.Fail($"Historical integrity scan failed: {ex.Message}");
        }
    }

    public async Task<Result<ManualReviewRecord>> SaveManualReviewDecisionAsync(
        HistoricalIntegrityFinding finding,
        ManualReviewStatus targetStatus,
        string reviewedBy,
        string reviewReason,
        string evidenceReference,
        ManualRepairOverrideSpec? overrideSpec = null,
        bool markReviewedOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (finding == null)
            return Result<ManualReviewRecord>.Fail("Finding cannot be null.");

        var reviewerClean = (reviewedBy ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(reviewerClean))
            return Result<ManualReviewRecord>.Fail("Reviewer identity is required.");

        var reasonClean = (reviewReason ?? string.Empty).Trim();
        var evidenceClean = (evidenceReference ?? string.Empty).Trim();

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DbContext>();

            var ctx = await LoadScanContextAsync(db, cancellationToken);
            if (!ctx.AllEntriesById.TryGetValue(finding.DsmEntryId, out var liveEntry))
                return Result<ManualReviewRecord>.Fail($"DsmEntry #{finding.DsmEntryId} no longer exists in the database.");

            var completedKey = $"{RepairCompletedMetaPrefix}{finding.FindingId}";
            if (ctx.CompletedKeys.Contains(completedKey))
                return Result<ManualReviewRecord>.Fail($"Finding '{finding.FindingId}' already has a completed repair applied.");

            var liveFingerprint = ComputeFindingStateFingerprint(liveEntry, ctx);
            if (string.IsNullOrWhiteSpace(finding.StateFingerprint) ||
                !string.Equals(liveFingerprint, finding.StateFingerprint, StringComparison.Ordinal))
            {
                return Result<ManualReviewRecord>.Fail(
                    "Database state changed since the last scan (stale state fingerprint). Re-scan before recording a manual review.");
            }

            if (markReviewedOnly)
            {
                var keptStatus = finding.ReviewStatus == ManualReviewStatus.NeedsMoreEvidence
                    ? ManualReviewStatus.NeedsMoreEvidence
                    : ManualReviewStatus.PendingReview;

                var reviewedRecord = new ManualReviewRecord
                {
                    FindingId = finding.FindingId,
                    DsmEntryId = finding.DsmEntryId,
                    RemoteGuid = finding.RemoteGuid,
                    ReviewStatus = keptStatus,
                    IsMarkedReviewed = true,
                    ApprovedAction = null,
                    OverrideSpec = null,
                    ReviewedBy = reviewerClean,
                    ReviewedAtUtc = DateTime.UtcNow,
                    ReviewReason = string.IsNullOrWhiteSpace(reasonClean) ? "Inspected (no repair approved yet)" : reasonClean,
                    EvidenceReference = evidenceClean,
                    StateFingerprintAtReview = liveFingerprint
                };

                await PersistManualReviewRecordAsync(db, reviewedRecord, cancellationToken);
                ApplyReviewRecordToFinding(finding, reviewedRecord);
                return Result<ManualReviewRecord>.Ok(reviewedRecord);
            }

            if (targetStatus == ManualReviewStatus.RepairApplied)
                return Result<ManualReviewRecord>.Fail("RepairApplied status can only be set by ApplyRepairsAsync execution.");

            if (targetStatus != ManualReviewStatus.ReviewedRepairApproved)
            {
                if ((targetStatus == ManualReviewStatus.ReviewedNoChange || targetStatus == ManualReviewStatus.NeedsMoreEvidence) &&
                    string.IsNullOrWhiteSpace(reasonClean))
                {
                    return Result<ManualReviewRecord>.Fail($"A review reason is required when marking {targetStatus}.");
                }

                var nonApprovalRecord = new ManualReviewRecord
                {
                    FindingId = finding.FindingId,
                    DsmEntryId = finding.DsmEntryId,
                    RemoteGuid = finding.RemoteGuid,
                    ReviewStatus = targetStatus,
                    IsMarkedReviewed = true,
                    ApprovedAction = null,
                    OverrideSpec = null,
                    ReviewedBy = reviewerClean,
                    ReviewedAtUtc = DateTime.UtcNow,
                    ReviewReason = reasonClean,
                    EvidenceReference = evidenceClean,
                    StateFingerprintAtReview = liveFingerprint
                };

                await PersistManualReviewRecordAsync(db, nonApprovalRecord, cancellationToken);
                ApplyReviewRecordToFinding(finding, nonApprovalRecord);
                return Result<ManualReviewRecord>.Ok(nonApprovalRecord);
            }

            // Verified repair approval validation (strict, fail-closed)
            if (string.IsNullOrWhiteSpace(reasonClean))
                return Result<ManualReviewRecord>.Fail("A detailed justification reason is required to approve a verified repair.");
            if (string.IsNullOrWhiteSpace(evidenceClean))
                return Result<ManualReviewRecord>.Fail("An evidence reference (e.g., physical log, continuity shift, or approval audit ID) is required.");
            if (overrideSpec == null || overrideSpec.ApprovedAction == HistoricalRepairAction.NoneManualReview)
                return Result<ManualReviewRecord>.Fail("A specific repair action must be selected before approval.");

            if (finding.AvailableManualActions.Count > 0 && !finding.AvailableManualActions.Contains(overrideSpec.ApprovedAction))
            {
                return Result<ManualReviewRecord>.Fail(
                    $"Action '{overrideSpec.ApprovedAction}' is not supported for category '{finding.Category}'.");
            }

            var validationRes = ValidateManualOverrideAgainstLiveState(liveEntry, overrideSpec, ctx);
            if (!validationRes.Success)
                return Result<ManualReviewRecord>.Fail(validationRes.Error!);

            var clonedSpec = CloneAndNormalizeOverrideSpec(liveEntry, overrideSpec, ctx);
            var approvedRecord = new ManualReviewRecord
            {
                FindingId = finding.FindingId,
                DsmEntryId = finding.DsmEntryId,
                RemoteGuid = finding.RemoteGuid,
                ReviewStatus = ManualReviewStatus.ReviewedRepairApproved,
                IsMarkedReviewed = true,
                ApprovedAction = clonedSpec.ApprovedAction,
                OverrideSpec = clonedSpec,
                ReviewedBy = reviewerClean,
                ReviewedAtUtc = DateTime.UtcNow,
                ReviewReason = reasonClean,
                EvidenceReference = evidenceClean,
                StateFingerprintAtReview = liveFingerprint
            };

            await PersistManualReviewRecordAsync(db, approvedRecord, cancellationToken);
            ApplyReviewRecordToFinding(finding, approvedRecord);
            return Result<ManualReviewRecord>.Ok(approvedRecord);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "SaveManualReviewDecisionAsync failed for finding {FindingId}", finding.FindingId);
            return Result<ManualReviewRecord>.Fail($"Failed saving review decision: {ex.Message}");
        }
    }

    public async Task<Result<HistoricalIntegrityRepairResult>> ApplyRepairsAsync(
        IEnumerable<HistoricalIntegrityFinding> selectedFindings,
        bool dryRun = true,
        bool simulateFailureBeforeCommit = false,
        CancellationToken cancellationToken = default)
    {
        var list = (selectedFindings ?? Enumerable.Empty<HistoricalIntegrityFinding>()).ToList();
        if (list.Count == 0)
            return Result<HistoricalIntegrityRepairResult>.Fail("No findings were selected.");

        if (dryRun)
        {
            return await BuildDryRunPreviewAsync(list, cancellationToken);
        }

        await _repairExecutionLock.WaitAsync(cancellationToken);
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DbContext>();
            var ctx = await LoadScanContextAsync(db, cancellationToken);

            var validatedPlan = await ValidateExecutionPlanAsync(db, list, ctx, cancellationToken);

            if (validatedPlan.ExecutableItems.Count == 0)
            {
                // Persist any stale invalidations if detected so UI reflects invalidated state immediately
                if (validatedPlan.StaleFindingIdsToReset.Count > 0)
                {
                    await ResetStaleApprovalsInDbAsync(db, validatedPlan.StaleFindingIdsToReset, cancellationToken);
                }

                if (validatedPlan.RejectedStaleApprovalCount > 0)
                {
                    return Result<HistoricalIntegrityRepairResult>.Fail(
                        $"Manual approval rejected: {validatedPlan.RejectedStaleApprovalCount} finding(s) changed in the database since review (stale state fingerprint). Re-scan and re-approve before applying.");
                }

                if (validatedPlan.BlockedAmbiguousCount == 0 && validatedPlan.AlreadyCompletedCount > 0)
                {
                    return Result<HistoricalIntegrityRepairResult>.Ok(new HistoricalIntegrityRepairResult
                    {
                        IsDryRun = false,
                        ExecutedAtUtc = DateTime.UtcNow,
                        StationId = ctx.StationId,
                        MachineId = ctx.MachineId,
                        AppliedCount = 0,
                        SkippedOrAlreadyRepairedCount = validatedPlan.AlreadyCompletedCount,
                        SkippedReasons = validatedPlan.SkippedReasons
                    });
                }

                return Result<HistoricalIntegrityRepairResult>.Fail(
                    validatedPlan.SkippedReasons.Count > 0
                        ? string.Join(" ", validatedPlan.SkippedReasons)
                        : "None of the selected findings are eligible for repair (unapproved manual-review items are blocked).");
            }

            string? backupPath = await CreateSqliteBackupAsync(db, cancellationToken);
            var appliedItems = new List<HistoricalRepairExecutionItem>();
            int automaticApplied = 0;
            int manualApplied = 0;
            int skippedOrAlreadyRepaired = validatedPlan.AlreadyCompletedCount;
            int blockedAmbiguous = validatedPlan.BlockedAmbiguousCount;
            int rejectedStale = validatedPlan.RejectedStaleApprovalCount;
            var skippedReasons = new List<string>(validatedPlan.SkippedReasons);

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            bool previousBypass = FuelProDbContext.BypassTracking;
            FuelProDbContext.BypassTracking = true;
            try
            {
                if (validatedPlan.StaleFindingIdsToReset.Count > 0)
                {
                    await MarkStaleApprovalsResetWithinTxAsync(db, validatedPlan.StaleFindingIdsToReset, cancellationToken);
                }

                var targetEntryIds = validatedPlan.ExecutableItems
                    .SelectMany(x =>
                    {
                        var ids = new List<int> { x.Finding.DsmEntryId };
                        if (x.ManualRecord?.OverrideSpec?.VerifiedParentEntryId is int pid) ids.Add(pid);
                        return ids;
                    })
                    .Distinct()
                    .ToList();

                var entriesById = await db.Set<DsmEntry>()
                    .Include(e => e.Shift)
                    .Include(e => e.NozzleReadings)
                    .Include(e => e.PaymentCollection)!.ThenInclude(p => p!.Items)
                    .Include(e => e.DebitEntries)
                    .Include(e => e.TestingEntries)
                    .Include(e => e.Expenses)
                    .Include(e => e.CashDenominations)
                    .Include(e => e.PersonalDebtors)
                    .Include(e => e.KhandharePetroleumEntries)
                    .Include(e => e.QrPayments)
                    .Where(e => targetEntryIds.Contains(e.DsmEntryId))
                    .ToDictionaryAsync(e => e.DsmEntryId, cancellationToken);

                var syncMappings = await db.Set<SyncIdMapping>()
                    .Where(m => m.TableName == "DsmEntries" || m.TableName == "NozzleReadings" || m.TableName == "PaymentCollections" || m.TableName == "PaymentCollectionItems")
                    .ToListAsync(cancellationToken);

                var utcNow = DateTime.UtcNow;

                foreach (var planItem in validatedPlan.ExecutableItems)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var finding = planItem.Finding;
                    var lockMetaKey = $"{RepairCompletedMetaPrefix}{finding.FindingId}";

                    if (await db.Set<AppMeta>().AsNoTracking().AnyAsync(m => m.Key == lockMetaKey, cancellationToken))
                    {
                        skippedOrAlreadyRepaired++;
                        skippedReasons.Add($"Finding '{finding.FindingId}' was already repaired previously.");
                        continue;
                    }

                    if (!entriesById.TryGetValue(finding.DsmEntryId, out var entry))
                    {
                        skippedOrAlreadyRepaired++;
                        skippedReasons.Add($"Entry #{finding.DsmEntryId} not found locally (already deleted or missing).");
                        continue;
                    }

                    // Revalidate fingerprint inside transaction immediately prior to mutation
                    var liveCtx = await LoadScanContextAsync(db, cancellationToken);
                    var fingerprintEntry = liveCtx.AllEntriesById.TryGetValue(finding.DsmEntryId, out var freshEntry) ? freshEntry : entry;
                    var txFingerprint = ComputeFindingStateFingerprint(fingerprintEntry, liveCtx);
                    if (planItem.IsManual)
                    {
                        if (planItem.ManualRecord == null ||
                            !string.Equals(txFingerprint, planItem.ManualRecord.StateFingerprintAtReview, StringComparison.Ordinal))
                        {
                            rejectedStale++;
                            skippedReasons.Add($"Rejected stale manual approval for '{finding.FindingId}' inside transaction (DB state modified).");
                            continue;
                        }
                    }

                    var execResult = await ExecuteValidatedRepairItemAsync(
                        db, entry, finding, planItem, entriesById, syncMappings, liveCtx, utcNow, cancellationToken);

                    if (!execResult.Mutated)
                    {
                        skippedOrAlreadyRepaired++;
                        if (!string.IsNullOrWhiteSpace(execResult.SkipReason))
                            skippedReasons.Add(execResult.SkipReason);
                        continue;
                    }

                    await UpsertAppMetaAsync(db, lockMetaKey, utcNow.ToString("o"), cancellationToken);
                    await UpsertAppMetaAsync(db, $"{RepairedEntryIdMetaPrefix}{finding.DsmEntryId}", utcNow.ToString("o"), cancellationToken);
                    if (!string.IsNullOrWhiteSpace(execResult.Item.RemoteGuid))
                    {
                        await UpsertAppMetaAsync(db, $"{RepairedEntryGuidMetaPrefix}{execResult.Item.RemoteGuid}", utcNow.ToString("o"), cancellationToken);
                    }

                    if (planItem.IsManual && planItem.ManualRecord != null)
                    {
                        planItem.ManualRecord.ReviewStatus = ManualReviewStatus.RepairApplied;
                        await UpsertAppMetaAsync(
                            db,
                            $"{ReviewMetaKeyPrefix}{finding.FindingId}",
                            JsonSerializer.Serialize(planItem.ManualRecord, JsonCompactOptions),
                            cancellationToken);
                        manualApplied++;
                    }
                    else
                    {
                        automaticApplied++;
                    }

                    appliedItems.Add(execResult.Item);
                }

                await db.SaveChangesAsync(cancellationToken);

                // Synchronize Auto Shift Shortage rows with tracked ChangeLogs/Tombstones for every mutated entry
                if (appliedItems.Count > 0)
                {
                    FuelProDbContext.BypassTracking = previousBypass;
                    bool syncedAnyShortage = false;
                    foreach (var repairedId in appliedItems.Select(i => i.DsmEntryId).Distinct())
                    {
                        if (entriesById.TryGetValue(repairedId, out var repairedEntry))
                        {
                            syncedAnyShortage |= await DsmPersonalDebtorReconciler.SyncAutoShortageForEntryAsync(
                                db, repairedEntry, cancellationToken);
                        }
                    }

                    if (syncedAnyShortage)
                    {
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    FuelProDbContext.BypassTracking = true;
                }

                if (simulateFailureBeforeCommit)
                {
                    throw new InvalidOperationException("Simulated failure before commit (rollback verification).");
                }

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
            finally
            {
                FuelProDbContext.BypassTracking = previousBypass;
            }

            var result = new HistoricalIntegrityRepairResult
            {
                IsDryRun = false,
                ExecutedAtUtc = DateTime.UtcNow,
                StationId = ctx.StationId,
                MachineId = ctx.MachineId,
                BackupFilePath = backupPath,
                AppliedCount = appliedItems.Count,
                AutomaticAppliedCount = automaticApplied,
                ManuallyApprovedAppliedCount = manualApplied,
                SkippedOrAlreadyRepairedCount = skippedOrAlreadyRepaired,
                BlockedAmbiguousCount = blockedAmbiguous,
                RejectedStaleApprovalCount = rejectedStale,
                AppliedItems = appliedItems,
                SkippedReasons = skippedReasons
            };

            result.AuditLogFilePath = await WriteImmutableAuditLogAsync(db, result, cancellationToken);
            return Result<HistoricalIntegrityRepairResult>.Ok(result);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed applying historical DSM integrity repairs");
            return Result<HistoricalIntegrityRepairResult>.Fail($"Historical repair failed (rolled back cleanly): {ex.Message}");
        }
        finally
        {
            _repairExecutionLock.Release();
        }
    }

    // ─── Scan Context & Inspection Helpers ───────────────────────────────────────────────────────────

    private sealed class ScanContext
    {
        public string StationId { get; init; } = string.Empty;
        public string MachineId { get; init; } = string.Empty;
        public List<PumpMapping> AllPumpMappings { get; init; } = new();
        public Dictionary<int, int> DbNozzleToPump { get; init; } = new();
        public List<DsmEntry> AllEntries { get; init; } = new();
        public Dictionary<int, DsmEntry> AllEntriesById { get; init; } = new();
        public Dictionary<int, List<DsmEntry>> AllEntriesByShift { get; init; } = new();
        public Dictionary<int, List<DsmEntry>> EntriesByPumpOrdered { get; init; } = new();
        public List<SyncIdMapping> AllSyncMappings { get; init; } = new();
        public Dictionary<int, string?> DsmGuidByLocalId { get; init; } = new();
        public Dictionary<int, string?> NrGuidByLocalId { get; init; } = new();
        public List<SyncTombstone> AllTombstones { get; init; } = new();
        public List<DsmApprovalAudit> AllAudits { get; init; } = new();
        public Dictionary<int, DsmApprovalAudit> AuditLookup { get; init; } = new();
        public List<CollectionTypeMaster> CollectionTypes { get; init; } = new();
        public Dictionary<string, ManualReviewRecord> PersistedReviewsByFindingId { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> CompletedKeys { get; init; } = new(StringComparer.Ordinal);
    }

    private async Task<ScanContext> LoadScanContextAsync(DbContext db, CancellationToken cancellationToken)
    {
        var appMetaList = await db.Set<AppMeta>().AsNoTracking().ToListAsync(cancellationToken);
        string stationId = appMetaList.FirstOrDefault(m => m.Key == "Sync.StationId")?.Value?.Trim() ?? string.Empty;
        string machineId = appMetaList.FirstOrDefault(m => m.Key == "Sync.MachineId")?.Value?.Trim() ?? Environment.MachineName;

        var dbPumpMappings = await db.Set<PumpMapping>().AsNoTracking().ToListAsync(cancellationToken);
        var dbNozzleToPump = dbPumpMappings
            .GroupBy(m => m.NozzleNumber)
            .ToDictionary(
                g => g.Key,
                g => (g.FirstOrDefault(x => x.IsActive) ?? g.First()).PumpId);

        var allEntries = await db.Set<DsmEntry>()
            .AsNoTracking()
            .Include(e => e.Shift)
            .Include(e => e.NozzleReadings)
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .Include(e => e.DebitEntries)
            .Include(e => e.TestingEntries)
            .Include(e => e.Expenses)
            .Include(e => e.CashDenominations)
            .Include(e => e.PersonalDebtors)
            .Include(e => e.KhandharePetroleumEntries)
            .Include(e => e.QrPayments)
            .OrderBy(e => e.ShiftId)
            .ThenBy(e => e.DsmEntryId)
            .ToListAsync(cancellationToken);

        var syncMappings = await db.Set<SyncIdMapping>().AsNoTracking()
            .Where(m => m.TableName == "DsmEntries" || m.TableName == "NozzleReadings")
            .ToListAsync(cancellationToken);

        var dsmGuidByLocalId = syncMappings
            .Where(m => m.TableName == "DsmEntries")
            .GroupBy(m => m.LocalId)
            .ToDictionary(g => g.Key, g => SelectBestMappingGuid(g, stationId));

        var nrGuidByLocalId = syncMappings
            .Where(m => m.TableName == "NozzleReadings")
            .GroupBy(m => m.LocalId)
            .ToDictionary(g => g.Key, g => SelectBestMappingGuid(g, stationId));

        var tombstones = await db.Set<SyncTombstone>().AsNoTracking()
            .Where(t => t.TableName == "DsmEntries" || t.TableName == "NozzleReadings")
            .ToListAsync(cancellationToken);

        var audits = await db.Set<DsmApprovalAudit>().AsNoTracking()
            .OrderByDescending(a => a.ApprovedAt)
            .ToListAsync(cancellationToken);

        var auditLookup = BuildAuditLookup(audits, dsmGuidByLocalId);

        var collectionTypes = _collectionTypeService != null
            ? await _collectionTypeService.GetAllCollectionTypesAsync()
            : new List<CollectionTypeMaster>();

        var persistedReviews = new Dictionary<string, ManualReviewRecord>(StringComparer.Ordinal);
        var completedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var meta in appMetaList)
        {
            if (meta.Key.StartsWith(ReviewMetaKeyPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(meta.Value))
            {
                try
                {
                    var rec = JsonSerializer.Deserialize<ManualReviewRecord>(meta.Value);
                    if (rec != null && !string.IsNullOrWhiteSpace(rec.FindingId))
                    {
                        persistedReviews[rec.FindingId] = rec;
                    }
                }
                catch
                {
                    // Ignore malformed local review JSON
                }
            }
            else if (meta.Key.StartsWith(RepairCompletedMetaPrefix, StringComparison.Ordinal))
            {
                completedKeys.Add(meta.Key);
            }
        }

        var entriesByPumpOrdered = allEntries
            .GroupBy(e => e.PumpId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(e => (e.Shift?.ShiftDate ?? e.CreatedAt).Date)
                      .ThenBy(e => GetShiftSortOrder(e.Shift?.ShiftType))
                      .ThenBy(e => e.ShiftId)
                      .ThenBy(e => e.DsmEntryId)
                      .ToList());

        return new ScanContext
        {
            StationId = stationId,
            MachineId = machineId,
            AllPumpMappings = dbPumpMappings,
            DbNozzleToPump = dbNozzleToPump,
            AllEntries = allEntries,
            AllEntriesById = allEntries.ToDictionary(e => e.DsmEntryId),
            AllEntriesByShift = allEntries.GroupBy(e => e.ShiftId).ToDictionary(g => g.Key, g => g.ToList()),
            EntriesByPumpOrdered = entriesByPumpOrdered,
            AllSyncMappings = syncMappings,
            DsmGuidByLocalId = dsmGuidByLocalId,
            NrGuidByLocalId = nrGuidByLocalId,
            AllTombstones = tombstones,
            AllAudits = audits,
            AuditLookup = auditLookup,
            CollectionTypes = collectionTypes,
            PersistedReviewsByFindingId = persistedReviews,
            CompletedKeys = completedKeys
        };
    }

    private void InspectPrimaryEntry(
        DsmEntry primary,
        string? remoteGuid,
        DateTime shiftDate,
        string shiftType,
        List<DsmEntry> shiftEntries,
        DsmApprovalAudit? entryAudit,
        ScanContext ctx,
        List<HistoricalIntegrityFinding> findings)
    {
        var linkedSlaves = ResolveLinkedSlavesForPrimary(primary, shiftEntries);
        var linkedSlaveSummaries = linkedSlaves
            .Select(s => $"#{s.DsmEntryId} Pump {s.PumpId} ({s.DsmName}) Gross ₹{s.GrossSales:N2}")
            .ToList();
        var group = new List<DsmEntry> { primary };
        group.AddRange(linkedSlaves);

        var configuredConnectedPumps = primary.GetEffectiveConnectedPumpIds();
        var allowedScopePumps = DsmEntryCalculationBuilder.GetAllowedPumpIdsForGroup(group);

        var ownAndSlaveNrs = (primary.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
        var actualNozzles = BuildNozzleOwnershipItems(ownAndSlaveNrs, allowedScopePumps, shiftDate, ctx.DbNozzleToPump, ctx.NrGuidByLocalId);

        var unscopedGross = ComputeUnscopedGrossSales(group);
        var splitSettings = ResolveSplitSettings(shiftType, ctx.CollectionTypes);
        var scopedDto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: ctx.DbNozzleToPump);
        var scopedCalc = _dsmCalculationService.Calculate(scopedDto);
        var unscopedMismatch = primary.TotalCollection - (unscopedGross - scopedCalc.TotalTesting);

        var auditNote = BuildAuditComparisonNote(entryAudit, out var auditApprovedNozzleIds, out var auditGross);

        // 1. Duplicate NozzleNumber rows inside primary
        var dupGroups = CheckDuplicateNozzleRowsInEntry(
            primary, remoteGuid, ctx.StationId, shiftDate, shiftType, linkedSlaves.Count, linkedSlaveSummaries,
            unscopedGross, unscopedMismatch, scopedCalc.GrossSales, scopedCalc.NetGrossSales, scopedCalc.TotalCollection, scopedCalc.Mismatch,
            ownAndSlaveNrs, actualNozzles, auditNote, ctx.NrGuidByLocalId, findings);

        // 2. Foreign-pump NozzleReadings inside primary
        var foreignNrs = actualNozzles
            .Where(n => n.PhysicalPumpId > 0 && !allowedScopePumps.Contains(n.PhysicalPumpId))
            .ToList();
        bool staleConnClearedByForeignRepair = false;
        if (foreignNrs.Count > 0)
        {
            var foreignPumps = foreignNrs.Select(n => n.PhysicalPumpId).Distinct().OrderBy(p => p).ToList();
            bool auditContainsForeign = auditApprovedNozzleIds.Count > 0
                && foreignNrs.Any(fn => auditApprovedNozzleIds.Contains(fn.NozzleNumber));

            bool everyForeignPumpHasIndependentShiftEntry = foreignPumps.All(fp =>
                shiftEntries.Any(other =>
                    other.DsmEntryId != primary.DsmEntryId
                    && other.PumpId == fp
                    && other.NozzleReadings != null
                    && other.NozzleReadings.Count > 0));

            bool storedGrossMatchesScoped = primary.GrossSales > 0m
                && Math.Abs(primary.GrossSales - scopedCalc.GrossSales) <= 1.00m;

            bool hasOwnPumpNozzles = actualNozzles.Any(n => n.PhysicalPumpId == primary.PumpId || n.PhysicalPumpId == 0);

            bool safeForeignDelete = !auditContainsForeign
                && hasOwnPumpNozzles
                && (everyForeignPumpHasIndependentShiftEntry || storedGrossMatchesScoped);

            bool alsoClearStaleConn = safeForeignDelete
                && CanSafelyClearStaleConnectedPump(primary, linkedSlaves, ownAndSlaveNrs, shiftEntries, shiftDate, ctx.DbNozzleToPump, auditApprovedNozzleIds, actualNozzles, scopedCalc.GrossSales);

            if (alsoClearStaleConn)
            {
                staleConnClearedByForeignRepair = true;
            }

            var foreignIds = foreignNrs.Select(n => n.NozzleReadingId).ToList();
            var action = !safeForeignDelete
                ? HistoricalRepairAction.NoneManualReview
                : (alsoClearStaleConn
                    ? HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump
                    : HistoricalRepairAction.DeleteForeignNozzleReadings);

            var availActions = new List<HistoricalRepairAction>
            {
                HistoricalRepairAction.DeleteForeignNozzleReadings,
                HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings
            };
            if (primary.ConnectedPumpId.HasValue || !string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson))
                availActions.Add(HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump);

            findings.Add(new HistoricalIntegrityFinding
            {
                FindingId = $"FOREIGNNR:{primary.DsmEntryId}:{remoteGuid ?? "local"}",
                Category = HistoricalIntegrityCategory.ForeignNozzleReadingsAttached,
                Severity = HistoricalIntegritySeverity.Critical,
                Confidence = safeForeignDelete ? HistoricalRepairConfidence.High : HistoricalRepairConfidence.Ambiguous,
                IsSafeForAutoRepair = safeForeignDelete,
                ProposedAction = action,
                DsmEntryId = primary.DsmEntryId,
                RemoteGuid = remoteGuid,
                StationId = ctx.StationId,
                ShiftId = primary.ShiftId,
                ShiftDate = shiftDate,
                ShiftType = shiftType,
                DsmName = primary.DsmName,
                PrimaryPumpId = primary.PumpId,
                StoredConnectedPumpId = primary.ConnectedPumpId,
                StoredConnectedPumpIdsJson = primary.ConnectedPumpIdsJson,
                LinkedSlaveCount = linkedSlaves.Count,
                LinkedSlaveSummaries = linkedSlaveSummaries,
                StoredHeaderGrossSales = primary.GrossSales,
                StoredHeaderTotalCollection = primary.TotalCollection,
                StoredHeaderMismatch = primary.Mismatch,
                UnscopedSummaryGrossSales = unscopedGross,
                UnscopedSummaryMismatch = unscopedMismatch,
                ExpectedSummaryGrossSales = safeForeignDelete ? scopedCalc.GrossSales : null,
                ExpectedSummaryNetSales = safeForeignDelete ? scopedCalc.NetGrossSales : null,
                ExpectedTotalCollection = primary.TotalCollection,
                ExpectedSummaryMismatch = safeForeignDelete ? scopedCalc.Mismatch : null,
                ActualNozzles = actualNozzles,
                ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                AuditComparisonNote = auditNote,
                TargetNozzleReadingIdsToDelete = safeForeignDelete ? foreignIds : new List<int>(),
                ShouldUpdateConnectedPumpMetadata = alsoClearStaleConn,
                ProposedConnectedPumpId = alsoClearStaleConn ? null : primary.ConnectedPumpId,
                ProposedConnectedPumpIdsJson = alsoClearStaleConn ? null : primary.ConnectedPumpIdsJson,
                AmbiguityExplanation = safeForeignDelete
                    ? string.Empty
                    : "Automatic foreign-nozzle deletion was blocked because provenance could not be proven against an independent shift entry or stored gross total, or approval snapshot included those nozzles.",
                MissingEvidenceSummary = safeForeignDelete
                    ? string.Empty
                    : "Verify physical nozzle slip / independent pump entry before removing foreign nozzles.",
                AvailableManualActions = availActions,
                ProposedChanges = safeForeignDelete
                    ? $"Delete {foreignIds.Count} foreign NozzleReading row(s) [{string.Join(", ", foreignIds)}] (Pump {string.Join(", ", foreignPumps)}) via sync-safe tombstone" +
                      (alsoClearStaleConn ? $" + clear stale ConnectedPumpId={primary.ConnectedPumpId} -> NULL." : ".")
                    : "Manual Review Required: cannot prove foreign nozzle provenance against independent shift entry or stored totals.",
                Reason = $"Entry (Pump {primary.PumpId}) contains {foreignNrs.Count} foreign NozzleReading(s) belonging to Pump {string.Join(", ", foreignPumps)} (total ₹{foreignNrs.Sum(n => (decimal)n.Amount):N2}), inflating View Shift Entries from ₹{scopedCalc.GrossSales:N2} to ₹{unscopedGross:N2}."
            });
        }

        // 2b. Faulty auto-connected Pump 2 on non-Pump-1 (and non-Pump-2) entries causing mismatch (e.g. Pump 7+2 or Pump 4+2)
        bool hasFaultyAutoPump2 = false;
        if (primary.PumpId != 1 && primary.PumpId != 2 &&
            (configuredConnectedPumps.Contains(2) ||
             linkedSlaves.Any(s => s.PumpId == 2) ||
             actualNozzles.Any(n => n.PhysicalPumpId == 2)))
        {
            var groupWithoutPump2 = BuildShallowGroupExcludingPump(primary, linkedSlaves, excludedPumpId: 2, shiftDate, ctx.DbNozzleToPump);
            var dtoWithoutPump2 = DsmEntryCalculationBuilder.FromEntryGroup(groupWithoutPump2, splitSettings, dbNozzleToPump: ctx.DbNozzleToPump);
            var calcWithoutPump2 = _dsmCalculationService.Calculate(dtoWithoutPump2);

            decimal absMismatchWithPump2 = Math.Abs(primary.TotalCollection - scopedCalc.NetGrossSales);
            decimal absMismatchWithoutPump2 = Math.Abs(primary.TotalCollection - calcWithoutPump2.NetGrossSales);

            if (absMismatchWithPump2 > 50.00m && absMismatchWithoutPump2 < absMismatchWithPump2 * 0.25m)
            {
                hasFaultyAutoPump2 = true;
                bool safeAutoPump2 = absMismatchWithoutPump2 <= 10.00m || absMismatchWithoutPump2 <= absMismatchWithPump2 * 0.10m;
                var remainingConn = configuredConnectedPumps.Where(p => p != 2).ToList();
                var pump2PrimaryNrIds = actualNozzles.Where(n => n.PhysicalPumpId == 2).Select(n => n.NozzleReadingId).ToList();
                var pump2SlavesList = linkedSlaves.Where(s => s.PumpId == 2).ToList();

                findings.Add(new HistoricalIntegrityFinding
                {
                    FindingId = $"AUTOPUMP2:{primary.DsmEntryId}:{remoteGuid ?? "local"}",
                    Category = HistoricalIntegrityCategory.FaultyAutoConnectedPump,
                    Severity = HistoricalIntegritySeverity.Critical,
                    Confidence = safeAutoPump2 ? HistoricalRepairConfidence.High : HistoricalRepairConfidence.Medium,
                    IsSafeForAutoRepair = safeAutoPump2,
                    ProposedAction = HistoricalRepairAction.DetachConnectedPumpAndRecalculate,
                    DsmEntryId = primary.DsmEntryId,
                    RemoteGuid = remoteGuid,
                    StationId = ctx.StationId,
                    ShiftId = primary.ShiftId,
                    ShiftDate = shiftDate,
                    ShiftType = shiftType,
                    DsmName = primary.DsmName,
                    PrimaryPumpId = primary.PumpId,
                    StoredConnectedPumpId = primary.ConnectedPumpId,
                    StoredConnectedPumpIdsJson = primary.ConnectedPumpIdsJson,
                    LinkedSlaveCount = linkedSlaves.Count,
                    LinkedSlaveSummaries = linkedSlaveSummaries,
                    StoredHeaderGrossSales = primary.GrossSales,
                    StoredHeaderTotalCollection = primary.TotalCollection,
                    StoredHeaderMismatch = primary.Mismatch,
                    UnscopedSummaryGrossSales = unscopedGross,
                    UnscopedSummaryMismatch = unscopedMismatch,
                    ExpectedSummaryGrossSales = calcWithoutPump2.GrossSales,
                    ExpectedSummaryNetSales = calcWithoutPump2.NetGrossSales,
                    ExpectedTotalCollection = primary.TotalCollection,
                    ExpectedSummaryMismatch = primary.TotalCollection - calcWithoutPump2.NetGrossSales,
                    ActualNozzles = actualNozzles,
                    ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                    AuditComparisonNote = auditNote,
                    TargetNozzleReadingIdsToDelete = pump2PrimaryNrIds,
                    ShouldUpdateConnectedPumpMetadata = true,
                    ProposedConnectedPumpId = remainingConn.Count > 0 ? remainingConn[0] : (int?)null,
                    ProposedConnectedPumpIdsJson = remainingConn.Count > 0 ? JsonSerializer.Serialize(remainingConn) : null,
                    ProposedHeaderGrossSales = calcWithoutPump2.GrossSales,
                    ProposedHeaderMismatch = primary.TotalCollection - calcWithoutPump2.NetGrossSales,
                    AvailableManualActions = new List<HistoricalRepairAction>
                    {
                        HistoricalRepairAction.DetachConnectedPumpAndRecalculate
                    },
                    ProposedChanges = $"Detach unwanted Pump 2 (clear ConnectedPump{(pump2SlavesList.Count > 0 ? $" + remove/unlink {pump2SlavesList.Count} Pump 2 slave(s)" : "")}) & recalculate GrossSales ₹{calcWithoutPump2.GrossSales:N2}, Mismatch ₹{(primary.TotalCollection - calcWithoutPump2.NetGrossSales):N2}.",
                    Reason = $"Pump 2 is connected to Pump {primary.PumpId}, inflating GrossSales to ₹{scopedCalc.GrossSales:N2} with Mismatch ₹{(primary.TotalCollection - scopedCalc.NetGrossSales):N2}; without Pump 2, own sales are ₹{calcWithoutPump2.GrossSales:N2} (Mismatch ₹{(primary.TotalCollection - calcWithoutPump2.NetGrossSales):N2} vs TotalCollection ₹{primary.TotalCollection:N2})."
                });
            }
        }

        // 3. Stale ConnectedPumpId metadata (Safeguard A)
        if (!staleConnClearedByForeignRepair &&
            !hasFaultyAutoPump2 &&
            (primary.ConnectedPumpId.HasValue || !string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson)) &&
            linkedSlaves.Count == 0)
        {
            bool hasConnectedNozzlesInPrimary = actualNozzles.Any(n =>
                n.PhysicalPumpId > 0 && n.PhysicalPumpId != primary.PumpId && configuredConnectedPumps.Contains(n.PhysicalPumpId));

            if (!hasConnectedNozzlesInPrimary)
            {
                bool safeToClear = CanSafelyClearStaleConnectedPump(
                    primary, linkedSlaves, ownAndSlaveNrs, shiftEntries, shiftDate, ctx.DbNozzleToPump, auditApprovedNozzleIds, actualNozzles, scopedCalc.GrossSales);

                findings.Add(new HistoricalIntegrityFinding
                {
                    FindingId = $"STALECONN:{primary.DsmEntryId}:{remoteGuid ?? "local"}",
                    Category = HistoricalIntegrityCategory.StaleConnectedPumpMetadata,
                    Severity = safeToClear ? HistoricalIntegritySeverity.Warning : HistoricalIntegritySeverity.Critical,
                    Confidence = safeToClear ? HistoricalRepairConfidence.High : HistoricalRepairConfidence.Ambiguous,
                    IsSafeForAutoRepair = safeToClear,
                    ProposedAction = safeToClear ? HistoricalRepairAction.ClearStaleConnectedPumpMetadata : HistoricalRepairAction.NoneManualReview,
                    DsmEntryId = primary.DsmEntryId,
                    RemoteGuid = remoteGuid,
                    StationId = ctx.StationId,
                    ShiftId = primary.ShiftId,
                    ShiftDate = shiftDate,
                    ShiftType = shiftType,
                    DsmName = primary.DsmName,
                    PrimaryPumpId = primary.PumpId,
                    StoredConnectedPumpId = primary.ConnectedPumpId,
                    StoredConnectedPumpIdsJson = primary.ConnectedPumpIdsJson,
                    LinkedSlaveCount = 0,
                    LinkedSlaveSummaries = linkedSlaveSummaries,
                    StoredHeaderGrossSales = primary.GrossSales,
                    StoredHeaderTotalCollection = primary.TotalCollection,
                    StoredHeaderMismatch = primary.Mismatch,
                    UnscopedSummaryGrossSales = unscopedGross,
                    UnscopedSummaryMismatch = unscopedMismatch,
                    ExpectedSummaryGrossSales = scopedCalc.GrossSales,
                    ExpectedSummaryNetSales = scopedCalc.NetGrossSales,
                    ExpectedTotalCollection = primary.TotalCollection,
                    ExpectedSummaryMismatch = scopedCalc.Mismatch,
                    ActualNozzles = actualNozzles,
                    ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                    AuditComparisonNote = auditNote,
                    ShouldUpdateConnectedPumpMetadata = safeToClear,
                    ProposedConnectedPumpId = null,
                    ProposedConnectedPumpIdsJson = null,
                    AmbiguityExplanation = safeToClear
                        ? string.Empty
                        : "Safeguard A prevented automatic ConnectedPump clearing because Stored GrossSales differs from own-pump nozzles, ConnectedPumpIdsJson is set, approval audit references the pump, or a same-DSM slave entry may be missing.",
                    MissingEvidenceSummary = safeToClear
                        ? string.Empty
                        : "Confirm whether a separate slave entry for the connected pump should exist or if the ConnectedPump metadata is genuinely stale.",
                    AvailableManualActions = new List<HistoricalRepairAction>
                    {
                        HistoricalRepairAction.ClearStaleConnectedPumpMetadata,
                        HistoricalRepairAction.RecalculateStoredFinancialHeader
                    },
                    ProposedChanges = safeToClear
                        ? $"Clear ConnectedPumpId={primary.ConnectedPumpId} -> NULL (no slave entry, no connected nozzles, stored GrossSales matches Pump {primary.PumpId} only)."
                        : "Manual Review Required (Safeguard A): connected-pump evidence exists in ConnectedPumpIdsJson, stored GrossSales, audit snapshot, or missing shift slave.",
                    Reason = safeToClear
                        ? $"Stale ConnectedPumpId={primary.ConnectedPumpId} with 0 slave entries and 0 Pump {primary.ConnectedPumpId} readings; causes Edit screen to show blank Pump {primary.ConnectedPumpId} rows."
                        : $"ConnectedPump metadata ([{string.Join(",", configuredConnectedPumps)}]) has no linked slave in ShiftId={primary.ShiftId}, but Safeguard A found potential historical evidence requiring manual review."
                });
            }
        }

        // 4. Financial header checks (Safeguard C)
        if (primary.GrossSales == 0m && scopedCalc.GrossSales > 1.00m)
        {
            bool completeNozzles = ArePumpNozzlesComplete(group, shiftDate, ctx.DbNozzleToPump)
                && foreignNrs.Count == 0
                && dupGroups.Count == 0;
            bool auditConfirmsNonZero = auditGross.HasValue && Math.Abs(auditGross.Value - scopedCalc.GrossSales) <= 1.00m;
            bool safeHeaderBackfill = completeNozzles && (primary.TotalCollection > 0m || auditConfirmsNonZero);

            findings.Add(new HistoricalIntegrityFinding
            {
                FindingId = $"ZEROGROSS:{primary.DsmEntryId}:{remoteGuid ?? "local"}",
                Category = HistoricalIntegrityCategory.ZeroGrossSalesHeaderWithChildReadings,
                Severity = HistoricalIntegritySeverity.Warning,
                Confidence = safeHeaderBackfill ? HistoricalRepairConfidence.Medium : HistoricalRepairConfidence.Ambiguous,
                IsSafeForAutoRepair = safeHeaderBackfill,
                ProposedAction = safeHeaderBackfill
                    ? HistoricalRepairAction.RecalculateStoredFinancialHeader
                    : HistoricalRepairAction.NoneManualReview,
                DsmEntryId = primary.DsmEntryId,
                RemoteGuid = remoteGuid,
                StationId = ctx.StationId,
                ShiftId = primary.ShiftId,
                ShiftDate = shiftDate,
                ShiftType = shiftType,
                DsmName = primary.DsmName,
                PrimaryPumpId = primary.PumpId,
                StoredConnectedPumpId = primary.ConnectedPumpId,
                StoredConnectedPumpIdsJson = primary.ConnectedPumpIdsJson,
                LinkedSlaveCount = linkedSlaves.Count,
                LinkedSlaveSummaries = linkedSlaveSummaries,
                StoredHeaderGrossSales = primary.GrossSales,
                StoredHeaderTotalCollection = primary.TotalCollection,
                StoredHeaderMismatch = primary.Mismatch,
                UnscopedSummaryGrossSales = unscopedGross,
                UnscopedSummaryMismatch = unscopedMismatch,
                ExpectedSummaryGrossSales = scopedCalc.GrossSales,
                ExpectedSummaryNetSales = scopedCalc.NetGrossSales,
                ExpectedTotalCollection = primary.TotalCollection,
                ExpectedSummaryMismatch = scopedCalc.Mismatch,
                ActualNozzles = actualNozzles,
                ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                AuditComparisonNote = auditNote,
                ProposedHeaderGrossSales = safeHeaderBackfill ? scopedCalc.GrossSales : null,
                ProposedHeaderTotalCollection = null, // Never mutate TotalCollection (Refinement 1)
                ProposedHeaderMismatch = safeHeaderBackfill ? scopedCalc.Mismatch : null,
                AmbiguityExplanation = safeHeaderBackfill
                    ? string.Empty
                    : "Safeguard C blocked automatic financial header recalculation because TotalCollection is ₹0.00 and no confirming approval snapshot exists (or nozzles are incomplete/duplicated).",
                MissingEvidenceSummary = safeHeaderBackfill
                    ? string.Empty
                    : "Confirm physical meter continuity and verify child nozzle readings before approving GrossSales recalculation (TotalCollection remains preserved).",
                AvailableManualActions = new List<HistoricalRepairAction>
                {
                    HistoricalRepairAction.RecalculateStoredFinancialHeader,
                    HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings
                },
                ProposedChanges = safeHeaderBackfill
                    ? $"Recalculate stored header GrossSales=₹{scopedCalc.GrossSales:N2}, Mismatch=₹{scopedCalc.Mismatch:N2} (preserving TotalCollection=₹{primary.TotalCollection:N2})."
                    : "Manual Review Required (Safeguard C): legacy zero GrossSales header with zero TotalCollection and no confirming approval snapshot.",
                Reason = $"Stored GrossSales is ₹0.00 while child NozzleReadings total ₹{scopedCalc.GrossSales:N2}."
            });
        }
        else if (!hasFaultyAutoPump2 && primary.GrossSales > 0m && Math.Abs(scopedCalc.GrossSales - primary.GrossSales) > 1.00m)
        {
            bool matchesAnotherShiftEntry = CheckIfOwnNozzlesMatchAnotherEntry(primary, ctx.AllEntriesByShift);
            string detailReason = linkedSlaves.Count > 0 && Math.Abs(primary.GrossSales - (decimal)actualNozzles.Where(n => n.PhysicalPumpId == primary.PumpId).Sum(n => n.Amount)) <= 1.00m
                ? $"Stored GrossSales (₹{primary.GrossSales:N2}) reflects primary Pump {primary.PumpId} only, while linked slave(s) [{string.Join(",", linkedSlaves.Select(s => $"#{s.DsmEntryId} Pump {s.PumpId}"))}] add ₹{scopedCalc.GrossSales - primary.GrossSales:N2}."
                : (matchesAnotherShiftEntry
                    ? $"Stored GrossSales (₹{primary.GrossSales:N2}) matches TotalCollection (₹{primary.TotalCollection:N2}), but child NozzleReadings sum to ₹{scopedCalc.GrossSales:N2} and match another shift/DSM entry — readings may have been overwritten."
                    : $"Stored GrossSales (₹{primary.GrossSales:N2}) differs from canonical scoped NozzleReadings sum (₹{scopedCalc.GrossSales:N2}) by ₹{scopedCalc.GrossSales - primary.GrossSales:N2}.");

            findings.Add(new HistoricalIntegrityFinding
            {
                FindingId = $"HEADERDIFF:{primary.DsmEntryId}:{remoteGuid ?? "local"}",
                Category = HistoricalIntegrityCategory.SummaryVsStoredHeaderDiscrepancy,
                Severity = HistoricalIntegritySeverity.Critical,
                Confidence = HistoricalRepairConfidence.Ambiguous,
                IsSafeForAutoRepair = false,
                ProposedAction = HistoricalRepairAction.NoneManualReview,
                DsmEntryId = primary.DsmEntryId,
                RemoteGuid = remoteGuid,
                StationId = ctx.StationId,
                ShiftId = primary.ShiftId,
                ShiftDate = shiftDate,
                ShiftType = shiftType,
                DsmName = primary.DsmName,
                PrimaryPumpId = primary.PumpId,
                StoredConnectedPumpId = primary.ConnectedPumpId,
                StoredConnectedPumpIdsJson = primary.ConnectedPumpIdsJson,
                LinkedSlaveCount = linkedSlaves.Count,
                LinkedSlaveSummaries = linkedSlaveSummaries,
                StoredHeaderGrossSales = primary.GrossSales,
                StoredHeaderTotalCollection = primary.TotalCollection,
                StoredHeaderMismatch = primary.Mismatch,
                UnscopedSummaryGrossSales = unscopedGross,
                UnscopedSummaryMismatch = unscopedMismatch,
                ExpectedSummaryGrossSales = matchesAnotherShiftEntry ? null : scopedCalc.GrossSales,
                ExpectedSummaryNetSales = matchesAnotherShiftEntry ? null : scopedCalc.NetGrossSales,
                ExpectedTotalCollection = primary.TotalCollection,
                ExpectedSummaryMismatch = matchesAnotherShiftEntry ? null : scopedCalc.Mismatch,
                ActualNozzles = actualNozzles,
                ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                AuditComparisonNote = auditNote,
                AmbiguityExplanation = matchesAnotherShiftEntry
                    ? "Stored GrossSales aligns with TotalCollection, while child NozzleReadings match another entry on this pump — strong evidence that NozzleReadings were overwritten rather than GrossSales being wrong."
                    : "Stored financial header disagrees with child readings or linked slaves; changing GrossSales alters accounting figures.",
                MissingEvidenceSummary = matchesAnotherShiftEntry
                    ? "Compare previous shift closing, next shift opening, and physical dispenser log to establish true Opening/Closing readings before replacing NozzleReadings."
                    : "Verify physical pump readings and linked slaves before approving GrossSales recalculation.",
                AvailableManualActions = BuildHeaderDiffAvailableActions(primary, configuredConnectedPumps, linkedSlaves),
                ProposedChanges = "Manual Review Required (Safeguard C): verify original meter continuity / slave attribution before adjusting headers or readings.",
                Reason = detailReason
            });
        }
    }

    private static List<IGrouping<int, NozzleReading>> CheckDuplicateNozzleRowsInEntry(
        DsmEntry entry,
        string? remoteGuid,
        string stationId,
        DateTime shiftDate,
        string shiftType,
        int linkedSlaveCount,
        List<string> linkedSlaveSummaries,
        decimal unscopedGross,
        decimal unscopedMismatch,
        decimal expectedGross,
        decimal expectedNet,
        decimal expectedCollection,
        decimal expectedMismatch,
        List<NozzleReading> readings,
        List<HistoricalNozzleOwnershipItem> actualNozzles,
        string auditNote,
        IReadOnlyDictionary<int, string?> nrGuidByLocalId,
        List<HistoricalIntegrityFinding> findings)
    {
        var dupGroups = readings
            .GroupBy(n => n.NozzleNumber)
            .Where(g => g.Count() > 1)
            .ToList();
        if (dupGroups.Count == 0)
            return dupGroups;

        bool allExactDuplicates = true;
        var idsToDelete = new List<int>();
        foreach (var g in dupGroups)
        {
            var ordered = g
                .OrderByDescending(n => nrGuidByLocalId.ContainsKey(n.NozzleReadingId))
                .ThenBy(n => n.NozzleReadingId)
                .ToList();
            var keep = ordered[0];
            foreach (var extra in ordered.Skip(1))
            {
                bool identical = Math.Abs(keep.OpeningReading - extra.OpeningReading) <= 0.001
                    && Math.Abs(keep.ClosingReading - extra.ClosingReading) <= 0.001
                    && Math.Abs(keep.Rate - extra.Rate) <= 0.001
                    && Math.Abs(keep.Amount - extra.Amount) <= 0.01;
                if (!identical)
                    allExactDuplicates = false;
                else
                    idsToDelete.Add(extra.NozzleReadingId);
            }
        }

        findings.Add(new HistoricalIntegrityFinding
        {
            FindingId = $"DUPNR:{entry.DsmEntryId}:{remoteGuid ?? "local"}",
            Category = HistoricalIntegrityCategory.DuplicateNozzleRowsInEntry,
            Severity = allExactDuplicates ? HistoricalIntegritySeverity.Warning : HistoricalIntegritySeverity.Critical,
            Confidence = allExactDuplicates ? HistoricalRepairConfidence.High : HistoricalRepairConfidence.Ambiguous,
            IsSafeForAutoRepair = allExactDuplicates && idsToDelete.Count > 0,
            ProposedAction = allExactDuplicates && idsToDelete.Count > 0
                ? HistoricalRepairAction.DeduplicateIdenticalNozzleRows
                : HistoricalRepairAction.NoneManualReview,
            DsmEntryId = entry.DsmEntryId,
            RemoteGuid = remoteGuid,
            StationId = stationId,
            ShiftId = entry.ShiftId,
            ShiftDate = shiftDate,
            ShiftType = shiftType,
            DsmName = entry.DsmName,
            PrimaryPumpId = entry.PumpId,
            StoredConnectedPumpId = entry.ConnectedPumpId,
            StoredConnectedPumpIdsJson = entry.ConnectedPumpIdsJson,
            ReconciledToPumpId = entry.ReconciledToPumpId,
            LinkedSlaveCount = linkedSlaveCount,
            LinkedSlaveSummaries = linkedSlaveSummaries,
            StoredHeaderGrossSales = entry.GrossSales,
            StoredHeaderTotalCollection = entry.TotalCollection,
            StoredHeaderMismatch = entry.Mismatch,
            UnscopedSummaryGrossSales = unscopedGross,
            UnscopedSummaryMismatch = unscopedMismatch,
            ExpectedSummaryGrossSales = expectedGross,
            ExpectedSummaryNetSales = expectedNet,
            ExpectedTotalCollection = expectedCollection,
            ExpectedSummaryMismatch = expectedMismatch,
            ActualNozzles = actualNozzles,
            ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
            AuditComparisonNote = auditNote,
            TargetNozzleReadingIdsToDelete = allExactDuplicates ? idsToDelete : new List<int>(),
            AmbiguityExplanation = allExactDuplicates
                ? string.Empty
                : "Multiple NozzleReading rows share the same NozzleNumber but have differing Opening/Closing/Rate/Amount values.",
            MissingEvidenceSummary = allExactDuplicates
                ? string.Empty
                : "Inspect NozzleReading SyncGuids, meter continuity, and approval snapshot to select the genuine surviving row ID(s).",
            AvailableManualActions = new List<HistoricalRepairAction>
            {
                HistoricalRepairAction.DeduplicateIdenticalNozzleRows,
                HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings
            },
            ProposedChanges = allExactDuplicates
                ? $"Delete {idsToDelete.Count} identical duplicate NozzleReading row(s) [{string.Join(", ", idsToDelete)}] via sync-safe tombstone."
                : "Manual Review Required: duplicate NozzleNumber rows contain differing readings.",
            Reason = allExactDuplicates
                ? $"Duplicate NozzleReading rows for same NozzleNumber(s) [{string.Join(", ", dupGroups.Select(g => g.Key))}] with identical readings/amounts."
                : "Duplicate NozzleNumber rows exist with differing meter values."
        });

        return dupGroups;
    }

    private void InspectSlaveEntry(
        DsmEntry slave,
        string? remoteGuid,
        DateTime shiftDate,
        string shiftType,
        List<DsmEntry> shiftEntries,
        ScanContext ctx,
        List<HistoricalIntegrityFinding> findings)
    {
        var slaveNrs = (slave.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
        var actualNozzles = BuildNozzleOwnershipItems(slaveNrs, new HashSet<int> { slave.PumpId }, shiftDate, ctx.DbNozzleToPump, ctx.NrGuidByLocalId);

        var slaveDistinctGross = (decimal)slaveNrs
            .GroupBy(n => n.NozzleNumber)
            .Select(g => (g.FirstOrDefault(x => x.Amount > 0 || x.ClosingReading > 0) ?? g.First()).Amount)
            .Sum();
        CheckDuplicateNozzleRowsInEntry(
            slave, remoteGuid, ctx.StationId, shiftDate, shiftType, linkedSlaveCount: 0, new List<string>(),
            unscopedGross: (decimal)slaveNrs.Sum(n => n.Amount), unscopedMismatch: 0m,
            expectedGross: slaveDistinctGross, expectedNet: slaveDistinctGross, expectedCollection: 0m, expectedMismatch: 0m,
            slaveNrs, actualNozzles, auditNote: "Slave entry duplicate nozzle check.", ctx.NrGuidByLocalId, findings);

        int targetId = slave.ReconciledToPumpId!.Value;
        ctx.DsmGuidByLocalId.TryGetValue(targetId, out var targetGuid);
        var candidates = BuildCandidateParentOptions(slave, shiftEntries, ctx);

        if (targetId == slave.DsmEntryId)
        {
            var trimmedSlaveDsm = (slave.DsmName ?? string.Empty).Trim();
            var candidatePrimaries = shiftEntries
                .Where(e => e.DsmEntryId != slave.DsmEntryId
                    && !e.ReconciledToPumpId.HasValue
                    && string.Equals((e.DsmName ?? string.Empty).Trim(), trimmedSlaveDsm, StringComparison.OrdinalIgnoreCase)
                    && e.GetEffectiveConnectedPumpIds().Contains(slave.PumpId))
                .ToList();

            bool uniquePrimaryWithFinancialProof = false;
            DsmEntry? verifiedPrimary = null;
            if (candidatePrimaries.Count == 1)
            {
                verifiedPrimary = candidatePrimaries[0];
                decimal primaryOwnGross = (decimal)(verifiedPrimary.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Sum(n => n.Amount);
                decimal slaveGross = (decimal)slaveNrs.Sum(n => n.Amount);
                if (verifiedPrimary.GrossSales > 0m && Math.Abs(verifiedPrimary.GrossSales - (primaryOwnGross + slaveGross)) <= 1.00m)
                {
                    uniquePrimaryWithFinancialProof = true;
                }
            }

            findings.Add(new HistoricalIntegrityFinding
            {
                FindingId = $"SELFSLAVE:{slave.DsmEntryId}:{remoteGuid ?? "local"}",
                Category = HistoricalIntegrityCategory.SelfReferencingSlave,
                Severity = HistoricalIntegritySeverity.Critical,
                Confidence = uniquePrimaryWithFinancialProof ? HistoricalRepairConfidence.High : HistoricalRepairConfidence.Ambiguous,
                IsSafeForAutoRepair = uniquePrimaryWithFinancialProof,
                ProposedAction = uniquePrimaryWithFinancialProof ? HistoricalRepairAction.RelinkSelfReferencingSlave : HistoricalRepairAction.NoneManualReview,
                DsmEntryId = slave.DsmEntryId,
                RemoteGuid = remoteGuid,
                StationId = ctx.StationId,
                ShiftId = slave.ShiftId,
                DsmName = slave.DsmName ?? string.Empty,
                StoredHeaderMismatch = slave.Mismatch,
                UnscopedSummaryGrossSales = slave.GrossSales,
                ExpectedSummaryGrossSales = slave.GrossSales,
                ActualNozzles = actualNozzles,
                ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                AuditComparisonNote = "Self-referencing slave check.",
                ProposedReconciledToPumpId = uniquePrimaryWithFinancialProof ? verifiedPrimary!.DsmEntryId : null,
                CandidateParentEntries = candidates,
                AmbiguityExplanation = uniquePrimaryWithFinancialProof
                    ? string.Empty
                    : "Multiple or zero same-shift/same-DSM primary candidates matched with financial proof.",
                MissingEvidenceSummary = uniquePrimaryWithFinancialProof
                    ? string.Empty
                    : "Select a verified same-shift/same-DSM primary entry or confirm whether this slave should be unlinked or deleted.",
                AvailableManualActions = new List<HistoricalRepairAction>
                {
                    HistoricalRepairAction.RelinkSlaveToVerifiedPrimary,
                    HistoricalRepairAction.UnlinkSlaveToStandalone,
                    HistoricalRepairAction.DeleteVerifiedSlaveEntry
                },
                ProposedChanges = uniquePrimaryWithFinancialProof
                    ? $"Relink ReconciledToPumpId {slave.ReconciledToPumpId} -> #{verifiedPrimary!.DsmEntryId} (Pump {verifiedPrimary.PumpId}, DSM '{verifiedPrimary.DsmName}')."
                    : "Manual Review Required: cannot uniquely verify target primary entry for self-referencing slave.",
                Reason = $"Self-referencing slave (ReconciledToPumpId == DsmEntryId #{slave.DsmEntryId}); excluded from shift reconciliation."
            });
            return;
        }

        ctx.AllEntriesById.TryGetValue(targetId, out var targetPrimary);
        string? mismatchReason = null;
        string missingEvidence = string.Empty;
        if (targetPrimary == null)
        {
            mismatchReason = $"Linked primary DsmEntry #{targetId} not found locally.";
            missingEvidence = "Locate the intended primary entry in this shift or verify whether this orphan slave should be deleted/unlinked.";
        }
        else if (targetPrimary.ReconciledToPumpId.HasValue)
        {
            mismatchReason = $"Target #{targetId} is itself a slave (linked to #{targetPrimary.ReconciledToPumpId}).";
            missingEvidence = "Identify the root primary entry for this shift/DSM or unlink as standalone.";
        }
        else if (targetPrimary.ShiftId != slave.ShiftId)
        {
            mismatchReason = $"Cross-shift slave link: slave is in ShiftId={slave.ShiftId} ({shiftDate:dd-MMM-yyyy} {shiftType}) while primary #{targetId} is in ShiftId={targetPrimary.ShiftId}.";
            missingEvidence = "Compare slave Pump readings with same-shift primary entries and meter continuity to determine whether slave belongs to a same-shift primary or is a duplicate artifact.";
        }
        else if (!string.Equals((targetPrimary.DsmName ?? "").Trim(), (slave.DsmName ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = $"Cross-DSM slave link: slave DSM='{slave.DsmName}' differs from primary #{targetId} DSM='{targetPrimary.DsmName}'.";
            missingEvidence = "Confirm true DSM assignment and connected pump ownership before relinking, unlinking, or deleting.";
        }
        else
        {
            var targetConn = targetPrimary.GetEffectiveConnectedPumpIds();
            decimal primaryOwnGross = (decimal)(targetPrimary.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Sum(n => n.Amount);
            bool targetUnconnected = targetConn.Count == 0 && targetPrimary.GrossSales > 0m && Math.Abs(targetPrimary.GrossSales - primaryOwnGross) <= 1.00m;
            if (targetUnconnected)
            {
                bool duplicatesAnotherEntry = CheckIfNozzlesDuplicateOtherEntry(slave, ctx.AllEntries);
                mismatchReason = duplicatesAnotherEntry
                    ? $"Primary #{targetId} (Pump {targetPrimary.PumpId}) has no ConnectedPumpId and Stored GrossSales (₹{targetPrimary.GrossSales:N2}) excludes this slave; slave readings duplicate another shift's entry."
                    : $"Primary #{targetId} (Pump {targetPrimary.PumpId}) has no ConnectedPumpId configured and Stored GrossSales (₹{targetPrimary.GrossSales:N2}) excludes this slave (₹{slave.GrossSales:N2}).";
                missingEvidence = duplicatesAnotherEntry
                    ? "Slave readings duplicate another entry — confirm with physical shift records whether this slave is an erroneous duplicate to delete."
                    : "Confirm whether the primary omitted its ConnectedPumpId or this slave was linked in error.";
            }
        }

        if (mismatchReason != null)
        {
            findings.Add(new HistoricalIntegrityFinding
            {
                FindingId = $"MISMATCHSLAVE:{slave.DsmEntryId}:{remoteGuid ?? "local"}",
                Category = HistoricalIntegrityCategory.MismatchedOrDuplicateSlaveLink,
                Severity = HistoricalIntegritySeverity.Critical,
                Confidence = HistoricalRepairConfidence.Ambiguous,
                IsSafeForAutoRepair = false,
                ProposedAction = HistoricalRepairAction.NoneManualReview,
                DsmEntryId = slave.DsmEntryId,
                RemoteGuid = remoteGuid,
                StationId = ctx.StationId,
                ShiftId = slave.ShiftId,
                ShiftDate = shiftDate,
                ShiftType = shiftType,
                DsmName = slave.DsmName ?? string.Empty,
                PrimaryPumpId = slave.PumpId,
                ReconciledToPumpId = slave.ReconciledToPumpId,
                ReconciledToPumpGuid = targetGuid,
                StoredHeaderGrossSales = slave.GrossSales,
                UnscopedSummaryGrossSales = slave.GrossSales,
                ActualNozzles = actualNozzles,
                ActualNozzlesSummary = FormatNozzleSummary(actualNozzles),
                AuditComparisonNote = ctx.AuditLookup.TryGetValue(slave.DsmEntryId, out var slaveAudit)
                    ? BuildAuditComparisonNote(slaveAudit, out _, out _)
                    : "Slave entry cross-shift/cross-DSM/duplicate check.",
                CandidateParentEntries = candidates,
                AmbiguityExplanation = "Cross-shift, cross-DSM, unconfigured-primary, or duplicate-slave ambiguity cannot be auto-resolved safely by name/amount heuristics alone.",
                MissingEvidenceSummary = missingEvidence,
                AvailableManualActions = new List<HistoricalRepairAction>
                {
                    HistoricalRepairAction.RelinkSlaveToVerifiedPrimary,
                    HistoricalRepairAction.UnlinkSlaveToStandalone,
                    HistoricalRepairAction.DeleteVerifiedSlaveEntry
                },
                ProposedChanges = "Manual Review Required: inspect candidate parents and continuity before relinking, unlinking, or deleting.",
                Reason = mismatchReason
            });
        }
    }

    private static List<HistoricalCandidateParentOption> BuildCandidateParentOptions(
        DsmEntry slave,
        List<DsmEntry> shiftEntries,
        ScanContext ctx)
    {
        var slaveDsm = (slave.DsmName ?? string.Empty).Trim();
        return shiftEntries
            .Where(e => e.DsmEntryId != slave.DsmEntryId && !e.ReconciledToPumpId.HasValue && e.PumpId != slave.PumpId)
            .Select(e =>
            {
                ctx.DsmGuidByLocalId.TryGetValue(e.DsmEntryId, out var pGuid);
                bool sameDsm = string.Equals((e.DsmName ?? string.Empty).Trim(), slaveDsm, StringComparison.OrdinalIgnoreCase);
                bool connMatch = e.GetEffectiveConnectedPumpIds().Contains(slave.PumpId);
                var reasons = new List<string> { "Same shift" };
                if (sameDsm) reasons.Add("Same DSM");
                if (connMatch) reasons.Add($"Configured ConnectedPump={slave.PumpId}");
                return new HistoricalCandidateParentOption
                {
                    DsmEntryId = e.DsmEntryId,
                    RemoteGuid = pGuid,
                    ShiftId = e.ShiftId,
                    ShiftDate = e.Shift?.ShiftDate ?? e.CreatedAt.Date,
                    ShiftType = e.Shift?.ShiftType ?? string.Empty,
                    PumpId = e.PumpId,
                    ConnectedPumpId = e.ConnectedPumpId,
                    ConnectedPumpIdsJson = e.ConnectedPumpIdsJson,
                    DsmName = e.DsmName,
                    StoredGrossSales = e.GrossSales,
                    TotalCollection = e.TotalCollection,
                    SameShift = true,
                    SameDsmName = sameDsm,
                    PumpConfiguredOnPrimary = connMatch,
                    MatchReason = string.Join(", ", reasons)
                };
            })
            .OrderByDescending(c => c.SameDsmName)
            .ThenByDescending(c => c.PumpConfiguredOnPrimary)
            .ThenBy(c => c.PumpId)
            .ThenBy(c => c.DsmEntryId)
            .ToList();
    }

    private static HistoricalContinuityContext BuildContinuityContext(DsmEntry entry, ScanContext ctx)
    {
        var result = new HistoricalContinuityContext();
        if (!ctx.EntriesByPumpOrdered.TryGetValue(entry.PumpId, out var pumpList) || pumpList.Count == 0)
            return result;

        int idx = pumpList.FindIndex(e => e.DsmEntryId == entry.DsmEntryId);
        if (idx < 0)
            return result;

        var prev = idx > 0 ? pumpList[idx - 1] : null;
        var next = idx + 1 < pumpList.Count ? pumpList[idx + 1] : null;

        if (prev != null)
        {
            var pd = prev.Shift?.ShiftDate ?? prev.CreatedAt.Date;
            result.PreviousShiftSummary = $"#{prev.DsmEntryId} | {pd:dd-MMM-yyyy} ({prev.Shift?.ShiftType}) | {prev.DsmName} | Gross ₹{prev.GrossSales:N2}";
        }
        if (next != null)
        {
            var nd = next.Shift?.ShiftDate ?? next.CreatedAt.Date;
            result.NextShiftSummary = $"#{next.DsmEntryId} | {nd:dd-MMM-yyyy} ({next.Shift?.ShiftType}) | {next.DsmName} | Gross ₹{next.GrossSales:N2}";
        }

        var prevByNozzle = (prev?.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
            .GroupBy(n => n.NozzleNumber)
            .ToDictionary(g => g.Key, g => g.First());
        var nextByNozzle = (next?.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
            .GroupBy(n => n.NozzleNumber)
            .ToDictionary(g => g.Key, g => g.First());

        var entryDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
        bool hasGap = false;
        foreach (var nr in (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).OrderBy(n => n.NozzleNumber))
        {
            prevByNozzle.TryGetValue(nr.NozzleNumber, out var prevNr);
            nextByNozzle.TryGetValue(nr.NozzleNumber, out var nextNr);

            var notes = new List<string>();
            if (prevNr != null)
            {
                double diff = nr.OpeningReading - prevNr.ClosingReading;
                if (Math.Abs(diff) > 0.05)
                {
                    hasGap = true;
                    notes.Add($"PrevClose={prevNr.ClosingReading:N2} vs Open={nr.OpeningReading:N2} (Δ={diff:+0.00;-0.00})");
                }
                else
                {
                    notes.Add("Prev→Open OK");
                }
            }
            if (nextNr != null)
            {
                double diffNext = nextNr.OpeningReading - nr.ClosingReading;
                bool copiedFromNext = Math.Abs(nr.OpeningReading - nextNr.OpeningReading) <= 0.01 &&
                                      Math.Abs(nr.ClosingReading - nextNr.ClosingReading) <= 0.01;
                if (copiedFromNext)
                {
                    hasGap = true;
                    notes.Add("COPIED/IDENTICAL TO NEXT SHIFT!");
                }
                else if (Math.Abs(diffNext) > 0.05)
                {
                    hasGap = true;
                    notes.Add($"Close={nr.ClosingReading:N2} vs NextOpen={nextNr.OpeningReading:N2} (Δ={diffNext:+0.00;-0.00})");
                }
                else
                {
                    notes.Add("Close→Next OK");
                }
            }

            result.Lines.Add(new HistoricalNozzleContinuityLine
            {
                NozzleNumber = nr.NozzleNumber,
                PhysicalPumpId = ResolvePhysicalPump(nr.NozzleNumber, entryDate, ctx.DbNozzleToPump),
                FuelType = nr.FuelType,
                PreviousShiftEntryId = prev?.DsmEntryId,
                PreviousShiftLabel = prev != null ? $"{(prev.Shift?.ShiftDate ?? prev.CreatedAt):dd-MMM} {prev.Shift?.ShiftType}" : "-",
                PreviousClosingReading = prevNr?.ClosingReading,
                CurrentOpeningReading = nr.OpeningReading,
                CurrentClosingReading = nr.ClosingReading,
                CurrentRate = nr.Rate,
                CurrentAmount = nr.Amount,
                NextShiftEntryId = next?.DsmEntryId,
                NextShiftLabel = next != null ? $"{(next.Shift?.ShiftDate ?? next.CreatedAt):dd-MMM} {next.Shift?.ShiftType}" : "-",
                NextOpeningReading = nextNr?.OpeningReading,
                ContinuityNote = notes.Count > 0 ? string.Join(" | ", notes) : "No neighbor continuity"
            });
        }

        result.HasContinuityGap = hasGap;
        result.ContinuitySummary = hasGap
            ? "Continuity discrepancy detected vs adjacent same-pump entries."
            : "Continuous with adjacent same-pump entries (or no neighbor data).";
        return result;
    }

    // ─── Comprehensive Canonical State Fingerprint (Refinement 2) ─────────────────────────────────────

    private static string ComputeFindingStateFingerprint(DsmEntry entry, ScanContext ctx)
    {
        var shiftDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
        ctx.DsmGuidByLocalId.TryGetValue(entry.DsmEntryId, out var entryGuid);
        string? reconGuid = null;
        if (entry.ReconciledToPumpId.HasValue)
            ctx.DsmGuidByLocalId.TryGetValue(entry.ReconciledToPumpId.Value, out reconGuid);

        var shiftEntries = ctx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var seList)
            ? seList
            : new List<DsmEntry>();

        var relatedEntries = new List<DsmEntry>();
        if (!entry.ReconciledToPumpId.HasValue)
        {
            relatedEntries.AddRange(ResolveLinkedSlavesForPrimary(entry, shiftEntries));
        }
        else if (ctx.AllEntriesById.TryGetValue(entry.ReconciledToPumpId.Value, out var parentEntry))
        {
            relatedEntries.Add(parentEntry);
        }

        var relevantEntryIds = new HashSet<int> { entry.DsmEntryId };
        var relevantPumpIds = new HashSet<int> { entry.PumpId };
        foreach (var cp in entry.GetEffectiveConnectedPumpIds()) relevantPumpIds.Add(cp);

        var relevantNozzleNumbers = new HashSet<int>();
        var relevantNozzleIds = new HashSet<int>();
        void CollectNozzlesAndPumps(DsmEntry e)
        {
            relevantEntryIds.Add(e.DsmEntryId);
            relevantPumpIds.Add(e.PumpId);
            foreach (var nr in e.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
            {
                relevantNozzleIds.Add(nr.NozzleReadingId);
                relevantNozzleNumbers.Add(nr.NozzleNumber);
                int pp = ResolvePhysicalPump(nr.NozzleNumber, shiftDate, ctx.DbNozzleToPump);
                if (pp > 0) relevantPumpIds.Add(pp);
            }
        }

        CollectNozzlesAndPumps(entry);
        foreach (var rel in relatedEntries) CollectNozzlesAndPumps(rel);

        var relevantMappings = ctx.AllPumpMappings
            .Where(m => relevantPumpIds.Contains(m.PumpId) || relevantNozzleNumbers.Contains(m.NozzleNumber))
            .OrderBy(m => m.NozzleNumber)
            .ThenBy(m => m.PumpId)
            .ThenBy(m => m.PumpMappingId)
            .Select(m => new
            {
                m.PumpMappingId,
                m.PumpId,
                m.NozzleNumber,
                m.IsActive,
                m.FuelType
            })
            .ToList();

        var relevantAudits = relevantEntryIds
            .Select(id => ctx.AuditLookup.TryGetValue(id, out var a) ? new { EntryId = id, Audit = a } : null)
            .Where(x => x != null)
            .OrderBy(x => x!.EntryId)
            .ThenBy(x => x!.Audit.DsmApprovalAuditId)
            .Select(x => new
            {
                x!.EntryId,
                x.Audit.DsmApprovalAuditId,
                x.Audit.SubmissionId,
                x.Audit.ApprovedBy,
                ApprovedAt = x.Audit.ApprovedAt.ToString("O", CultureInfo.InvariantCulture),
                x.Audit.OriginalDataJson,
                x.Audit.ApprovedDataJson
            })
            .ToList();

        var relevantSyncMappings = ctx.AllSyncMappings
            .Where(m =>
                (m.TableName == "DsmEntries" && relevantEntryIds.Contains(m.LocalId)) ||
                (m.TableName == "NozzleReadings" && relevantNozzleIds.Contains(m.LocalId)))
            .OrderBy(m => m.TableName, StringComparer.Ordinal)
            .ThenBy(m => m.LocalId)
            .ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.TableName, m.LocalId, m.RemoteGuid, m.StationId })
            .ToList();

        var relevantGuids = relevantSyncMappings
            .Select(m => m.RemoteGuid)
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var relevantTombstones = ctx.AllTombstones
            .Where(t =>
                (string.Equals(t.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                 (relevantEntryIds.Contains(t.LocalRecordId) || relevantGuids.Contains(t.RecordGuid))) ||
                (string.Equals(t.TableName, "NozzleReadings", StringComparison.OrdinalIgnoreCase) &&
                 (relevantNozzleIds.Contains(t.LocalRecordId) || relevantGuids.Contains(t.RecordGuid))))
            .OrderBy(t => t.TableName, StringComparer.Ordinal)
            .ThenBy(t => t.RecordGuid, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.LocalRecordId)
            .Select(t => new
            {
                t.Id,
                t.StationId,
                t.TableName,
                t.RecordGuid,
                t.LocalRecordId,
                DeletedAtUtc = t.DeletedAtUtc.ToString("O", CultureInfo.InvariantCulture)
            })
            .ToList();

        var canonicalPayload = new
        {
            ctx.StationId,
            Shift = new
            {
                entry.ShiftId,
                ShiftDate = shiftDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ShiftType = entry.Shift?.ShiftType ?? string.Empty
            },
            Entry = new
            {
                entry.DsmEntryId,
                RemoteGuid = entryGuid,
                entry.ShiftId,
                entry.DsmName,
                entry.PumpId,
                entry.ConnectedPumpId,
                entry.ConnectedPumpIdsJson,
                entry.ReconciledToPumpId,
                ReconciledToPumpGuid = reconGuid,
                entry.GrossSales,
                entry.TotalCollection,
                entry.TotalCreditors,
                entry.TotalInDirect,
                entry.Mismatch,
                entry.IsReconciled,
                UpdatedAt = entry.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                NozzleReadings = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                    .OrderBy(n => n.NozzleReadingId)
                    .ThenBy(n => n.NozzleNumber)
                    .Select(nr => new
                    {
                        nr.NozzleReadingId,
                        RemoteGuid = ctx.NrGuidByLocalId.TryGetValue(nr.NozzleReadingId, out var ng) ? ng : null,
                        nr.NozzleNumber,
                        PhysicalPumpId = ResolvePhysicalPump(nr.NozzleNumber, shiftDate, ctx.DbNozzleToPump),
                        nr.FuelType,
                        nr.OpeningReading,
                        nr.ClosingReading,
                        nr.SaleLitres,
                        nr.Rate,
                        nr.Amount
                    })
                    .ToList()
            },
            LinkedEntries = relatedEntries
                .OrderBy(r => r.DsmEntryId)
                .Select(r => new
                {
                    r.DsmEntryId,
                    RemoteGuid = ctx.DsmGuidByLocalId.TryGetValue(r.DsmEntryId, out var rg) ? rg : null,
                    r.ShiftId,
                    r.PumpId,
                    r.ConnectedPumpId,
                    r.ConnectedPumpIdsJson,
                    r.ReconciledToPumpId,
                    r.DsmName,
                    r.GrossSales,
                    r.TotalCollection,
                    UpdatedAt = r.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    NozzleReadings = (r.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                        .OrderBy(n => n.NozzleReadingId)
                        .ThenBy(n => n.NozzleNumber)
                        .Select(nr => new
                        {
                            nr.NozzleReadingId,
                            RemoteGuid = ctx.NrGuidByLocalId.TryGetValue(nr.NozzleReadingId, out var ng) ? ng : null,
                            nr.NozzleNumber,
                            PhysicalPumpId = ResolvePhysicalPump(nr.NozzleNumber, shiftDate, ctx.DbNozzleToPump),
                            nr.FuelType,
                            nr.OpeningReading,
                            nr.ClosingReading,
                            nr.SaleLitres,
                            nr.Rate,
                            nr.Amount
                        })
                        .ToList()
                })
                .ToList(),
            PumpMappings = relevantMappings,
            ApprovalAudits = relevantAudits,
            SyncIdMappings = relevantSyncMappings,
            SyncTombstones = relevantTombstones
        };

        var json = JsonSerializer.Serialize(canonicalPayload, JsonCompactOptions);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ApplyPersistedReviewAndCompletedState(HistoricalIntegrityFinding f, ScanContext ctx)
    {
        bool completed = ctx.CompletedKeys.Contains($"{RepairCompletedMetaPrefix}{f.FindingId}");
        if (ctx.PersistedReviewsByFindingId.TryGetValue(f.FindingId, out var rec))
        {
            if (completed)
            {
                rec.ReviewStatus = ManualReviewStatus.RepairApplied;
                ApplyReviewRecordToFinding(f, rec);
                return;
            }

            if (rec.ReviewStatus == ManualReviewStatus.ReviewedRepairApproved &&
                !string.Equals(rec.StateFingerprintAtReview, f.StateFingerprint, StringComparison.Ordinal))
            {
                var downgraded = new ManualReviewRecord
                {
                    FindingId = rec.FindingId,
                    DsmEntryId = rec.DsmEntryId,
                    RemoteGuid = rec.RemoteGuid,
                    ReviewStatus = ManualReviewStatus.PendingReview,
                    IsMarkedReviewed = rec.IsMarkedReviewed,
                    ApprovedAction = null,
                    OverrideSpec = null,
                    ReviewedBy = rec.ReviewedBy,
                    ReviewedAtUtc = rec.ReviewedAtUtc,
                    ReviewReason = rec.ReviewReason,
                    EvidenceReference = rec.EvidenceReference,
                    StateFingerprintAtReview = string.Empty,
                    StaleInvalidationNote = "Previous manual approval invalidated because database state changed since review."
                };
                ApplyReviewRecordToFinding(f, downgraded);
                return;
            }

            ApplyReviewRecordToFinding(f, rec);
            return;
        }

        if (completed)
        {
            f.ReviewStatus = ManualReviewStatus.RepairApplied;
        }
    }

    private static void ApplyReviewRecordToFinding(HistoricalIntegrityFinding finding, ManualReviewRecord rec)
    {
        finding.ReviewStatus = rec.ReviewStatus;
        finding.IsMarkedReviewed = rec.IsMarkedReviewed;
        finding.ManualApproval = rec;
    }

    private static async Task PersistManualReviewRecordAsync(DbContext db, ManualReviewRecord record, CancellationToken ct)
    {
        var key = $"{ReviewMetaKeyPrefix}{record.FindingId}";
        var json = JsonSerializer.Serialize(record, JsonCompactOptions);
        await UpsertAppMetaAsync(db, key, json, ct);

        bool prevBypass = FuelProDbContext.BypassTracking;
        FuelProDbContext.BypassTracking = true;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            FuelProDbContext.BypassTracking = prevBypass;
        }
    }

    // ─── Validation of Manual Override Specs Against Live DB State ───────────────────────────────────

    private Result ValidateManualOverrideAgainstLiveState(
        DsmEntry entry,
        ManualRepairOverrideSpec spec,
        ScanContext ctx)
    {
        switch (spec.ApprovedAction)
        {
            case HistoricalRepairAction.RelinkSlaveToVerifiedPrimary:
            case HistoricalRepairAction.RelinkSelfReferencingSlave:
            {
                if (!entry.ReconciledToPumpId.HasValue)
                    return Result.Fail($"Entry #{entry.DsmEntryId} is not a slave entry.");
                if (!spec.VerifiedParentEntryId.HasValue || spec.VerifiedParentEntryId.Value <= 0)
                    return Result.Fail("Verified parent DsmEntryId must be selected for relinking.");
                int parentId = spec.VerifiedParentEntryId.Value;
                if (parentId == entry.DsmEntryId)
                    return Result.Fail("Self-reference rejected: parent DsmEntryId cannot equal the slave entry ID.");
                if (!ctx.AllEntriesById.TryGetValue(parentId, out var targetPrimary))
                    return Result.Fail($"Target parent DsmEntry #{parentId} not found in local database.");
                if (targetPrimary.ReconciledToPumpId.HasValue)
                    return Result.Fail($"Cycle/slave-to-slave rejected: target #{parentId} is itself a slave linked to #{targetPrimary.ReconciledToPumpId}.");

                // Cycle check: no entry may point to this slave
                if (ctx.AllEntries.Any(o => o.ReconciledToPumpId == entry.DsmEntryId))
                    return Result.Fail($"Cycle rejected: other entry(ies) currently point to slave #{entry.DsmEntryId}.");

                if (targetPrimary.ShiftId != entry.ShiftId)
                    return Result.Fail($"Cross-shift relink rejected: slave is in ShiftId={entry.ShiftId} while target #{parentId} is in ShiftId={targetPrimary.ShiftId}.");

                if (!string.Equals((targetPrimary.DsmName ?? string.Empty).Trim(), (entry.DsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                    return Result.Fail($"Cross-DSM relink rejected: slave DSM '{entry.DsmName}' != target primary DSM '{targetPrimary.DsmName}'.");

                if (!AreSameStationInMappings(entry.DsmEntryId, parentId, ctx))
                    return Result.Fail($"Cross-station relink rejected: target #{parentId} does not match active station '{ctx.StationId}'.");

                if (targetPrimary.PumpId == entry.PumpId)
                    return Result.Fail($"Physical pump conflict: target primary #{parentId} has the same PumpId={entry.PumpId}.");

                // Validate slave nozzles physically belong to slave.PumpId (when mappings exist)
                var shiftDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
                foreach (var nr in entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                {
                    int physPump = ResolvePhysicalPump(nr.NozzleNumber, shiftDate, ctx.DbNozzleToPump);
                    if (physPump > 0 && physPump != entry.PumpId)
                        return Result.Fail($"Physical pump ownership conflict: NozzleReading #{nr.NozzleReadingId} (N{nr.NozzleNumber}) belongs to Pump {physPump}, not slave Pump {entry.PumpId}.");
                }

                // Conflicting connected-pump relationship checks
                var targetConn = targetPrimary.GetEffectiveConnectedPumpIds();
                if (targetConn.Count > 0 && !targetConn.Contains(entry.PumpId))
                    return Result.Fail($"Target primary #{parentId} has conflicting connected pump config [{string.Join(",", targetConn)}] which excludes Pump {entry.PumpId}.");

                var conflictingSlave = ctx.AllEntries.FirstOrDefault(o =>
                    o.DsmEntryId != entry.DsmEntryId &&
                    o.ShiftId == targetPrimary.ShiftId &&
                    o.ReconciledToPumpId == parentId &&
                    o.PumpId == entry.PumpId);
                if (conflictingSlave != null)
                    return Result.Fail($"Conflicting existing slave relationship: primary #{parentId} already has slave #{conflictingSlave.DsmEntryId} on Pump {entry.PumpId}.");

                return Result.Ok();
            }

            case HistoricalRepairAction.UnlinkSlaveToStandalone:
            {
                if (!entry.ReconciledToPumpId.HasValue)
                    return Result.Fail($"Entry #{entry.DsmEntryId} is not linked to any parent.");
                return Result.Ok();
            }

            case HistoricalRepairAction.DeleteVerifiedSlaveEntry:
            {
                if (!entry.ReconciledToPumpId.HasValue)
                    return Result.Fail($"Refused deleting DsmEntry #{entry.DsmEntryId}: only verified slave entries can be deleted through this action.");
                if (ctx.AllEntries.Any(o => o.ReconciledToPumpId == entry.DsmEntryId))
                    return Result.Fail($"Cannot delete #{entry.DsmEntryId}: other entry(ies) currently link to it.");
                if (HasFinancialDependentRecords(entry))
                    return Result.Fail($"Cannot delete slave #{entry.DsmEntryId}: entry contains non-empty financial/collection dependent records that would be affected.");
                return Result.Ok();
            }

            case HistoricalRepairAction.DeleteForeignNozzleReadings:
            case HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump:
            {
                if (spec.VerifiedNozzleReadingIdsToDelete.Count == 0)
                    return Result.Fail("At least one foreign NozzleReading ID must be selected for removal.");
                var entryNrIds = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Select(n => n.NozzleReadingId).ToHashSet();
                if (spec.VerifiedNozzleReadingIdsToDelete.Any(id => !entryNrIds.Contains(id)))
                    return Result.Fail("One or more specified NozzleReading IDs do not belong to the target DsmEntry.");
                return Result.Ok();
            }

            case HistoricalRepairAction.DeduplicateIdenticalNozzleRows:
            {
                if (spec.VerifiedNozzleReadingIdsToDelete.Count == 0)
                    return Result.Fail("Select the duplicate NozzleReading row ID(s) to remove while preserving one surviving row per NozzleNumber.");
                var entryNrs = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
                var entryNrIds = entryNrs.Select(n => n.NozzleReadingId).ToHashSet();
                if (spec.VerifiedNozzleReadingIdsToDelete.Any(id => !entryNrIds.Contains(id)))
                    return Result.Fail("One or more specified NozzleReading IDs do not belong to this entry.");

                var delSet = spec.VerifiedNozzleReadingIdsToDelete.ToHashSet();
                foreach (var grp in entryNrs.Where(n => delSet.Contains(n.NozzleReadingId)).GroupBy(n => n.NozzleNumber))
                {
                    int totalForNozzle = entryNrs.Count(n => n.NozzleNumber == grp.Key);
                    if (totalForNozzle - grp.Count() < 1)
                        return Result.Fail($"Cannot delete all rows for Nozzle {grp.Key}; at least one surviving row must be retained.");
                }
                return Result.Ok();
            }

            case HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings:
            {
                if (spec.VerifiedNozzleReplacements.Count == 0 && spec.VerifiedNozzleReadingIdsToDelete.Count == 0)
                    return Result.Fail("Provide verified nozzle reading replacement values or explicit nozzle deletions.");
                var entryNrs = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToDictionary(n => n.NozzleReadingId);
                foreach (var delId in spec.VerifiedNozzleReadingIdsToDelete)
                {
                    if (!entryNrs.ContainsKey(delId))
                        return Result.Fail($"NozzleReading #{delId} does not belong to DsmEntry #{entry.DsmEntryId}.");
                }
                foreach (var rep in spec.VerifiedNozzleReplacements)
                {
                    if (!entryNrs.TryGetValue(rep.NozzleReadingId, out var existingNr))
                        return Result.Fail($"Replacement NozzleReading #{rep.NozzleReadingId} does not belong to DsmEntry #{entry.DsmEntryId}.");
                    if (double.IsNaN(rep.OpeningReading) || double.IsInfinity(rep.OpeningReading) || rep.OpeningReading < 0 ||
                        double.IsNaN(rep.ClosingReading) || double.IsInfinity(rep.ClosingReading) || rep.ClosingReading < rep.OpeningReading ||
                        double.IsNaN(rep.Rate) || double.IsInfinity(rep.Rate) || rep.Rate <= 0)
                    {
                        return Result.Fail($"Invalid meter values for Nozzle {existingNr.NozzleNumber}: require finite Opening >= 0, Closing >= Opening, and Rate > 0.");
                    }
                }
                return Result.Ok();
            }

            case HistoricalRepairAction.ClearStaleConnectedPumpMetadata:
            {
                if (!entry.ConnectedPumpId.HasValue && string.IsNullOrWhiteSpace(entry.ConnectedPumpIdsJson))
                    return Result.Fail($"Entry #{entry.DsmEntryId} has no ConnectedPump metadata to clear.");
                return Result.Ok();
            }

            case HistoricalRepairAction.RecalculateStoredFinancialHeader:
            {
                if (!spec.SecondaryFinancialConfirmation)
                    return Result.Fail("Secondary financial confirmation is required before modifying stored GrossSales and Mismatch.");
                var shiftEntries = ctx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var se) ? se : new List<DsmEntry> { entry };
                var slaves = ResolveLinkedSlavesForPrimary(entry, shiftEntries);
                var group = new List<DsmEntry> { entry };
                group.AddRange(slaves);
                var splitSettings = ResolveSplitSettings(entry.Shift?.ShiftType ?? string.Empty, ctx.CollectionTypes);
                var dto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: ctx.DbNozzleToPump);
                var calc = _dsmCalculationService.Calculate(dto);
                if (calc.GrossSales <= 0m)
                    return Result.Fail("Canonical GrossSales computed from verified child readings is <= ₹0.00; cannot recalculate header.");
                return Result.Ok();
            }

            case HistoricalRepairAction.DetachConnectedPumpAndRecalculate:
            {
                var conn = entry.GetEffectiveConnectedPumpIds();
                var shiftEntries = ctx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var se) ? se : new List<DsmEntry> { entry };
                var slaves = ResolveLinkedSlavesForPrimary(entry, shiftEntries);
                bool hasPump2 = conn.Contains(2) || slaves.Any(s => s.PumpId == 2) ||
                    (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Any(n =>
                        ResolvePhysicalPump(n.NozzleNumber, entry.Shift?.ShiftDate ?? entry.CreatedAt.Date, ctx.DbNozzleToPump) == 2);
                if (!hasPump2)
                    return Result.Fail($"Entry #{entry.DsmEntryId} has no Pump 2 connection, slave, or Pump 2 nozzle to detach.");
                return Result.Ok();
            }

            default:
                return Result.Fail($"Unsupported repair action '{spec.ApprovedAction}'.");
        }
    }

    private ManualRepairOverrideSpec CloneAndNormalizeOverrideSpec(DsmEntry entry, ManualRepairOverrideSpec src, ScanContext ctx)
    {
        var spec = new ManualRepairOverrideSpec
        {
            ApprovedAction = src.ApprovedAction,
            VerifiedParentEntryId = src.VerifiedParentEntryId,
            VerifiedNozzleReadingIdsToDelete = src.VerifiedNozzleReadingIdsToDelete.Distinct().ToList(),
            VerifiedNozzleReplacements = src.VerifiedNozzleReplacements
                .Select(r => new VerifiedNozzleReplacementSpec
                {
                    NozzleReadingId = r.NozzleReadingId,
                    NozzleNumber = r.NozzleNumber,
                    OpeningReading = r.OpeningReading,
                    ClosingReading = r.ClosingReading,
                    Rate = r.Rate
                })
                .ToList(),
            UpdateConnectedPumpMetadata = src.UpdateConnectedPumpMetadata,
            VerifiedConnectedPumpId = src.VerifiedConnectedPumpId,
            VerifiedConnectedPumpIdsJson = src.VerifiedConnectedPumpIdsJson,
            SecondaryFinancialConfirmation = src.SecondaryFinancialConfirmation,
            ProposedSummary = src.ProposedSummary
        };

        if (spec.VerifiedParentEntryId.HasValue && ctx.DsmGuidByLocalId.TryGetValue(spec.VerifiedParentEntryId.Value, out var pGuid))
            spec.VerifiedParentRemoteGuid = pGuid;

        if (spec.ApprovedAction == HistoricalRepairAction.RecalculateStoredFinancialHeader)
        {
            var shiftEntries = ctx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var se) ? se : new List<DsmEntry> { entry };
            var slaves = ResolveLinkedSlavesForPrimary(entry, shiftEntries);
            var group = new List<DsmEntry> { entry };
            group.AddRange(slaves);
            var splitSettings = ResolveSplitSettings(entry.Shift?.ShiftType ?? string.Empty, ctx.CollectionTypes);
            var dto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: ctx.DbNozzleToPump);
            var calc = _dsmCalculationService.Calculate(dto);
            spec.VerifiedHeaderGrossSales = calc.GrossSales;
            spec.VerifiedHeaderMismatch = entry.TotalCollection - calc.NetGrossSales; // Canonical GrossSales change preserving exact existing TotalCollection & Testing
        }

        if (string.IsNullOrWhiteSpace(spec.ProposedSummary))
        {
            spec.ProposedSummary = $"[MANUAL VERIFIED] {spec.ApprovedAction}" +
                (spec.VerifiedParentEntryId.HasValue ? $" Parent=#{spec.VerifiedParentEntryId}" : "") +
                (spec.VerifiedNozzleReadingIdsToDelete.Count > 0 ? $" DeleteNRs=[{string.Join(",", spec.VerifiedNozzleReadingIdsToDelete)}]" : "") +
                (spec.VerifiedNozzleReplacements.Count > 0 ? $" ReplaceNRs=[{string.Join(",", spec.VerifiedNozzleReplacements.Select(r => r.NozzleReadingId))}]" : "") +
                (spec.VerifiedHeaderGrossSales.HasValue ? $" Gross=₹{spec.VerifiedHeaderGrossSales:N2} (TotalCollection ₹{entry.TotalCollection:N2} preserved)" : "");
        }

        return spec;
    }

    private static bool AreSameStationInMappings(int entryIdA, int entryIdB, ScanContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.StationId))
            return true;

        var mapA = ctx.AllSyncMappings.Where(m => m.TableName == "DsmEntries" && m.LocalId == entryIdA).ToList();
        var mapB = ctx.AllSyncMappings.Where(m => m.TableName == "DsmEntries" && m.LocalId == entryIdB).ToList();

        bool aMismatch = mapA.Any(m => !string.IsNullOrWhiteSpace(m.StationId) && !string.Equals(m.StationId, ctx.StationId, StringComparison.OrdinalIgnoreCase))
            && !mapA.Any(m => string.Equals(m.StationId, ctx.StationId, StringComparison.OrdinalIgnoreCase));
        bool bMismatch = mapB.Any(m => !string.IsNullOrWhiteSpace(m.StationId) && !string.Equals(m.StationId, ctx.StationId, StringComparison.OrdinalIgnoreCase))
            && !mapB.Any(m => string.Equals(m.StationId, ctx.StationId, StringComparison.OrdinalIgnoreCase));

        return !aMismatch && !bMismatch;
    }

    private static bool HasFinancialDependentRecords(DsmEntry entry)
    {
        if ((entry.DebitEntries?.Count ?? 0) > 0 ||
            (entry.Expenses?.Count ?? 0) > 0 ||
            (entry.TestingEntries?.Count ?? 0) > 0 ||
            (entry.CashDenominations?.Count ?? 0) > 0 ||
            (entry.PersonalDebtors?.Count ?? 0) > 0 ||
            (entry.KhandharePetroleumEntries?.Count ?? 0) > 0 ||
            (entry.QrPayments?.Count ?? 0) > 0)
        {
            return true;
        }

        var pc = entry.PaymentCollection;
        if (pc != null)
        {
            if ((pc.Items?.Count ?? 0) > 0) return true;
            if (Math.Abs(pc.CashDeposit) > 0.001 ||
                Math.Abs(pc.PhonePe) > 0.001 ||
                Math.Abs(pc.PhonePeCard) > 0.001 ||
                Math.Abs(pc.PhonePeMorning) > 0.001 ||
                Math.Abs(pc.PhonePeDay) > 0.001 ||
                Math.Abs(pc.PhonePeNight) > 0.001 ||
                Math.Abs(pc.PhonePeCardMorning) > 0.001 ||
                Math.Abs(pc.PhonePeCardDay) > 0.001 ||
                Math.Abs(pc.PhonePeCardNight) > 0.001 ||
                Math.Abs(pc.CreditCard) > 0.001 ||
                Math.Abs(pc.CreditCardMorning) > 0.001 ||
                Math.Abs(pc.CreditCardDay) > 0.001 ||
                Math.Abs(pc.CreditCardNight) > 0.001 ||
                Math.Abs(pc.PetroCard) > 0.001 ||
                Math.Abs(pc.PetroCardMorning) > 0.001 ||
                Math.Abs(pc.PetroCardDay) > 0.001 ||
                Math.Abs(pc.PetroCardNight) > 0.001 ||
                Math.Abs(pc.Others) > 0.001 ||
                Math.Abs(pc.CollectionReduction) > 0.001)
            {
                return true;
            }
        }

        return false;
    }

    // ─── Dry-Run Preview & Execution Plan Validation ──────────────────────────────────────────────────

    private sealed class ValidatedPlanItem
    {
        public HistoricalIntegrityFinding Finding { get; init; } = null!;
        public bool IsManual { get; init; }
        public ManualReviewRecord? ManualRecord { get; init; }
        public HistoricalRepairAction EffectiveAction { get; init; }
    }

    private sealed class ValidatedExecutionPlan
    {
        public List<ValidatedPlanItem> ExecutableItems { get; } = new();
        public List<string> SkippedReasons { get; } = new();
        public List<string> StaleFindingIdsToReset { get; } = new();
        public int BlockedAmbiguousCount { get; set; }
        public int RejectedStaleApprovalCount { get; set; }
        public int AlreadyCompletedCount { get; set; }
    }

    private async Task<Result<HistoricalIntegrityRepairResult>> BuildDryRunPreviewAsync(
        List<HistoricalIntegrityFinding> list,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DbContext>();
            var ctx = await LoadScanContextAsync(db, cancellationToken);
            var plan = await ValidateExecutionPlanAsync(db, list, ctx, cancellationToken);

            var previewItems = plan.ExecutableItems.Select(p =>
            {
                var f = p.Finding;
                var ov = p.ManualRecord?.OverrideSpec;
                return new HistoricalRepairExecutionItem
                {
                    FindingId = f.FindingId,
                    DsmEntryId = f.DsmEntryId,
                    RemoteGuid = f.RemoteGuid,
                    Category = f.Category,
                    Action = p.EffectiveAction,
                    WasManuallyVerified = p.IsManual,
                    ReviewedBy = p.ManualRecord?.ReviewedBy,
                    ReviewedAtUtc = p.ManualRecord?.ReviewedAtUtc,
                    ReviewReason = p.ManualRecord?.ReviewReason,
                    EvidenceReference = p.ManualRecord?.EvidenceReference,
                    Summary = p.IsManual
                        ? $"[DRY-RUN PREVIEW MANUAL] {ov?.ProposedSummary ?? p.EffectiveAction.ToString()}"
                        : $"[DRY-RUN PREVIEW] {f.ProposedChanges}",
                    DeletedNozzleReadingIds = p.IsManual
                        ? (ov?.VerifiedNozzleReadingIdsToDelete.ToList() ?? new List<int>())
                        : f.TargetNozzleReadingIdsToDelete.ToList(),
                    BeforeGrossSales = f.StoredHeaderGrossSales,
                    AfterGrossSales = p.IsManual
                        ? (ov?.VerifiedHeaderGrossSales ?? f.StoredHeaderGrossSales)
                        : (f.ProposedHeaderGrossSales ?? f.StoredHeaderGrossSales),
                    BeforeTotalCollection = f.StoredHeaderTotalCollection,
                    AfterTotalCollection = f.StoredHeaderTotalCollection, // Always preserved (Refinement 1)
                    BeforeMismatch = f.StoredHeaderMismatch,
                    AfterMismatch = p.IsManual
                        ? (ov?.VerifiedHeaderMismatch ?? f.StoredHeaderMismatch)
                        : (f.ProposedHeaderMismatch ?? f.StoredHeaderMismatch),
                    BeforeConnectedPumpId = f.StoredConnectedPumpId,
                    AfterConnectedPumpId = p.IsManual
                        ? (ov?.UpdateConnectedPumpMetadata == true ? ov.VerifiedConnectedPumpId : f.StoredConnectedPumpId)
                        : (f.ShouldUpdateConnectedPumpMetadata ? f.ProposedConnectedPumpId : f.StoredConnectedPumpId),
                    BeforeReconciledToPumpId = f.ReconciledToPumpId,
                    AfterReconciledToPumpId = p.IsManual
                        ? (p.EffectiveAction == HistoricalRepairAction.UnlinkSlaveToStandalone ? null : ov?.VerifiedParentEntryId ?? f.ReconciledToPumpId)
                        : (f.ProposedReconciledToPumpId ?? f.ReconciledToPumpId)
                };
            }).ToList();

            return Result<HistoricalIntegrityRepairResult>.Ok(new HistoricalIntegrityRepairResult
            {
                IsDryRun = true,
                ExecutedAtUtc = DateTime.UtcNow,
                StationId = ctx.StationId,
                MachineId = ctx.MachineId,
                AppliedCount = 0,
                BlockedAmbiguousCount = plan.BlockedAmbiguousCount,
                RejectedStaleApprovalCount = plan.RejectedStaleApprovalCount,
                SkippedOrAlreadyRepairedCount = plan.AlreadyCompletedCount,
                SkippedReasons = plan.SkippedReasons,
                AppliedItems = previewItems
            });
        }
        catch (Exception ex)
        {
            return Result<HistoricalIntegrityRepairResult>.Fail($"Dry-run preview failed: {ex.Message}");
        }
    }

    private async Task<ValidatedExecutionPlan> ValidateExecutionPlanAsync(
        DbContext db,
        List<HistoricalIntegrityFinding> list,
        ScanContext ctx,
        CancellationToken cancellationToken)
    {
        var plan = new ValidatedExecutionPlan();
        foreach (var f in list)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ctx.CompletedKeys.Contains($"{RepairCompletedMetaPrefix}{f.FindingId}"))
            {
                plan.AlreadyCompletedCount++;
                plan.SkippedReasons.Add($"Finding '{f.FindingId}' was already repaired previously.");
                continue;
            }

            if (f.IsAutoRepairEligible && f.ProposedAction != HistoricalRepairAction.NoneManualReview)
            {
                plan.ExecutableItems.Add(new ValidatedPlanItem
                {
                    Finding = f,
                    IsManual = false,
                    ManualRecord = null,
                    EffectiveAction = f.ProposedAction
                });
                continue;
            }

            if (f.DirectUserOverride != null && f.DirectUserOverride.ApprovedAction != HistoricalRepairAction.NoneManualReview)
            {
                if (!ctx.AllEntriesById.TryGetValue(f.DsmEntryId, out var directLiveEntry))
                {
                    plan.AlreadyCompletedCount++;
                    plan.SkippedReasons.Add($"Entry #{f.DsmEntryId} not found locally (already deleted or missing).");
                    continue;
                }

                var directLiveFingerprint = ComputeFindingStateFingerprint(directLiveEntry, ctx);
                if (!string.IsNullOrWhiteSpace(f.StateFingerprint) &&
                    !string.Equals(directLiveFingerprint, f.StateFingerprint, StringComparison.Ordinal))
                {
                    plan.RejectedStaleApprovalCount++;
                    plan.SkippedReasons.Add($"Rejected stale selection for '{f.FindingId}' (Entry #{f.DsmEntryId}): database state changed since scan. Re-scan and try again.");
                    continue;
                }

                var directValidation = ValidateManualOverrideAgainstLiveState(directLiveEntry, f.DirectUserOverride, ctx);
                if (!directValidation.Success)
                {
                    plan.BlockedAmbiguousCount++;
                    plan.SkippedReasons.Add($"Blocked direct repair for '{f.FindingId}': {directValidation.Error}");
                    continue;
                }

                var normalizedDirectSpec = CloneAndNormalizeOverrideSpec(directLiveEntry, f.DirectUserOverride, ctx);
                var directRecord = new ManualReviewRecord
                {
                    FindingId = f.FindingId,
                    DsmEntryId = f.DsmEntryId,
                    RemoteGuid = f.RemoteGuid,
                    ReviewStatus = ManualReviewStatus.ReviewedRepairApproved,
                    IsMarkedReviewed = true,
                    ApprovedAction = normalizedDirectSpec.ApprovedAction,
                    OverrideSpec = normalizedDirectSpec,
                    ReviewedBy = string.IsNullOrWhiteSpace(f.ManualApproval?.ReviewedBy) ? Environment.UserName : f.ManualApproval.ReviewedBy,
                    ReviewedAtUtc = DateTime.UtcNow,
                    ReviewReason = "Direct selection in Developer Integrity grid",
                    EvidenceReference = "Admin direct selection",
                    StateFingerprintAtReview = directLiveFingerprint
                };

                plan.ExecutableItems.Add(new ValidatedPlanItem
                {
                    Finding = f,
                    IsManual = true,
                    ManualRecord = directRecord,
                    EffectiveAction = normalizedDirectSpec.ApprovedAction
                });
                continue;
            }

            // Fall back to persisted AppMeta review approval validation when no direct user override was provided
            if (!ctx.PersistedReviewsByFindingId.TryGetValue(f.FindingId, out var persistedRec) ||
                persistedRec.ReviewStatus != ManualReviewStatus.ReviewedRepairApproved ||
                !persistedRec.ApprovedAction.HasValue ||
                persistedRec.ApprovedAction.Value == HistoricalRepairAction.NoneManualReview ||
                persistedRec.OverrideSpec == null)
            {
                plan.BlockedAmbiguousCount++;
                plan.SkippedReasons.Add(
                    $"Blocked unapproved manual-review finding '{f.FindingId}' (Entry #{f.DsmEntryId}, {f.Category}). Persisted admin review and verified repair approval required.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(persistedRec.ReviewedBy) ||
                string.IsNullOrWhiteSpace(persistedRec.ReviewReason) ||
                string.IsNullOrWhiteSpace(persistedRec.EvidenceReference))
            {
                plan.BlockedAmbiguousCount++;
                plan.SkippedReasons.Add($"Blocked manual approval for '{f.FindingId}': missing reviewer, reason, or evidence reference.");
                continue;
            }

            if (!ctx.AllEntriesById.TryGetValue(f.DsmEntryId, out var liveEntry))
            {
                plan.AlreadyCompletedCount++;
                plan.SkippedReasons.Add($"Entry #{f.DsmEntryId} not found locally (already deleted or missing).");
                continue;
            }

            // Check live state fingerprint against review fingerprint (Refinement 2)
            var liveFingerprint = ComputeFindingStateFingerprint(liveEntry, ctx);
            if (!string.Equals(liveFingerprint, persistedRec.StateFingerprintAtReview, StringComparison.Ordinal))
            {
                plan.RejectedStaleApprovalCount++;
                plan.StaleFindingIdsToReset.Add(f.FindingId);
                plan.SkippedReasons.Add(
                    $"Rejected stale manual approval for '{f.FindingId}' (Entry #{f.DsmEntryId}): database state changed since review at {persistedRec.ReviewedAtUtc:yyyy-MM-dd HH:mm} UTC.");
                continue;
            }

            // Validate action consistency with in-memory finding if caller passed an altered action
            if (f.ManualApproval?.ApprovedAction is HistoricalRepairAction memAction &&
                memAction != HistoricalRepairAction.NoneManualReview &&
                memAction != persistedRec.ApprovedAction.Value)
            {
                plan.BlockedAmbiguousCount++;
                plan.SkippedReasons.Add($"Blocked finding '{f.FindingId}': requested action differs from persisted approved action.");
                continue;
            }

            var liveValidation = ValidateManualOverrideAgainstLiveState(liveEntry, persistedRec.OverrideSpec, ctx);
            if (!liveValidation.Success)
            {
                plan.BlockedAmbiguousCount++;
                plan.SkippedReasons.Add($"Blocked finding '{f.FindingId}': {liveValidation.Error}");
                continue;
            }

            plan.ExecutableItems.Add(new ValidatedPlanItem
            {
                Finding = f,
                IsManual = true,
                ManualRecord = persistedRec,
                EffectiveAction = persistedRec.ApprovedAction.Value
            });
        }

        await Task.CompletedTask;
        return plan;
    }

    private async Task ResetStaleApprovalsInDbAsync(DbContext db, List<string> staleFindingIds, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        bool prevBypass = FuelProDbContext.BypassTracking;
        FuelProDbContext.BypassTracking = true;
        try
        {
            await MarkStaleApprovalsResetWithinTxAsync(db, staleFindingIds, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            FuelProDbContext.BypassTracking = prevBypass;
        }
    }

    private static async Task MarkStaleApprovalsResetWithinTxAsync(DbContext db, List<string> staleFindingIds, CancellationToken ct)
    {
        foreach (var fid in staleFindingIds.Distinct())
        {
            var key = $"{ReviewMetaKeyPrefix}{fid}";
            var existing = await db.Set<AppMeta>().FirstOrDefaultAsync(m => m.Key == key, ct);
            if (existing == null || string.IsNullOrWhiteSpace(existing.Value)) continue;
            try
            {
                var rec = JsonSerializer.Deserialize<ManualReviewRecord>(existing.Value);
                if (rec == null) continue;
                rec.ReviewStatus = ManualReviewStatus.PendingReview;
                rec.ApprovedAction = null;
                rec.OverrideSpec = null;
                rec.StateFingerprintAtReview = string.Empty;
                rec.StaleInvalidationNote = $"Approval automatically invalidated on {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC because DB state changed.";
                existing.Value = JsonSerializer.Serialize(rec, JsonCompactOptions);
            }
            catch
            {
                // Ignore malformed review JSON
            }
        }
    }

    // ─── Transactional Execution of Each Repair Item ──────────────────────────────────────────────────

    private async Task<(bool Mutated, HistoricalRepairExecutionItem Item, string? SkipReason)> ExecuteValidatedRepairItemAsync(
        DbContext db,
        DsmEntry entry,
        HistoricalIntegrityFinding finding,
        ValidatedPlanItem planItem,
        Dictionary<int, DsmEntry> entriesById,
        List<SyncIdMapping> syncMappings,
        ScanContext liveCtx,
        DateTime utcNow,
        CancellationToken ct)
    {
        var stationId = liveCtx.StationId;
        var machineId = liveCtx.MachineId;
        var dsmMap = SelectBestMappingObject(syncMappings, "DsmEntries", entry.DsmEntryId, stationId);
        var dsmGuid = dsmMap?.RemoteGuid ?? finding.RemoteGuid;

        string? beforeReconGuid = null;
        if (entry.ReconciledToPumpId.HasValue)
        {
            beforeReconGuid = SelectBestMappingObject(syncMappings, "DsmEntries", entry.ReconciledToPumpId.Value, stationId)?.RemoteGuid;
        }

        var execItem = new HistoricalRepairExecutionItem
        {
            FindingId = finding.FindingId,
            DsmEntryId = entry.DsmEntryId,
            RemoteGuid = dsmGuid,
            Category = finding.Category,
            Action = planItem.EffectiveAction,
            WasManuallyVerified = planItem.IsManual,
            ReviewedBy = planItem.ManualRecord?.ReviewedBy,
            ReviewedAtUtc = planItem.ManualRecord?.ReviewedAtUtc,
            ReviewReason = planItem.ManualRecord?.ReviewReason,
            EvidenceReference = planItem.ManualRecord?.EvidenceReference,
            BeforeGrossSales = entry.GrossSales,
            AfterGrossSales = entry.GrossSales,
            BeforeTotalCollection = entry.TotalCollection,
            AfterTotalCollection = entry.TotalCollection,
            BeforeMismatch = entry.Mismatch,
            AfterMismatch = entry.Mismatch,
            BeforeConnectedPumpId = entry.ConnectedPumpId,
            AfterConnectedPumpId = entry.ConnectedPumpId,
            BeforeReconciledToPumpId = entry.ReconciledToPumpId,
            AfterReconciledToPumpId = entry.ReconciledToPumpId,
            BeforeReconciledToPumpGuid = beforeReconGuid,
            AfterReconciledToPumpGuid = beforeReconGuid
        };

        bool mutated = false;
        bool queueDsmUpdate = false;
        var ov = planItem.ManualRecord?.OverrideSpec;

        if (!planItem.IsManual)
        {
            if (finding.ProposedAction == HistoricalRepairAction.DetachConnectedPumpAndRecalculate)
            {
                var (detMut, detUpdate) = await ExecuteDetachPump2Async(
                    db, entry, syncMappings, liveCtx, utcNow, execItem, ct);
                mutated |= detMut;
                queueDsmUpdate |= detUpdate || detMut;
                execItem.Summary = finding.ProposedChanges;
            }
            else
            {
                // Automatic safe repair path (unchanged semantics + never mutates TotalCollection)
                if (finding.TargetNozzleReadingIdsToDelete.Count > 0)
                {
                    if (await DeleteNozzleReadingsWithTombstonesAsync(
                        db, entry, finding.TargetNozzleReadingIdsToDelete, syncMappings, stationId, machineId, utcNow, execItem, ct))
                    {
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                }

                if (finding.ShouldUpdateConnectedPumpMetadata)
                {
                    if (entry.ConnectedPumpId != finding.ProposedConnectedPumpId ||
                        entry.ConnectedPumpIdsJson != finding.ProposedConnectedPumpIdsJson)
                    {
                        entry.ConnectedPumpId = finding.ProposedConnectedPumpId;
                        entry.ConnectedPumpIdsJson = finding.ProposedConnectedPumpIdsJson;
                        execItem.AfterConnectedPumpId = entry.ConnectedPumpId;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                }

                if (finding.ProposedAction == HistoricalRepairAction.RelinkSelfReferencingSlave &&
                    finding.ProposedReconciledToPumpId.HasValue &&
                    finding.ProposedReconciledToPumpId.Value != entry.DsmEntryId &&
                    entry.ReconciledToPumpId != finding.ProposedReconciledToPumpId)
                {
                    var pGuid = await EnsureEntrySyncMappingGuidAsync(db, syncMappings, finding.ProposedReconciledToPumpId.Value, stationId, ct);
                    entry.ReconciledToPumpId = finding.ProposedReconciledToPumpId.Value;
                    execItem.AfterReconciledToPumpId = entry.ReconciledToPumpId;
                    execItem.AfterReconciledToPumpGuid = pGuid;
                    mutated = true;
                    queueDsmUpdate = true;
                }

                if (finding.ProposedAction == HistoricalRepairAction.RecalculateStoredFinancialHeader &&
                    finding.ProposedHeaderGrossSales.HasValue &&
                    Math.Abs(entry.GrossSales - finding.ProposedHeaderGrossSales.Value) > 0.01m)
                {
                    entry.GrossSales = finding.ProposedHeaderGrossSales.Value;
                    if (finding.ProposedHeaderMismatch.HasValue)
                        entry.Mismatch = finding.ProposedHeaderMismatch.Value;
                    else
                        entry.Mismatch = entry.TotalCollection - (entry.GrossSales - (decimal)(entry.TestingEntries?.Sum(t => t.Amount) ?? 0.0));
                    execItem.AfterGrossSales = entry.GrossSales;
                    execItem.AfterMismatch = entry.Mismatch;
                    mutated = true;
                    queueDsmUpdate = true;
                }

                execItem.Summary = finding.ProposedChanges;
            }
        }
        else if (ov != null)
        {
            // Manually Verified & Approved execution path (Refinements 1, 3, 6)
            switch (ov.ApprovedAction)
            {
                case HistoricalRepairAction.DeleteForeignNozzleReadings:
                case HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump:
                case HistoricalRepairAction.DeduplicateIdenticalNozzleRows:
                {
                    if (await DeleteNozzleReadingsWithTombstonesAsync(
                        db, entry, ov.VerifiedNozzleReadingIdsToDelete, syncMappings, stationId, machineId, utcNow, execItem, ct))
                    {
                        mutated = true;
                        queueDsmUpdate = true;
                    }

                    if ((ov.ApprovedAction == HistoricalRepairAction.DeleteForeignNozzleReadingsAndClearStaleConnectedPump || ov.UpdateConnectedPumpMetadata) &&
                        (entry.ConnectedPumpId != ov.VerifiedConnectedPumpId || entry.ConnectedPumpIdsJson != ov.VerifiedConnectedPumpIdsJson))
                    {
                        entry.ConnectedPumpId = ov.VerifiedConnectedPumpId;
                        entry.ConnectedPumpIdsJson = ov.VerifiedConnectedPumpIdsJson;
                        execItem.AfterConnectedPumpId = entry.ConnectedPumpId;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                    break;
                }

                case HistoricalRepairAction.ClearStaleConnectedPumpMetadata:
                {
                    if (entry.ConnectedPumpId != null || entry.ConnectedPumpIdsJson != null)
                    {
                        entry.ConnectedPumpId = null;
                        entry.ConnectedPumpIdsJson = null;
                        execItem.AfterConnectedPumpId = null;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                    break;
                }

                case HistoricalRepairAction.RelinkSlaveToVerifiedPrimary:
                case HistoricalRepairAction.RelinkSelfReferencingSlave:
                {
                    int newParentId = ov.VerifiedParentEntryId!.Value;
                    var parentGuid = await EnsureEntrySyncMappingGuidAsync(db, syncMappings, newParentId, stationId, ct);
                    if (entry.ReconciledToPumpId != newParentId)
                    {
                        entry.ReconciledToPumpId = newParentId;
                        execItem.AfterReconciledToPumpId = newParentId;
                        execItem.AfterReconciledToPumpGuid = parentGuid;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                    break;
                }

                case HistoricalRepairAction.UnlinkSlaveToStandalone:
                {
                    if (entry.ReconciledToPumpId.HasValue)
                    {
                        entry.ReconciledToPumpId = null;
                        execItem.AfterReconciledToPumpId = null;
                        execItem.AfterReconciledToPumpGuid = null;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                    break;
                }

                case HistoricalRepairAction.DeleteVerifiedSlaveEntry:
                {
                    // Re-verify inside transaction: still a slave, no references, no financial dependents
                    if (!entry.ReconciledToPumpId.HasValue || HasFinancialDependentRecords(entry))
                    {
                        return (false, execItem, $"Refused deleting DsmEntry #{entry.DsmEntryId}: failed in-transaction financial/slave safety check.");
                    }

                    bool anyChildLinks = await db.Set<DsmEntry>().AsNoTracking()
                        .AnyAsync(e => e.ReconciledToPumpId == entry.DsmEntryId, ct);
                    if (anyChildLinks)
                    {
                        return (false, execItem, $"Refused deleting DsmEntry #{entry.DsmEntryId}: another DsmEntry links to it.");
                    }

                    var allChildIds = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                        .Select(n => n.NozzleReadingId)
                        .ToList();
                    if (allChildIds.Count > 0)
                    {
                        await DeleteNozzleReadingsWithTombstonesAsync(
                            db, entry, allChildIds, syncMappings, stationId, machineId, utcNow, execItem, ct);
                    }

                    // Remove empty PaymentCollection with tombstone/mapping cleanup if present
                    if (entry.PaymentCollection != null)
                    {
                        await RemoveMappedEntityWithTombstoneAsync(
                            db, "PaymentCollections", entry.PaymentCollection.PaymentId,
                            syncMappings, stationId, machineId, utcNow, ct);
                        db.Set<PaymentCollection>().Remove(entry.PaymentCollection);
                    }

                    // Tombstone + DELETE log + station-scoped mapping removal for the slave DsmEntry itself
                    var slaveMaps = syncMappings
                        .Where(m => m.TableName == "DsmEntries" && m.LocalId == entry.DsmEntryId &&
                                    (string.IsNullOrEmpty(stationId) || string.IsNullOrEmpty(m.StationId) ||
                                     string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase)))
                        .ToList();

                    string effectiveSlaveGuid = dsmGuid ?? string.Empty;
                    foreach (var sMap in slaveMaps)
                    {
                        if (!string.IsNullOrWhiteSpace(sMap.RemoteGuid))
                        {
                            effectiveSlaveGuid = sMap.RemoteGuid;
                            execItem.DeletedDsmEntryRemoteGuids.Add(sMap.RemoteGuid);
                            await UpsertTombstoneAsync(db, stationId, "DsmEntries", sMap.RemoteGuid, entry.DsmEntryId, machineId, utcNow, ct);
                            db.Set<SyncChangeLog>().Add(new SyncChangeLog
                            {
                                TableName = "DsmEntries",
                                RecordId = entry.DsmEntryId,
                                Operation = "DELETE",
                                CreatedAt = DateTime.Now,
                                IsSynced = false,
                                StationId = stationId,
                                MachineId = machineId,
                                SyncGuid = Guid.NewGuid().ToString(),
                                RecordGuid = sMap.RemoteGuid
                            });
                        }
                        db.Set<SyncIdMapping>().Remove(sMap);
                        syncMappings.Remove(sMap);
                    }

                    execItem.DeletedDsmEntryIds.Add(entry.DsmEntryId);
                    execItem.AfterGrossSales = 0m;
                    execItem.AfterReconciledToPumpId = null;
                    execItem.AfterReconciledToPumpGuid = null;
                    db.Set<DsmEntry>().Remove(entry);
                    entriesById.Remove(entry.DsmEntryId);
                    execItem.Summary = ov.ProposedSummary;
                    return (true, execItem, null);
                }

                case HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings:
                {
                    if (ov.VerifiedNozzleReadingIdsToDelete.Count > 0)
                    {
                        mutated |= await DeleteNozzleReadingsWithTombstonesAsync(
                            db, entry, ov.VerifiedNozzleReadingIdsToDelete, syncMappings, stationId, machineId, utcNow, execItem, ct);
                    }

                    foreach (var rep in ov.VerifiedNozzleReplacements)
                    {
                        var nr = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                            .FirstOrDefault(n => n.NozzleReadingId == rep.NozzleReadingId);
                        if (nr == null) continue;

                        nr.OpeningReading = rep.OpeningReading;
                        nr.ClosingReading = rep.ClosingReading;
                        nr.Rate = rep.Rate;
                        nr.SaleLitres = rep.ComputedSaleLitres;
                        nr.Amount = rep.ComputedAmount;
                        if (db.Entry(nr).State == EntityState.Unchanged)
                            db.Entry(nr).State = EntityState.Modified;

                        var nrGuid = SelectBestMappingObject(syncMappings, "NozzleReadings", nr.NozzleReadingId, stationId)?.RemoteGuid;
                        db.Set<SyncChangeLog>().Add(new SyncChangeLog
                        {
                            TableName = "NozzleReadings",
                            RecordId = nr.NozzleReadingId,
                            Operation = "UPDATE",
                            CreatedAt = DateTime.Now,
                            IsSynced = false,
                            StationId = stationId,
                            MachineId = machineId,
                            SyncGuid = Guid.NewGuid().ToString(),
                            RecordGuid = nrGuid
                        });
                        execItem.ModifiedNozzleReadingIds.Add(nr.NozzleReadingId);
                        mutated = true;
                        queueDsmUpdate = true;
                    }

                    if (mutated && ov.SecondaryFinancialConfirmation)
                    {
                        // Recompute canonical GrossSales & Mismatch from updated readings, NEVER modifying TotalCollection (Refinement 1)
                        var shiftEntries = liveCtx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var se) ? se : new List<DsmEntry> { entry };
                        var slaves = ResolveLinkedSlavesForPrimary(entry, shiftEntries);
                        var group = new List<DsmEntry> { entry };
                        group.AddRange(slaves);
                        var splitSettings = ResolveSplitSettings(entry.Shift?.ShiftType ?? string.Empty, liveCtx.CollectionTypes);
                        var dto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: liveCtx.DbNozzleToPump);
                        var calc = _dsmCalculationService.Calculate(dto);
                        if (Math.Abs(entry.GrossSales - calc.GrossSales) > 0.01m)
                        {
                            entry.GrossSales = calc.GrossSales;
                            entry.Mismatch = entry.TotalCollection - calc.NetGrossSales;
                            execItem.AfterGrossSales = entry.GrossSales;
                            execItem.AfterMismatch = entry.Mismatch;
                            queueDsmUpdate = true;
                        }
                    }
                    break;
                }

                case HistoricalRepairAction.RecalculateStoredFinancialHeader:
                {
                    if (!ov.SecondaryFinancialConfirmation)
                        return (false, execItem, $"Refused header repair on #{entry.DsmEntryId}: missing secondary financial confirmation.");

                    var shiftEntries = liveCtx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var se) ? se : new List<DsmEntry> { entry };
                    var slaves = ResolveLinkedSlavesForPrimary(entry, shiftEntries);
                    var group = new List<DsmEntry> { entry };
                    group.AddRange(slaves);
                    var splitSettings = ResolveSplitSettings(entry.Shift?.ShiftType ?? string.Empty, liveCtx.CollectionTypes);
                    var dto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: liveCtx.DbNozzleToPump);
                    var calc = _dsmCalculationService.Calculate(dto);

                    if (calc.GrossSales <= 0m)
                        return (false, execItem, $"Refused header repair on #{entry.DsmEntryId}: canonical GrossSales <= 0.");

                    var expectedMismatch = entry.TotalCollection - calc.NetGrossSales;
                    if (Math.Abs(entry.GrossSales - calc.GrossSales) > 0.01m || Math.Abs(entry.Mismatch - expectedMismatch) > 0.01m)
                    {
                        entry.GrossSales = calc.GrossSales;
                        // Refinement 1: NEVER modify entry.TotalCollection, CashDenominations, PaymentCollection, or DsmApprovalAudit
                        entry.Mismatch = expectedMismatch;
                        execItem.AfterGrossSales = entry.GrossSales;
                        execItem.AfterMismatch = entry.Mismatch;
                        mutated = true;
                        queueDsmUpdate = true;
                    }
                    break;
                }

                case HistoricalRepairAction.DetachConnectedPumpAndRecalculate:
                {
                    var (detMut, detUpdate) = await ExecuteDetachPump2Async(
                        db, entry, syncMappings, liveCtx, utcNow, execItem, ct);
                    mutated |= detMut;
                    queueDsmUpdate |= detUpdate || detMut;
                    break;
                }
            }

            execItem.Summary = ov.ProposedSummary;
        }

        if (!mutated)
        {
            return (false, execItem, $"Finding '{finding.FindingId}' no longer requires changes (idempotent skip).");
        }

        entry.UpdatedAt = DateTime.Now; // LocalInstant semantics matching DsmEntry.UpdatedAt
        if (db.Entry(entry).State == EntityState.Unchanged)
            db.Entry(entry).State = EntityState.Modified;

        if (queueDsmUpdate || mutated)
        {
            db.Set<SyncChangeLog>().Add(new SyncChangeLog
            {
                TableName = "DsmEntries",
                RecordId = entry.DsmEntryId,
                Operation = "UPDATE",
                CreatedAt = DateTime.Now,
                IsSynced = false,
                StationId = stationId,
                MachineId = machineId,
                SyncGuid = Guid.NewGuid().ToString(),
                RecordGuid = dsmGuid
            });
        }

        return (true, execItem, null);
    }

    private async Task<(bool Mutated, bool QueueDsmUpdate)> ExecuteDetachPump2Async(
        DbContext db,
        DsmEntry entry,
        List<SyncIdMapping> syncMappings,
        ScanContext liveCtx,
        DateTime utcNow,
        HistoricalRepairExecutionItem execItem,
        CancellationToken ct)
    {
        bool mutated = false;
        bool queueDsmUpdate = false;
        string stationId = liveCtx.StationId;
        string machineId = liveCtx.MachineId;
        var shiftDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
        var trimmedDsm = (entry.DsmName ?? string.Empty).Trim();

        // 1. Delete any Pump 2 NozzleReadings directly attached on the primary entry
        var pump2PrimaryNrIds = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
            .Where(nr => ResolvePhysicalPump(nr.NozzleNumber, shiftDate, liveCtx.DbNozzleToPump) == 2)
            .Select(nr => nr.NozzleReadingId)
            .ToList();
        if (pump2PrimaryNrIds.Count > 0)
        {
            mutated |= await DeleteNozzleReadingsWithTombstonesAsync(
                db, entry, pump2PrimaryNrIds, syncMappings, stationId, machineId, utcNow, execItem, ct);
        }

        // 2. Remove Pump 2 from ConnectedPumpId & ConnectedPumpIdsJson
        var remainingConn = entry.GetEffectiveConnectedPumpIds().Where(id => id != 2).Distinct().ToList();
        int? newConnId = remainingConn.Count > 0 ? remainingConn[0] : (int?)null;
        string? newConnJson = remainingConn.Count > 0 ? JsonSerializer.Serialize(remainingConn) : null;
        if (entry.ConnectedPumpId != newConnId || entry.ConnectedPumpIdsJson != newConnJson)
        {
            entry.ConnectedPumpId = newConnId;
            entry.ConnectedPumpIdsJson = newConnJson;
            execItem.AfterConnectedPumpId = entry.ConnectedPumpId;
            mutated = true;
            queueDsmUpdate = true;
        }

        // 3. Detach or delete linked Pump 2 slave entry(ies) for this primary
        var shiftSlaves = await db.Set<DsmEntry>()
            .Include(e => e.NozzleReadings)
            .Include(e => e.PaymentCollection)!.ThenInclude(p => p!.Items)
            .Include(e => e.DebitEntries)
            .Include(e => e.TestingEntries)
            .Include(e => e.Expenses)
            .Include(e => e.CashDenominations)
            .Include(e => e.PersonalDebtors)
            .Include(e => e.KhandharePetroleumEntries)
            .Include(e => e.QrPayments)
            .Where(e => e.DsmEntryId != entry.DsmEntryId
                && e.ShiftId == entry.ShiftId
                && e.PumpId == 2
                && e.ReconciledToPumpId.HasValue
                && (e.ReconciledToPumpId == entry.DsmEntryId || e.ReconciledToPumpId == entry.PumpId))
            .ToListAsync(ct);

        static bool IsCompat(string? a, string? b)
        {
            var l = (a ?? string.Empty).Trim();
            var r = (b ?? string.Empty).Trim();
            return string.IsNullOrEmpty(l) || string.IsNullOrEmpty(r) || string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
        }

        var attachedPump2Slaves = shiftSlaves
            .Where(s => s.ReconciledToPumpId == entry.DsmEntryId || IsCompat(s.DsmName, trimmedDsm))
            .ToList();
        var attachedSlaveIds = attachedPump2Slaves.Select(s => s.DsmEntryId).ToHashSet();

        foreach (var slave in attachedPump2Slaves)
        {
            bool otherPump2ExistsInShift = liveCtx.AllEntries.Any(o =>
                o.DsmEntryId != slave.DsmEntryId &&
                !attachedSlaveIds.Contains(o.DsmEntryId) &&
                o.ShiftId == entry.ShiftId &&
                o.PumpId == 2 &&
                (o.NozzleReadings?.Count ?? 0) > 0);
            bool dupElsewhere = CheckIfNozzlesDuplicateOtherEntry(slave, liveCtx.AllEntries);
            bool referencedByAnother = await db.Set<DsmEntry>().AsNoTracking()
                .AnyAsync(e => e.ReconciledToPumpId == slave.DsmEntryId, ct);

            if ((otherPump2ExistsInShift || dupElsewhere || (slave.NozzleReadings?.Count ?? 0) == 0) &&
                !HasFinancialDependentRecords(slave) &&
                !referencedByAnother)
            {
                var slaveNrIds = (slave.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Select(n => n.NozzleReadingId).ToList();
                if (slaveNrIds.Count > 0)
                {
                    await DeleteNozzleReadingsWithTombstonesAsync(
                        db, slave, slaveNrIds, syncMappings, stationId, machineId, utcNow, execItem, ct);
                }
                if (slave.PaymentCollection != null)
                {
                    await RemoveMappedEntityWithTombstoneAsync(
                        db, "PaymentCollections", slave.PaymentCollection.PaymentId, syncMappings, stationId, machineId, utcNow, ct);
                    db.Set<PaymentCollection>().Remove(slave.PaymentCollection);
                }

                var slaveMaps = syncMappings
                    .Where(m => m.TableName == "DsmEntries" && m.LocalId == slave.DsmEntryId &&
                                (string.IsNullOrEmpty(stationId) || string.IsNullOrEmpty(m.StationId) ||
                                 string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                foreach (var sMap in slaveMaps)
                {
                    if (!string.IsNullOrWhiteSpace(sMap.RemoteGuid))
                    {
                        execItem.DeletedDsmEntryRemoteGuids.Add(sMap.RemoteGuid);
                        await UpsertTombstoneAsync(db, stationId, "DsmEntries", sMap.RemoteGuid, slave.DsmEntryId, machineId, utcNow, ct);
                        db.Set<SyncChangeLog>().Add(new SyncChangeLog
                        {
                            TableName = "DsmEntries",
                            RecordId = slave.DsmEntryId,
                            Operation = "DELETE",
                            CreatedAt = DateTime.Now,
                            IsSynced = false,
                            StationId = stationId,
                            MachineId = machineId,
                            SyncGuid = Guid.NewGuid().ToString(),
                            RecordGuid = sMap.RemoteGuid
                        });
                    }
                    db.Set<SyncIdMapping>().Remove(sMap);
                    syncMappings.Remove(sMap);
                }

                execItem.DeletedDsmEntryIds.Add(slave.DsmEntryId);
                db.Set<DsmEntry>().Remove(slave);
                mutated = true;
            }
            else if (slave.ReconciledToPumpId.HasValue)
            {
                slave.ReconciledToPumpId = null;
                slave.UpdatedAt = DateTime.Now;
                if (db.Entry(slave).State == EntityState.Unchanged)
                    db.Entry(slave).State = EntityState.Modified;

                var slaveGuid = SelectBestMappingObject(syncMappings, "DsmEntries", slave.DsmEntryId, stationId)?.RemoteGuid;
                db.Set<SyncChangeLog>().Add(new SyncChangeLog
                {
                    TableName = "DsmEntries",
                    RecordId = slave.DsmEntryId,
                    Operation = "UPDATE",
                    CreatedAt = DateTime.Now,
                    IsSynced = false,
                    StationId = stationId,
                    MachineId = machineId,
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = slaveGuid
                });
                mutated = true;
            }
        }

        // 4. Recompute primary GrossSales & Mismatch from remaining own-scope nozzles + remaining non-Pump-2 slaves
        var allShiftEntriesForEntry = liveCtx.AllEntriesByShift.TryGetValue(entry.ShiftId, out var seList)
            ? seList.Where(x => x.DsmEntryId != entry.DsmEntryId && !attachedSlaveIds.Contains(x.DsmEntryId)).ToList()
            : new List<DsmEntry>();
        var remainingSlaves = ResolveLinkedSlavesForPrimary(entry, allShiftEntriesForEntry);
        var group = new List<DsmEntry> { entry };
        group.AddRange(remainingSlaves);
        var splitSettings = ResolveSplitSettings(entry.Shift?.ShiftType ?? string.Empty, liveCtx.CollectionTypes);
        var dto = DsmEntryCalculationBuilder.FromEntryGroup(group, splitSettings, dbNozzleToPump: liveCtx.DbNozzleToPump);
        var calc = _dsmCalculationService.Calculate(dto);
        decimal newMismatch = entry.TotalCollection - calc.NetGrossSales;

        if (Math.Abs(entry.GrossSales - calc.GrossSales) > 0.01m || Math.Abs(entry.Mismatch - newMismatch) > 0.01m)
        {
            entry.GrossSales = calc.GrossSales;
            entry.Mismatch = newMismatch; // TotalCollection preserved!
            execItem.AfterGrossSales = entry.GrossSales;
            execItem.AfterMismatch = entry.Mismatch;
            mutated = true;
            queueDsmUpdate = true;
        }

        return (mutated, queueDsmUpdate);
    }

    private static List<DsmEntry> BuildShallowGroupExcludingPump(
        DsmEntry primary,
        List<DsmEntry> linkedSlaves,
        int excludedPumpId,
        DateTime shiftDate,
        IReadOnlyDictionary<int, int> dbNozzleToPump)
    {
        var remConn = primary.GetEffectiveConnectedPumpIds().Where(p => p != excludedPumpId).ToList();
        var filteredPrimary = new DsmEntry
        {
            DsmEntryId = primary.DsmEntryId,
            ShiftId = primary.ShiftId,
            Shift = primary.Shift,
            DsmName = primary.DsmName,
            PumpId = primary.PumpId,
            ConnectedPumpId = remConn.Count > 0 ? remConn[0] : null,
            ConnectedPumpIdsJson = remConn.Count > 0 ? JsonSerializer.Serialize(remConn) : null,
            GrossSales = primary.GrossSales,
            TotalCollection = primary.TotalCollection,
            TotalCreditors = primary.TotalCreditors,
            TotalInDirect = primary.TotalInDirect,
            Mismatch = primary.Mismatch,
            NozzleReadings = (primary.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                .Where(nr => ResolvePhysicalPump(nr.NozzleNumber, shiftDate, dbNozzleToPump) != excludedPumpId)
                .ToList(),
            PaymentCollection = primary.PaymentCollection,
            DebitEntries = primary.DebitEntries,
            TestingEntries = primary.TestingEntries,
            Expenses = primary.Expenses,
            CashDenominations = primary.CashDenominations,
            PersonalDebtors = primary.PersonalDebtors,
            KhandharePetroleumEntries = primary.KhandharePetroleumEntries,
            QrPayments = primary.QrPayments
        };

        var res = new List<DsmEntry> { filteredPrimary };
        res.AddRange(linkedSlaves.Where(s => s.PumpId != excludedPumpId));
        return res;
    }

    private static List<HistoricalRepairAction> BuildHeaderDiffAvailableActions(
        DsmEntry primary,
        List<int> configuredConnectedPumps,
        List<DsmEntry> linkedSlaves)
    {
        var actions = new List<HistoricalRepairAction>
        {
            HistoricalRepairAction.ReplaceOrEditVerifiedNozzleReadings,
            HistoricalRepairAction.RecalculateStoredFinancialHeader
        };
        if (primary.PumpId != 1 && (configuredConnectedPumps.Contains(2) || linkedSlaves.Any(s => s.PumpId == 2)))
        {
            actions.Insert(0, HistoricalRepairAction.DetachConnectedPumpAndRecalculate);
        }
        return actions;
    }

    private static async Task<bool> DeleteNozzleReadingsWithTombstonesAsync(
        DbContext db,
        DsmEntry entry,
        List<int> targetIds,
        List<SyncIdMapping> syncMappings,
        string stationId,
        string machineId,
        DateTime utcNow,
        HistoricalRepairExecutionItem execItem,
        CancellationToken ct)
    {
        if (targetIds.Count == 0) return false;
        var deleteIdSet = targetIds.ToHashSet();
        var rowsToRemove = (entry.NozzleReadings ?? new List<NozzleReading>())
            .Where(nr => deleteIdSet.Contains(nr.NozzleReadingId))
            .ToList();

        bool mutated = false;
        foreach (var nr in rowsToRemove)
        {
            var nrMaps = syncMappings
                .Where(m => m.TableName == "NozzleReadings"
                    && m.LocalId == nr.NozzleReadingId
                    && (string.IsNullOrEmpty(stationId) || string.IsNullOrEmpty(m.StationId) ||
                        string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var nrMap in nrMaps)
            {
                if (!string.IsNullOrWhiteSpace(nrMap.RemoteGuid))
                {
                    execItem.DeletedNozzleRemoteGuids.Add(nrMap.RemoteGuid);
                    await UpsertTombstoneAsync(db, stationId, "NozzleReadings", nrMap.RemoteGuid, nr.NozzleReadingId, machineId, utcNow, ct);
                    db.Set<SyncChangeLog>().Add(new SyncChangeLog
                    {
                        TableName = "NozzleReadings",
                        RecordId = nr.NozzleReadingId,
                        Operation = "DELETE",
                        CreatedAt = DateTime.Now,
                        IsSynced = false,
                        StationId = stationId,
                        MachineId = machineId,
                        SyncGuid = Guid.NewGuid().ToString(),
                        RecordGuid = nrMap.RemoteGuid
                    });
                }
                db.Set<SyncIdMapping>().Remove(nrMap);
                syncMappings.Remove(nrMap);
            }

            execItem.DeletedNozzleReadingIds.Add(nr.NozzleReadingId);
            db.Set<NozzleReading>().Remove(nr);
            entry.NozzleReadings?.Remove(nr);
            mutated = true;
        }
        return mutated;
    }

    private static async Task RemoveMappedEntityWithTombstoneAsync(
        DbContext db,
        string tableName,
        int localId,
        List<SyncIdMapping> syncMappings,
        string stationId,
        string machineId,
        DateTime utcNow,
        CancellationToken ct)
    {
        var maps = syncMappings
            .Where(m => m.TableName == tableName && m.LocalId == localId &&
                        (string.IsNullOrEmpty(stationId) || string.IsNullOrEmpty(m.StationId) ||
                         string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var map in maps)
        {
            if (!string.IsNullOrWhiteSpace(map.RemoteGuid))
            {
                await UpsertTombstoneAsync(db, stationId, tableName, map.RemoteGuid, localId, machineId, utcNow, ct);
                db.Set<SyncChangeLog>().Add(new SyncChangeLog
                {
                    TableName = tableName,
                    RecordId = localId,
                    Operation = "DELETE",
                    CreatedAt = DateTime.Now,
                    IsSynced = false,
                    StationId = stationId,
                    MachineId = machineId,
                    SyncGuid = Guid.NewGuid().ToString(),
                    RecordGuid = map.RemoteGuid
                });
            }
            db.Set<SyncIdMapping>().Remove(map);
            syncMappings.Remove(map);
        }
    }

    private static async Task<string> EnsureEntrySyncMappingGuidAsync(
        DbContext db,
        List<SyncIdMapping> syncMappings,
        int localEntryId,
        string stationId,
        CancellationToken ct)
    {
        var existing = SelectBestMappingObject(syncMappings, "DsmEntries", localEntryId, stationId);
        if (existing != null && !string.IsNullOrWhiteSpace(existing.RemoteGuid))
            return existing.RemoteGuid;

        var newGuid = Guid.NewGuid().ToString();
        var map = new SyncIdMapping
        {
            TableName = "DsmEntries",
            LocalId = localEntryId,
            RemoteGuid = newGuid,
            StationId = stationId
        };
        db.Set<SyncIdMapping>().Add(map);
        syncMappings.Add(map);
        await Task.CompletedTask;
        return newGuid;
    }

    // ─── Existing Safeguard & Continuity Helpers ──────────────────────────────────────────────────────

    private static int GetShiftSortOrder(string? shiftType) => (shiftType ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "A" => 0,
        "B" => 1,
        "C" => 2,
        _ => 9
    };

    private static bool CanSafelyClearStaleConnectedPump(
        DsmEntry primary,
        List<DsmEntry> linkedSlaves,
        List<NozzleReading> primaryNrs,
        List<DsmEntry> shiftEntries,
        DateTime shiftDate,
        IReadOnlyDictionary<int, int> dbNozzleToPump,
        HashSet<int> auditApprovedNozzleIds,
        List<HistoricalNozzleOwnershipItem> actualNozzles,
        decimal scopedGrossSales)
    {
        if (linkedSlaves.Count > 0) return false;
        if (!string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson)) return false;
        if (!primary.ConnectedPumpId.HasValue || primary.ConnectedPumpId.Value <= 0) return false;

        int stalePumpId = primary.ConnectedPumpId.Value;
        if (stalePumpId == primary.PumpId) return true;

        if (actualNozzles.Any(n => n.PhysicalPumpId == stalePumpId)) return false;

        if (auditApprovedNozzleIds.Any(nId => ResolvePhysicalPump(nId, shiftDate, dbNozzleToPump) == stalePumpId))
            return false;

        decimal primaryOwnNozzlesSum = (decimal)actualNozzles
            .Where(n => n.PhysicalPumpId == primary.PumpId || n.PhysicalPumpId == 0)
            .Sum(n => n.Amount);
        if (primary.GrossSales <= 0m || Math.Abs(primary.GrossSales - primaryOwnNozzlesSum) > 1.00m)
            return false;

        bool operatedByDifferentDsmInShift = shiftEntries.Any(other =>
            other.DsmEntryId != primary.DsmEntryId
            && other.PumpId == stalePumpId
            && !string.Equals((other.DsmName ?? "").Trim(), (primary.DsmName ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
            && other.NozzleReadings != null
            && other.NozzleReadings.Count > 0);

        bool sameDsmHasSlaveOrEntryForStalePump = shiftEntries.Any(other =>
            other.DsmEntryId != primary.DsmEntryId
            && other.PumpId == stalePumpId
            && string.Equals((other.DsmName ?? "").Trim(), (primary.DsmName ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

        return operatedByDifferentDsmInShift || !sameDsmHasSlaveOrEntryForStalePump;
    }

    private static bool ArePumpNozzlesComplete(
        List<DsmEntry> group,
        DateTime shiftDate,
        IReadOnlyDictionary<int, int> dbNozzleToPump)
    {
        foreach (var e in group)
        {
            var expectedNozzles = dbNozzleToPump.Count > 0 && shiftDate.Date >= PumpConfiguration.Legacy22PumpCutoffDate
                ? dbNozzleToPump.Where(kv => kv.Value == e.PumpId).Select(kv => kv.Key).ToArray()
                : (PumpConfiguration.GetNozzlesForPump(e.PumpId, shiftDate) ?? Array.Empty<int>());

            if (expectedNozzles.Length == 0) return false;
            var present = (e.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Select(n => n.NozzleNumber).ToHashSet();
            if (!expectedNozzles.All(n => present.Contains(n))) return false;
        }
        return true;
    }

    private static bool CheckIfOwnNozzlesMatchAnotherEntry(
        DsmEntry primary,
        Dictionary<int, List<DsmEntry>> allEntriesByShift)
    {
        var ownNrs = (primary.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
        if (ownNrs.Count == 0) return false;

        foreach (var kvp in allEntriesByShift)
        {
            foreach (var other in kvp.Value)
            {
                if (other.DsmEntryId == primary.DsmEntryId || other.PumpId != primary.PumpId) continue;
                if (IsSameNozzleReadingSet(ownNrs, other.NozzleReadings)) return true;
            }
        }
        return false;
    }

    private static bool CheckIfNozzlesDuplicateOtherEntry(DsmEntry entry, List<DsmEntry> allEntries)
    {
        var nrs = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).ToList();
        if (nrs.Count == 0) return false;

        return allEntries.Any(other =>
            other.DsmEntryId != entry.DsmEntryId
            && other.PumpId == entry.PumpId
            && IsSameNozzleReadingSet(nrs, other.NozzleReadings));
    }

    private static bool IsSameNozzleReadingSet(ICollection<NozzleReading>? a, ICollection<NozzleReading>? b)
    {
        if (a == null || b == null || a.Count == 0 || a.Count != b.Count) return false;
        var mapB = b.GroupBy(n => n.NozzleNumber).ToDictionary(g => g.Key, g => g.First());
        foreach (var nrA in a)
        {
            if (!mapB.TryGetValue(nrA.NozzleNumber, out var nrB)) return false;
            if (Math.Abs(nrA.OpeningReading - nrB.OpeningReading) > 0.01 ||
                Math.Abs(nrA.ClosingReading - nrB.ClosingReading) > 0.01)
                return false;
        }
        return true;
    }

    private static List<DsmEntry> ResolveLinkedSlavesForPrimary(DsmEntry primary, List<DsmEntry> shiftEntries)
    {
        var allSlaves = shiftEntries.Where(e => e.ReconciledToPumpId.HasValue).OrderBy(e => e.DsmEntryId).ToList();
        var primaryIds = shiftEntries.Where(e => !e.ReconciledToPumpId.HasValue).Select(e => e.DsmEntryId).ToHashSet();

        static bool IsCompat(string? a, string? b)
        {
            var l = (a ?? "").Trim();
            var r = (b ?? "").Trim();
            return string.IsNullOrEmpty(l) || string.IsNullOrEmpty(r) || string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
        }

        var result = allSlaves
            .Where(s => s.ReconciledToPumpId == primary.DsmEntryId && IsCompat(s.DsmName, primary.DsmName))
            .ToList();
        var used = result.Select(s => s.DsmEntryId).ToHashSet();

        var primaryConn = primary.GetEffectiveConnectedPumpIds();
        var trimmedName = (primary.DsmName ?? "").Trim();
        if (!string.IsNullOrEmpty(trimmedName))
        {
            foreach (var s in allSlaves)
            {
                if (used.Contains(s.DsmEntryId)) continue;
                if (primaryIds.Contains(s.ReconciledToPumpId!.Value)) continue;
                if (s.ReconciledToPumpId == primary.PumpId
                    && string.Equals((s.DsmName ?? "").Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)
                    && (primaryConn.Count == 0 || primaryConn.Contains(s.PumpId)))
                {
                    result.Add(s);
                }
            }
        }
        return result;
    }

    private static decimal ComputeUnscopedGrossSales(List<DsmEntry> group)
    {
        return (decimal)group
            .SelectMany(e => e.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
            .GroupBy(n => n.NozzleNumber)
            .Select(g => (g.FirstOrDefault(x => x.Amount > 0 || x.ClosingReading > 0) ?? g.First()).Amount)
            .Sum();
    }

    private static List<HistoricalNozzleOwnershipItem> BuildNozzleOwnershipItems(
        List<NozzleReading> readings,
        HashSet<int> allowedScopePumps,
        DateTime shiftDate,
        IReadOnlyDictionary<int, int> dbNozzleToPump,
        IReadOnlyDictionary<int, string?> nrGuidByLocalId)
    {
        var countByNozzle = readings.GroupBy(n => n.NozzleNumber).ToDictionary(g => g.Key, g => g.Count());
        return readings.OrderBy(n => n.NozzleNumber).ThenBy(n => n.NozzleReadingId).Select(nr =>
        {
            int physPump = ResolvePhysicalPump(nr.NozzleNumber, shiftDate, dbNozzleToPump);
            bool inScope = physPump <= 0 || allowedScopePumps.Contains(physPump);
            bool isDup = countByNozzle.TryGetValue(nr.NozzleNumber, out var cnt) && cnt > 1;
            nrGuidByLocalId.TryGetValue(nr.NozzleReadingId, out var nrGuid);
            return new HistoricalNozzleOwnershipItem
            {
                NozzleReadingId = nr.NozzleReadingId,
                NozzleNumber = nr.NozzleNumber,
                PhysicalPumpId = physPump,
                FuelType = nr.FuelType,
                OpeningReading = nr.OpeningReading,
                ClosingReading = nr.ClosingReading,
                SaleLitres = nr.SaleLitres,
                Rate = nr.Rate,
                Amount = nr.Amount,
                RemoteGuid = nrGuid,
                IsInEntryPumpScope = inScope,
                IsDuplicateNozzleNumber = isDup,
                OwnershipNote = !inScope
                    ? $"FOREIGN (Pump {physPump})"
                    : (isDup ? "DUPLICATE NOZZLE" : "OK")
            };
        }).ToList();
    }

    private static int ResolvePhysicalPump(int nozzleNumber, DateTime shiftDate, IReadOnlyDictionary<int, int> dbNozzleToPump)
    {
        if (shiftDate.Date >= PumpConfiguration.Legacy22PumpCutoffDate &&
            dbNozzleToPump.TryGetValue(nozzleNumber, out var mappedPump))
        {
            return mappedPump;
        }
        return PumpConfiguration.GetPumpIdForNozzle(nozzleNumber, shiftDate);
    }

    private DsmPaymentSplitSettings ResolveSplitSettings(string shiftType, List<CollectionTypeMaster> types)
    {
        bool useMorningNight = _featureToggleService?.IsFeatureEnabled("Collection_UseMorningNight", true) ?? true;
        bool phNight = types.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PHONEPE", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool ccNight = types.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "CREDIT_CARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool pcNight = types.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PETROCARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        return new DsmPaymentSplitSettings(shiftType, useMorningNight, phNight, ccNight, pcNight);
    }

    private static string FormatNozzleSummary(List<HistoricalNozzleOwnershipItem> items)
    {
        if (items.Count == 0) return "(none)";
        return string.Join(", ", items.Select(n =>
            $"N{n.NozzleNumber}(P{n.PhysicalPumpId})=₹{n.Amount:N2}" + (n.IsInEntryPumpScope ? "" : "[FOREIGN]")));
    }

    private static string? SelectBestMappingGuid(IEnumerable<SyncIdMapping> maps, string stationId)
    {
        return maps
            .OrderByDescending(m => string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.Id)
            .FirstOrDefault()?.RemoteGuid;
    }

    private static SyncIdMapping? SelectBestMappingObject(IEnumerable<SyncIdMapping> maps, string tableName, int localId, string stationId)
    {
        return maps
            .Where(m => m.TableName == tableName && m.LocalId == localId)
            .OrderByDescending(m => string.Equals(m.StationId, stationId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.Id)
            .FirstOrDefault();
    }

    private static Dictionary<int, DsmApprovalAudit> BuildAuditLookup(
        List<DsmApprovalAudit> audits,
        Dictionary<int, string?> dsmGuidByLocalId)
    {
        var guidToLocalId = dsmGuidByLocalId
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .GroupBy(kv => kv.Value!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);

        var lookup = new Dictionary<int, DsmApprovalAudit>();
        foreach (var a in audits)
        {
            if (string.IsNullOrWhiteSpace(a.ApprovedDataJson)) continue;
            try
            {
                using var doc = JsonDocument.Parse(a.ApprovedDataJson);
                var root = doc.RootElement;
                int eid = 0;
                if (TryGetJsonString(root, "DsmEntrySyncGuid", out var syncGuid) &&
                    !string.IsNullOrWhiteSpace(syncGuid) &&
                    guidToLocalId.TryGetValue(syncGuid.Trim(), out var mappedId))
                {
                    eid = mappedId;
                }
                else if (TryGetJsonInt(root, "DsmEntryId", out var idVal) && idVal > 0 && string.IsNullOrWhiteSpace(syncGuid))
                {
                    eid = idVal;
                }
                if (eid > 0 && !lookup.ContainsKey(eid))
                {
                    lookup[eid] = a;
                }
            }
            catch
            {
                // Ignore malformed historical audit JSON
            }
        }
        return lookup;
    }

    private static string BuildAuditComparisonNote(
        DsmApprovalAudit? audit,
        out HashSet<int> approvedNozzleIds,
        out decimal? approvedGrossSales)
    {
        approvedNozzleIds = new HashSet<int>();
        approvedGrossSales = null;
        if (audit == null || string.IsNullOrWhiteSpace(audit.ApprovedDataJson))
            return "No linked approval snapshot (manual desktop entry or unlinked GUID).";

        try
        {
            using var doc = JsonDocument.Parse(audit.ApprovedDataJson);
            var root = doc.RootElement;
            if (TryGetJsonDecimal(root, "GrossSales", out var ag))
                approvedGrossSales = ag;

            if (TryGetJsonArray(root, "Readings", out var readingsArr))
            {
                foreach (var item in readingsArr.EnumerateArray())
                {
                    if (TryGetJsonInt(item, "NozzleId", out var nid) && nid > 0)
                        approvedNozzleIds.Add(nid);
                }
            }
            return $"Approved {audit.ApprovedAt:dd-MMM-yy HH:mm} by {audit.ApprovedBy}: Snapshot Gross=₹{(approvedGrossSales ?? 0m):N2}, Nozzles=[{string.Join(",", approvedNozzleIds.OrderBy(x => x))}]";
        }
        catch
        {
            return $"Approval audit #{audit.DsmApprovalAuditId} present (JSON parse skipped).";
        }
    }

    private static bool TryGetJsonString(JsonElement el, string prop, out string? value)
    {
        value = null;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
            {
                value = p.Value.GetString();
                return true;
            }
        }
        return false;
    }

    private static bool TryGetJsonInt(JsonElement el, string prop, out int value)
    {
        value = 0;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.TryGetInt32(out value))
                return true;
        }
        return false;
    }

    private static bool TryGetJsonDecimal(JsonElement el, string prop, out decimal value)
    {
        value = 0m;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.TryGetDecimal(out value))
                return true;
        }
        return false;
    }

    private static bool TryGetJsonArray(JsonElement el, string prop, out JsonElement value)
    {
        value = default;
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, prop, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    private static async Task UpsertTombstoneAsync(
        DbContext db,
        string stationId,
        string tableName,
        string recordGuid,
        int localRecordId,
        string machineId,
        DateTime utcNow,
        CancellationToken ct)
    {
        var existing = db.Set<SyncTombstone>().Local.FirstOrDefault(t =>
                string.Equals(t.StationId, stationId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.TableName, tableName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.RecordGuid, recordGuid, StringComparison.OrdinalIgnoreCase))
            ?? await db.Set<SyncTombstone>().FirstOrDefaultAsync(t =>
                t.StationId == stationId && t.TableName == tableName && t.RecordGuid == recordGuid, ct);

        if (existing != null)
        {
            existing.DeletedAtUtc = utcNow;
            existing.LocalRecordId = localRecordId;
            existing.SourceMachineId = machineId;
        }
        else
        {
            db.Set<SyncTombstone>().Add(new SyncTombstone
            {
                StationId = stationId,
                TableName = tableName,
                RecordGuid = recordGuid,
                LocalRecordId = localRecordId,
                SourceMachineId = machineId,
                DeletedAtUtc = utcNow
            });
        }
    }

    private static async Task UpsertAppMetaAsync(DbContext db, string key, string value, CancellationToken ct)
    {
        var existing = db.Set<AppMeta>().Local.FirstOrDefault(m => m.Key == key)
            ?? await db.Set<AppMeta>().FirstOrDefaultAsync(m => m.Key == key, ct);
        if (existing != null)
        {
            existing.Value = value;
        }
        else
        {
            db.Set<AppMeta>().Add(new AppMeta { Key = key, Value = value });
        }
    }

    private static string? ResolveSqliteFilePath(DbContext db)
    {
        try
        {
            var connStr = db.Database.GetConnectionString();
            if (string.IsNullOrWhiteSpace(connStr))
                return null;
            var builder = new SqliteConnectionStringBuilder(connStr);
            var dataSource = builder.DataSource;
            if (string.IsNullOrWhiteSpace(dataSource) ||
                dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return File.Exists(dataSource) ? dataSource : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> CreateSqliteBackupAsync(DbContext db, CancellationToken ct)
    {
        var dbPath = ResolveSqliteFilePath(db);
        if (string.IsNullOrWhiteSpace(dbPath))
            return null;

        var dir = Path.Combine(Path.GetDirectoryName(dbPath)!, "IntegrityBackups");
        Directory.CreateDirectory(dir);
        var backupPath = Path.Combine(dir, $"fuelPro_before_historical_repair_{DateTime.Now:yyyyMMdd_HHmmss_fff}.db");

        var connStr = $"Data Source={dbPath};Pooling=False";
        await using var sourceConn = new SqliteConnection(connStr);
        await sourceConn.OpenAsync(ct);
        await using var backupConn = new SqliteConnection($"Data Source={backupPath};Pooling=False");
        await backupConn.OpenAsync(ct);
        sourceConn.BackupDatabase(backupConn);

        _logger.Information("Created pre-repair SQLite backup at {BackupPath}", backupPath);
        return backupPath;
    }

    private async Task<string?> WriteImmutableAuditLogAsync(
        DbContext db,
        HistoricalIntegrityRepairResult result,
        CancellationToken ct)
    {
        var dbPath = ResolveSqliteFilePath(db);
        var baseDir = !string.IsNullOrWhiteSpace(dbPath)
            ? Path.Combine(Path.GetDirectoryName(dbPath)!, "IntegrityBackups")
            : Path.Combine(Path.GetTempPath(), "PyroSync_HistoricalRepairAudits");
        Directory.CreateDirectory(baseDir);

        var auditPath = Path.Combine(baseDir, $"HistoricalRepairAudit_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.json");
        var json = JsonSerializer.Serialize(result, JsonPrettyOptions);
        await File.WriteAllTextAsync(auditPath, json, ct);

        _logger.Information("Wrote immutable historical repair audit log to {AuditPath}", auditPath);
        return auditPath;
    }
}
