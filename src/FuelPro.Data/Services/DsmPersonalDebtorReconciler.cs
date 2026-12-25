using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace FuelPro.Data.Services;

public class DsmPersonalDebtorReconciler : IDsmPersonalDebtorReconciler
{
    private readonly FuelProDbContext _dbContext;
    private readonly IDsmCalculationService _dsmCalculationService;
    private readonly ICollectionTypeService? _collectionTypeService;
    private readonly IFeatureToggleService? _featureToggleService;
    private readonly ILogger _logger = Log.ForContext<DsmPersonalDebtorReconciler>();

    public DsmPersonalDebtorReconciler(
        FuelProDbContext dbContext,
        IDsmCalculationService dsmCalculationService,
        ICollectionTypeService? collectionTypeService = null,
        IFeatureToggleService? featureToggleService = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _dsmCalculationService = dsmCalculationService ?? throw new ArgumentNullException(nameof(dsmCalculationService));
        _collectionTypeService = collectionTypeService;
        _featureToggleService = featureToggleService;
    }

    public static bool IsAutoShortageRow(DsmPersonalDebtor p) =>
        p != null
        && p.DsmEntryId.HasValue
        && !string.Equals(p.EntryType, "OpeningBalance", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(p.EntryType, "DeactivatedOpening", StringComparison.OrdinalIgnoreCase)
        && p.Remarks != null
        && p.Remarks.Contains("Shortage", StringComparison.OrdinalIgnoreCase);

    public async Task<Result<DsmShortageReconcileScanResult>> ScanAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken ct = default)
    {
        try
        {
            var items = await BuildScanItemsAsync(fromDate, toDate, ct);
            var safeCount = items.Count(i => i.CanAutoRepair);
            var manualCount = items.Count(i => !i.CanAutoRepair);
            var deltaSum = items.Where(i => i.CanAutoRepair)
                .Sum(i => Math.Abs(i.ExistingPersonalDebtorTotal - i.EffectiveTargetShortage));

            var totalPrimary = await _dbContext.DsmEntries
                .AsNoTracking()
                .CountAsync(e => !e.ReconciledToPumpId.HasValue, ct);

            return Result<DsmShortageReconcileScanResult>.Ok(new DsmShortageReconcileScanResult
            {
                TotalPrimaryEntriesScanned = totalPrimary,
                Items = items,
                SafeAutoCount = safeCount,
                ManualReviewCount = manualCount,
                TotalStaleDelta = deltaSum,
                StatusMessage = items.Count == 0
                    ? $"Scanned {totalPrimary} primary DSM entries — all Auto Shift Shortage rows match canonical shift calculations."
                    : $"Scanned {totalPrimary} primary DSM entries — found {items.Count} shortage ledger issue(s) ({safeCount} safe auto-fixable, {manualCount} manual review)."
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "DSM personal debtor reconciliation scan failed");
            return Result<DsmShortageReconcileScanResult>.Fail($"Scan failed: {ex.Message}");
        }
    }

    public async Task<Result<DsmShortageReconcileApplyResult>> ApplyAsync(
        IEnumerable<DsmShortageReconcileItem>? selectedItems = null,
        bool createBackup = true,
        CancellationToken ct = default)
    {
        try
        {
            var candidates = selectedItems != null
                ? selectedItems.Where(i => i.CanAutoRepair && i.IsSelected).ToList()
                : (await BuildScanItemsAsync(null, null, ct)).Where(i => i.CanAutoRepair).ToList();

            if (candidates.Count == 0)
            {
                return Result<DsmShortageReconcileApplyResult>.Ok(new DsmShortageReconcileApplyResult
                {
                    AlreadyApplied = true,
                    SummaryMessage = "No auto-fixable stale DSM shortage rows found."
                });
            }

            string? backupPath = null;
            if (createBackup)
            {
                backupPath = await CreateSqliteBackupAsync(ct);
            }

            int headersUpdated = 0;
            int rowsUpdated = 0;
            int rowsDeleted = 0;
            int rowsCreated = 0;
            int duplicatesRemoved = 0;
            int skipped = 0;

            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var entryIds = candidates.Select(c => c.DsmEntryId).Distinct().ToList();
                var entriesById = await _dbContext.DsmEntries
                    .Include(e => e.Shift)
                    .Where(e => entryIds.Contains(e.DsmEntryId))
                    .ToDictionaryAsync(e => e.DsmEntryId, ct);

                var allShortageRows = await _dbContext.DsmPersonalDebtors
                    .Where(p => p.DsmEntryId.HasValue && entryIds.Contains(p.DsmEntryId.Value))
                    .ToListAsync(ct);

                var pdIds = allShortageRows.Select(p => p.Id).ToList();
                var repaymentCountsByPdId = pdIds.Count > 0
                    ? await _dbContext.DsmPersonalDebtorRepayments
                        .AsNoTracking()
                        .Where(r => pdIds.Contains(r.DsmPersonalDebtorId))
                        .GroupBy(r => r.DsmPersonalDebtorId)
                        .Select(g => new { Id = g.Key, Count = g.Count(), Total = g.Sum(x => x.Amount) })
                        .ToDictionaryAsync(x => x.Id, x => (x.Count, x.Total), ct)
                    : new Dictionary<int, (int Count, double Total)>();

                var deletedPdIdsForMappingCleanup = new List<int>();

                foreach (var item in candidates)
                {
                    if (!entriesById.TryGetValue(item.DsmEntryId, out var entry))
                    {
                        skipped++;
                        continue;
                    }

                    // 1. Heal DsmEntry summary header only if verified safe
                    if (item.ShouldUpdateEntryHeader && !entry.ReconciledToPumpId.HasValue)
                    {
                        bool headerChanged =
                            Math.Abs(entry.GrossSales - item.TargetHeaderGrossSales) > 0.005m
                            || Math.Abs(entry.TotalCollection - item.TargetHeaderTotalCollection) > 0.005m
                            || Math.Abs(entry.Mismatch - item.TargetHeaderMismatch) > 0.005m;

                        if (headerChanged)
                        {
                            entry.GrossSales = item.TargetHeaderGrossSales;
                            entry.TotalCollection = item.TargetHeaderTotalCollection;
                            entry.Mismatch = item.TargetHeaderMismatch;
                            entry.UpdatedAt = DateTime.Now;
                            _dbContext.Entry(entry).State = EntityState.Modified;
                            headersUpdated++;
                        }
                    }

                    var entryShortages = allShortageRows
                        .Where(p => p.DsmEntryId == entry.DsmEntryId && IsAutoShortageRow(p))
                        .OrderBy(p => p.Id)
                        .ToList();

                    // Re-verify repayment FK safety live inside transaction
                    var rowsWithReps = entryShortages
                        .Where(p => repaymentCountsByPdId.TryGetValue(p.Id, out var rc) && rc.Count > 0)
                        .ToList();

                    // Slave entry should never carry auto shortages
                    if (entry.ReconciledToPumpId.HasValue)
                    {
                        if (rowsWithReps.Count > 0)
                        {
                            skipped++;
                            continue;
                        }

                        foreach (var r in entryShortages)
                        {
                            await EnsureTombstoneFallbackIfUnmappedAsync(r, ct);
                            _dbContext.DsmPersonalDebtors.Remove(r);
                            deletedPdIdsForMappingCleanup.Add(r.Id);
                            rowsDeleted++;
                        }
                        continue;
                    }

                    // 2. Deduplicate multiple auto shortage rows on the same primary entry
                    DsmPersonalDebtor? survivor = null;
                    if (entryShortages.Count > 0)
                    {
                        if (rowsWithReps.Count > 1)
                        {
                            // Never cascade-delete multiple rows that each own repayments
                            skipped++;
                            continue;
                        }

                        survivor = rowsWithReps.FirstOrDefault() ?? entryShortages.First();
                        foreach (var dup in entryShortages.Where(p => p.Id != survivor.Id).ToList())
                        {
                            if (repaymentCountsByPdId.TryGetValue(dup.Id, out var rc) && rc.Count > 0)
                            {
                                skipped++;
                                continue;
                            }

                            await EnsureTombstoneFallbackIfUnmappedAsync(dup, ct);
                            _dbContext.DsmPersonalDebtors.Remove(dup);
                            deletedPdIdsForMappingCleanup.Add(dup.Id);
                            duplicatesRemoved++;
                            rowsDeleted++;
                        }
                    }

                    // 3. Reconcile survivor against EffectiveTargetShortage
                    if (item.EffectiveTargetShortage <= 0.005)
                    {
                        if (survivor != null)
                        {
                            if (repaymentCountsByPdId.TryGetValue(survivor.Id, out var rc) && rc.Count > 0)
                            {
                                skipped++;
                                continue;
                            }

                            await EnsureTombstoneFallbackIfUnmappedAsync(survivor, ct);
                            _dbContext.DsmPersonalDebtors.Remove(survivor);
                            deletedPdIdsForMappingCleanup.Add(survivor.Id);
                            rowsDeleted++;
                        }
                    }
                    else
                    {
                        double targetAmount = Math.Round(item.EffectiveTargetShortage, 4);
                        if (survivor == null)
                        {
                            var shiftDate = entry.Shift?.ShiftDate ?? entry.CreatedAt.Date;
                            var shiftType = entry.Shift?.ShiftType ?? string.Empty;
                            _dbContext.DsmPersonalDebtors.Add(new DsmPersonalDebtor
                            {
                                SyncGuid = Guid.NewGuid().ToString(),
                                DsmEntryId = entry.DsmEntryId,
                                DsmName = entry.DsmName ?? string.Empty,
                                Date = shiftDate,
                                Time = entry.CreatedAt.ToString("hh:mm tt"),
                                Amount = targetAmount,
                                Remarks = $"Auto Shift Shortage (Pump {entry.PumpId}, Shift {shiftType})",
                                PaymentMethod = "Cash",
                                EntryType = "Operational",
                                CreatedAt = DateTime.Now
                            });
                            rowsCreated++;
                        }
                        else
                        {
                            if (repaymentCountsByPdId.TryGetValue(survivor.Id, out var rc) && rc.Total > targetAmount + 0.01)
                            {
                                // Do not reduce below already-recorded child repayments automatically
                                skipped++;
                                continue;
                            }

                            if (Math.Abs(survivor.Amount - targetAmount) > 0.005)
                            {
                                survivor.Amount = targetAmount;
                                _dbContext.Entry(survivor).State = EntityState.Modified;
                                rowsUpdated++;
                            }
                        }
                    }
                }

                // Save mutations first so FuelProDbContext.SaveChangesAsync reads SyncIdMappings and writes ChangeLogs + Tombstones
                await _dbContext.SaveChangesAsync(ct);

                // Now clean obsolete SyncIdMappings for removed PD IDs
                if (deletedPdIdsForMappingCleanup.Count > 0)
                {
                    var oldMappings = await _dbContext.SyncIdMappings
                        .Where(m => m.TableName == "DsmPersonalDebtors" && deletedPdIdsForMappingCleanup.Contains(m.LocalId))
                        .ToListAsync(ct);
                    if (oldMappings.Count > 0)
                    {
                        _dbContext.SyncIdMappings.RemoveRange(oldMappings);
                        await _dbContext.SaveChangesAsync(ct);
                    }
                }

                await transaction.CommitAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }

            var summary = $"Reconciled DSM shortage ledger: {headersUpdated} entry header(s) updated, {rowsUpdated} row(s) updated, {rowsDeleted} stale/duplicate row(s) removed (duplicates: {duplicatesRemoved}), {rowsCreated} missing row(s) added, {skipped} skipped.";
            _logger.Information(summary);

            return Result<DsmShortageReconcileApplyResult>.Ok(new DsmShortageReconcileApplyResult
            {
                BackupFilePath = backupPath,
                HeadersUpdatedCount = headersUpdated,
                RowsUpdatedCount = rowsUpdated,
                RowsDeletedCount = rowsDeleted,
                RowsCreatedCount = rowsCreated,
                DuplicateRowsRemovedCount = duplicatesRemoved,
                SkippedCount = skipped,
                AlreadyApplied = (headersUpdated + rowsUpdated + rowsDeleted + rowsCreated) == 0,
                SummaryMessage = summary
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to apply DSM personal debtor reconciliation");
            return Result<DsmShortageReconcileApplyResult>.Fail($"Apply failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Synchronizes an individual primary DsmEntry's Auto Shift Shortage row inside an active DbContext transaction
    /// (e.g. after DsmHistoricalIntegrityService or RecalculationMigrationService repairs entry.GrossSales/Mismatch).
    /// Returns true if any DsmPersonalDebtor change was staged.
    /// </summary>
    public static async Task<bool> SyncAutoShortageForEntryAsync(
        DbContext db,
        DsmEntry entry,
        CancellationToken ct = default)
    {
        if (entry == null || entry.DsmEntryId <= 0) return false;

        var existingShortages = db.Set<DsmPersonalDebtor>().Local
            .Where(p => p.DsmEntryId == entry.DsmEntryId && IsAutoShortageRow(p))
            .ToList();

        if (existingShortages.Count == 0)
        {
            existingShortages = await db.Set<DsmPersonalDebtor>()
                .Where(p => p.DsmEntryId == entry.DsmEntryId)
                .ToListAsync(ct);
            existingShortages = existingShortages.Where(IsAutoShortageRow).ToList();
        }

        if (entry.ReconciledToPumpId.HasValue)
        {
            bool changedSlave = false;
            foreach (var r in existingShortages)
            {
                bool hasReps = await db.Set<DsmPersonalDebtorRepayment>()
                    .AsNoTracking()
                    .AnyAsync(rep => rep.DsmPersonalDebtorId == r.Id, ct);
                if (!hasReps)
                {
                    await EnsureTombstoneFallbackIfUnmappedStaticAsync(db, r, ct);
                    db.Set<DsmPersonalDebtor>().Remove(r);
                    changedSlave = true;
                }
            }
            return changedSlave;
        }

        double targetShortage = entry.Mismatch < -0.005m ? (double)Math.Abs(entry.Mismatch) : 0.0;
        var pdIds = existingShortages.Select(p => p.Id).Where(id => id > 0).ToList();
        var repCounts = pdIds.Count > 0
            ? await db.Set<DsmPersonalDebtorRepayment>()
                .AsNoTracking()
                .Where(r => pdIds.Contains(r.DsmPersonalDebtorId))
                .GroupBy(r => r.DsmPersonalDebtorId)
                .Select(g => new { g.Key, Cnt = g.Count(), Sum = g.Sum(x => x.Amount) })
                .ToDictionaryAsync(x => x.Key, x => (x.Cnt, x.Sum), ct)
            : new Dictionary<int, (int Cnt, double Sum)>();

        bool mutated = false;
        DsmPersonalDebtor? survivor = null;

        if (existingShortages.Count > 0)
        {
            var withReps = existingShortages.Where(p => repCounts.TryGetValue(p.Id, out var rc) && rc.Cnt > 0).ToList();
            if (withReps.Count > 1) return false; // leave ambiguous multi-repayment duplicates alone

            survivor = withReps.FirstOrDefault() ?? existingShortages.OrderBy(p => p.Id).First();
            foreach (var dup in existingShortages.Where(p => p != survivor).ToList())
            {
                if (!repCounts.TryGetValue(dup.Id, out var rc) || rc.Cnt == 0)
                {
                    await EnsureTombstoneFallbackIfUnmappedStaticAsync(db, dup, ct);
                    db.Set<DsmPersonalDebtor>().Remove(dup);
                    mutated = true;
                }
            }
        }

        if (targetShortage <= 0.005)
        {
            if (survivor != null)
            {
                if (!repCounts.TryGetValue(survivor.Id, out var rc) || rc.Cnt == 0)
                {
                    await EnsureTombstoneFallbackIfUnmappedStaticAsync(db, survivor, ct);
                    db.Set<DsmPersonalDebtor>().Remove(survivor);
                    mutated = true;
                }
            }
            return mutated;
        }

        double roundedTarget = Math.Round(targetShortage, 4);
        if (survivor == null)
        {
            var shift = entry.Shift ?? await db.Set<Shift>().AsNoTracking().FirstOrDefaultAsync(s => s.ShiftId == entry.ShiftId, ct);
            db.Set<DsmPersonalDebtor>().Add(new DsmPersonalDebtor
            {
                SyncGuid = Guid.NewGuid().ToString(),
                DsmEntryId = entry.DsmEntryId,
                DsmName = entry.DsmName ?? string.Empty,
                Date = shift?.ShiftDate ?? entry.CreatedAt.Date,
                Time = entry.CreatedAt.ToString("hh:mm tt"),
                Amount = roundedTarget,
                Remarks = $"Auto Shift Shortage (Pump {entry.PumpId}, Shift {shift?.ShiftType ?? string.Empty})",
                PaymentMethod = "Cash",
                EntryType = "Operational",
                CreatedAt = DateTime.Now
            });
            mutated = true;
        }
        else if (Math.Abs(survivor.Amount - roundedTarget) > 0.005)
        {
            if (!repCounts.TryGetValue(survivor.Id, out var rc) || roundedTarget + 0.01 >= rc.Sum)
            {
                survivor.Amount = roundedTarget;
                if (db.Entry(survivor).State == EntityState.Unchanged)
                    db.Entry(survivor).State = EntityState.Modified;
                mutated = true;
            }
        }

        return mutated;
    }

    private async Task<List<DsmShortageReconcileItem>> BuildScanItemsAsync(
        DateTime? fromDate,
        DateTime? toDate,
        CancellationToken ct)
    {
        var collectionTypes = _collectionTypeService != null
            ? await _collectionTypeService.GetAllCollectionTypesAsync()
            : await _dbContext.CollectionTypes.AsNoTracking().ToListAsync(ct);

        bool useMorningNight;
        bool unifiedEnabled;
        if (_featureToggleService != null)
        {
            useMorningNight = _featureToggleService.IsFeatureEnabled("Collection_UseMorningNight", true);
            unifiedEnabled = _featureToggleService.IsFeatureEnabled("UnifiedDsmEntryEnabled", false);
        }
        else
        {
            var setting = await _dbContext.AppFeatureSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.FeatureKey == "Collection_UseMorningNight", ct);
            useMorningNight = setting?.IsEnabled ?? true;

            var unifiedSetting = await _dbContext.AppFeatureSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.FeatureKey == "UnifiedDsmEntryEnabled", ct);
            unifiedEnabled = unifiedSetting?.IsEnabled ?? false;
        }

        bool phNight = collectionTypes.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PHONEPE", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool ccNight = collectionTypes.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "CREDIT_CARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool pcNight = collectionTypes.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PETROCARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;

        var dbNozzleToPump = (await _dbContext.PumpMappings.AsNoTracking().ToListAsync(ct))
            .GroupBy(m => m.NozzleNumber)
            .ToDictionary(g => g.Key, g => (g.FirstOrDefault(x => x.IsActive) ?? g.First()).PumpId);

        var allEntries = await _dbContext.DsmEntries
            .AsNoTracking()
            .Include(e => e.Shift)
            .Include(e => e.NozzleReadings)
            .Include(e => e.PaymentCollection).ThenInclude(p => p!.Items)
            .Include(e => e.DebitEntries)
            .Include(e => e.TestingEntries)
            .Include(e => e.Expenses)
            .Include(e => e.CashDenominations)
            .Include(e => e.KhandharePetroleumEntries)
            .Include(e => e.QrPayments)
            .OrderBy(e => e.ShiftId)
            .ThenBy(e => e.DsmEntryId)
            .ToListAsync(ct);

        var allShortageRows = (await _dbContext.DsmPersonalDebtors
            .AsNoTracking()
            .Where(p => p.DsmEntryId.HasValue)
            .ToListAsync(ct))
            .Where(IsAutoShortageRow)
            .ToList();

        var shortagePdIds = allShortageRows.Select(p => p.Id).ToList();
        var repaymentStatsByPdId = shortagePdIds.Count > 0
            ? await _dbContext.DsmPersonalDebtorRepayments
                .AsNoTracking()
                .Where(r => shortagePdIds.Contains(r.DsmPersonalDebtorId))
                .GroupBy(r => r.DsmPersonalDebtorId)
                .Select(g => new { Id = g.Key, Count = g.Count(), Total = g.Sum(x => x.Amount) })
                .ToDictionaryAsync(x => x.Id, x => (x.Count, x.Total), ct)
            : new Dictionary<int, (int Count, double Total)>();

        var shortagesByEntryId = allShortageRows
            .GroupBy(p => p.DsmEntryId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Id).ToList());

        var entriesByShift = allEntries.GroupBy(e => e.ShiftId).ToDictionary(g => g.Key, g => g.ToList());
        var items = new List<DsmShortageReconcileItem>();

        static bool IsOperatorCompatible(string? a, string? b)
        {
            var left = (a ?? string.Empty).Trim();
            var right = (b ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return true;
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        // First catch any Auto Shift Shortage rows attached to slave entries
        foreach (var slave in allEntries.Where(e => e.ReconciledToPumpId.HasValue))
        {
            var shiftDate = slave.Shift?.ShiftDate ?? slave.CreatedAt.Date;
            if (fromDate.HasValue && shiftDate.Date < fromDate.Value.Date) continue;
            if (toDate.HasValue && shiftDate.Date > toDate.Value.Date) continue;

            if (shortagesByEntryId.TryGetValue(slave.DsmEntryId, out var slaveShortages) && slaveShortages.Count > 0)
            {
                int repCount = slaveShortages.Sum(p => repaymentStatsByPdId.TryGetValue(p.Id, out var rc) ? rc.Count : 0);
                bool canAuto = repCount == 0;
                items.Add(new DsmShortageReconcileItem
                {
                    DsmEntryId = slave.DsmEntryId,
                    ShiftId = slave.ShiftId,
                    ShiftDate = shiftDate,
                    ShiftType = slave.Shift?.ShiftType ?? string.Empty,
                    PumpId = slave.PumpId,
                    DsmName = slave.DsmName ?? string.Empty,
                    AnomalyKind = canAuto ? DsmShortageAnomalyKind.SlaveEntryAutoShortageRow : DsmShortageAnomalyKind.BlockedByChildRepayments,
                    CanAutoRepair = canAuto,
                    IsSelected = canAuto,
                    StoredHeaderGrossSales = slave.GrossSales,
                    StoredHeaderTotalCollection = slave.TotalCollection,
                    StoredHeaderMismatch = slave.Mismatch,
                    EffectiveTargetShortage = 0,
                    ExistingPersonalDebtorIds = slaveShortages.Select(p => p.Id).ToList(),
                    ExistingPersonalDebtorTotal = slaveShortages.Sum(p => p.Amount),
                    LinkedRepaymentCount = repCount,
                    Reason = canAuto
                        ? $"Slave entry #{slave.DsmEntryId} (reconciled to #{slave.ReconciledToPumpId}) carries stale Auto Shift Shortage row(s)."
                        : $"Slave entry #{slave.DsmEntryId} carries Auto Shift Shortage row(s) with {repCount} linked repayment(s); requires manual review."
                });
            }
        }

        // Now evaluate all primary entries using the canonical DsmEntryService pipeline
        foreach (var shiftGroup in entriesByShift.Values)
        {
            var primaries = shiftGroup.Where(e => !e.ReconciledToPumpId.HasValue).OrderBy(e => e.DsmEntryId).ToList();
            var slaves = shiftGroup.Where(e => e.ReconciledToPumpId.HasValue).ToList();
            var usedSlaveIds = new HashSet<int>();

            foreach (var primary in primaries)
            {
                var shiftDate = primary.Shift?.ShiftDate ?? primary.CreatedAt.Date;
                if (fromDate.HasValue && shiftDate.Date < fromDate.Value.Date) continue;
                if (toDate.HasValue && shiftDate.Date > toDate.Value.Date) continue;

                var linkedSlaves = slaves
                    .Where(s => !usedSlaveIds.Contains(s.DsmEntryId)
                             && s.ReconciledToPumpId == primary.DsmEntryId
                             && IsOperatorCompatible(s.DsmName, primary.DsmName))
                    .ToList();
                foreach (var ls in linkedSlaves) usedSlaveIds.Add(ls.DsmEntryId);

                var group = new List<DsmEntry> { primary };
                group.AddRange(linkedSlaves);

                var shiftType = primary.Shift?.ShiftType ?? string.Empty;
                var splitSettings = new DsmPaymentSplitSettings(shiftType, useMorningNight, phNight, ccNight, pcNight);

                var (oilTotal, defTotal) = await DsmEntryService.ResolveEntryOilDefTotalsAsync(_dbContext, primary.DsmEntryId, primary.ShiftId);
                decimal productSales = (decimal)(oilTotal + defTotal);
                decimal settledRepayments = (decimal)await DsmEntryService.ResolveEntrySettledDebtorRepaymentsAsync(_dbContext, primary, collectionTypes);
                var groupPumpIds = group.Select(e => e.PumpId)
                    .Concat(primary.GetEffectiveConnectedPumpIds())
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();
                bool isUnifiedCalculation = DsmEntryCalculationBuilder.ResolveIsUnifiedCalculation(
                    unifiedEnabled,
                    primary.DsmName,
                    primary.PumpId,
                    groupPumpIds,
                    shiftDate);
                decimal effectiveProductSales = isUnifiedCalculation ? 0m : productSales;

                bool hasExplicitChildCollections =
                    group.Any(e => e.PaymentCollection != null
                                || (e.CashDenominations != null && e.CashDenominations.Count > 0)
                                || (e.DebitEntries != null && e.DebitEntries.Count > 0)
                                || (e.Expenses != null && e.Expenses.Count > 0)
                                || (e.KhandharePetroleumEntries != null && e.KhandharePetroleumEntries.Count > 0)
                                || (e.QrPayments != null && e.QrPayments.Count > 0))
                    || effectiveProductSales > 0m
                    || (isUnifiedCalculation && (primary.OilSale > 0m || primary.DefSale > 0m))
                    || settledRepayments > 0m;

                var distinctNozzles = DsmEntryCalculationBuilder.CollectScopedDistinctNozzleReadings(group, shiftDate, dbNozzleToPump);
                var calcDto = DsmEntryCalculationBuilder.FromEntryGroup(
                    group,
                    splitSettings: splitSettings,
                    productSales: effectiveProductSales,
                    settledDebtorRepayments: settledRepayments,
                    dbNozzleToPump: dbNozzleToPump,
                    oilSale: primary.OilSale,
                    defSale: primary.DefSale,
                    includeSettledDebtorRepaymentsInCollection: isUnifiedCalculation);

                bool hasNonZeroNozzle = distinctNozzles.Any(n => n.Amount > 0 || n.ClosingReading > 0);
                if (!hasNonZeroNozzle && primary.GrossSales > 0 && calcDto.NozzleReadings.Sum(r => r.Amount) == 0m)
                {
                    calcDto.NozzleReadings = new List<NozzleReadingDto> { new() { Amount = primary.GrossSales } };
                }

                var calc = _dsmCalculationService.Calculate(calcDto);

                // Determine authoritative target header & effective mismatch safely
                decimal effectiveMismatch = primary.Mismatch;
                bool shouldUpdateHeader = false;
                decimal targetGross = primary.GrossSales;
                decimal targetCollection = primary.TotalCollection;
                decimal targetMismatch = primary.Mismatch;
                bool hasCorruptZeroCollectionHeader = primary.TotalCollection == 0m
                    && primary.GrossSales > 100m
                    && Math.Abs(primary.Mismatch + primary.GrossSales) <= 1.00m;

                if (hasExplicitChildCollections)
                {
                    bool zeroedHeader = (primary.TotalCollection == 0m && calc.TotalCollection > 0m)
                        || (primary.GrossSales == 0m && calc.GrossSales > 0m);

                    bool canSafelyHealHeader =
                        (zeroedHeader && Math.Abs(calc.Mismatch) <= 2000m)
                        || (calc.GrossSales >= primary.GrossSales - 1.00m
                            && Math.Abs(calc.Mismatch) + 0.05m < Math.Abs(primary.Mismatch)
                            && (Math.Abs(calc.Mismatch) <= 50m || Math.Abs(calc.Mismatch) < Math.Abs(primary.Mismatch) * 0.5m));

                    if (canSafelyHealHeader)
                    {
                        effectiveMismatch = calc.Mismatch;
                        targetGross = calc.GrossSales;
                        targetCollection = calc.TotalCollection;
                        targetMismatch = calc.Mismatch;
                        shouldUpdateHeader =
                            Math.Abs(primary.GrossSales - targetGross) > 0.005m
                            || Math.Abs(primary.TotalCollection - targetCollection) > 0.005m
                            || Math.Abs(primary.Mismatch - targetMismatch) > 0.005m;
                    }
                    else if (hasCorruptZeroCollectionHeader && Math.Abs(calc.Mismatch) > 2000m)
                    {
                        // Do not auto-inflate PD to -GrossSales when TotalCollection=0 and child sum also diverges hugely
                        if (shortagesByEntryId.TryGetValue(primary.DsmEntryId, out var existingPds) && existingPds.Count > 0)
                        {
                            items.Add(new DsmShortageReconcileItem
                            {
                                DsmEntryId = primary.DsmEntryId,
                                ShiftId = primary.ShiftId,
                                ShiftDate = shiftDate,
                                ShiftType = shiftType,
                                PumpId = primary.PumpId,
                                DsmName = primary.DsmName ?? string.Empty,
                                AnomalyKind = DsmShortageAnomalyKind.StaleShortageAmountMismatch,
                                CanAutoRepair = false,
                                IsSelected = false,
                                StoredHeaderGrossSales = primary.GrossSales,
                                StoredHeaderTotalCollection = primary.TotalCollection,
                                StoredHeaderMismatch = primary.Mismatch,
                                CanonicalGrossSales = calc.GrossSales,
                                CanonicalTotalCollection = calc.TotalCollection,
                                CanonicalMismatch = calc.Mismatch,
                                EffectiveTargetShortage = existingPds.Sum(p => p.Amount),
                                ExistingPersonalDebtorIds = existingPds.Select(p => p.Id).ToList(),
                                ExistingPersonalDebtorTotal = existingPds.Sum(p => p.Amount),
                                Reason = $"Stored TotalCollection is ₹0.00 while child collections leave canonical mismatch ₹{calc.Mismatch:N2}; manual verification required."
                            });
                        }
                        continue;
                    }
                }

                double targetShortage = effectiveMismatch < -0.005m ? Math.Round((double)Math.Abs(effectiveMismatch), 4) : 0.0;
                shortagesByEntryId.TryGetValue(primary.DsmEntryId, out var entryShortages);
                entryShortages ??= new List<DsmPersonalDebtor>();

                int repCountTotal = entryShortages.Sum(p => repaymentStatsByPdId.TryGetValue(p.Id, out var rc) ? rc.Count : 0);
                double repAmountTotal = entryShortages.Sum(p => repaymentStatsByPdId.TryGetValue(p.Id, out var rc) ? rc.Total : 0);
                var rowsWithReps = entryShortages.Where(p => repaymentStatsByPdId.TryGetValue(p.Id, out var rc) && rc.Count > 0).ToList();

                bool hasDuplicate = entryShortages.Count > 1;
                double existingTotal = entryShortages.Sum(p => p.Amount);
                bool hasAmountMismatch = entryShortages.Count == 1
                    ? Math.Abs(entryShortages[0].Amount - targetShortage) > 0.005
                    : (entryShortages.Count == 0 && targetShortage > 0.005) || (entryShortages.Count > 1);

                if (!shouldUpdateHeader && !hasDuplicate && !hasAmountMismatch)
                    continue;

                DsmShortageAnomalyKind kind;
                bool canAuto = true;
                string reason;
                var survivor = rowsWithReps.FirstOrDefault() ?? entryShortages.FirstOrDefault();
                var dupIds = survivor != null
                    ? entryShortages.Where(p => p.Id != survivor.Id).Select(p => p.Id).ToList()
                    : new List<int>();

                if (rowsWithReps.Count > 1 || (repCountTotal > 0 && targetShortage <= 0.005) || (repCountTotal > 0 && targetShortage + 0.01 < repAmountTotal))
                {
                    kind = DsmShortageAnomalyKind.BlockedByChildRepayments;
                    canAuto = false;
                    reason = $"Reconciliation wants ₹{targetShortage:N2} (from ₹{existingTotal:N2}), but {repCountTotal} child repayment(s) totaling ₹{repAmountTotal:N2} exist.";
                }
                else if (entryShortages.Count > 0 && targetShortage <= 0.005)
                {
                    kind = DsmShortageAnomalyKind.StaleExcessOrBalancedShortageRow;
                    reason = $"Shift is balanced/excess (mismatch {effectiveMismatch:+#,##0.00;-#,##0.00;0.00}), but stale Auto Shift Shortage row(s) total ₹{existingTotal:N2}.";
                }
                else if (entryShortages.Count == 0 && targetShortage > 0.005)
                {
                    kind = DsmShortageAnomalyKind.MissingAutoShortageRow;
                    reason = $"Shift shortage is ₹{targetShortage:N2} (mismatch {effectiveMismatch:N2}), but no Auto Shift Shortage row exists in DsmPersonalDebtors.";
                }
                else if (hasDuplicate)
                {
                    kind = DsmShortageAnomalyKind.DuplicateAutoShortageRows;
                    reason = $"{entryShortages.Count} duplicate Auto Shift Shortage rows exist (IDs [{string.Join(",", entryShortages.Select(p => p.Id))}], total ₹{existingTotal:N2}) for canonical shortage ₹{targetShortage:N2}.";
                }
                else
                {
                    kind = DsmShortageAnomalyKind.StaleShortageAmountMismatch;
                    reason = $"Stored Auto Shift Shortage ₹{existingTotal:N2} differs from effective shortage ₹{targetShortage:N2} (stored header mismatch {primary.Mismatch:N2}, canonical {calc.Mismatch:N2}).";
                }

                items.Add(new DsmShortageReconcileItem
                {
                    DsmEntryId = primary.DsmEntryId,
                    ShiftId = primary.ShiftId,
                    ShiftDate = shiftDate,
                    ShiftType = shiftType,
                    PumpId = primary.PumpId,
                    DsmName = primary.DsmName ?? string.Empty,
                    AnomalyKind = kind,
                    CanAutoRepair = canAuto,
                    IsSelected = canAuto,
                    StoredHeaderGrossSales = primary.GrossSales,
                    StoredHeaderTotalCollection = primary.TotalCollection,
                    StoredHeaderMismatch = primary.Mismatch,
                    CanonicalGrossSales = calc.GrossSales,
                    CanonicalTotalCollection = calc.TotalCollection,
                    CanonicalMismatch = calc.Mismatch,
                    ShouldUpdateEntryHeader = shouldUpdateHeader,
                    TargetHeaderGrossSales = targetGross,
                    TargetHeaderTotalCollection = targetCollection,
                    TargetHeaderMismatch = targetMismatch,
                    EffectiveTargetShortage = targetShortage,
                    ExistingPersonalDebtorIds = entryShortages.Select(p => p.Id).ToList(),
                    ExistingPersonalDebtorTotal = existingTotal,
                    SurvivorPersonalDebtorId = survivor?.Id,
                    DuplicateIdsToDelete = dupIds,
                    LinkedRepaymentCount = repCountTotal,
                    Reason = reason
                });
            }
        }

        return items
            .OrderByDescending(i => i.ShiftDate)
            .ThenBy(i => i.DsmName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.DsmEntryId)
            .ToList();
    }

    private Task EnsureTombstoneFallbackIfUnmappedAsync(DsmPersonalDebtor row, CancellationToken ct) =>
        EnsureTombstoneFallbackIfUnmappedStaticAsync(_dbContext, row, ct);

    private static async Task EnsureTombstoneFallbackIfUnmappedStaticAsync(DbContext db, DsmPersonalDebtor row, CancellationToken ct)
    {
        if (row.Id <= 0 || string.IsNullOrWhiteSpace(row.SyncGuid)) return;

        var activeStation = (await db.Set<AppMeta>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.Key == "Sync.StationId", ct))?.Value?.Trim() ?? string.Empty;

        bool hasMapping = await db.Set<SyncIdMapping>().AsNoTracking()
            .AnyAsync(m => m.TableName == "DsmPersonalDebtors" && m.LocalId == row.Id, ct);

        if (hasMapping) return;

        var guidClean = row.SyncGuid.Trim();
        bool hasTombstone = db.Set<SyncTombstone>().Local.Any(t =>
                t.TableName == "DsmPersonalDebtors" && string.Equals(t.RecordGuid, guidClean, StringComparison.OrdinalIgnoreCase))
            || await db.Set<SyncTombstone>().AsNoTracking()
                .AnyAsync(t => t.TableName == "DsmPersonalDebtors"
                            && t.RecordGuid == guidClean
                            && (string.IsNullOrEmpty(activeStation) || t.StationId == activeStation), ct);

        if (!hasTombstone)
        {
            var machineId = (await db.Set<AppMeta>().AsNoTracking()
                .FirstOrDefaultAsync(m => m.Key == "Sync.MachineId", ct))?.Value?.Trim() ?? string.Empty;

            db.Set<SyncTombstone>().Add(new SyncTombstone
            {
                StationId = activeStation,
                TableName = "DsmPersonalDebtors",
                RecordGuid = guidClean,
                LocalRecordId = row.Id,
                SourceMachineId = machineId,
                DeletedAtUtc = DateTime.UtcNow
            });
        }
    }

    private async Task<string?> CreateSqliteBackupAsync(CancellationToken ct)
    {
        var connStr = _dbContext.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connStr)) return null;

        var builder = new SqliteConnectionStringBuilder(connStr);
        var dbPath = builder.DataSource;
        if (string.IsNullOrWhiteSpace(dbPath)
            || dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(dbPath))
        {
            return null;
        }

        var dir = Path.Combine(Path.GetDirectoryName(dbPath)!, "IntegrityBackups");
        Directory.CreateDirectory(dir);
        var backupPath = Path.Combine(dir, $"fuelPro_backup_before_shortage_reconcile_{DateTime.Now:yyyyMMdd_HHmmss}.db");

        await using var sourceConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        await sourceConn.OpenAsync(ct);
        await using var backupConn = new SqliteConnection($"Data Source={backupPath}");
        await backupConn.OpenAsync(ct);
        sourceConn.BackupDatabase(backupConn);

        _logger.Information("Created pre-reconcile SQLite backup at {BackupPath}", backupPath);
        return backupPath;
    }
}
