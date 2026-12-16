using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Serilog;

namespace FuelPro.Data.AppMigration;

public class AuditOriginalDataDto
{
    public List<AuditNozzleReadingDto>? Readings { get; set; }
    public List<AuditNozzleReadingDto>? nozzleReadings { get; set; }
}

public class AuditNozzleReadingDto
{
    public int NozzleId { get; set; }
    public int nozzleId { get; set; }
    public double OpeningReading { get; set; }
    public double openingReading { get; set; }
    public double ClosingReading { get; set; }
    public double closingReading { get; set; }
    public double Rate { get; set; }
    public double rate { get; set; }

    public int GetNozzleId() => NozzleId > 0 ? NozzleId : nozzleId;
    public double GetOpening() => OpeningReading > 0 ? OpeningReading : openingReading;
    public double GetClosing() => ClosingReading > 0 ? ClosingReading : closingReading;
    public double GetRate() => Rate > 0 ? Rate : rate;
}

public class AuditApprovedDataDto
{
    public int DsmEntryId { get; set; }
    public int dsmEntryId { get; set; }
    public string? DsmEntrySyncGuid { get; set; }
    public string? dsmEntrySyncGuid { get; set; }
    public List<AuditNozzleReadingDto>? Readings { get; set; }
    public List<AuditNozzleReadingDto>? readings { get; set; }
    public int GetDsmEntryId() => DsmEntryId > 0 ? DsmEntryId : dsmEntryId;
    public string? GetDsmEntrySyncGuid() => !string.IsNullOrWhiteSpace(DsmEntrySyncGuid) ? DsmEntrySyncGuid : dsmEntrySyncGuid;
    public List<AuditNozzleReadingDto>? GetReadings() => Readings ?? readings;
}

public class RecalculationMigrationService
{
    private readonly FuelProDbContext _dbContext;
    private readonly IDsmCalculationService _dsmCalculationService;
    private readonly IDsmPersonalDebtorReconciler? _personalDebtorReconciler;
    private readonly ILogger _logger = Log.ForContext<RecalculationMigrationService>();

    public RecalculationMigrationService(
        FuelProDbContext dbContext,
        IDsmCalculationService dsmCalculationService,
        IDsmPersonalDebtorReconciler? personalDebtorReconciler = null)
    {
        _dbContext = dbContext;
        _dsmCalculationService = dsmCalculationService;
        _personalDebtorReconciler = personalDebtorReconciler;
    }

