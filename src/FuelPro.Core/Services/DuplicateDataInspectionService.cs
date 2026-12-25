using FuelPro.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FuelPro.Core.Services;

/// <summary>
/// Scans the database for duplicate and orphan records without modifying any data.
/// All detection uses EF Core LINQ — no raw SQL.
/// </summary>
public class DuplicateDataInspectionService : IDuplicateDataInspectionService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger = Log.ForContext<DuplicateDataInspectionService>();
    private DataIntegrityReport? _cachedReport;

    public DuplicateDataInspectionService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public async Task<DataIntegrityReport> RunFullScanAsync()
    {
        _logger.Information("Starting full data integrity scan...");

        var report = new DataIntegrityReport { ScannedAt = DateTime.Now };

        report.DsmEntryGroups = await FindDuplicateDsmEntriesAsync();
        report.DuplicateDsmEntries = report.DsmEntryGroups.Sum(g => g.DuplicateCount);

        report.DebitEntryGroups = await FindDuplicateDebitEntriesAsync();
        report.DuplicateDebitEntries = report.DebitEntryGroups.Sum(g => g.DuplicateCount);

        report.ExpenseGroups = await FindDuplicateExpensesAsync();
        report.DuplicateExpenses = report.ExpenseGroups.Sum(g => g.DuplicateCount);

        report.RepaymentGroups = await FindDuplicateRepaymentsAsync();
        report.DuplicateRepayments = report.RepaymentGroups.Sum(g => g.DuplicateCount);

        report.Orphans = await FindOrphanRecordsAsync();
        report.OrphanRecords = report.Orphans.Count;

        report.BrokenForeignKeys = await CountBrokenForeignKeysAsync();

        report.MismatchedSlavePrimaries = await FindMismatchedSlavePrimariesAsync();
        report.DuplicateShiftDsmGroups = await FindDuplicateShiftDsmGroupsAsync();

        _cachedReport = report;

        _logger.Information(
            "Integrity scan complete. DsmDuplicates={D} DebitDuplicates={De} ExpenseDuplicates={Ex} RepaymentDuplicates={R} Orphans={O} BrokenFKs={B}",
            report.DuplicateDsmEntries, report.DuplicateDebitEntries, report.DuplicateExpenses,
            report.DuplicateRepayments, report.OrphanRecords, report.BrokenForeignKeys);

        return report;
    }

    public DataIntegrityReport? GetCachedReport() => _cachedReport;

    // ── Detection methods ─────────────────────────────────────────────────────

    public async Task<List<DsmEntryDuplicateGroup>> FindDuplicateDsmEntriesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            // Load all entries with full financial/operational navigations needed for completeness scoring
            var entries = await db.Set<DsmEntry>()
                .Include(e => e.Shift)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p!.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.NozzleReadings)
                .Include(e => e.Expenses)
                .Include(e => e.TestingEntries)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .OrderBy(e => e.CreatedAt)
                .ToListAsync();

            var auditedEntryIds = await LoadAuditedDsmEntryIdsAsync(db);
            var personalDebtorIdsWithRepayments = (await db.Set<DsmPersonalDebtorRepayment>()
                .AsNoTracking()
                .Select(r => r.DsmPersonalDebtorId)
                .Distinct()
                .ToListAsync()).ToHashSet();
            var slaveParentIds = entries
                .Where(e => e.ReconciledToPumpId.HasValue)
                .Select(e => e.ReconciledToPumpId!.Value)
                .ToHashSet();

            // Group by business key: ShiftId + PumpId + Primary/Slave role + DsmName (case-insensitive)
            var groups = entries
                .GroupBy(e => new
                {
                    e.ShiftId,
                    e.PumpId,
                    IsSlave = e.ReconciledToPumpId.HasValue,
                    DsmName = (e.DsmName ?? string.Empty).Trim().ToLowerInvariant()
                })
                .Where(g => g.Count() > 1 && (g.Any(e => e.PaymentCollection == null || !HasNonEmptyPayment(e) || e.NozzleReadings == null || e.NozzleReadings.Count == 0) || IsIdenticalNozzleReadings(g.ToList())))
                .ToList();

            var result = new List<DsmEntryDuplicateGroup>();
            foreach (var group in groups)
            {
                // Order strictly by business-data completeness FIRST, never blindly by CreatedAt.
                var ordered = group
                    .OrderByDescending(e => ScoreEntryCompleteness(e, auditedEntryIds, slaveParentIds, personalDebtorIdsWithRepayments))
                    .ThenBy(e => e.CreatedAt)
                    .ThenBy(e => e.DsmEntryId)
                    .ToList();

                var winner = ordered.First();
                var duplicates = ordered.Skip(1).ToList();

                var winnerScore = EvaluateEntrySignals(winner, auditedEntryIds, slaveParentIds, personalDebtorIdsWithRepayments);
                var conflictReasons = new List<string>();
                foreach (var dup in duplicates)
                {
                    var dupScore = EvaluateEntrySignals(dup, auditedEntryIds, slaveParentIds, personalDebtorIdsWithRepayments);
                    if (dupScore.HasAudit)
                        conflictReasons.Add($"Entry #{dup.DsmEntryId} has an approval audit record");
                    if (dupScore.HasRepayments)
                        conflictReasons.Add($"Entry #{dup.DsmEntryId} has personal debtor repayments");
                    if (dupScore.HasConnectedSlaves)
                        conflictReasons.Add($"Entry #{dup.DsmEntryId} has linked connected-pump slave entries");
                    if (winnerScore.HasNonEmptyPayment && dupScore.HasNonEmptyPayment &&
                        winnerScore.HasNozzles && dupScore.HasNozzles &&
                        !IsIdenticalNozzleReadings(new List<DsmEntry> { winner, dup }))
                    {
                        conflictReasons.Add($"Entry #{dup.DsmEntryId} also contains non-empty collections and distinct nozzle readings");
                    }
                    else if (!winnerScore.HasNonEmptyPayment && dupScore.HasNonEmptyPayment)
                    {
                        conflictReasons.Add($"Entry #{dup.DsmEntryId} contains collections while selected survivor #{winner.DsmEntryId} does not");
                    }
                }

                var primaryDup = duplicates.First();
                result.Add(new DsmEntryDuplicateGroup
                {
                    OriginalRecord = winner,
                    DuplicateRecords = duplicates,
                    Reason = "Same ShiftId + PumpId + DsmName (case-insensitive)",
                    IsAmbiguousConflict = conflictReasons.Count > 0,
                    AmbiguityReason = string.Join("; ", conflictReasons.Distinct()),
                    OriginalHasNonEmptyPayment = winnerScore.HasNonEmptyPayment,
                    OriginalTotalCollection = winner.TotalCollection,
                    OriginalNozzleCount = winner.NozzleReadings?.Count ?? 0,
                    DuplicateHasNonEmptyPayment = HasNonEmptyPayment(primaryDup),
                    DuplicateTotalCollection = primaryDup.TotalCollection
                });
            }

            _logger.Information("Found {Count} DsmEntry duplicate groups", result.Count);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate DsmEntries");
            return new List<DsmEntryDuplicateGroup>();
        }
    }

    internal static bool HasNonEmptyPayment(DsmEntry entry)
    {
        if (entry.TotalCollection > 0 || entry.TotalInDirect > 0 || entry.TotalCreditors > 0)
            return true;

        var pc = entry.PaymentCollection;
        if (pc == null) return false;

        if (pc.PhonePeMorning > 0 || pc.PhonePeDay > 0 || pc.PhonePeNight > 0 ||
            pc.PhonePeCardMorning > 0 || pc.PhonePeCardDay > 0 || pc.PhonePeCardNight > 0 ||
            pc.CreditCardMorning > 0 || pc.CreditCardDay > 0 || pc.CreditCardNight > 0 ||
            pc.PetroCardMorning > 0 || pc.PetroCardDay > 0 || pc.PetroCardNight > 0 ||
            pc.CashDeposit > 0 || pc.Others > 0 || pc.CollectionReduction > 0 ||
            !string.IsNullOrWhiteSpace(pc.DynamicItemsJson))
        {
            return true;
        }

        return pc.Items != null && pc.Items.Any(i => i.Amount > 0);
    }

    internal static async Task<HashSet<int>> LoadAuditedDsmEntryIdsAsync(DbContext db)
    {
        var ids = new HashSet<int>();
        var audits = await db.Set<DsmApprovalAudit>()
            .AsNoTracking()
            .Select(a => a.ApprovedDataJson)
            .ToListAsync();

        foreach (var json in audits)
        {
            if (string.IsNullOrWhiteSpace(json)) continue;
            var match = System.Text.RegularExpressions.Regex.Match(json, "\"DsmEntryId\"\\s*:\\s*(\\d+)");
            if (match.Success && int.TryParse(match.Groups[1].Value, out int parsedId) && parsedId > 0)
            {
                ids.Add(parsedId);
            }
        }
        return ids;
    }

    private static (bool HasAudit, bool HasNonEmptyPayment, bool HasNozzles, bool HasRepayments, bool HasConnectedSlaves, long Score)
        EvaluateEntrySignals(DsmEntry e, HashSet<int> auditedEntryIds, HashSet<int> slaveParentIds, HashSet<int> personalDebtorIdsWithRepayments)
    {
        bool hasAudit = auditedEntryIds.Contains(e.DsmEntryId);
        bool hasNonEmptyPayment = HasNonEmptyPayment(e);
        int nozzleCount = e.NozzleReadings?.Count ?? 0;
        bool hasNozzles = nozzleCount > 0;
        bool hasRepayments = e.PersonalDebtors?.Any(pd => personalDebtorIdsWithRepayments.Contains(pd.Id)) ?? false;
        bool hasConnectedSlaves = slaveParentIds.Contains(e.DsmEntryId);
        bool hasPaymentRow = e.PaymentCollection != null;
        bool hasSales = e.GrossSales > 0;

        int childRichness =
            (e.CashDenominations?.Count ?? 0) +
            (e.DebitEntries?.Count ?? 0) +
            (e.Expenses?.Count ?? 0) +
            (e.TestingEntries?.Count ?? 0) +
            (e.PersonalDebtors?.Count ?? 0) +
            (e.KhandharePetroleumEntries?.Count ?? 0) +
            (e.QrPayments?.Count ?? 0) +
            (e.PaymentCollection?.Items?.Count ?? 0);

        long score = 0;
        if (hasAudit) score += 100_000;
        if (hasNonEmptyPayment) score += 50_000;
        if (hasRepayments) score += 20_000;
        if (hasConnectedSlaves) score += 15_000;
        if (hasNozzles) score += 10_000;
        if (hasSales) score += 5_000;
        if (hasPaymentRow) score += 1_000;
        score += childRichness * 50L + nozzleCount * 10L;

        return (hasAudit, hasNonEmptyPayment, hasNozzles, hasRepayments, hasConnectedSlaves, score);
    }

    private static long ScoreEntryCompleteness(DsmEntry e, HashSet<int> auditedEntryIds, HashSet<int> slaveParentIds, HashSet<int> personalDebtorIdsWithRepayments)
        => EvaluateEntrySignals(e, auditedEntryIds, slaveParentIds, personalDebtorIdsWithRepayments).Score;

    public async Task<List<DebitEntryDuplicateGroup>> FindDuplicateDebitEntriesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var entries = await db.Set<DebitEntry>()
                .Include(d => d.DsmEntry)
                .Where(d => d.DsmEntryId > 0 && d.DsmEntry != null)
                .OrderBy(d => d.DebitId)
                .ToListAsync();

            // Group by parent DsmEntryId + normalized DebtorName + rounded Amount
            var groups = entries
                .GroupBy(d => new
                {
                    d.DsmEntryId,
                    DebtorName = (d.DebtorName ?? string.Empty).Trim().ToLowerInvariant(),
                    Amount = Math.Round(d.Amount, 2)
                })
                .Where(g => g.Count() > 1)
                .ToList();

            var result = new List<DebitEntryDuplicateGroup>();
            foreach (var group in groups)
            {
                var candidateList = group.ToList();
                var dsmEntry = candidateList.First().DsmEntry;

                // Lineage ordering for canonical record:
                // 1. Closest CreatedAt to parent DsmEntry.CreatedAt (original save batch)
                // 2. Earlier CreatedAt
                // 3. Lowest DebitId as deterministic tie-breaker
                var ordered = candidateList
                    .OrderBy(d => dsmEntry != null ? Math.Abs((d.CreatedAt - dsmEntry.CreatedAt).TotalSeconds) : double.MaxValue)
                    .ThenBy(d => d.CreatedAt)
                    .ThenBy(d => d.DebitId)
                    .ToList();

                var canonical = ordered.First();
                var confirmedDuplicates = new List<DebitEntry>();
                string matchReason = string.Empty;

                foreach (var candidate in ordered.Skip(1))
                {
                    bool isDuplicate = false;
                    string reason = string.Empty;

                    var slip1 = !string.IsNullOrWhiteSpace(canonical.SlipNumber)
                        ? canonical.SlipNumber.Trim()
                        : (canonical.ChequeNo ?? string.Empty).Trim();
                    var slip2 = !string.IsNullOrWhiteSpace(candidate.SlipNumber)
                        ? candidate.SlipNumber.Trim()
                        : (candidate.ChequeNo ?? string.Empty).Trim();

                    var veh1 = (canonical.VehicleNumber ?? string.Empty).Trim();
                    var veh2 = (candidate.VehicleNumber ?? string.Empty).Trim();

                    // If non-empty SlipNumbers exist on both, they must match (and if both carry non-empty VehicleNumber, vehicles must not conflict)
                    if (!string.IsNullOrEmpty(slip1) && !string.IsNullOrEmpty(slip2))
                    {
                        if (string.Equals(slip1, slip2, StringComparison.OrdinalIgnoreCase)
                            && (string.IsNullOrEmpty(veh1) || string.IsNullOrEmpty(veh2)
                                || string.Equals(veh1, veh2, StringComparison.OrdinalIgnoreCase)))
                        {
                            isDuplicate = true;
                            reason = $"Matching Slip '{slip1}'";
                        }
                    }
                    // If non-empty VehicleNumbers exist on both, they must match
                    else if (!string.IsNullOrEmpty(veh1) && !string.IsNullOrEmpty(veh2))
                    {
                        if (string.Equals(veh1, veh2, StringComparison.OrdinalIgnoreCase))
                        {
                            isDuplicate = true;
                            reason = $"Matching VehicleNumber '{veh1}'";
                        }
                    }
                    // If both SlipNumber and VehicleNumber are NULL/empty:
                    // NULL must NOT be treated as equality. Require lineage evidence (e.g. distinct timestamps / sync cycle)
                    else if (string.IsNullOrEmpty(slip1) && string.IsNullOrEmpty(slip2) &&
                             string.IsNullOrEmpty(veh1) && string.IsNullOrEmpty(veh2))
                    {
                        double timeDiff = Math.Abs((candidate.CreatedAt - canonical.CreatedAt).TotalSeconds);
                        if (timeDiff > 5.0)
                        {
                            isDuplicate = true;
                            reason = $"Lineage proof: creation timestamp differs by {timeDiff:F1}s from canonical DSM save";
                        }
                    }

                    if (isDuplicate)
                    {
                        confirmedDuplicates.Add(candidate);
                        if (string.IsNullOrEmpty(matchReason)) matchReason = reason;
                    }
                }

                if (confirmedDuplicates.Count > 0)
                {
                    result.Add(new DebitEntryDuplicateGroup
                    {
                        OriginalRecord = canonical,
                        DuplicateRecords = confirmedDuplicates,
                        Reason = matchReason
                    });
                }
            }

            _logger.Information("Found {Count} DebitEntry duplicate groups", result.Count);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate DebitEntries");
            return new List<DebitEntryDuplicateGroup>();
        }
    }

    public async Task<List<ExpenseDuplicateGroup>> FindDuplicateExpensesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var expenses = await db.Set<Expense>()
                .Include(e => e.DsmEntry)
                .Where(e => e.DsmEntryId.HasValue && e.DsmEntryId.Value > 0 && e.DsmEntry != null)
                .OrderBy(e => e.ExpenseId)
                .ToListAsync();

            // Group by parent DsmEntryId + normalized Description + rounded Amount
            var groups = expenses
                .GroupBy(e => new
                {
                    DsmEntryId = e.DsmEntryId!.Value,
                    Description = (e.Description ?? string.Empty).Trim().ToLowerInvariant(),
                    Amount = Math.Round(e.Amount, 2)
                })
                .Where(g => g.Count() > 1)
                .ToList();

            if (groups.Count == 0) return new List<ExpenseDuplicateGroup>();

            // Query SyncChangeLogs for lineage evidence
            var candidateExpenseIds = groups.SelectMany(g => g.Select(e => e.ExpenseId)).ToList();
            var logs = await db.Set<SyncChangeLog>()
                .Where(l => l.TableName == "Expenses" && candidateExpenseIds.Contains(l.RecordId) && l.Operation == "INSERT")
                .OrderBy(l => l.Id)
                .ToListAsync();
            var logsByExpenseId = logs.GroupBy(l => l.RecordId).ToDictionary(g => g.Key, g => g.First());

            var result = new List<ExpenseDuplicateGroup>();
            foreach (var group in groups)
            {
                var candidateList = group.ToList();
                var dsmEntry = candidateList.First().DsmEntry;

                // Lineage ordering for canonical record:
                // 1. Closest SyncChangeLog.CreatedAt to parent DsmEntry.CreatedAt
                // 2. Earlier SyncChangeLog.CreatedAt
                // 3. Lowest ExpenseId as deterministic tie-breaker
                var ordered = candidateList
                    .OrderBy(e =>
                    {
                        var log = logsByExpenseId.GetValueOrDefault(e.ExpenseId);
                        return (log != null && dsmEntry != null)
                            ? Math.Abs((log.CreatedAt - dsmEntry.CreatedAt).TotalSeconds)
                            : double.MaxValue;
                    })
                    .ThenBy(e => logsByExpenseId.GetValueOrDefault(e.ExpenseId)?.CreatedAt ?? DateTime.MaxValue)
                    .ThenBy(e => e.ExpenseId)
                    .ToList();

                var canonical = ordered.First();
                var canonicalLog = logsByExpenseId.GetValueOrDefault(canonical.ExpenseId);
                var confirmedDuplicates = new List<Expense>();
                string matchReason = string.Empty;

                foreach (var candidate in ordered.Skip(1))
                {
                    var candidateLog = logsByExpenseId.GetValueOrDefault(candidate.ExpenseId);
                    bool isDuplicate = false;
                    string reason = string.Empty;

                    if (canonicalLog != null && candidateLog != null)
                    {
                        double diff = Math.Abs((candidateLog.CreatedAt - canonicalLog.CreatedAt).TotalSeconds);
                        if (diff > 5.0)
                        {
                            isDuplicate = true;
                            reason = $"Proven synced duplicate: SyncChangeLogs differ by {diff:F1}s (Log #{canonicalLog.Id} vs #{candidateLog.Id})";
                        }
                    }

                    if (isDuplicate)
                    {
                        confirmedDuplicates.Add(candidate);
                        if (string.IsNullOrEmpty(matchReason)) matchReason = reason;
                    }
                }

                if (confirmedDuplicates.Count > 0)
                {
                    result.Add(new ExpenseDuplicateGroup
                    {
                        OriginalRecord = canonical,
                        DuplicateRecords = confirmedDuplicates,
                        Reason = matchReason
                    });
                }
            }

            _logger.Information("Found {Count} Expense duplicate groups", result.Count);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate Expenses");
            return new List<ExpenseDuplicateGroup>();
        }
    }

    public async Task<List<RepaymentDuplicateGroup>> FindDuplicateRepaymentsAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var repayments = await db.Set<CreditorRepayment>()
                .OrderBy(r => r.CreditorRepaymentId)
                .ToListAsync();

            var groups = repayments
                .GroupBy(r => new
                {
                    CreditorName = (r.CreditorName ?? string.Empty).Trim().ToLowerInvariant(),
                    RepaymentDate = r.RepaymentDate.Date,
                    r.Amount,
                    PaymentMode = (r.PaymentMode ?? string.Empty).Trim().ToLowerInvariant()
                })
                .Where(g => g.Count() > 1)
                .ToList();

            var result = new List<RepaymentDuplicateGroup>();
            foreach (var group in groups)
            {
                var ordered = group.OrderBy(r => r.CreditorRepaymentId).ToList();
                result.Add(new RepaymentDuplicateGroup
                {
                    OriginalRecord = ordered.First(),
                    DuplicateRecords = ordered.Skip(1).ToList(),
                    Reason = "Same CreditorName + RepaymentDate + Amount + PaymentMode"
                });
            }

            _logger.Information("Found {Count} CreditorRepayment duplicate groups", result.Count);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate CreditorRepayments");
            return new List<RepaymentDuplicateGroup>();
        }
    }

    public async Task<List<OrphanRecord>> FindOrphanRecordsAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var orphans = new List<OrphanRecord>();

            var validDsmEntryIdsList = await db.Set<DsmEntry>()
                .Select(e => e.DsmEntryId)
                .ToListAsync();
            var validDsmEntryIds = new HashSet<int>(validDsmEntryIdsList);

            // Orphan NozzleReadings
            var orphanNozzles = await db.Set<NozzleReading>()
                .Where(n => !validDsmEntryIds.Contains(n.DsmEntryId))
                .Select(n => n.NozzleReadingId)
                .ToListAsync();
            orphans.AddRange(orphanNozzles.Select(id => new OrphanRecord
            {
                EntityType = "NozzleReading",
                EntityId = id,
                Description = $"NozzleReading {id} has no parent DsmEntry"
            }));

            // Orphan DebitEntries
            var orphanDebits = await db.Set<DebitEntry>()
                .Where(d => !validDsmEntryIds.Contains(d.DsmEntryId))
                .Select(d => d.DebitId)
                .ToListAsync();
            orphans.AddRange(orphanDebits.Select(id => new OrphanRecord
            {
                EntityType = "DebitEntry",
                EntityId = id,
                Description = $"DebitEntry {id} has no parent DsmEntry"
            }));

            // Orphan Expenses
            var orphanExpenses = await db.Set<Expense>()
                .Where(e => e.DsmEntryId.HasValue && !validDsmEntryIds.Contains(e.DsmEntryId!.Value))
                .Select(e => e.ExpenseId)
                .ToListAsync();
            orphans.AddRange(orphanExpenses.Select(id => new OrphanRecord
            {
                EntityType = "Expense",
                EntityId = id,
                Description = $"Expense {id} references a non-existent DsmEntry"
            }));

            // Orphan CashDenominations
            var orphanCash = await db.Set<CashDenomination>()
                .Where(c => !validDsmEntryIds.Contains(c.DsmEntryId))
                .Select(c => c.CashDenomId)
                .ToListAsync();
            orphans.AddRange(orphanCash.Select(id => new OrphanRecord
            {
                EntityType = "CashDenomination",
                EntityId = id,
                Description = $"CashDenomination {id} has no parent DsmEntry"
            }));

            // Orphan PaymentCollections
            var orphanPayments = await db.Set<PaymentCollection>()
                .Where(p => !validDsmEntryIds.Contains(p.DsmEntryId))
                .Select(p => p.PaymentId)
                .ToListAsync();
            orphans.AddRange(orphanPayments.Select(id => new OrphanRecord
            {
                EntityType = "PaymentCollection",
                EntityId = id,
                Description = $"PaymentCollection {id} has no parent DsmEntry"
            }));

            _logger.Information("Found {Count} orphan records", orphans.Count);
            return orphans;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find orphan records");
            return new List<OrphanRecord>();
        }
    }

    public async Task<List<SlavePrimaryMismatchReportItem>> FindMismatchedSlavePrimariesAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var entries = await db.Set<DsmEntry>()
                .AsNoTracking()
                .Include(e => e.Shift)
                .ToListAsync();
            var byId = entries.ToDictionary(e => e.DsmEntryId);

            var results = new List<SlavePrimaryMismatchReportItem>();
            foreach (var slave in entries.Where(e => e.ReconciledToPumpId.HasValue).OrderByDescending(e => e.DsmEntryId))
            {
                var targetId = slave.ReconciledToPumpId!.Value;
                string? reason = null;
                DsmEntry? primary = null;

                if (targetId == slave.DsmEntryId)
                {
                    reason = "Self-reference (ReconciledToPumpId == own DsmEntryId)";
                }
                else if (targetId <= 0 || !byId.TryGetValue(targetId, out primary))
                {
                    reason = "Linked primary DsmEntry not found";
                }
                else if (primary.ReconciledToPumpId.HasValue)
                {
                    reason = $"Target #{targetId} is itself a slave (linked to #{primary.ReconciledToPumpId})";
                }
                else
                {
                    var reasons = new List<string>();
                    if (primary.ShiftId != slave.ShiftId)
                        reasons.Add($"ShiftId differs (slave={slave.ShiftId}, primary={primary.ShiftId})");
                    var slaveName = (slave.DsmName ?? string.Empty).Trim();
                    var primaryName = (primary.DsmName ?? string.Empty).Trim();
                    if (!string.Equals(slaveName, primaryName, StringComparison.OrdinalIgnoreCase))
                        reasons.Add($"DsmName differs (slave='{slaveName}', primary='{primaryName}')");

                    if (reasons.Count > 0)
                        reason = string.Join("; ", reasons);
                }

                if (reason != null)
                {
                    results.Add(new SlavePrimaryMismatchReportItem
                    {
                        SlaveDsmEntryId = slave.DsmEntryId,
                        SlaveShiftId = slave.ShiftId,
                        ShiftDate = slave.Shift?.ShiftDate,
                        ShiftType = slave.Shift?.ShiftType ?? string.Empty,
                        SlavePumpId = slave.PumpId,
                        SlaveDsmName = slave.DsmName ?? string.Empty,
                        ReconciledToPumpId = slave.ReconciledToPumpId,
                        PrimaryShiftId = primary?.ShiftId,
                        PrimaryPumpId = primary?.PumpId,
                        PrimaryDsmName = primary?.DsmName ?? "(missing)",
                        SlaveGrossSales = (double)slave.GrossSales,
                        MismatchReason = reason
                    });
                }
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find mismatched slave primaries");
            return new List<SlavePrimaryMismatchReportItem>();
        }
    }

    public async Task<List<DuplicateShiftDsmGroupReportItem>> FindDuplicateShiftDsmGroupsAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var entries = await db.Set<DsmEntry>()
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                .OrderBy(e => e.CreatedAt)
                .ThenBy(e => e.DsmEntryId)
                .ToListAsync();

            var groups = entries
                .GroupBy(e => new
                {
                    e.ShiftId,
                    DsmName = (e.DsmName ?? string.Empty).Trim().ToLowerInvariant(),
                    e.PumpId
                })
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Key.ShiftId)
                .ToList();

            var results = new List<DuplicateShiftDsmGroupReportItem>();
            foreach (var g in groups)
            {
                var ordered = g.OrderBy(e => e.CreatedAt).ThenBy(e => e.DsmEntryId).ToList();
                var first = ordered[0];
                bool readingsDiffer = !IsIdenticalNozzleReadings(ordered);
                int primaryCount = ordered.Count(e => !e.ReconciledToPumpId.HasValue);
                int slaveCount = ordered.Count(e => e.ReconciledToPumpId.HasValue);

                results.Add(new DuplicateShiftDsmGroupReportItem
                {
                    ShiftId = g.Key.ShiftId,
                    ShiftDate = first.Shift?.ShiftDate,
                    ShiftType = first.Shift?.ShiftType ?? string.Empty,
                    PumpId = g.Key.PumpId,
                    DsmName = (first.DsmName ?? string.Empty).Trim(),
                    EntryCount = ordered.Count,
                    EntryIds = ordered.Select(e => e.DsmEntryId).ToList(),
                    ReadingsDiffer = readingsDiffer,
                    RoleSummary = $"Primaries={primaryCount}, Slaves={slaveCount}",
                    Notes = readingsDiffer
                        ? "Nozzle readings/collections differ — review before manual resolution"
                        : "Identical nozzle readings"
                });
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate (ShiftId, DsmName, PumpId) groups");
            return new List<DuplicateShiftDsmGroupReportItem>();
        }
    }

    public async Task<ChildDuplicateScanResult> FindDuplicateChildRowsAsync()
    {
        var scan = new ChildDuplicateScanResult { ScannedAt = DateTime.Now };
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var allMappings = await db.Set<SyncIdMapping>().AsNoTracking().ToListAsync();
            var mappingLookup = allMappings
                .GroupBy(m => (m.TableName, m.LocalId))
                .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.Id).First().RemoteGuid);

            var allLogs = await db.Set<SyncChangeLog>().AsNoTracking()
                .Where(l => l.Operation != "DELETE")
                .OrderBy(l => l.Id)
                .ToListAsync();
            var machineLookup = allLogs
                .Where(l => !string.IsNullOrWhiteSpace(l.MachineId))
                .GroupBy(l => (l.TableName, l.RecordId))
                .ToDictionary(g => g.Key, g => g.Last().MachineId!.Trim());
            var insertLogTimeLookup = allLogs
                .Where(l => l.Operation == "INSERT")
                .GroupBy(l => (l.TableName, l.RecordId))
                .ToDictionary(g => g.Key, g => g.First().CreatedAt);

            string GetGuid(string table, int id, string? inlineGuid = null)
                => !string.IsNullOrWhiteSpace(inlineGuid)
                    ? inlineGuid.Trim()
                    : (mappingLookup.TryGetValue((table, id), out var mg) ? mg : "(unmapped)");

            string GetMachine(string table, int id)
                => machineLookup.TryGetValue((table, id), out var m) ? m : "(local/unknown)";

            // 1. DebitEntries across all debtors
            var debitGroups = await FindDuplicateDebitEntriesAsync();
            foreach (var g in debitGroups)
            {
                g.OriginalDetails = new ChildDuplicateRowDetail
                {
                    TableName = "DebitEntries",
                    EntityId = g.OriginalRecord.DebitId,
                    DsmEntryId = g.OriginalRecord.DsmEntryId,
                    PrimaryLabel = g.OriginalRecord.DebtorName,
                    SecondaryLabel = $"Slip: {(!string.IsNullOrWhiteSpace(g.OriginalRecord.SlipNumber) ? g.OriginalRecord.SlipNumber : g.OriginalRecord.ChequeNo) ?? "-"} | Veh: {g.OriginalRecord.VehicleNumber ?? "-"}",
                    Amount = g.OriginalRecord.Amount,
                    SyncGuid = GetGuid("DebitEntries", g.OriginalRecord.DebitId),
                    CreatedAt = g.OriginalRecord.CreatedAt,
                    MachineId = GetMachine("DebitEntries", g.OriginalRecord.DebitId),
                    Notes = "Canonical (kept)"
                };
                foreach (var dup in g.DuplicateRecords)
                {
                    g.DuplicateDetails.Add(new ChildDuplicateRowDetail
                    {
                        TableName = "DebitEntries",
                        EntityId = dup.DebitId,
                        DsmEntryId = dup.DsmEntryId,
                        PrimaryLabel = dup.DebtorName,
                        SecondaryLabel = $"Slip: {(!string.IsNullOrWhiteSpace(dup.SlipNumber) ? dup.SlipNumber : dup.ChequeNo) ?? "-"} | Veh: {dup.VehicleNumber ?? "-"}",
                        Amount = dup.Amount,
                        SyncGuid = GetGuid("DebitEntries", dup.DebitId),
                        CreatedAt = dup.CreatedAt,
                        MachineId = GetMachine("DebitEntries", dup.DebitId),
                        Notes = g.Reason
                    });
                }
            }
            scan.DebitGroups = debitGroups;
            scan.DebtorSummaries = debitGroups
                .GroupBy(g => (g.OriginalRecord.DebtorName ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new DebtorDuplicateSummaryItem
                {
                    DebtorName = g.Key,
                    GroupCount = g.Count(),
                    DuplicateRowCount = g.Sum(x => x.DuplicateCount),
                    TotalExtraAmount = g.Sum(x => x.TotalExtraAmount)
                })
                .OrderByDescending(s => s.TotalExtraAmount)
                .ToList();

            // 2. CashDenominations duplicate check (same DsmEntryId + CashType)
            var cashRows = await db.Set<CashDenomination>().AsNoTracking()
                .OrderBy(c => c.CashDenomId)
                .ToListAsync();
            foreach (var grp in cashRows.GroupBy(c => new { c.DsmEntryId, Type = (c.CashType ?? string.Empty).Trim().ToUpperInvariant() }).Where(g => g.Count() > 1))
            {
                var ordered = grp.OrderBy(c => c.CashDenomId).ToList();
                var orig = ordered[0];
                var dups = ordered.Skip(1).ToList();
                var cg = new CashDenomDuplicateGroup
                {
                    DsmEntryId = orig.DsmEntryId,
                    CashType = orig.CashType,
                    OriginalRecord = orig,
                    DuplicateRecords = dups,
                    Reason = $"Duplicate CashDenomination ({orig.CashType}) on DsmEntry #{orig.DsmEntryId}",
                    OriginalDetails = new ChildDuplicateRowDetail
                    {
                        TableName = "CashDenominations",
                        EntityId = orig.CashDenomId,
                        DsmEntryId = orig.DsmEntryId,
                        PrimaryLabel = orig.CashType,
                        Amount = orig.TotalAmount,
                        SyncGuid = GetGuid("CashDenominations", orig.CashDenomId),
                        CreatedAt = insertLogTimeLookup.TryGetValue(("CashDenominations", orig.CashDenomId), out var oct) ? oct : DateTime.MinValue,
                        MachineId = GetMachine("CashDenominations", orig.CashDenomId)
                    }
                };
                foreach (var d in dups)
                {
                    cg.DuplicateDetails.Add(new ChildDuplicateRowDetail
                    {
                        TableName = "CashDenominations",
                        EntityId = d.CashDenomId,
                        DsmEntryId = d.DsmEntryId,
                        PrimaryLabel = d.CashType,
                        Amount = d.TotalAmount,
                        SyncGuid = GetGuid("CashDenominations", d.CashDenomId),
                        CreatedAt = insertLogTimeLookup.TryGetValue(("CashDenominations", d.CashDenomId), out var dct) ? dct : DateTime.MinValue,
                        MachineId = GetMachine("CashDenominations", d.CashDenomId),
                        Notes = cg.Reason
                    });
                }
                scan.CashDenomGroups.Add(cg);
            }

            // 3. PaymentCollections duplicate check (same DsmEntryId)
            var pcRows = await db.Set<PaymentCollection>().AsNoTracking()
                .Include(p => p.Items)
                .OrderBy(p => p.PaymentId)
                .ToListAsync();
            foreach (var grp in pcRows.GroupBy(p => p.DsmEntryId).Where(g => g.Count() > 1))
            {
                var ordered = grp.OrderBy(p => p.PaymentId).ToList();
                var orig = ordered[0];
                var dups = ordered.Skip(1).ToList();
                double CalcPcTotal(PaymentCollection p) => p.TotalDigitalPayments + p.CashDeposit + p.Others - p.CollectionReduction;
                var pg = new PaymentCollectionDuplicateGroup
                {
                    DsmEntryId = orig.DsmEntryId,
                    OriginalRecord = orig,
                    DuplicateRecords = dups,
                    Reason = $"Duplicate PaymentCollection on DsmEntry #{orig.DsmEntryId}",
                    OriginalDetails = new ChildDuplicateRowDetail
                    {
                        TableName = "PaymentCollections",
                        EntityId = orig.PaymentId,
                        DsmEntryId = orig.DsmEntryId,
                        PrimaryLabel = $"PaymentCollection (DsmEntry #{orig.DsmEntryId})",
                        Amount = CalcPcTotal(orig),
                        SyncGuid = GetGuid("PaymentCollections", orig.PaymentId),
                        CreatedAt = insertLogTimeLookup.TryGetValue(("PaymentCollections", orig.PaymentId), out var opct) ? opct : DateTime.MinValue,
                        MachineId = GetMachine("PaymentCollections", orig.PaymentId)
                    }
                };
                foreach (var d in dups)
                {
                    pg.DuplicateDetails.Add(new ChildDuplicateRowDetail
                    {
                        TableName = "PaymentCollections",
                        EntityId = d.PaymentId,
                        DsmEntryId = d.DsmEntryId,
                        PrimaryLabel = $"PaymentCollection (DsmEntry #{d.DsmEntryId})",
                        Amount = CalcPcTotal(d),
                        SyncGuid = GetGuid("PaymentCollections", d.PaymentId),
                        CreatedAt = insertLogTimeLookup.TryGetValue(("PaymentCollections", d.PaymentId), out var dpct) ? dpct : DateTime.MinValue,
                        MachineId = GetMachine("PaymentCollections", d.PaymentId),
                        Notes = pg.Reason
                    });
                }
                scan.PaymentCollectionGroups.Add(pg);
            }

            // 4. Expenses (both proven synced duplicates AND un-proven repeats flagged "Possible legitimate repeat")
            var allExpenses = await db.Set<Expense>().AsNoTracking()
                .Include(e => e.DsmEntry)
                .Where(e => e.DsmEntryId.HasValue && e.DsmEntryId.Value > 0 && e.DsmEntry != null)
                .OrderBy(e => e.ExpenseId)
                .ToListAsync();
            foreach (var grp in allExpenses
                .GroupBy(e => new { DsmEntryId = e.DsmEntryId!.Value, Desc = (e.Description ?? string.Empty).Trim().ToLowerInvariant(), Amount = Math.Round(e.Amount, 2) })
                .Where(g => g.Count() > 1))
            {
                var ordered = grp.OrderBy(e => e.ExpenseId).ToList();
                var orig = ordered[0];
                var dups = ordered.Skip(1).ToList();
                DateTime origLogTime = insertLogTimeLookup.TryGetValue(("Expenses", orig.ExpenseId), out var ol) ? ol : (orig.DsmEntry?.CreatedAt ?? DateTime.MinValue);
                bool hasTimeDiff = dups.Any(d =>
                {
                    var dt = insertLogTimeLookup.TryGetValue(("Expenses", d.ExpenseId), out var dl) ? dl : (d.DsmEntry?.CreatedAt ?? origLogTime);
                    return Math.Abs((dt - origLogTime).TotalSeconds) > 5.0;
                });

                var eg = new ExpenseDuplicateGroup
                {
                    OriginalRecord = orig,
                    DuplicateRecords = dups,
                    IsPossibleLegitimateRepeat = !hasTimeDiff,
                    Reason = hasTimeDiff
                        ? "Proven synced duplicate (>5s between Expense log inserts)"
                        : "Possible legitimate repeat",
                    OriginalDetails = new ChildDuplicateRowDetail
                    {
                        TableName = "Expenses",
                        EntityId = orig.ExpenseId,
                        DsmEntryId = orig.DsmEntryId,
                        PrimaryLabel = orig.Description,
                        Amount = orig.Amount,
                        SyncGuid = GetGuid("Expenses", orig.ExpenseId),
                        CreatedAt = origLogTime,
                        MachineId = GetMachine("Expenses", orig.ExpenseId)
                    }
                };
                foreach (var d in dups)
                {
                    DateTime dTime = insertLogTimeLookup.TryGetValue(("Expenses", d.ExpenseId), out var dl) ? dl : (d.DsmEntry?.CreatedAt ?? origLogTime);
                    eg.DuplicateDetails.Add(new ChildDuplicateRowDetail
                    {
                        TableName = "Expenses",
                        EntityId = d.ExpenseId,
                        DsmEntryId = d.DsmEntryId,
                        PrimaryLabel = d.Description,
                        Amount = d.Amount,
                        SyncGuid = GetGuid("Expenses", d.ExpenseId),
                        CreatedAt = dTime,
                        MachineId = GetMachine("Expenses", d.ExpenseId),
                        IsPossibleLegitimateRepeat = !hasTimeDiff,
                        Notes = eg.Reason
                    });
                }
                scan.ExpenseGroups.Add(eg);
            }

            // 5. DsmPersonalDebtors duplicate check
            var pds = await db.Set<DsmPersonalDebtor>().AsNoTracking()
                .OrderBy(p => p.Id)
                .ToListAsync();
            foreach (var grp in pds
                .GroupBy(p => new
                {
                    p.DsmEntryId,
                    Date = p.Date.Date,
                    Dsm = (p.DsmName ?? string.Empty).Trim().ToLowerInvariant(),
                    Remarks = (p.Remarks ?? string.Empty).Trim().ToLowerInvariant(),
                    Amount = Math.Round(p.Amount, 2),
                    Method = (p.PaymentMethod ?? string.Empty).Trim().ToLowerInvariant()
                })
                .Where(g => g.Count() > 1))
            {
                var ordered = grp.OrderBy(p => p.Id).ToList();
                var orig = ordered[0];
                var dups = ordered.Skip(1).ToList();
                var pg = new PersonalDebtorDuplicateGroup
                {
                    DsmEntryId = orig.DsmEntryId,
                    DsmName = orig.DsmName,
                    OriginalRecord = orig,
                    DuplicateRecords = dups,
                    Reason = $"Duplicate DsmPersonalDebtor ({orig.DsmName}, ₹{orig.Amount:N2})",
                    OriginalDetails = new ChildDuplicateRowDetail
                    {
                        TableName = "DsmPersonalDebtors",
                        EntityId = orig.Id,
                        DsmEntryId = orig.DsmEntryId,
                        PrimaryLabel = orig.DsmName,
                        SecondaryLabel = orig.Remarks ?? "-",
                        Amount = orig.Amount,
                        SyncGuid = GetGuid("DsmPersonalDebtors", orig.Id, orig.SyncGuid),
                        CreatedAt = orig.CreatedAt,
                        MachineId = GetMachine("DsmPersonalDebtors", orig.Id)
                    }
                };
                foreach (var d in dups)
                {
                    pg.DuplicateDetails.Add(new ChildDuplicateRowDetail
                    {
                        TableName = "DsmPersonalDebtors",
                        EntityId = d.Id,
                        DsmEntryId = d.DsmEntryId,
                        PrimaryLabel = d.DsmName,
                        SecondaryLabel = d.Remarks ?? "-",
                        Amount = d.Amount,
                        SyncGuid = GetGuid("DsmPersonalDebtors", d.Id, d.SyncGuid),
                        CreatedAt = d.CreatedAt,
                        MachineId = GetMachine("DsmPersonalDebtors", d.Id),
                        Notes = pg.Reason
                    });
                }
                scan.PersonalDebtorGroups.Add(pg);
            }

            return scan;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to find duplicate child rows across all tables");
            return scan;
        }
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<int> CountBrokenForeignKeysAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = GetDbContext(scope);

            var validShiftIdsList = await db.Set<Shift>()
                .Select(s => s.ShiftId)
                .ToListAsync();
            var validShiftIds = new HashSet<int>(validShiftIdsList);

            // DsmEntries with invalid ShiftId
            var brokenDsm = await db.Set<DsmEntry>()
                .CountAsync(e => !validShiftIds.Contains(e.ShiftId));

            return brokenDsm;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to count broken foreign keys");
            return 0;
        }
    }

    internal static bool IsIdenticalNozzleReadings(List<DsmEntry> entries)
    {
        if (entries == null || entries.Count < 2) return false;
        for (int i = 0; i < entries.Count; i++)
        {
            for (int j = i + 1; j < entries.Count; j++)
            {
                var r1 = entries[i].NozzleReadings.OrderBy(n => n.NozzleNumber).ToList();
                var r2 = entries[j].NozzleReadings.OrderBy(n => n.NozzleNumber).ToList();
                if (r1.Count > 0 && r1.Count == r2.Count)
                {
                    bool match = true;
                    for (int k = 0; k < r1.Count; k++)
                    {
                        if (Math.Abs(r1[k].OpeningReading - r2[k].OpeningReading) > 0.01 ||
                            Math.Abs(r1[k].ClosingReading - r2[k].ClosingReading) > 0.01)
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
            }
        }
        return false;
    }

    private static DbContext GetDbContext(IServiceScope scope)
    {
        // Resolve via base DbContext (mapped in DI)
        return scope.ServiceProvider.GetRequiredService<DbContext>();
    }
}