    public async Task RunIfNeededAsync()
    {
        await HealCorruptedNozzleReadingsAsync();
        await RunAutoShortageLedgerReconcileIfNeededAsync();

        var done = await _dbContext.AppMeta.FirstOrDefaultAsync(x => x.Key == "RecalcMigrationV2Done");
        if (done?.Value == "true") return;

        var entries = await _dbContext.DsmEntries
            .Include(e => e.NozzleReadings)
            .Include(e => e.PaymentCollection)
            .Include(e => e.DebitEntries)
            .Include(e => e.TestingEntries)
            .Include(e => e.Expenses)
            .Include(e => e.CashDenominations)
            .ToListAsync();

        var updatedCount = 0;
        foreach (var entry in entries)
        {
            try
            {
                var calc = _dsmCalculationService.Calculate(new DsmEntryDto
                {
                    DSMEntryId = entry.DsmEntryId,
                    NozzleReadings = entry.NozzleReadings.Select(n => new NozzleReadingDto { Amount = (decimal)n.Amount }).ToList(),
                    PaymentCollection = new PaymentCollectionDto
                    {
                        PhonePe      = (decimal)((entry.PaymentCollection?.PhonePe ?? 0)
                                                + (entry.PaymentCollection?.PhonePeCard ?? 0)),
                        CreditCard   = (decimal)((entry.PaymentCollection?.CreditCard ?? 0) + (entry.PaymentCollection?.PetroCard ?? 0)),
                        CashDeposit  = (decimal)(entry.PaymentCollection?.CashDeposit ?? 0),
                        PhysicalCash = (decimal)(entry.CashDenominations.Where(x => x.CashType == "Cash1").Sum(x => x.TotalAmount)
                                                + entry.CashDenominations.Where(x => x.CashType == "Cash2").Sum(x => x.TotalAmount))
                    },
                    DebitEntries   = entry.DebitEntries.Where(d => !DebitEntry.IsChequeBounceCharge(d)).Select(d => new DebitEntryDto { Amount = (decimal)d.Amount }).ToList(),
                    Expenses       = entry.Expenses.Select(e => new ExpenseDto { Amount = (decimal)e.Amount }).ToList(),
                    TestingEntries = entry.TestingEntries.Select(t => new TestingEntryDto { Amount = (decimal)t.Amount }).ToList()
                });

                entry.GrossSales = calc.GrossSales;
                entry.TotalInDirect = calc.TotalInDirect;
                entry.TotalCreditors = calc.TotalCreditors;
                entry.TotalCollection = calc.TotalCollection;
                entry.Mismatch = calc.Mismatch;
                updatedCount++;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed recalculation for DSMEntryId: {Id}", entry.DsmEntryId);
            }
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.AppMeta.Add(new Core.Models.AppMeta { Key = "RecalcMigrationV2Done", Value = "true" });
        await _dbContext.SaveChangesAsync();
        _logger.Information("Recalculation migration completed for {Count} entries.", updatedCount);

        await RunConnectedPumpLinkRepairAsync();
    }

    private async Task RunConnectedPumpLinkRepairAsync()
    {
        var done = await _dbContext.AppMeta.FirstOrDefaultAsync(x => x.Key == "ConnectedPumpLinkRepairDone");
        if (done?.Value == "true") return;

        var entries = await _dbContext.DsmEntries.ToListAsync();
        var primaryEntries = entries.Where(e => !e.ReconciledToPumpId.HasValue).ToList();
        var connectedEntries = entries.Where(e => e.ReconciledToPumpId.HasValue).ToList();

        var updatedCount = 0;
        foreach (var primary in primaryEntries)
        {
            if (primary.ConnectedPumpId.HasValue) continue;

            var match = connectedEntries.FirstOrDefault(c =>
                c.ShiftId == primary.ShiftId
                && c.ReconciledToPumpId == primary.PumpId
                && string.Equals(c.DsmName, primary.DsmName, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                primary.ConnectedPumpId = match.PumpId;
                _dbContext.Entry(primary).State = EntityState.Modified;
                updatedCount++;
            }
        }

        if (updatedCount > 0)
        {
            await _dbContext.SaveChangesAsync();
        }

        _dbContext.AppMeta.Add(new Core.Models.AppMeta { Key = "ConnectedPumpLinkRepairDone", Value = "true" });
        await _dbContext.SaveChangesAsync();
        _logger.Information("Connected pump link repair migration completed. Linked {Count} primary entries.", updatedCount);
    }

    private async Task HealCorruptedNozzleReadingsAsync()
    {
        try
        {
            var audits = await _dbContext.DsmApprovalAudits.ToListAsync();
            if (!audits.Any()) return;

            var activeStation = (await _dbContext.AppMeta.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Key == "Sync.StationId"))?.Value?.Trim() ?? string.Empty;

            var stationTombstones = await _dbContext.SyncTombstones.AsNoTracking()
                .Where(t => (t.TableName == "NozzleReadings" || t.TableName == "DsmEntries")
                    && (string.IsNullOrEmpty(activeStation)
                        || string.IsNullOrEmpty(t.StationId)
                        || t.StationId == activeStation))
                .ToListAsync();

            static DateTime ToUtcComparable(DateTime dt) => dt.Kind == DateTimeKind.Utc
                ? dt
                : DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();

            bool anyRepaired = false;
            foreach (var audit in audits)
            {
                if (string.IsNullOrWhiteSpace(audit.OriginalDataJson) || string.IsNullOrWhiteSpace(audit.ApprovedDataJson))
                    continue;

                int approvedEntryId = 0;
                AuditApprovedDataDto? appObj = null;
                try
                {
                    appObj = JsonConvert.DeserializeObject<AuditApprovedDataDto>(audit.ApprovedDataJson);
                    approvedEntryId = appObj?.GetDsmEntryId() ?? 0;
                }
                catch {}

                string? approvedEntrySyncGuid = appObj?.GetDsmEntrySyncGuid();
                if (approvedEntryId <= 0 && string.IsNullOrWhiteSpace(approvedEntrySyncGuid)) continue;

                AuditOriginalDataDto? origObj = null;
                try
                {
                    origObj = JsonConvert.DeserializeObject<AuditOriginalDataDto>(audit.OriginalDataJson);
                }
                catch {}

                var approvedReadings = appObj?.GetReadings();
                var rawReadings = (approvedReadings != null && approvedReadings.Any())
                    ? approvedReadings
                    : (origObj?.Readings ?? origObj?.nozzleReadings);
                if (rawReadings == null || !rawReadings.Any()) continue;

                var expectedReadings = rawReadings
                    .Select(r => (NozzleId: r.GetNozzleId(), Opening: r.GetOpening(), Closing: r.GetClosing(), Rate: r.GetRate()))
                    .Where(x => x.NozzleId > 0)
                    .ToList();

                if (!expectedReadings.Any()) continue;

                DsmEntry? entry = null;
                if (!string.IsNullOrWhiteSpace(approvedEntrySyncGuid))
                {
                    var guidMap = await _dbContext.SyncIdMappings
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == approvedEntrySyncGuid);
                    if (guidMap != null)
                    {
                        entry = await _dbContext.DsmEntries
                            .Include(e => e.NozzleReadings)
                            .Include(e => e.TestingEntries)
                            .Include(e => e.Shift)
                            .FirstOrDefaultAsync(e => e.DsmEntryId == guidMap.LocalId);
                    }
                }

                // Fallback to integer DsmEntryId only when no SyncGuid was recorded in ApprovedDataJson
                if (entry == null && string.IsNullOrWhiteSpace(approvedEntrySyncGuid) && approvedEntryId > 0)
                {
                    entry = await _dbContext.DsmEntries
                        .Include(e => e.NozzleReadings)
                        .Include(e => e.TestingEntries)
                        .Include(e => e.Shift)
                        .FirstOrDefaultAsync(e => e.DsmEntryId == approvedEntryId);
                }

                if (entry == null) continue;

                DsmEntry primaryEntry = entry;
                // If approvedEntryId points to a slave entry, find its primary entry
                if (entry.ReconciledToPumpId.HasValue)
                {
                    var realPrimary = await _dbContext.DsmEntries
                        .Include(e => e.NozzleReadings)
                        .Include(e => e.TestingEntries)
                        .Include(e => e.Shift)
                        .FirstOrDefaultAsync(e => e.DsmEntryId == entry.ReconciledToPumpId.Value);

                    if (realPrimary == null)
                    {
                        continue;
                    }
                    primaryEntry = realPrimary;
                }

                DateTime? shiftDate = primaryEntry.Shift?.ShiftDate ?? (primaryEntry.CreatedAt != default ? primaryEntry.CreatedAt.Date : (DateTime?)null);

                // Protect against cross-PC integer DsmEntryId collisions and post-approval manual edits.
                var configuredPrimaryNozzlesPrecheck = shiftDate.HasValue
                    ? (PumpConfiguration.GetNozzlesForPump(primaryEntry.PumpId, shiftDate.Value) ?? Array.Empty<int>())
                    : Array.Empty<int>();
                if (configuredPrimaryNozzlesPrecheck.Length > 0
                    && !expectedReadings.Any(r => configuredPrimaryNozzlesPrecheck.Contains(r.NozzleId)))
                {
                    _logger.Warning(
                        "Skipping startup nozzle heal for DsmEntry {EntryId} (Pump {PumpId}): audit nozzles do not match pump configuration (possible cross-PC ID mismatch).",
                        primaryEntry.DsmEntryId, primaryEntry.PumpId);
                    continue;
                }

                // Look for slave entry linked to primaryEntry.DsmEntryId if connected pump exists (or infer ONLY from audit nozzles)
                int? effectiveConnectedPumpId = primaryEntry.ConnectedPumpId;
                if (!effectiveConnectedPumpId.HasValue && shiftDate.HasValue)
                {
                    var foreignPumpIds = expectedReadings
                        .Select(r => PumpConfiguration.GetPumpIdForNozzle(r.NozzleId, shiftDate.Value))
                        .Where(p => p > 0 && p != primaryEntry.PumpId)
                        .Distinct()
                        .ToList();
                    if (foreignPumpIds.Count == 1)
                    {
                        effectiveConnectedPumpId = foreignPumpIds[0];
                    }
                }

                DsmEntry? slaveEntry = effectiveConnectedPumpId.HasValue
                    ? await _dbContext.DsmEntries
                        .Include(e => e.NozzleReadings)
                        .Include(e => e.TestingEntries)
                        .FirstOrDefaultAsync(e => e.ShiftId == primaryEntry.ShiftId
                            && e.PumpId == effectiveConnectedPumpId.Value
                            && e.ReconciledToPumpId == primaryEntry.DsmEntryId)
                    : null;

                var refAuditTime = audit.ApprovedAt != default
                    ? audit.ApprovedAt
                    : (primaryEntry.CreatedAt != default ? primaryEntry.CreatedAt : (DateTime?)null);
                var approvedUtc = refAuditTime.HasValue ? ToUtcComparable(refAuditTime.Value) : DateTime.MinValue;

                if (refAuditTime.HasValue)
                {
                    var primaryUpdatedUtc = primaryEntry.UpdatedAt != default
                        ? ToUtcComparable(primaryEntry.UpdatedAt)
                        : DateTime.MinValue;
                    var slaveUpdatedUtc = slaveEntry != null && slaveEntry.UpdatedAt != default
                        ? ToUtcComparable(slaveEntry.UpdatedAt)
                        : DateTime.MinValue;
                    if (primaryUpdatedUtc > approvedUtc.AddSeconds(2) || slaveUpdatedUtc > approvedUtc.AddSeconds(2))
                    {
                        _logger.Information(
                            "Skipping startup nozzle heal for DsmEntry {EntryId}: entry was edited after approval/creation (EntryUpdated={Updated:o}, Ref={Ref:o}).",
                            primaryEntry.DsmEntryId, primaryUpdatedUtc, approvedUtc);
                        continue;
                    }
                }

                // Skip entries already explicitly repaired by DsmHistoricalIntegrityService so older snapshots cannot undo repairs.
                var repairMarkerKey = !string.IsNullOrWhiteSpace(approvedEntrySyncGuid)
                    ? $"HistoricalIntegrityRepaired.DsmEntry:{approvedEntrySyncGuid.Trim()}"
                    : $"HistoricalIntegrityRepaired.DsmEntryId:{primaryEntry.DsmEntryId}";
                bool isHistoricalRepairLocked = await _dbContext.AppMeta.AsNoTracking()
                    .AnyAsync(m => m.Key == repairMarkerKey
                        || m.Key == $"HistoricalIntegrityRepaired.DsmEntryId:{primaryEntry.DsmEntryId}");
                if (isHistoricalRepairLocked)
                {
                    _logger.Information(
                        "Skipping startup nozzle heal for DsmEntry {EntryId}: protected by historical integrity repair marker.",
                        primaryEntry.DsmEntryId);
                    continue;
                }

                // Respect any deleted/tombstoned DsmEntries or NozzleReadings (both currently mapped AND previously tombstoned rows whose mappings were already deleted)
                // so startup heal never resurrects deleted foreign/duplicate nozzles or detached/deleted slaves on another PC.
                var localNrGuids = await _dbContext.SyncIdMappings.AsNoTracking()
                    .Where(m => m.TableName == "NozzleReadings")
                    .ToListAsync();
                bool hasTombstoneBlockingHeal = false;
                if (!string.IsNullOrWhiteSpace(approvedEntrySyncGuid))
                {
                    hasTombstoneBlockingHeal = stationTombstones.Any(t =>
                        t.TableName == "DsmEntries" &&
                        string.Equals(t.RecordGuid, approvedEntrySyncGuid.Trim(), StringComparison.OrdinalIgnoreCase));
                }

                if (!hasTombstoneBlockingHeal && primaryEntry.NozzleReadings != null)
                {
                    var nrIds = primaryEntry.NozzleReadings.Select(n => n.NozzleReadingId).ToHashSet();
                    var nrGuids = localNrGuids.Where(m => nrIds.Contains(m.LocalId)).Select(m => m.RemoteGuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (nrGuids.Count > 0)
                    {
                        hasTombstoneBlockingHeal = stationTombstones.Any(t =>
                            t.TableName == "NozzleReadings" && nrGuids.Contains(t.RecordGuid));
                    }
                }

                if (!hasTombstoneBlockingHeal && refAuditTime.HasValue)
                {
                    bool missingExpectedSlave = effectiveConnectedPumpId.HasValue && slaveEntry == null;
                    bool hasPostAuditDsmTombstone = stationTombstones.Any(t =>
                        t.TableName == "DsmEntries" && t.DeletedAtUtc >= approvedUtc.AddSeconds(-5));

                    var currentNozzleNumbers = (primaryEntry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                        .Select(n => n.NozzleNumber)
                        .Concat(slaveEntry?.NozzleReadings?.Select(n => n.NozzleNumber) ?? Enumerable.Empty<int>())
                        .ToHashSet();
                    bool missingAuditNozzle = expectedReadings.Any(r => !currentNozzleNumbers.Contains(r.NozzleId));
                    bool hasPostAuditNozzleTombstone = stationTombstones.Any(t =>
                        t.TableName == "NozzleReadings" && t.DeletedAtUtc >= approvedUtc.AddSeconds(-5));

                    if ((missingExpectedSlave && hasPostAuditDsmTombstone) || (missingAuditNozzle && hasPostAuditNozzleTombstone))
                    {
                        hasTombstoneBlockingHeal = true;
                        _logger.Information(
                            "Skipping startup nozzle heal for DsmEntry {EntryId}: post-approval delete tombstone detected (missingSlave={MissingSlave}, missingNozzle={MissingNozzle}).",
                            primaryEntry.DsmEntryId, missingExpectedSlave, missingAuditNozzle);
                    }
                }

                if (hasTombstoneBlockingHeal)
                {
                    continue;
                }

                bool nozzleReadingsHealed = false;
                bool slaveEntryCreated = false;
                bool slaveLinkRepaired = false;

                // If slave entry missing or incorrectly linked, repair link or create it safely
                if (slaveEntry == null && effectiveConnectedPumpId.HasValue)
                {
                    var connNozzles = PumpConfiguration.GetNozzlesForPump(effectiveConnectedPumpId.Value, shiftDate);
                    var targetNozzleIds = connNozzles != null && connNozzles.Length > 0 ? connNozzles : (effectiveConnectedPumpId.Value == 2 ? new int[] { 2, 4 } : Array.Empty<int>());

                    var connReadings = expectedReadings.Where(r => targetNozzleIds.Contains(r.NozzleId)).ToList();
                    if (connReadings.Any())
                    {
                        var primaryIdsInShift = await _dbContext.DsmEntries
                            .AsNoTracking()
                            .Where(e => e.ShiftId == primaryEntry.ShiftId && !e.ReconciledToPumpId.HasValue)
                            .Select(e => e.DsmEntryId)
                            .ToListAsync();
                        var primaryIdSetInShift = primaryIdsInShift.ToHashSet();

                        var competingPrimaryCount = await _dbContext.DsmEntries
                            .AsNoTracking()
                            .CountAsync(e => e.ShiftId == primaryEntry.ShiftId
                                && !e.ReconciledToPumpId.HasValue
                                && e.PumpId == primaryEntry.PumpId
                                && e.DsmName.ToLower() == primaryEntry.DsmName.ToLower());

                        var candidateSlaves = await _dbContext.DsmEntries
                            .Include(e => e.NozzleReadings)
                            .Include(e => e.TestingEntries)
                            .Where(e => e.ShiftId == primaryEntry.ShiftId
                                && e.PumpId == effectiveConnectedPumpId.Value
                                && e.ReconciledToPumpId.HasValue
                                && e.DsmName.ToLower() == primaryEntry.DsmName.ToLower())
                            .ToListAsync();

                        var unownedCandidates = candidateSlaves
                            .Where(e => !primaryIdSetInShift.Contains(e.ReconciledToPumpId!.Value))
                            .ToList();
                        var ownedByCompetingPrimary = candidateSlaves
                            .Where(e => primaryIdSetInShift.Contains(e.ReconciledToPumpId!.Value) && e.ReconciledToPumpId.Value != primaryEntry.DsmEntryId)
                            .ToList();

                        if (competingPrimaryCount > 1 || unownedCandidates.Count > 1 || (unownedCandidates.Count == 0 && ownedByCompetingPrimary.Count > 0))
                        {
                            _logger.Warning(
                                "Ambiguous primary/slave DsmEntry ownership in ShiftId={ShiftId} for PrimaryEntryId={PrimaryId} (PumpId={PumpId}, ConnectedPumpId={ConnPumpId}, DsmName={DsmName}, CompetingPrimaries={PrimaryCount}, OwnedSlaves={OwnedCount}, UnownedCandidates={UnownedCount}). Skipping automatic slave re-link or creation.",
                                primaryEntry.ShiftId, primaryEntry.DsmEntryId, primaryEntry.PumpId, effectiveConnectedPumpId.Value, primaryEntry.DsmName,
                                competingPrimaryCount, ownedByCompetingPrimary.Count, unownedCandidates.Count);
                            continue;
                        }

                        // Re-assign only an unambiguously unowned/orphan slave entry
                        slaveEntry = unownedCandidates.FirstOrDefault();

                        if (!primaryEntry.ConnectedPumpId.HasValue)
                        {
                            primaryEntry.ConnectedPumpId = effectiveConnectedPumpId.Value;
                            _dbContext.Entry(primaryEntry).State = EntityState.Modified;
                        }

                        if (slaveEntry != null)
                        {
                            if (slaveEntry.ReconciledToPumpId != primaryEntry.DsmEntryId)
                            {
                                slaveEntry.ReconciledToPumpId = primaryEntry.DsmEntryId;
                                slaveEntry.UpdatedAt = DateTime.Now;
                                _dbContext.Entry(slaveEntry).State = EntityState.Modified;
                                slaveLinkRepaired = true;
                                anyRepaired = true;
                            }
                        }
                        else
                        {
                            slaveEntry = new DsmEntry
                            {
                                ShiftId = primaryEntry.ShiftId,
                                PumpId = effectiveConnectedPumpId.Value,
                                ReconciledToPumpId = primaryEntry.DsmEntryId,
                                DsmName = primaryEntry.DsmName,
                                GrossSales = 0m,
                                TotalCollection = 0m,
                                Mismatch = 0m,
                                CreatedAt = primaryEntry.CreatedAt,
                                UpdatedAt = DateTime.Now
                            };
                            _dbContext.DsmEntries.Add(slaveEntry);
                            await _dbContext.SaveChangesAsync();
                            slaveEntryCreated = true;
                            anyRepaired = true;
                        }

                        if (slaveLinkRepaired)
                        {
                            _logger.Information("Re-linked existing slave entry {SlaveId} to primary entry {PrimaryId} (link-only repair)", slaveEntry.DsmEntryId, primaryEntry.DsmEntryId);
                        }

                        if (slaveEntry.NozzleReadings == null) slaveEntry.NozzleReadings = new List<NozzleReading>();

                        foreach (var cr in connReadings)
                        {
                            var existingNr = slaveEntry.NozzleReadings.FirstOrDefault(n => n.NozzleNumber == cr.NozzleId);
                            if (existingNr != null)
                            {
                                if (Math.Abs(existingNr.OpeningReading - cr.Opening) > 0.001 || Math.Abs(existingNr.ClosingReading - cr.Closing) > 0.001)
                                {
                                    existingNr.OpeningReading = cr.Opening;
                                    existingNr.ClosingReading = cr.Closing;
                                    existingNr.SaleLitres = cr.Closing - cr.Opening;
                                    existingNr.Rate = cr.Rate;
                                    existingNr.Amount = (cr.Closing - cr.Opening) * cr.Rate;
                                    nozzleReadingsHealed = true;
                                    anyRepaired = true;
                                }
                            }
                            else
                            {
                                var nr = new NozzleReading
                                {
                                    DsmEntryId = slaveEntry.DsmEntryId,
                                    NozzleNumber = cr.NozzleId,
                                    OpeningReading = cr.Opening,
                                    ClosingReading = cr.Closing,
                                    SaleLitres = cr.Closing - cr.Opening,
                                    Rate = cr.Rate,
                                    Amount = (cr.Closing - cr.Opening) * cr.Rate
                                };
                                slaveEntry.NozzleReadings.Add(nr);
                                if (!slaveEntryCreated)
                                {
                                    nozzleReadingsHealed = true;
                                }
                                anyRepaired = true;
                            }
                        }
                        slaveEntry.GrossSales = (decimal)slaveEntry.NozzleReadings.Sum(r => r.Amount);
                        slaveEntry.UpdatedAt = DateTime.Now;
                        await _dbContext.SaveChangesAsync();
                    }
                }

                bool slaveHealed = false;
                bool primaryNozzlesHealed = false;

                // Fix slave entry readings if slave exists
                if (slaveEntry != null && slaveEntry.NozzleReadings != null)
                {
                    foreach (var sReading in slaveEntry.NozzleReadings)
                    {
                        var exp = expectedReadings.FirstOrDefault(x => x.NozzleId == sReading.NozzleNumber);
                        if (exp.NozzleId > 0)
                        {
                            if (Math.Abs(sReading.OpeningReading - exp.Opening) > 0.001 || Math.Abs(sReading.ClosingReading - exp.Closing) > 0.001)
                            {
                                sReading.OpeningReading = exp.Opening;
                                sReading.ClosingReading = exp.Closing;
                                sReading.SaleLitres = sReading.ClosingReading - sReading.OpeningReading;
                                sReading.Amount = sReading.SaleLitres * sReading.Rate;
                                slaveHealed = true;
                                nozzleReadingsHealed = true;
                                anyRepaired = true;
                            }
                        }
                    }
                    if (slaveHealed)
                    {
                        slaveEntry.UpdatedAt = DateTime.Now;
                    }
                }

                // Fix primary entry readings (strictly within primaryEntry's own physical pump)
                if (primaryEntry.NozzleReadings != null)
                {
                    foreach (var pReading in primaryEntry.NozzleReadings)
                    {
                        int nrPump = shiftDate.HasValue
                            ? PumpConfiguration.GetPumpIdForNozzle(pReading.NozzleNumber, shiftDate.Value)
                            : 0;
                        if (nrPump > 0 && nrPump != primaryEntry.PumpId)
                            continue;

                        var exp = expectedReadings.FirstOrDefault(x => x.NozzleId == pReading.NozzleNumber);
                        if (exp.NozzleId > 0)
                        {
                            if (Math.Abs(pReading.OpeningReading - exp.Opening) > 0.001 || Math.Abs(pReading.ClosingReading - exp.Closing) > 0.001)
                            {
                                pReading.OpeningReading = exp.Opening;
                                pReading.ClosingReading = exp.Closing;
                                pReading.SaleLitres = pReading.ClosingReading - pReading.OpeningReading;
                                pReading.Amount = pReading.SaleLitres * pReading.Rate;
                                primaryNozzlesHealed = true;
                                nozzleReadingsHealed = true;
                                anyRepaired = true;
                            }
                        }
                    }
                }

                // --- STRICT AUTHORITATIVE NOZZLE COMPLETENESS VALIDATION ---
                int[] configuredPrimaryNozzles = shiftDate.HasValue 
                    ? (PumpConfiguration.GetNozzlesForPump(primaryEntry.PumpId, shiftDate.Value) ?? Array.Empty<int>())
                    : Array.Empty<int>();

                int[] configuredSlaveNozzles = (shiftDate.HasValue && effectiveConnectedPumpId.HasValue)
                    ? (PumpConfiguration.GetNozzlesForPump(effectiveConnectedPumpId.Value, shiftDate.Value) ?? Array.Empty<int>())
                    : Array.Empty<int>();

                var auditNozzleIds = expectedReadings.Select(r => r.NozzleId).ToList();
                bool auditHasDuplicates = auditNozzleIds.Count != auditNozzleIds.Distinct().Count();

                var auditPrimaryIds = auditNozzleIds.Where(id => configuredPrimaryNozzles.Contains(id)).Distinct().ToList();
                bool auditPrimaryExact = !auditHasDuplicates 
                    && configuredPrimaryNozzles.Length > 0 
                    && auditPrimaryIds.Count == configuredPrimaryNozzles.Length 
                    && configuredPrimaryNozzles.All(id => auditPrimaryIds.Contains(id));

                var auditSlaveIds = auditNozzleIds.Where(id => configuredSlaveNozzles.Contains(id)).Distinct().ToList();
                bool auditSlaveExact = !auditHasDuplicates 
                    && (!effectiveConnectedPumpId.HasValue || (configuredSlaveNozzles.Length > 0 && auditSlaveIds.Count == configuredSlaveNozzles.Length && configuredSlaveNozzles.All(id => auditSlaveIds.Contains(id))));

                var allConfiguredNozzles = configuredPrimaryNozzles.Concat(configuredSlaveNozzles).ToHashSet();
                bool auditHasUnexpected = auditNozzleIds.Any(id => !allConfiguredNozzles.Contains(id));

                var actualPrimaryNozzles = primaryEntry.NozzleReadings?.ToList() ?? new List<NozzleReading>();
                bool primaryHasDuplicates = actualPrimaryNozzles.GroupBy(n => n.NozzleNumber).Any(g => g.Count() > 1);
                bool primaryHasUnexpected = actualPrimaryNozzles.Any(n => !configuredPrimaryNozzles.Contains(n.NozzleNumber));
                bool primaryMissingAny = configuredPrimaryNozzles.Any(id => !actualPrimaryNozzles.Any(n => n.NozzleNumber == id));

                bool primaryValidAndComplete = !primaryHasDuplicates && !primaryHasUnexpected && !primaryMissingAny
                    && configuredPrimaryNozzles.Length > 0 && actualPrimaryNozzles.Count == configuredPrimaryNozzles.Length;

                bool slaveValidAndComplete = true;
                List<NozzleReading> actualSlaveNozzles = new();
                if (effectiveConnectedPumpId.HasValue)
                {
                    actualSlaveNozzles = slaveEntry?.NozzleReadings?.ToList() ?? new List<NozzleReading>();
                    bool slaveHasDuplicates = actualSlaveNozzles.GroupBy(n => n.NozzleNumber).Any(g => g.Count() > 1);
                    bool slaveHasUnexpected = actualSlaveNozzles.Any(n => !configuredSlaveNozzles.Contains(n.NozzleNumber));
                    bool slaveMissingAny = configuredSlaveNozzles.Any(id => !actualSlaveNozzles.Any(n => n.NozzleNumber == id));

                    slaveValidAndComplete = slaveEntry != null && !slaveHasDuplicates && !slaveHasUnexpected && !slaveMissingAny
                        && configuredSlaveNozzles.Length > 0 && actualSlaveNozzles.Count == configuredSlaveNozzles.Length;
                }

                bool hasCompleteNozzleData = shiftDate.HasValue
                    && configuredPrimaryNozzles.Length > 0
                    && (!effectiveConnectedPumpId.HasValue || (configuredSlaveNozzles.Length > 0 && !configuredPrimaryNozzles.Intersect(configuredSlaveNozzles).Any()))
                    && !auditHasDuplicates
                    && auditPrimaryExact
                    && auditSlaveExact
                    && !auditHasUnexpected
                    && primaryValidAndComplete
                    && slaveValidAndComplete;

                decimal primaryGross = hasCompleteNozzleData ? (decimal)actualPrimaryNozzles.Sum(n => n.Amount) : 0m;
                decimal slaveGross = (hasCompleteNozzleData && effectiveConnectedPumpId.HasValue) ? (decimal)actualSlaveNozzles.Sum(n => n.Amount) : 0m;
                decimal combinedNozzleGross = primaryGross + slaveGross;

                bool grossDiscrepancy = hasCompleteNozzleData && Math.Abs(primaryEntry.GrossSales - combinedNozzleGross) > 0.01m;

                if (!hasCompleteNozzleData)
                {
                    _logger.Warning("Incomplete nozzle dataset for approved entry {EntryId} (ShiftDate: {ShiftDate}, Pump: {PumpId}, ConnectedPump: {ConnectedPumpId}). Skipping financial recalculation.",
                        primaryEntry.DsmEntryId, shiftDate, primaryEntry.PumpId, effectiveConnectedPumpId);
                }

                if (hasCompleteNozzleData && (nozzleReadingsHealed || slaveEntryCreated || grossDiscrepancy))
                {
                    if (slaveEntry != null && (slaveHealed || slaveEntryCreated))
                    {
                        bool slaveTotalsChanged = Math.Abs(slaveEntry.GrossSales - slaveGross) > 0.01m || Math.Abs(slaveEntry.Mismatch) > 0.01m;
                        if (slaveTotalsChanged)
                        {
                            slaveEntry.GrossSales = slaveGross;
                            slaveEntry.Mismatch = 0m;
                            slaveEntry.UpdatedAt = DateTime.Now;
                            _dbContext.Entry(slaveEntry).State = EntityState.Modified;
                            anyRepaired = true;
                        }
                    }

                    // Aggregate testing entries across primary and slave exactly once
                    var groupTestingList = new List<TestingEntry>();
                    if (primaryEntry.TestingEntries != null)
                    {
                        groupTestingList.AddRange(primaryEntry.TestingEntries);
                    }
                    if (slaveEntry?.TestingEntries != null)
                    {
                        foreach (var st in slaveEntry.TestingEntries)
                        {
                            if (st.TestingId > 0 && groupTestingList.Any(t => t.TestingId == st.TestingId))
                                continue;
                            if (groupTestingList.Contains(st))
                                continue;
                            groupTestingList.Add(st);
                        }
                    }

                    decimal groupTesting = (decimal)groupTestingList.Sum(t => t.Amount);
                    decimal netSales = combinedNozzleGross - groupTesting;
                    decimal newMismatch = primaryEntry.TotalCollection - netSales;
                    bool primaryTotalsChanged = Math.Abs(primaryEntry.GrossSales - combinedNozzleGross) > 0.01m
                        || Math.Abs(primaryEntry.Mismatch - newMismatch) > 0.01m;

                    if (primaryTotalsChanged || primaryNozzlesHealed)
                    {
                        primaryEntry.GrossSales = combinedNozzleGross;
                        primaryEntry.Mismatch = newMismatch;
                        primaryEntry.UpdatedAt = DateTime.Now;
                        _dbContext.Entry(primaryEntry).State = EntityState.Modified;
                        await FuelPro.Data.Services.DsmPersonalDebtorReconciler.SyncAutoShortageForEntryAsync(_dbContext, primaryEntry);
                        anyRepaired = true;
                    }
                }
            }

            if (anyRepaired)
            {
                await _dbContext.SaveChangesAsync();
                _logger.Information("Successfully auto-healed corrupted nozzle readings for approved submissions.");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to auto-heal corrupted approved entries.");
        }
    }

    private const string AutoShortageReconcileMetaKey = "DsmAutoShortageReconcileV1Done";

    private async Task RunAutoShortageLedgerReconcileIfNeededAsync()
    {
        try
        {
            var done = await _dbContext.AppMeta.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == AutoShortageReconcileMetaKey);
            if (string.Equals(done?.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool hasAnyEntries = await _dbContext.DsmEntries.AsNoTracking().AnyAsync();
            if (!hasAnyEntries)
            {
                _dbContext.AppMeta.Add(new Core.Models.AppMeta { Key = AutoShortageReconcileMetaKey, Value = "true" });
                await _dbContext.SaveChangesAsync();
                return;
            }

            var reconciler = _personalDebtorReconciler
                ?? new FuelPro.Data.Services.DsmPersonalDebtorReconciler(_dbContext, _dsmCalculationService);

            var result = await reconciler.ApplyAsync(selectedItems: null, createBackup: true);
            if (result.Success)
            {
                _dbContext.AppMeta.Add(new Core.Models.AppMeta { Key = AutoShortageReconcileMetaKey, Value = "true" });
                await _dbContext.SaveChangesAsync();
                _logger.Information("Startup DSM auto-shortage ledger reconciliation completed: {Message}", result.Data?.SummaryMessage);
            }
            else
            {
                _logger.Warning("Startup DSM auto-shortage ledger reconciliation failed (will retry next launch): {Error}", result.Error);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Non-fatal: startup DSM auto-shortage ledger reconciliation failed");
        }
    }
}
