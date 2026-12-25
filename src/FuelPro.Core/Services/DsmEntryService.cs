using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FuelPro.Core.Services;

/// <summary>
/// Orchestrates complete DSM entry save/load with transactions.
/// </summary>
public class DsmEntryService
{
    public static event Action? DsmEntryChanged;
    public static void RaiseDsmEntryChanged() => DsmEntryChanged?.Invoke();

    public static event Action? PettyCashChanged;
    public static void RaisePettyCashChanged() => PettyCashChanged?.Invoke();

    public static event Action? InventoryChanged;
    public static void RaiseInventoryChanged() => InventoryChanged?.Invoke();

    public static event Action? DebtorChanged;
    public static void RaiseDebtorChanged() => DebtorChanged?.Invoke();

    public static event Action? DsmProfileChanged;
    public static event Action<string, string>? DsmProfileRenamed;
    public static event Action<string>? DsmProfileDeleted;

    public static void RaiseDsmProfileChanged() => DsmProfileChanged?.Invoke();
    public static void RaiseDsmProfileRenamed(string oldName, string newName)
    {
        DsmProfileRenamed?.Invoke(oldName, newName);
        DsmProfileChanged?.Invoke();
    }
    public static void RaiseDsmProfileDeleted(string dsmName)
    {
        DsmProfileDeleted?.Invoke(dsmName);
        DsmProfileChanged?.Invoke();
    }

    public static event Action? PayrollChanged;
    public static void RaisePayrollChanged() => PayrollChanged?.Invoke();

    public static event Action? FuelRatesChanged;
    public static void RaiseFuelRatesChanged()
    {
        FuelRatesChanged?.Invoke();
        SettingsChanged?.Invoke();
        StationConfigurationChanged?.Invoke();
    }

    public static event Action? SettingsChanged;
    public static void RaiseSettingsChanged() => SettingsChanged?.Invoke();

    public static event Action? StationConfigurationChanged;
    public static void RaiseStationConfigurationChanged() => StationConfigurationChanged?.Invoke();

    private readonly IDsmEntryRepository _dsmRepo;
    private readonly INozzleReadingRepository _nozzleRepo;
    private readonly IPaymentRepository _paymentRepo;
    private readonly IDebitEntryRepository _debitRepo;
    private readonly ITestingEntryRepository _testingRepo;
    private readonly IExpenseRepository _expenseRepo;
    private readonly ICashDenominationRepository _cashRepo;
    private readonly IShiftRepository _shiftRepo;
    private readonly ISettingsRepository _settingsRepo;
    private readonly IDsmCalculationService _dsmCalculationService;
    private readonly IDsmPersonalDebtorRepository _personalDebtorRepo;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger = Log.ForContext<DsmEntryService>();

    public DsmEntryService(
        IDsmEntryRepository dsmRepo,
        INozzleReadingRepository nozzleRepo,
        IPaymentRepository paymentRepo,
        IDebitEntryRepository debitRepo,
        ITestingEntryRepository testingRepo,
        IExpenseRepository expenseRepo,
        ICashDenominationRepository cashRepo,
        IShiftRepository shiftRepo,
        ISettingsRepository settingsRepo,
        IDsmCalculationService dsmCalculationService,
        IDsmPersonalDebtorRepository personalDebtorRepo,
        IServiceProvider serviceProvider)
    {
        _dsmRepo = dsmRepo;
        _nozzleRepo = nozzleRepo;
        _paymentRepo = paymentRepo;
        _debitRepo = debitRepo;
        _testingRepo = testingRepo;
        _expenseRepo = expenseRepo;
        _cashRepo = cashRepo;
        _shiftRepo = shiftRepo;
        _settingsRepo = settingsRepo;
        _dsmCalculationService = dsmCalculationService;
        _personalDebtorRepo = personalDebtorRepo;
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Saves a complete DSM entry with all child data.
    /// </summary>
    public async Task<Result<DsmEntry>> SaveCompleteEntryAsync(
        DateTime date, string shiftType, string dsmName, int pumpId,
        List<NozzleReading> nozzleReadings,
        PaymentCollection payment,
        List<DebitEntry> debits,
        List<TestingEntry> testingEntries,
        List<Expense> expenses,
        List<CashDenomination> cashDenominations,
        int? connectedPumpId = null,
        int? existingEntryId = null,
        string? startTime = null,
        string? endTime = null,
        List<DsmPersonalDebtor>? personalDebtors = null,
        List<KhandharePetroleumEntry>? khandharePetroleumEntries = null,
        List<DsmQrPaymentEntry>? qrPayments = null,
        IEnumerable<int>? connectedPumpIds = null,
        bool suppressChangeNotification = false,
        decimal productSales = 0m,
        decimal settledDebtorRepayments = 0m,
        IReadOnlyDictionary<int, double>? mobileSubmittedOpeningReadings = null,
        decimal oilSale = 0m,
        decimal defSale = 0m,
        bool? includeSettledRepaymentsInCollection = null)
    {
        var capCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanModifyOperationalData("Save DSM entry");
        if (capCheck != null && !capCheck.Success)
        {
            return Result<DsmEntry>.Fail(capCheck.Error);
        }

        var syncCoordinator = _serviceProvider.GetService<ISyncSaveCoordinator>();
        IAsyncDisposable? saveScope = null;
        try
        {
            if (syncCoordinator != null)
            {
                saveScope = await syncCoordinator.BeginSaveScopeAsync();
            }

            // Resolve a single compatible scoped DbContext so primary, child, recalculation,
            // connected slave entries, and orphan cleanups commit atomically in one transaction.
            using var txScope = _serviceProvider.CreateScope();
            var atomicContext = ResolveAtomicDbContext(txScope.ServiceProvider);
            if (atomicContext != null)
            {
                await using var tx = await atomicContext.Database.BeginTransactionAsync();
                try
                {
                    var txResult = await SaveCompleteEntryWithContextAsync(
                        atomicContext,
                        date, shiftType, dsmName, pumpId,
                        nozzleReadings, payment, debits, testingEntries, expenses, cashDenominations,
                        connectedPumpId, existingEntryId, startTime, endTime,
                        personalDebtors, khandharePetroleumEntries, qrPayments, connectedPumpIds,
                        productSales, settledDebtorRepayments, mobileSubmittedOpeningReadings,
                        oilSale, defSale, includeSettledRepaymentsInCollection);

                    if (!txResult.Success || txResult.Data == null)
                    {
                        await tx.RollbackAsync();
                        return txResult;
                    }

                    await tx.CommitAsync();

                    var committedId = txResult.Data.DsmEntryId;
                    var reloaded = await atomicContext.Set<DsmEntry>()
                        .AsNoTracking()
                        .Include(e => e.NozzleReadings)
                        .Include(e => e.PaymentCollection)
                            .ThenInclude(p => p!.Items)
                        .Include(e => e.DebitEntries)
                        .Include(e => e.TestingEntries)
                        .Include(e => e.Expenses)
                        .Include(e => e.CashDenominations)
                        .Include(e => e.PersonalDebtors)
                        .Include(e => e.KhandharePetroleumEntries)
                        .Include(e => e.QrPayments)
                        .Include(e => e.Shift)
                        .FirstOrDefaultAsync(e => e.DsmEntryId == committedId);

                    var committedEntry = reloaded ?? txResult.Data;
                    if (committedEntry.TestingEntries == null)
                    {
                        committedEntry.TestingEntries = testingEntries;
                    }

                    _logger.Information("DSM entry saved atomically: DsmEntryId={Id}, DsmName={DsmName}, Pump={PumpId}",
                        committedId, dsmName, pumpId);
                    if (!suppressChangeNotification)
                    {
                        RaiseDsmEntryChanged();
                    }
                    return Result<DsmEntry>.Ok(committedEntry);
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }

            // Fallback path for repository-mocked unit tests without an EF DbContext
            // 1. Resolve effective connected pumps with backward-compatible fallback
            List<int> effectiveConnectedPumps;
            var resolvedFromInput = PumpConnectionConfiguration.ResolveEffectiveConnectedPumpIds(connectedPumpId, null, connectedPumpIds)
                .Where(id => id != pumpId)
                .ToList();

            if (resolvedFromInput.Count > 0 || connectedPumpIds != null || (connectedPumpId.HasValue && connectedPumpId.Value > 0))
            {
                effectiveConnectedPumps = resolvedFromInput;
            }
            else
            {
                var stationConfigService = _serviceProvider.GetService<IStationConfigurationService>();
                if (stationConfigService != null)
                {
                    var config = await stationConfigService.GetPumpConnectionConfigurationAsync();
                    if (config != null && config.IsEnabled)
                    {
                        var grp = config.Groups.FirstOrDefault(g => g.PrimaryPumpId == pumpId);
                        effectiveConnectedPumps = grp != null
                            ? grp.ConnectedPumpIds.Where(id => id > 0 && id != pumpId).Distinct().ToList()
                            : new List<int>();
                    }
                    else
                    {
                        effectiveConnectedPumps = new List<int>();
                    }
                }
                else
                {
                    effectiveConnectedPumps = new List<int>();
                }
            }

            var allEffectivePumps = new List<int> { pumpId }.Concat(effectiveConnectedPumps).Distinct().ToList();

            // 2. Strict Upfront Validation (BEFORE ANY DB WRITE)
            // Duplicate nozzle reading check
            var duplicateNozzle = nozzleReadings
                .GroupBy(r => r.NozzleNumber)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicateNozzle != null)
            {
                return Result<DsmEntry>.Fail($"Duplicate nozzle reading found for Nozzle {duplicateNozzle.Key}.");
            }

            // Nozzle ownership validation - must belong to configured group and resolve to a valid physical pump
            foreach (var nr in nozzleReadings)
            {
                var nozzlePumpId = PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, date);
                if (nozzlePumpId <= 0)
                {
                    return Result<DsmEntry>.Fail($"Nozzle {nr.NozzleNumber} could not be resolved to a valid pump for date {date:yyyy-MM-dd}.");
                }
                if (!allEffectivePumps.Contains(nozzlePumpId))
                {
                    return Result<DsmEntry>.Fail($"Nozzle {nr.NozzleNumber} belongs to Pump {nozzlePumpId}, which is not part of connection group [{string.Join(", ", allEffectivePumps)}].");
                }
            }

            var capabilityCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanModifyOperationalData("Save DSM entry");
            if (capabilityCheck != null && !capabilityCheck.Success)
            {
                return Result<DsmEntry>.Fail(capabilityCheck.Error);
            }

            var openingPermissionError = await ValidateOpeningReadingEditPermissionAsync(
                null, date, shiftType, nozzleReadings, allEffectivePumps, existingEntryId, mobileSubmittedOpeningReadings);
            if (openingPermissionError != null)
            {
                return Result<DsmEntry>.Fail(openingPermissionError);
            }

            // Check shift lock
            var shiftResult = await _shiftRepo.GetOrCreateShiftAsync(date, shiftType);
            if (!shiftResult.Success) return Result<DsmEntry>.Fail(shiftResult.Error);
            var shift = shiftResult.Data!;

            if (shift.IsLocked)
                return Result<DsmEntry>.Fail("This shift is locked and cannot be edited.");

            // Pre-calculate nozzle readings SaleLitres and Amount in memory so they are available for gross sales calculations
            foreach (var nr in nozzleReadings)
            {
                nr.SaleLitres = nr.ClosingReading - nr.OpeningReading;
                nr.Amount = nr.SaleLitres * nr.Rate;
            }

            // Dynamic partitioning of nozzle readings by physical pump
            var readingsByPump = nozzleReadings
                .GroupBy(nr => PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, date))
                .ToDictionary(g => g.Key, g => g.ToList());

            var primaryReadings = readingsByPump.TryGetValue(pumpId, out var pr) ? pr : new List<NozzleReading>();

            // Create or update primary DSM entry
            var entry = new DsmEntry
            {
                DsmEntryId = existingEntryId ?? 0,
                ShiftId = shift.ShiftId,
                DsmName = dsmName,
                PumpId = pumpId,
                ConnectedPumpId = effectiveConnectedPumps.FirstOrDefault() > 0 ? effectiveConnectedPumps.FirstOrDefault() : null,
                ConnectedPumpIdsJson = effectiveConnectedPumps.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(effectiveConnectedPumps) : null,
                StartTime = startTime,
                EndTime = endTime,
                OilSale = oilSale,
                DefSale = defSale
            };

            var saveResult = await _dsmRepo.SaveEntryAsync(entry);
            if (!saveResult.Success) return saveResult;
            var savedEntry = saveResult.Data!;

            // Save all child data for primary entry
            var nozzleResult = await _nozzleRepo.SaveReadingsAsync(savedEntry.DsmEntryId, primaryReadings);
            if (!nozzleResult.Success) return Result<DsmEntry>.Fail(nozzleResult.Error);

            payment.DsmEntryId = savedEntry.DsmEntryId;
            var paymentResult = await _paymentRepo.SavePaymentAsync(payment);
            if (!paymentResult.Success) return Result<DsmEntry>.Fail(paymentResult.Error);

            var debitResult = await _debitRepo.SaveDebitsAsync(savedEntry.DsmEntryId, debits);
            if (!debitResult.Success) return Result<DsmEntry>.Fail(debitResult.Error);

            var testingResult = await _testingRepo.SaveTestingEntriesAsync(savedEntry.DsmEntryId, testingEntries);
            if (!testingResult.Success) return Result<DsmEntry>.Fail(testingResult.Error);

            var expenseResult = await _expenseRepo.SaveExpensesAsync(savedEntry.DsmEntryId, expenses);
            if (!expenseResult.Success) return Result<DsmEntry>.Fail(expenseResult.Error);

            var cashResult = await _cashRepo.SaveCashDenominationsAsync(savedEntry.DsmEntryId, cashDenominations);
            if (!cashResult.Success) return Result<DsmEntry>.Fail(cashResult.Error);

            if (personalDebtors != null)
            {
                var personalDebtorResult = await _personalDebtorRepo.SavePersonalDebtorsAsync(savedEntry.DsmEntryId, personalDebtors);
                if (!personalDebtorResult.Success) return Result<DsmEntry>.Fail(personalDebtorResult.Error);
            }

            // Save Khandhare Petroleum & Cross-DSM QR Entries in place by ID/SyncGuid + 1-to-1 signature fallback
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<DbContext>();
                await ChildCollectionReconciler.ReconcileKhandharePetroleumEntriesAsync(
                    dbContext, savedEntry.DsmEntryId, dsmName, shift.ShiftDate, khandharePetroleumEntries);
                await ChildCollectionReconciler.ReconcileQrPaymentEntriesAsync(
                    dbContext, savedEntry.DsmEntryId, dsmName, shift.ShiftDate, qrPayments);
                await dbContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to save child collections for DsmEntryId {DsmEntryId}", savedEntry.DsmEntryId);
            }

            // Re-load full entry and persist canonical totals.
            var fullResult = await _dsmRepo.GetFullEntryAsync(savedEntry.DsmEntryId);
            if (fullResult.Success && fullResult.Data != null)
            {
                bool isUnifiedCalculation = ResolveIsUnifiedCalculation(
                    includeSettledRepaymentsInCollection,
                    dsmName,
                    pumpId,
                    effectiveConnectedPumps,
                    shift.ShiftDate);
                decimal effectiveProductSales = isUnifiedCalculation ? 0m : productSales;

                var splitSettings = await ResolvePaymentSplitSettingsAsync(shiftType);
                var calcDto = ToCalculationDto(
                    fullResult.Data,
                    paymentFallback: payment,
                    debitsFallback: debits,
                    testingFallback: testingEntries,
                    expensesFallback: expenses,
                    cashFallback: cashDenominations,
                    personalDebtorsFallback: personalDebtors,
                    kpFallback: khandharePetroleumEntries,
                    qrFallback: qrPayments,
                    productSales: effectiveProductSales,
                    settledDebtorRepayments: settledDebtorRepayments,
                    splitSettings: splitSettings,
                    oilSale: oilSale,
                    defSale: defSale,
                    includeSettledDebtorRepaymentsInCollection: isUnifiedCalculation);

                var calc = _dsmCalculationService.Calculate(calcDto);
                var totalConnectedGross = (decimal)effectiveConnectedPumps
                    .Sum(slavePumpId => readingsByPump.TryGetValue(slavePumpId, out var sr) ? sr.Sum(x => x.Amount) : 0);

                var existingSlavesRes = await _dsmRepo.GetEntriesForShiftAsync(shift.ShiftId);
                var existingSlaves = existingSlavesRes.Success && existingSlavesRes.Data != null ? existingSlavesRes.Data : new List<DsmEntry>();
                var slaveTesting = (decimal)effectiveConnectedPumps.Sum(spId =>
                    existingSlaves.Where(e => e.PumpId == spId
                                           && e.ReconciledToPumpId.HasValue
                                           && (e.ReconciledToPumpId == savedEntry.DsmEntryId || e.ReconciledToPumpId == pumpId)
                                           && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                                           && e.TestingEntries != null)
                                  .SelectMany(e => e.TestingEntries)
                                  .Sum(t => t.Amount));
                var groupTesting = (fullResult.Data.TestingEntries?.Sum(t => (decimal)t.Amount) ?? 0m) + slaveTesting;

                bool hasExplicitPositiveCollections =
                    (payment != null && (payment.TotalDigitalPayments > 0 || payment.CashDeposit > 0 || payment.Others > 0)) ||
                    (debits != null && debits.Any(d => d.Amount > 0)) ||
                    (expenses != null && expenses.Any(e => e.Amount > 0)) ||
                    (cashDenominations != null && cashDenominations.Any(c => c.TotalAmount > 0)) ||
                    (qrPayments != null && qrPayments.Any(q => q.Amount > 0));

                bool isCalculationInputIncomplete = false;
                if (hasExplicitPositiveCollections && calc.TotalCollection == 0)
                {
                    isCalculationInputIncomplete = true;
                    _logger.Warning("Recalculation produced zero TotalCollection despite presence of positive child collection records for DsmEntryId {EntryId}. Overwrite of financial summaries prevented.", savedEntry.DsmEntryId);
                }
                else if (calc.TotalCollection == 0 && savedEntry.TotalCollection > 0 && !hasExplicitPositiveCollections &&
                         (debits?.Count > 0 || expenses?.Count > 0 || payment != null))
                {
                    isCalculationInputIncomplete = true;
                    _logger.Warning("Recalculation produced zero TotalCollection while existing entry has valid TotalCollection ({Existing}) for DsmEntryId {EntryId}. Overwrite of financial summaries prevented.", savedEntry.TotalCollection, savedEntry.DsmEntryId);
                }

                savedEntry.GrossSales = calc.GrossSales + totalConnectedGross;
                if (!isCalculationInputIncomplete)
                {
                    savedEntry.TotalInDirect = calc.TotalInDirect;
                    savedEntry.TotalCreditors = calc.TotalCreditors;
                    savedEntry.TotalCollection = calc.TotalCollection;
                }
                else
                {
                    _logger.Warning("Preserving existing financial summary values for DsmEntryId {EntryId}: TotalInDirect={Direct}, TotalCreditors={Creditors}, TotalCollection={Coll}",
                        savedEntry.DsmEntryId, savedEntry.TotalInDirect, savedEntry.TotalCreditors, savedEntry.TotalCollection);
                }

                var netGrossSales = savedEntry.GrossSales - groupTesting;
                var manualOilDef = isUnifiedCalculation ? (oilSale + defSale) : 0m;
                var salesLiability = netGrossSales + effectiveProductSales + manualOilDef;
                savedEntry.Mismatch = savedEntry.TotalCollection - (salesLiability + settledDebtorRepayments);
                savedEntry.OilSale = oilSale;
                savedEntry.DefSale = defSale;
                await _dsmRepo.SaveEntryAsync(savedEntry);

                // Automatic DSM Loss (Personal Debtor) handling based on shortage (no tolerance)
                try
                {
                    double totalShortage = savedEntry.Mismatch < -0.005m ? (double)Math.Abs(savedEntry.Mismatch) : 0;
                    double dsmLossAmount = totalShortage;
                    var currentPDsRes = await _personalDebtorRepo.GetByDsmEntryIdAsync(savedEntry.DsmEntryId);
                    var pdList = currentPDsRes.Success && currentPDsRes.Data != null ? currentPDsRes.Data : new List<DsmPersonalDebtor>();
                    bool pdChanged = false;

                    var shortageRows = pdList
                        .Where(p => p.Remarks != null && p.Remarks.Contains("Shortage", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(p => p.Id)
                        .ToList();
                    var existingShortage = shortageRows.FirstOrDefault();

                    // Remove any duplicate auto-shortage rows on the same entry
                    foreach (var extra in shortageRows.Skip(1))
                    {
                        pdList.Remove(extra);
                        pdChanged = true;
                    }

                    if (dsmLossAmount > 0.005)
                    {
                        if (existingShortage != null)
                        {
                            if (Math.Abs(existingShortage.Amount - dsmLossAmount) > 0.005)
                            {
                                existingShortage.Amount = dsmLossAmount;
                                pdChanged = true;
                            }
                        }
                        else
                        {
                            pdList.Add(new DsmPersonalDebtor
                            {
                                DsmEntryId = savedEntry.DsmEntryId,
                                DsmName = dsmName,
                                Date = shift.ShiftDate,
                                Time = DateTime.Now.ToString("hh:mm tt"),
                                Amount = dsmLossAmount,
                                Remarks = $"Auto Shift Shortage (Pump {pumpId}, Shift {shiftType})",
                                PaymentMethod = "Cash"
                            });
                            pdChanged = true;
                        }
                    }
                    else if (existingShortage != null)
                    {
                        pdList.Remove(existingShortage);
                        pdChanged = true;
                    }

                    if (pdChanged)
                    {
                        await _personalDebtorRepo.SavePersonalDebtorsAsync(savedEntry.DsmEntryId, pdList);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to auto-update DSM Personal Debtor shortage for DsmEntryId {DsmEntryId}", savedEntry.DsmEntryId);
                }
            }

            // Save slave DsmEntry for each connected pump
            var shiftEntriesResult = await _dsmRepo.GetEntriesForShiftAsync(shift.ShiftId);
            var shiftEntries = shiftEntriesResult.Success && shiftEntriesResult.Data != null ? shiftEntriesResult.Data : new List<DsmEntry>();
            var activeSlaveEntryIds = new HashSet<int>();

            foreach (var slavePumpId in effectiveConnectedPumps)
            {
                var existingSlaveEntry = shiftEntries.FirstOrDefault(e =>
                    savedEntry.DsmEntryId != 0
                    && e.ReconciledToPumpId == savedEntry.DsmEntryId
                    && e.PumpId == slavePumpId
                    && e.ShiftId == shift.ShiftId
                    && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

                var connectedEntry = new DsmEntry
                {
                    DsmEntryId = existingSlaveEntry?.DsmEntryId ?? 0,
                    ShiftId = shift.ShiftId,
                    DsmName = dsmName,
                    PumpId = slavePumpId,
                    ReconciledToPumpId = savedEntry.DsmEntryId,
                    StartTime = startTime,
                    EndTime = endTime
                };

                var saveConnResult = await _dsmRepo.SaveEntryAsync(connectedEntry);
                if (saveConnResult.Success)
                {
                    var savedConnectedEntry = saveConnResult.Data!;
                    activeSlaveEntryIds.Add(savedConnectedEntry.DsmEntryId);

                    var slaveReadings = readingsByPump.TryGetValue(slavePumpId, out var sr) ? sr : new List<NozzleReading>();
                    await _nozzleRepo.SaveReadingsAsync(savedConnectedEntry.DsmEntryId, slaveReadings);

                    var connPayment = new PaymentCollection { DsmEntryId = savedConnectedEntry.DsmEntryId };
                    await _paymentRepo.SavePaymentAsync(connPayment);

                    await _debitRepo.SaveDebitsAsync(savedConnectedEntry.DsmEntryId, new List<DebitEntry>());
                    await _testingRepo.SaveTestingEntriesAsync(savedConnectedEntry.DsmEntryId, new List<TestingEntry>());
                    await _expenseRepo.SaveExpensesAsync(savedConnectedEntry.DsmEntryId, new List<Expense>());
                    await _cashRepo.SaveCashDenominationsAsync(savedConnectedEntry.DsmEntryId, new List<CashDenomination>());

                    var connFullResult = await _dsmRepo.GetFullEntryAsync(savedConnectedEntry.DsmEntryId);
                    if (connFullResult.Success && connFullResult.Data != null)
                    {
                        var calc = _dsmCalculationService.Calculate(ToCalculationDto(connFullResult.Data));
                        savedConnectedEntry.GrossSales = calc.GrossSales;
                        savedConnectedEntry.TotalInDirect = 0m;
                        savedConnectedEntry.TotalCreditors = 0m;
                        savedConnectedEntry.TotalCollection = 0m;
                        savedConnectedEntry.Mismatch = 0m; // Connected entry mismatch is always 0 because collections are in primary
                        await _dsmRepo.SaveEntryAsync(savedConnectedEntry);
                    }
                }
            }

            // Remove orphaned slave entries (e.g. if edited connection group removed a previously attached pump)
            var orphanedSlaves = shiftEntries.Where(e =>
                savedEntry.DsmEntryId != 0
                && e.DsmEntryId != savedEntry.DsmEntryId
                && e.ShiftId == shift.ShiftId
                && e.ReconciledToPumpId.HasValue
                && (e.ReconciledToPumpId == savedEntry.DsmEntryId || (e.ReconciledToPumpId == pumpId && e.PumpId != pumpId))
                && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                && !activeSlaveEntryIds.Contains(e.DsmEntryId)
                && !effectiveConnectedPumps.Contains(e.PumpId)).ToList();

            if (orphanedSlaves.Count > 0)
            {
                try
                {
                    using var scope = _serviceProvider.CreateScope();
                    var dbContext = scope.ServiceProvider.GetRequiredService<DbContext>();
                    foreach (var orphan in orphanedSlaves)
                    {
                        var entryToDelete = await dbContext.Set<DsmEntry>()
                            .Include(e => e.NozzleReadings)
                            .Include(e => e.PaymentCollection)
                            .Include(e => e.DebitEntries)
                            .Include(e => e.TestingEntries)
                            .Include(e => e.Expenses)
                            .Include(e => e.CashDenominations)
                            .Include(e => e.PersonalDebtors)
                            .Include(e => e.KhandharePetroleumEntries)
                            .Include(e => e.QrPayments)
                            .FirstOrDefaultAsync(e => e.DsmEntryId == orphan.DsmEntryId);
                        if (entryToDelete != null)
                        {
                            dbContext.Set<DsmEntry>().Remove(entryToDelete);
                        }
                    }
                    await dbContext.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to clean up orphaned slave entries for DsmEntryId {DsmEntryId}", savedEntry.DsmEntryId);
                }
            }

            // Sync ConnectedPumpId and ConnectedPumpIdsJson for saved primary entry
            var finalShiftEntriesResult = await _dsmRepo.GetEntriesForShiftAsync(shift.ShiftId);
            if (finalShiftEntriesResult.Success && finalShiftEntriesResult.Data != null)
            {
                var finalEntries = finalShiftEntriesResult.Data;
                var firstEntry = finalEntries.FirstOrDefault(e => e.DsmEntryId == savedEntry.DsmEntryId);
                if (firstEntry != null)
                {
                    var targetConnId = effectiveConnectedPumps.FirstOrDefault() > 0 ? effectiveConnectedPumps.FirstOrDefault() : (int?)null;
                    var targetConnJson = effectiveConnectedPumps.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(effectiveConnectedPumps) : null;
                    if (firstEntry.ConnectedPumpId != targetConnId || firstEntry.ConnectedPumpIdsJson != targetConnJson)
                    {
                        firstEntry.ConnectedPumpId = targetConnId;
                        firstEntry.ConnectedPumpIdsJson = targetConnJson;
                        await _dsmRepo.SaveEntryAsync(firstEntry);
                    }
                }
            }

            _logger.Information("DSM entry saved successfully: {DsmName} Pump {PumpId} with {SlaveCount} slaves", dsmName, pumpId, effectiveConnectedPumps.Count);
            if (!suppressChangeNotification)
            {
                RaiseDsmEntryChanged();
            }

            var finalReload = await _dsmRepo.GetFullEntryAsync(savedEntry.DsmEntryId);
            var returnEntry = finalReload.Success && finalReload.Data != null ? finalReload.Data : savedEntry;
            if (returnEntry.TestingEntries == null)
            {
                returnEntry.TestingEntries = testingEntries;
            }
            return Result<DsmEntry>.Ok(returnEntry);
        }
        catch (DbUpdateException dbEx)
        {
            var innerMsg = dbEx.InnerException?.Message ?? dbEx.Message;
            _logger.Error(dbEx, "DbUpdateException saving DSM entry. Inner: {InnerMessage}", innerMsg);
            return Result<DsmEntry>.Fail($"Database save failed: {innerMsg}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save complete DSM entry");
            return Result<DsmEntry>.Fail($"Failed to save DSM entry: {ex.Message}");
        }
        finally
        {
            if (saveScope != null)
            {
                await saveScope.DisposeAsync();
            }
        }
    }

    private DbContext? ResolveAtomicDbContext(IServiceProvider scopedProvider)
    {
        var ctx = scopedProvider.GetService<DbContext>();
        if (ctx != null) return ctx;

        if (_dsmRepo is IDbContextAccessor accessor)
        {
            return scopedProvider.GetService(accessor.CurrentDbContext.GetType()) as DbContext;
        }

        return null;
    }

    /// <summary>
    /// Gets current fuel rates from settings.
    /// </summary>
    public async Task<(double hsdRate, double msIRate, double msIIRate, double cngRate)> GetCurrentRatesAsync()
    {
        var result = await _settingsRepo.GetSettingsAsync();
        if (result.Success && result.Data != null)
            return (result.Data.HsdRate, result.Data.MsIRate, result.Data.MsIIRate, result.Data.CngRate);
        return (90.35, 103.81, 103.81, 85.0);
    }

    /// <summary>
    /// Gets full dynamic fuel rates dictionary from settings.
    /// </summary>
    public async Task<Dictionary<string, double>> GetFuelRatesMapAsync()
    {
        var result = await _settingsRepo.GetSettingsAsync();
        if (result.Success && result.Data != null)
            return result.Data.FuelRates;
        return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["HSD - 20KL"] = 90.35,
            ["MS - 20KL"] = 103.81,
            ["HSD - 20KL II"] = 90.35,
            ["CNG"] = 85.0
        };
    }

    /// <summary>
    /// Gets all DSM entries for a shift as summary DTOs.
    /// </summary>
    public async Task<Result<List<DsmEntrySummaryDto>>> GetShiftEntrySummariesAsync(int shiftId)
    {
        try
        {
            var entriesResult = await _dsmRepo.GetEntriesForShiftAsync(shiftId);
            if (!entriesResult.Success) return Result<List<DsmEntrySummaryDto>>.Fail(entriesResult.Error);

            var allEntries = entriesResult.Data!;
            var primaryEntries = allEntries
                .Where(e => !e.ReconciledToPumpId.HasValue)
                .OrderBy(e => e.DsmEntryId)
                .ToList();
            var allSlaves = allEntries.Where(e => e.ReconciledToPumpId.HasValue).ToList();
            var usedSlaveIds = new HashSet<int>();
            var summaries = new List<DsmEntrySummaryDto>();

            DbContext? readDb = null;
            IServiceScope? readScope = null;
            List<CollectionTypeMaster>? collectionTypes = null;
            try
            {
                if (_serviceProvider != null)
                {
                    readScope = _serviceProvider.CreateScope();
                    readDb = ResolveAtomicDbContext(readScope.ServiceProvider);
                    var colSvc = readScope.ServiceProvider.GetService<ICollectionTypeService>();
                    if (colSvc != null)
                    {
                        collectionTypes = await colSvc.GetAllCollectionTypesAsync();
                    }
                }

                string? shiftType = primaryEntries.FirstOrDefault()?.Shift?.ShiftType ?? allEntries.FirstOrDefault()?.Shift?.ShiftType;
                if (string.IsNullOrWhiteSpace(shiftType) && readDb != null)
                {
                    shiftType = await readDb.Set<Shift>().AsNoTracking()
                        .Where(s => s.ShiftId == shiftId)
                        .Select(s => s.ShiftType)
                        .FirstOrDefaultAsync();
                }
                var splitSettings = await ResolvePaymentSplitSettingsAsync(shiftType, collectionTypes);

                static bool IsOperatorCompatible(string? a, string? b)
                {
                    var left = (a ?? string.Empty).Trim();
                    var right = (b ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return true;
                    return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
                }

                var allPrimaryIds = new HashSet<int>(primaryEntries.Select(p => p.DsmEntryId));
                var slavesByPrimaryId = primaryEntries.ToDictionary(p => p.DsmEntryId, _ => new List<DsmEntry>());

                // Pass 1: Assign explicit FK slaves (ReconciledToPumpId == primary.DsmEntryId) with operator compatibility
                foreach (var primary in primaryEntries)
                {
                    var explicitSlaves = allSlaves
                        .Where(e => !usedSlaveIds.Contains(e.DsmEntryId)
                                 && e.ReconciledToPumpId == primary.DsmEntryId
                                 && IsOperatorCompatible(e.DsmName, primary.DsmName))
                        .ToList();
                    foreach (var s in explicitSlaves)
                    {
                        usedSlaveIds.Add(s.DsmEntryId);
                        slavesByPrimaryId[primary.DsmEntryId].Add(s);
                    }
                }

                static bool IsStrictOperatorMatch(string? a, string? b)
                {
                    var left = (a ?? string.Empty).Trim();
                    var right = (b ?? string.Empty).Trim();
                    return !string.IsNullOrEmpty(left)
                        && !string.IsNullOrEmpty(right)
                        && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
                }

                // Pass 2: Fallback only for unclaimed slaves whose ReconciledToPumpId is not an active primary DsmEntryId
                // and that are not claimed by any other primary (never steal another DSM's or another primary's connected pump)
                foreach (var primary in primaryEntries)
                {
                    var primaryConnectedPumps = primary.GetEffectiveConnectedPumpIds();
                    var fallbackSlaves = allSlaves
                        .Where(e => !usedSlaveIds.Contains(e.DsmEntryId)
                                 && e.ReconciledToPumpId.HasValue
                                 && !allPrimaryIds.Contains(e.ReconciledToPumpId.Value)
                                 && IsStrictOperatorMatch(e.DsmName, primary.DsmName)
                                 && !primaryEntries.Any(other =>
                                     other.DsmEntryId != primary.DsmEntryId
                                     && IsOperatorCompatible(e.DsmName, other.DsmName)
                                     && (other.DsmEntryId == e.ReconciledToPumpId.Value
                                         || (other.PumpId == e.ReconciledToPumpId.Value && other.GetEffectiveConnectedPumpIds().Contains(e.PumpId))))
                                 && e.ReconciledToPumpId == primary.PumpId
                                 && (primaryConnectedPumps.Count == 0 || primaryConnectedPumps.Contains(e.PumpId)))
                        .OrderBy(e => e.ReconciledToPumpId == primary.PumpId ? 0 : 1)
                        .ThenBy(e => e.DsmEntryId)
                        .ToList();

                    foreach (var s in fallbackSlaves)
                    {
                        usedSlaveIds.Add(s.DsmEntryId);
                        slavesByPrimaryId[primary.DsmEntryId].Add(s);
                    }
                }

                var dbNozzleToPump = readDb != null
                    ? (await readDb.Set<PumpMapping>().AsNoTracking().ToListAsync())
                        .GroupBy(m => m.NozzleNumber)
                        .ToDictionary(g => g.Key, g => (g.FirstOrDefault(x => x.IsActive) ?? g.First()).PumpId)
                    : null;

                var shiftDateForNozzles = primaryEntries.FirstOrDefault()?.Shift?.ShiftDate;
                int sequenceCounter = 1;
                foreach (var primary in primaryEntries)
                {
                    var connectedSlaves = slavesByPrimaryId[primary.DsmEntryId];
                    var group = new List<DsmEntry> { primary };
                    group.AddRange(connectedSlaves);

                    var distinctNozzles = DsmEntryCalculationBuilder.CollectScopedDistinctNozzleReadings(group, shiftDateForNozzles, dbNozzleToPump);

                    decimal productSales = 0m;
                    decimal settledDebtorRepayments = 0m;
                    if (readDb != null)
                    {
                        var (oilTotal, defTotal) = await ResolveEntryOilDefTotalsAsync(readDb, primary.DsmEntryId, primary.ShiftId);
                        productSales = (decimal)(oilTotal + defTotal);
                        settledDebtorRepayments = (decimal)await ResolveEntrySettledDebtorRepaymentsAsync(readDb, primary, collectionTypes);
                    }

                    bool hasAnyChildRecords =
                        group.Any(e => (e.NozzleReadings != null && e.NozzleReadings.Count > 0)
                                    || e.PaymentCollection != null
                                    || (e.CashDenominations != null && e.CashDenominations.Count > 0)
                                    || (e.DebitEntries != null && e.DebitEntries.Count > 0)
                                    || (e.Expenses != null && e.Expenses.Count > 0)
                                    || (e.TestingEntries != null && e.TestingEntries.Count > 0)
                                    || (e.KhandharePetroleumEntries != null && e.KhandharePetroleumEntries.Count > 0)
                                    || (e.QrPayments != null && e.QrPayments.Count > 0))
                        || productSales > 0m
                        || settledDebtorRepayments > 0m;

                    double totalGrossSales;
                    double totalTesting;
                    double netSales;
                    double totalCollection;
                    double mismatch;

                    if (hasAnyChildRecords)
                    {
                        bool isUnifiedCalculation = ResolveIsUnifiedCalculation(
                            explicitFlag: null,
                            primary.DsmName,
                            primary.PumpId,
                            primary.GetEffectiveConnectedPumpIds(),
                            shiftDateForNozzles ?? primary.Shift?.ShiftDate);
                        decimal effectiveProductSales = isUnifiedCalculation ? 0m : productSales;

                        var calcDto = DsmEntryCalculationBuilder.FromEntryGroup(
                            group,
                            splitSettings: splitSettings,
                            productSales: effectiveProductSales,
                            settledDebtorRepayments: settledDebtorRepayments,
                            dbNozzleToPump: dbNozzleToPump,
                            oilSale: primary.OilSale,
                            defSale: primary.DefSale,
                            includeSettledDebtorRepaymentsInCollection: isUnifiedCalculation);

                        // Historical fallback for entries whose child nozzle rows are absent or zeroed while primary.GrossSales holds meter total
                        bool hasNonZeroNozzle = distinctNozzles.Any(n => n.Amount > 0 || n.ClosingReading > 0);
                        if (!hasNonZeroNozzle && primary.GrossSales > 0 && calcDto.NozzleReadings.Sum(r => r.Amount) == 0m)
                        {
                            calcDto.NozzleReadings = new List<NozzleReadingDto> { new() { Amount = primary.GrossSales } };
                        }

                        var calc = _dsmCalculationService.Calculate(calcDto);
                        totalGrossSales = (double)calc.GrossSales;
                        totalTesting = (double)calc.TotalTesting;
                        netSales = (double)calc.NetGrossSales;

                        // Preserve legacy summary-only totals ONLY if entry has no child collections yet still has stored summary amounts
                        bool hasExplicitChildCollections =
                            group.Any(e => e.PaymentCollection != null
                                        || (e.CashDenominations != null && e.CashDenominations.Count > 0)
                                        || (e.DebitEntries != null && e.DebitEntries.Count > 0)
                                        || (e.Expenses != null && e.Expenses.Count > 0)
                                        || (e.KhandharePetroleumEntries != null && e.KhandharePetroleumEntries.Count > 0)
                                        || (e.QrPayments != null && e.QrPayments.Count > 0))
                            || productSales > 0m
                            || settledDebtorRepayments > 0m;

                        if (!hasExplicitChildCollections && calc.TotalCollection == 0m && primary.TotalCollection > 0m)
                        {
                            totalCollection = (double)primary.TotalCollection;
                            mismatch = (double)primary.Mismatch;
                        }
                        else
                        {
                            totalCollection = (double)calc.TotalCollection;
                            mismatch = (double)calc.Mismatch;
                        }
                    }
                    else
                    {
                        // Historical summary-only row without any child collections or nozzles
                        totalGrossSales = (double)primary.GrossSales;
                        totalTesting = 0d;
                        netSales = (double)primary.NetGrossSales;
                        totalCollection = (double)primary.TotalCollection;
                        mismatch = (double)primary.Mismatch;
                    }

                    var configuredConnectedPumps = primary.GetEffectiveConnectedPumpIds();
                    bool hasGenuineConnectedNozzle = distinctNozzles.Any(n =>
                    {
                        int mappedPump = DsmEntryCalculationBuilder.ResolvePhysicalPumpId(n.NozzleNumber, primary.Shift?.ShiftDate ?? shiftDateForNozzles, dbNozzleToPump);
                        return mappedPump > 0 && mappedPump != primary.PumpId && configuredConnectedPumps.Contains(mappedPump);
                    });
                    bool preservePrimaryConnectedMeta = !string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson) || hasGenuineConnectedNozzle;

                    summaries.Add(new DsmEntrySummaryDto
                    {
                        SequenceNo = sequenceCounter++,
                        DsmEntryId = primary.DsmEntryId,
                        DsmName = primary.DsmName,
                        PumpId = primary.PumpId,
                        ConnectedPumpId = connectedSlaves.FirstOrDefault()?.PumpId
                            ?? (preservePrimaryConnectedMeta ? primary.ConnectedPumpId : null),
                        ConnectedPumpIdsJson = connectedSlaves.Count > 0
                            ? System.Text.Json.JsonSerializer.Serialize(connectedSlaves.Select(s => s.PumpId).Distinct())
                            : (preservePrimaryConnectedMeta ? primary.ConnectedPumpIdsJson : null),
                        ReconciledToPumpId = null,
                        GrossSales = totalGrossSales,
                        TestingAmount = totalTesting,
                        NetSales = netSales,
                        TotalPaymentIn = totalCollection,
                        Difference = mismatch,
                        CreatedAt = primary.CreatedAt
                    });
                }
            }
            finally
            {
                readScope?.Dispose();
            }

            return Result<List<DsmEntrySummaryDto>>.Ok(summaries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift entry summaries");
            return Result<List<DsmEntrySummaryDto>>.Fail($"Failed to load summaries: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets shift-level cumulative fuel type summaries (DSR) across all entries in the shift.
    /// </summary>
    public async Task<Result<List<FuelTypeReadingSummary>>> GetShiftFuelTypeSummariesAsync(int shiftId)
    {
        try
        {
            var entriesResult = await _dsmRepo.GetEntriesForShiftAsync(shiftId);
            if (!entriesResult.Success) return Result<List<FuelTypeReadingSummary>>.Fail(entriesResult.Error);

            var allEntries = entriesResult.Data!;
            // Group distinct nozzle readings across the shift by (PumpId, NozzleNumber) to avoid duplicate counting of connected pumps
            var distinctNozzles = allEntries
                .SelectMany(e => (e.NozzleReadings ?? new List<NozzleReading>())
                    .Select(n => new { Entry = e, Reading = n }))
                .GroupBy(x => new { x.Entry.PumpId, x.Reading.NozzleNumber })
                .Select(g => g.First().Reading)
                .ToList();

            var summaries = distinctNozzles
                .Where(n => !string.IsNullOrWhiteSpace(n.FuelType))
                .GroupBy(n => n.FuelType.Trim().ToUpperInvariant())
                .OrderBy(g => g.Key)
                .Select(g => new FuelTypeReadingSummary
                {
                    FuelType = g.First().FuelType,
                    NozzleCount = g.Count(),
                    TotalLitres = g.Sum(n => (double)n.SaleLitres),
                    Rate = g.FirstOrDefault(n => (double)n.Rate > 0)?.Rate ?? 0,
                    TotalAmount = g.Sum(n => (double)n.Amount)
                })
                .ToList();

            return Result<List<FuelTypeReadingSummary>>.Ok(summaries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift fuel type summaries");
            return Result<List<FuelTypeReadingSummary>>.Fail($"Failed to load fuel summaries: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets autocomplete DSM names from previous entries.
    /// </summary>
    public async Task<List<string>> GetDsmNameSuggestionsAsync()
    {
        var result = await _dsmRepo.GetDistinctDsmNamesAsync();
        return result.Success ? result.Data! : new List<string>();
    }

    private async Task<DsmPaymentSplitSettings> ResolvePaymentSplitSettingsAsync(
        string? shiftType,
        List<CollectionTypeMaster>? cachedTypes = null)
    {
        bool useMorningNight = true;
        var featureSvc = _serviceProvider?.GetService<IFeatureToggleService>();
        if (featureSvc != null)
        {
            useMorningNight = featureSvc.IsFeatureEnabled("Collection_UseMorningNight", true);
        }

        var types = cachedTypes;
        if (types == null)
        {
            var colSvc = _serviceProvider?.GetService<ICollectionTypeService>();
            if (colSvc != null)
            {
                types = await colSvc.GetAllCollectionTypesAsync();
            }
        }

        bool phNight = types?.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PHONEPE", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool ccNight = types?.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "CREDIT_CARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;
        bool pcNight = types?.FirstOrDefault(t => string.Equals(PaymentCollection.NormalizeCollectionTypeCode(t.Code), "PETROCARD", StringComparison.OrdinalIgnoreCase))?.EnableNight ?? true;

        return new DsmPaymentSplitSettings(shiftType ?? string.Empty, useMorningNight, phNight, ccNight, pcNight);
    }

    public static async Task<(double OilTotal, double DefTotal)> ResolveEntryOilDefTotalsAsync(
        DbContext db,
        int dsmEntryId,
        int shiftId)
    {
        int shiftPrimaryCount = await db.Set<DsmEntry>()
            .AsNoTracking()
            .CountAsync(e => e.ShiftId == shiftId && e.ReconciledToPumpId == null);

        var audit = dsmEntryId > 0
            ? await db.Set<DsmApprovalAudit>()
                .AsNoTracking()
                .Where(a => a.ApprovedDataJson.Contains($"\"DsmEntryId\":{dsmEntryId}")
                         || a.ApprovedDataJson.Contains($"\"DsmEntryId\": {dsmEntryId}"))
                .OrderByDescending(a => a.ApprovedAt)
                .FirstOrDefaultAsync()
            : null;

        if (shiftPrimaryCount <= 1)
        {
            var shiftLogs = await db.Set<OilDefDailyLog>()
                .AsNoTracking()
                .Include(o => o.Product)
                .Where(o => o.ShiftId == shiftId && o.SoldQuantity > 0)
                .ToListAsync();

            if (shiftLogs.Count > 0)
            {
                double oil = 0;
                double def = 0;
                foreach (var log in shiftLogs)
                {
                    string cat = log.Product?.Category ?? log.ProductType ?? "Oil";
                    double val = log.SalesValue;
                    if (string.Equals(cat, "DEF", StringComparison.OrdinalIgnoreCase))
                        def += val;
                    else
                        oil += val;
                }
                return (oil, def);
            }
        }

        if (audit != null)
        {
            var fromApproved = TryExtractOilDefTotalsFromJson(audit.ApprovedDataJson);
            if (fromApproved.HasSales)
            {
                return (fromApproved.OilTotal, fromApproved.DefTotal);
            }
            var fromOriginal = TryExtractOilDefTotalsFromJson(audit.OriginalDataJson);
            if (fromOriginal.HasSales)
            {
                return (fromOriginal.OilTotal, fromOriginal.DefTotal);
            }
        }

        return (0, 0);
    }

    public static (bool HasSales, double OilTotal, double DefTotal) TryExtractOilDefTotalsFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (false, 0, 0);
        try
        {
            var obj = Newtonsoft.Json.Linq.JObject.Parse(json);
            var arr = (obj["oilDefSales"] ?? obj["OilDefSales"]) as Newtonsoft.Json.Linq.JArray;
            if (arr == null || arr.Count == 0) return (false, 0, 0);

            double oil = 0;
            double def = 0;
            bool any = false;
            foreach (var item in arr)
            {
                double qty = (double?)(item["quantity"] ?? item["Quantity"]) ?? 0;
                if (qty <= 0) continue;
                double price = (double?)(item["price"] ?? item["Price"]) ?? 0;
                double total = (double?)(item["total"] ?? item["Total"]) ?? (qty * price);
                string cat = (string?)(item["category"] ?? item["Category"]) ?? "Oil";
                if (string.Equals(cat, "DEF", StringComparison.OrdinalIgnoreCase))
                    def += total;
                else
                    oil += total;
                any = true;
            }
            return (any, oil, def);
        }
        catch
        {
            return (false, 0, 0);
        }
    }

    public sealed record ResolvedEntryRepaymentRow(int CreditorRepaymentId, string DebtorName, double Amount, string PaymentMode, string? Notes);

    public static async Task<List<ResolvedEntryRepaymentRow>> ResolveEntryRepaymentRowsAsync(
        DbContext db,
        DsmEntry entry,
        DateTime? fallbackDate = null,
        string? fallbackShiftType = null)
    {
        var resolved = new List<ResolvedEntryRepaymentRow>();
        if (entry == null) return resolved;

        var audit = entry.DsmEntryId > 0
            ? await db.Set<DsmApprovalAudit>()
                .AsNoTracking()
                .Where(a => a.ApprovedDataJson.Contains($"\"DsmEntryId\":{entry.DsmEntryId}")
                         || a.ApprovedDataJson.Contains($"\"DsmEntryId\": {entry.DsmEntryId}"))
                .FirstOrDefaultAsync()
            : null;

        Guid? linkedSubId = audit?.SubmissionId;
        var shiftDate = entry.Shift?.ShiftDate.Date ?? (fallbackDate?.Date ?? entry.CreatedAt.Date);
        var shiftNum = entry.Shift?.ShiftType ?? fallbackShiftType ?? string.Empty;
        if (string.IsNullOrWhiteSpace(shiftNum) && entry.ShiftId > 0)
        {
            var sInfo = await db.Set<Shift>().AsNoTracking()
                .Where(s => s.ShiftId == entry.ShiftId)
                .Select(s => new { s.ShiftDate, s.ShiftType })
                .FirstOrDefaultAsync();
            if (sInfo != null)
            {
                shiftDate = sInfo.ShiftDate.Date;
                shiftNum = sInfo.ShiftType;
            }
        }

        var dsmTag = $"DSM: {entry.DsmName}";
        var existingDbReps = await db.Set<CreditorRepayment>()
            .AsNoTracking()
            .Where(r => (entry.DsmEntryId > 0 && r.ChequeNo != null && (r.ChequeNo.Contains($"[Entry:{entry.DsmEntryId}:") || r.ChequeNo.Contains($"[Entry:{entry.DsmEntryId}]")))
                     || (linkedSubId.HasValue && r.ChequeNo != null && (r.ChequeNo.Contains($"[Sub:{linkedSubId.Value:N}:") || r.ChequeNo.Contains($"[Sub:{linkedSubId.Value:N}]")))
                     || (r.RepaymentDate.Date == shiftDate && r.ShiftNumber == shiftNum && r.ChequeNo != null && r.ChequeNo.Contains(dsmTag)))
            .ToListAsync();

        var taggedDbReps = existingDbReps
            .Where(r => DsmRepaymentIdentityHelper.MatchesEntryAnyIndex(r.ChequeNo, entry.DsmEntryId)
                     || (linkedSubId.HasValue && DsmRepaymentIdentityHelper.MatchesSubmissionAnyIndex(r.ChequeNo, linkedSubId.Value)))
            .OrderBy(r => DsmRepaymentIdentityHelper.ExtractTagIndex(r.ChequeNo))
            .ThenBy(r => r.CreditorRepaymentId)
            .ToList();

        if (taggedDbReps.Count > 0)
        {
            foreach (var r in taggedDbReps)
            {
                resolved.Add(new ResolvedEntryRepaymentRow(
                    r.CreditorRepaymentId,
                    r.CreditorName,
                    r.Amount,
                    r.PaymentMode ?? "Cash",
                    DsmRepaymentIdentityHelper.ExtractUserNotes(r.ChequeNo, dsmTag)));
            }
        }
        else if (audit != null
              && !string.IsNullOrEmpty(audit.OriginalDataJson)
              && !(audit.Remarks?.Contains("[RepaymentsCleared]", StringComparison.Ordinal) ?? false))
        {
            var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<dynamic>(audit.OriginalDataJson);
            var repRawList = parsed?.debtorRepayments ?? parsed?.DebtorRepayments ?? parsed?.settlements;
            if (repRawList != null)
            {
                var matchedIds = new HashSet<int>();
                foreach (var rep in repRawList)
                {
                    string auditDebtorName = (rep.debtorName ?? rep.DebtorName ?? rep.customerName ?? rep.customer ?? string.Empty).ToString();
                    double auditAmount = Convert.ToDouble((object?)(rep.amount ?? rep.Amount ?? 0.0));
                    string auditPaymentMode = (rep.paymentMode ?? rep.PaymentMode ?? rep.mode ?? "Cash").ToString();
                    string auditNotes = (rep.notes ?? rep.Notes ?? string.Empty).ToString();

                    if (auditAmount > 0 && !string.IsNullOrWhiteSpace(auditDebtorName))
                    {
                        var dbMatch = existingDbReps.FirstOrDefault(r =>
                            !matchedIds.Contains(r.CreditorRepaymentId)
                            && !DsmRepaymentIdentityHelper.HasAnyOwnershipTag(r.ChequeNo)
                            && string.Equals(r.CreditorName, auditDebtorName.Trim(), StringComparison.OrdinalIgnoreCase)
                            && Math.Abs(r.Amount - auditAmount) < 0.01);

                        if (dbMatch != null)
                        {
                            matchedIds.Add(dbMatch.CreditorRepaymentId);
                            resolved.Add(new ResolvedEntryRepaymentRow(
                                dbMatch.CreditorRepaymentId,
                                dbMatch.CreditorName,
                                dbMatch.Amount,
                                dbMatch.PaymentMode ?? auditPaymentMode,
                                !string.IsNullOrWhiteSpace(auditNotes) ? auditNotes : DsmRepaymentIdentityHelper.ExtractUserNotes(dbMatch.ChequeNo, dsmTag)));
                        }
                        else if (existingDbReps.Count == 0)
                        {
                            resolved.Add(new ResolvedEntryRepaymentRow(0, auditDebtorName, auditAmount, auditPaymentMode, auditNotes));
                        }
                    }
                }
            }
        }

        if (resolved.Count == 0 && existingDbReps.Count > 0)
        {
            foreach (var r in existingDbReps.Where(r => !DsmRepaymentIdentityHelper.HasAnyOwnershipTag(r.ChequeNo)))
            {
                resolved.Add(new ResolvedEntryRepaymentRow(
                    r.CreditorRepaymentId,
                    r.CreditorName,
                    r.Amount,
                    r.PaymentMode ?? "Cash",
                    DsmRepaymentIdentityHelper.ExtractUserNotes(r.ChequeNo, dsmTag)));
            }
        }

        return resolved;
    }

    public static async Task<double> ResolveEntrySettledDebtorRepaymentsAsync(
        DbContext db,
        DsmEntry entry,
        IEnumerable<CollectionTypeMaster>? collectionTypes = null)
    {
        var rows = await ResolveEntryRepaymentRowsAsync(db, entry);
        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.DebtorName)
                     && r.Amount > 0
                     && DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode(r.PaymentMode, collectionTypes))
            .Sum(r => r.Amount);
    }

    private bool ResolveIsUnifiedCalculation(
        bool? explicitFlag,
        string? dsmName,
        int primaryPumpId,
        IReadOnlyCollection<int>? connectedPumpIds,
        DateTime? shiftDate)
    {
        if (explicitFlag.HasValue)
            return explicitFlag.Value;

        bool unifiedEnabled = _serviceProvider?.GetService<IFeatureToggleService>()?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;
        return DsmEntryCalculationBuilder.ResolveIsUnifiedCalculation(
            unifiedEnabled,
            dsmName,
            primaryPumpId,
            connectedPumpIds,
            shiftDate);
    }

    private static DsmEntryDto ToCalculationDto(
        DsmEntry entry,
        PaymentCollection? paymentFallback = null,
        List<DebitEntry>? debitsFallback = null,
        List<TestingEntry>? testingFallback = null,
        List<Expense>? expensesFallback = null,
        List<CashDenomination>? cashFallback = null,
        List<DsmPersonalDebtor>? personalDebtorsFallback = null,
        List<KhandharePetroleumEntry>? kpFallback = null,
        List<DsmQrPaymentEntry>? qrFallback = null,
        decimal productSales = 0m,
        decimal settledDebtorRepayments = 0m,
        DsmPaymentSplitSettings? splitSettings = null,
        decimal? oilSale = null,
        decimal? defSale = null,
        bool includeSettledDebtorRepaymentsInCollection = false)
    {
        return DsmEntryCalculationBuilder.FromEntryGroup(
            new[] { entry },
            splitSettings: splitSettings,
            paymentFallback: paymentFallback,
            debitsFallback: debitsFallback,
            testingFallback: testingFallback,
            expensesFallback: expensesFallback,
            cashFallback: cashFallback,
            kpFallback: kpFallback,
            qrFallback: qrFallback,
            productSales: productSales,
            settledDebtorRepayments: settledDebtorRepayments,
            oilSale: oilSale,
            defSale: defSale,
            includeSettledDebtorRepaymentsInCollection: includeSettledDebtorRepaymentsInCollection);
    }

    public async Task<Result> PropagateNozzleReadingsAsync(DateTime startDate, string startShiftType)
    {
        // Saved entries are finalized upon submission and must not be retroactively mutated.
        await Task.CompletedTask;
        return Result.Ok();
    }

    public async Task<Result<DsmEntry>> SaveCompleteEntryWithContextAsync(
        DbContext context,
        DateTime date, string shiftType, string dsmName, int pumpId,
        List<NozzleReading> nozzleReadings,
        PaymentCollection payment,
        List<DebitEntry> debits,
        List<TestingEntry> testingEntries,
        List<Expense> expenses,
        List<CashDenomination> cashDenominations,
        int? connectedPumpId = null,
        int? existingEntryId = null,
        string? startTime = null,
        string? endTime = null,
        List<DsmPersonalDebtor>? personalDebtors = null,
        List<KhandharePetroleumEntry>? khandharePetroleumEntries = null,
        List<DsmQrPaymentEntry>? qrPayments = null,
        IEnumerable<int>? connectedPumpIds = null,
        decimal productSales = 0m,
        decimal settledDebtorRepayments = 0m,
        IReadOnlyDictionary<int, double>? mobileSubmittedOpeningReadings = null,
        decimal oilSale = 0m,
        decimal defSale = 0m,
        bool? includeSettledRepaymentsInCollection = null)
    {
        try
        {
            // 1. Resolve effective connected pumps with backward-compatible fallback
            List<int> effectiveConnectedPumps;
            var resolvedFromInput = PumpConnectionConfiguration.ResolveEffectiveConnectedPumpIds(connectedPumpId, null, connectedPumpIds)
                .Where(id => id != pumpId)
                .ToList();

            if (resolvedFromInput.Count > 0 || connectedPumpIds != null || (connectedPumpId.HasValue && connectedPumpId.Value > 0))
            {
                effectiveConnectedPumps = resolvedFromInput;
            }
            else
            {
                var stationConfigService = _serviceProvider.GetService<IStationConfigurationService>();
                if (stationConfigService != null)
                {
                    var config = await stationConfigService.GetPumpConnectionConfigurationAsync();
                    if (config != null && config.IsEnabled)
                    {
                        var grp = config.Groups.FirstOrDefault(g => g.PrimaryPumpId == pumpId);
                        effectiveConnectedPumps = grp != null
                            ? grp.ConnectedPumpIds.Where(id => id > 0 && id != pumpId).Distinct().ToList()
                            : new List<int>();
                    }
                    else
                    {
                        effectiveConnectedPumps = new List<int>();
                    }
                }
                else
                {
                    effectiveConnectedPumps = new List<int>();
                }
            }

            var allEffectivePumps = new List<int> { pumpId }.Concat(effectiveConnectedPumps).Distinct().ToList();

            // 2. Strict Upfront Validation (BEFORE ANY DB WRITE)
            var duplicateNozzle = nozzleReadings
                .GroupBy(r => r.NozzleNumber)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicateNozzle != null)
            {
                return Result<DsmEntry>.Fail($"Duplicate nozzle reading found for Nozzle {duplicateNozzle.Key}.");
            }

            foreach (var nr in nozzleReadings)
            {
                var nozzlePumpId = PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, date);
                if (nozzlePumpId <= 0)
                {
                    return Result<DsmEntry>.Fail($"Nozzle {nr.NozzleNumber} could not be resolved to a valid pump for date {date:yyyy-MM-dd}.");
                }
                if (!allEffectivePumps.Contains(nozzlePumpId))
                {
                    return Result<DsmEntry>.Fail($"Nozzle {nr.NozzleNumber} belongs to Pump {nozzlePumpId}, which is not part of connection group [{string.Join(", ", allEffectivePumps)}].");
                }
            }

            var capabilityCheck = _serviceProvider?.GetService<IComputerCapabilityService>()?.EnsureCanModifyOperationalData("Save DSM entry");
            if (capabilityCheck != null && !capabilityCheck.Success)
            {
                return Result<DsmEntry>.Fail(capabilityCheck.Error);
            }

            var openingPermissionError = await ValidateOpeningReadingEditPermissionAsync(
                context, date, shiftType, nozzleReadings, allEffectivePumps, existingEntryId, mobileSubmittedOpeningReadings);
            if (openingPermissionError != null)
            {
                return Result<DsmEntry>.Fail(openingPermissionError);
            }

            var dateOnly = date.Date;
            var altShift = shiftType == "A" ? "I" : (shiftType == "B" ? "II" : (shiftType == "C" ? "III" : (shiftType == "I" ? "A" : (shiftType == "II" ? "B" : (shiftType == "III" ? "C" : shiftType)))));
            
            // Check/Get/Create Shift
            var shift = await context.Set<Shift>()
                .FirstOrDefaultAsync(s => s.ShiftDate == dateOnly && (s.ShiftType == shiftType || s.ShiftType == altShift));
            if (shift == null)
            {
                shift = new Shift
                {
                    ShiftDate = dateOnly,
                    ShiftType = shiftType,
                    IsLocked = false,
                    CreatedAt = DateTime.Now
                };
                context.Set<Shift>().Add(shift);
                try
                {
                    await context.SaveChangesAsync();
                }
                catch (Exception)
                {
                    shift = await context.Set<Shift>()
                        .FirstOrDefaultAsync(s => s.ShiftDate == dateOnly && (s.ShiftType == shiftType || s.ShiftType == altShift));
                    if (shift == null)
                        throw;
                }
            }

            if (shift.IsLocked)
                return Result<DsmEntry>.Fail("This shift is locked and cannot be edited.");

            // Pre-calculate nozzle readings SaleLitres and Amount
            foreach (var nr in nozzleReadings)
            {
                nr.SaleLitres = nr.ClosingReading - nr.OpeningReading;
                nr.Amount = nr.SaleLitres * nr.Rate;
            }

            // Dynamic partitioning of nozzle readings by physical pump
            var readingsByPump = nozzleReadings
                .GroupBy(nr => PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, date))
                .ToDictionary(g => g.Key, g => g.ToList());

            var primaryReadings = readingsByPump.TryGetValue(pumpId, out var pr) ? pr : new List<NozzleReading>();

            // Create or update primary DSM entry
            DsmEntry? entry = null;
            if (existingEntryId.HasValue && existingEntryId.Value != 0)
            {
                entry = await context.Set<DsmEntry>().FindAsync(existingEntryId.Value);
            }

            if (entry != null)
            {
                entry.ShiftId = shift.ShiftId;
                entry.DsmName = dsmName;
                entry.PumpId = pumpId;
                entry.ConnectedPumpId = effectiveConnectedPumps.FirstOrDefault() > 0 ? effectiveConnectedPumps.FirstOrDefault() : null;
                entry.ConnectedPumpIdsJson = effectiveConnectedPumps.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(effectiveConnectedPumps) : null;
                entry.StartTime = startTime;
                entry.EndTime = endTime;
                entry.OilSale = oilSale;
                entry.DefSale = defSale;
                entry.UpdatedAt = DateTime.Now;
            }
            else
            {
                var normalizedDsmName = (dsmName ?? string.Empty).Trim().ToLowerInvariant();
                var duplicatePrimary = await context.Set<DsmEntry>()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(e => e.ShiftId == shift.ShiftId
                        && e.PumpId == pumpId
                        && e.ReconciledToPumpId == null
                        && e.DsmName != null
                        && e.DsmName.Trim().ToLower() == normalizedDsmName);
                if (duplicatePrimary != null)
                {
                    return Result<DsmEntry>.Fail(
                        $"A DSM entry (#{duplicatePrimary.DsmEntryId}) already exists for '{dsmName}' on Pump {pumpId} ({shift.ShiftDate:dd-MMM-yyyy} Shift {shift.ShiftType}). Please edit the existing entry instead of creating a duplicate.");
                }

                entry = new DsmEntry
                {
                    ShiftId = shift.ShiftId,
                    DsmName = dsmName,
                    PumpId = pumpId,
                    ConnectedPumpId = effectiveConnectedPumps.FirstOrDefault() > 0 ? effectiveConnectedPumps.FirstOrDefault() : null,
                    ConnectedPumpIdsJson = effectiveConnectedPumps.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(effectiveConnectedPumps) : null,
                    StartTime = startTime,
                    EndTime = endTime,
                    OilSale = oilSale,
                    DefSale = defSale,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now
                };
                context.Set<DsmEntry>().Add(entry);
            }

            await context.SaveChangesAsync();
            var savedEntryId = entry.DsmEntryId;

            // Save nozzle readings in place so (DsmEntryId, NozzleNumber) identity and SyncGuid remain stable across edits
            await ReconcileNozzleReadingsAsync(context, savedEntryId, primaryReadings);

            // Save Payment Collection
            var existingPayment = await context.Set<PaymentCollection>().FirstOrDefaultAsync(p => p.DsmEntryId == savedEntryId);
            if (existingPayment != null)
            {
                existingPayment.PhonePeMorning = payment.PhonePeMorning;
                existingPayment.PhonePeNight = payment.PhonePeNight;
                existingPayment.PhonePeDay = payment.PhonePeDay;
                existingPayment.PhonePeCardMorning = payment.PhonePeCardMorning;
                existingPayment.PhonePeCardNight = payment.PhonePeCardNight;
                existingPayment.PhonePeCardDay = payment.PhonePeCardDay;
                existingPayment.CreditCardMorning = payment.CreditCardMorning;
                existingPayment.CreditCardNight = payment.CreditCardNight;
                existingPayment.CreditCardDay = payment.CreditCardDay;
                existingPayment.PetroCardMorning = payment.PetroCardMorning;
                existingPayment.PetroCardNight = payment.PetroCardNight;
                existingPayment.PetroCardDay = payment.PetroCardDay;
                existingPayment.CashDeposit = payment.CashDeposit;
                existingPayment.Others = payment.Others;
                existingPayment.CollectionReduction = payment.CollectionReduction;
                existingPayment.CollectionReductionRemark = payment.CollectionReductionRemark;

                existingPayment.CardTid = payment.CardTid;
                existingPayment.CardBatch = payment.CardBatch;
                existingPayment.PhonePeTid = payment.PhonePeTid;
                existingPayment.PhonePeBatch = payment.PhonePeBatch;
                existingPayment.PetroCardTid = payment.PetroCardTid;
                existingPayment.PetroCardBatch = payment.PetroCardBatch;
                existingPayment.PhonePeTidMorning = payment.PhonePeTidMorning;
                existingPayment.PhonePeBatchMorning = payment.PhonePeBatchMorning;
                existingPayment.PhonePeTidNight = payment.PhonePeTidNight;
                existingPayment.PhonePeBatchNight = payment.PhonePeBatchNight;
                existingPayment.CreditCardTidMorning = payment.CreditCardTidMorning;
                existingPayment.CreditCardBatchMorning = payment.CreditCardBatchMorning;
                existingPayment.CreditCardTidNight = payment.CreditCardTidNight;
                existingPayment.CreditCardBatchNight = payment.CreditCardBatchNight;
                existingPayment.PetroCardTidMorning = payment.PetroCardTidMorning;
                existingPayment.PetroCardBatchMorning = payment.PetroCardBatchMorning;
                existingPayment.PetroCardTidNight = payment.PetroCardTidNight;
                existingPayment.PetroCardBatchNight = payment.PetroCardBatchNight;
                var serializedJson = payment.Items != null && payment.Items.Count > 0
                    ? PaymentCollection.SerializeDynamicItemsJson(payment.Items)
                    : (string.IsNullOrWhiteSpace(payment.DynamicItemsJson) ? null : payment.DynamicItemsJson);
                existingPayment.DynamicItemsJson = serializedJson;
                payment.DynamicItemsJson = serializedJson;

                var existingItems = await context.Set<PaymentCollectionItem>()
                    .Where(i => i.PaymentId == existingPayment.PaymentId)
                    .OrderBy(i => i.Id)
                    .ToListAsync();
                PaymentCollection.ReconcileItems(
                    existingItems,
                    payment.Items,
                    existingPayment.PaymentId,
                    added =>
                    {
                        added.PaymentCollection = existingPayment;
                        context.Set<PaymentCollectionItem>().Add(added);
                    },
                    removed =>
                    {
                        context.Set<PaymentCollectionItem>().Remove(removed);
                    });
            }
            else
            {
                payment.DsmEntryId = savedEntryId;
                if (payment.Items != null && payment.Items.Count > 0)
                {
                    payment.DynamicItemsJson = PaymentCollection.SerializeDynamicItemsJson(payment.Items);
                }
                context.Set<PaymentCollection>().Add(payment);
            }

            // Save Debits in place by PK + 1-to-1 signature fallback so IDs & SyncGuids stay stable across edits
            await ChildCollectionReconciler.ReconcileDebitEntriesAsync(context, savedEntryId, debits);

            // Save Testing in place by FuelType to preserve TestingId & SyncGuid across edits
            await ReconcileTestingEntriesAsync(context, savedEntryId, testingEntries);

            // Save Expenses in place
            await ChildCollectionReconciler.ReconcileExpensesAsync(context, savedEntryId, expenses);

            // Save Cash Denominations in place so (DsmEntryId, CashType) unique identity
            // and SyncIdMappings GUIDs remain stable across edits.
            await ReconcileCashDenominationsAsync(context, savedEntryId, cashDenominations);

            // Save Personal Debtors in place when explicitly provided
            if (personalDebtors != null)
            {
                await ChildCollectionReconciler.ReconcilePersonalDebtorsAsync(
                    context, savedEntryId, dsmName, shift.ShiftDate, personalDebtors);
            }

            // Save Khandhare Petroleum Drawings in place
            await ChildCollectionReconciler.ReconcileKhandharePetroleumEntriesAsync(
                context, savedEntryId, dsmName, shift.ShiftDate, khandharePetroleumEntries);

            // Save Cross-DSM QR Payments in place
            await ChildCollectionReconciler.ReconcileQrPaymentEntriesAsync(
                context, savedEntryId, dsmName, shift.ShiftDate, qrPayments);

            await context.SaveChangesAsync();

            // Recalculate canonical totals for primary entry
            var fullEntry = await context.Set<DsmEntry>()
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.DsmEntryId == savedEntryId);

            var shiftEntries = await context.Set<DsmEntry>()
                .Include(e => e.TestingEntries)
                .Where(e => e.ShiftId == shift.ShiftId)
                .ToListAsync();

            if (fullEntry != null || entry != null)
            {
                var targetEntry = fullEntry ?? entry;
                var splitSettings = await ResolvePaymentSplitSettingsAsync(shiftType);
                bool isUnifiedCalculation = ResolveIsUnifiedCalculation(
                    includeSettledRepaymentsInCollection,
                    dsmName,
                    pumpId,
                    effectiveConnectedPumps,
                    shift.ShiftDate);
                decimal effectiveProductSales = isUnifiedCalculation ? 0m : productSales;

                var calcDto = ToCalculationDto(
                    targetEntry,
                    paymentFallback: payment,
                    debitsFallback: debits,
                    testingFallback: testingEntries,
                    expensesFallback: expenses,
                    cashFallback: cashDenominations,
                    personalDebtorsFallback: personalDebtors,
                    kpFallback: khandharePetroleumEntries,
                    qrFallback: qrPayments,
                    productSales: effectiveProductSales,
                    settledDebtorRepayments: settledDebtorRepayments,
                    splitSettings: splitSettings,
                    oilSale: oilSale,
                    defSale: defSale,
                    includeSettledDebtorRepaymentsInCollection: isUnifiedCalculation);

                var calc = _dsmCalculationService.Calculate(calcDto);
                var totalConnectedGross = (decimal)effectiveConnectedPumps
                    .Sum(slavePumpId => readingsByPump.TryGetValue(slavePumpId, out var sr) ? sr.Sum(x => x.Amount) : 0);

                var slaveTesting = (decimal)effectiveConnectedPumps.Sum(spId =>
                    shiftEntries.Where(e => e.PumpId == spId
                                         && e.ReconciledToPumpId.HasValue
                                         && (e.ReconciledToPumpId == savedEntryId || e.ReconciledToPumpId == pumpId)
                                         && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                                         && e.TestingEntries != null)
                                .SelectMany(e => e.TestingEntries)
                                .Sum(t => t.Amount));
                var groupTesting = ((fullEntry?.TestingEntries ?? testingEntries)?.Sum(t => (decimal)t.Amount) ?? 0m) + slaveTesting;

                var effectivePayment = fullEntry?.PaymentCollection ?? payment;
                var effectiveDebits = (fullEntry?.DebitEntries != null && fullEntry.DebitEntries.Count > 0 ? fullEntry.DebitEntries : debits)
                    ?.Where(d => !DebitEntry.IsChequeBounceCharge(d))
                    .ToList();
                var effectiveExpenses = (fullEntry?.Expenses != null && fullEntry.Expenses.Count > 0) ? fullEntry.Expenses : expenses;
                var effectiveCash = (fullEntry?.CashDenominations != null && fullEntry.CashDenominations.Count > 0) ? fullEntry.CashDenominations : cashDenominations;
                var effectiveQr = (fullEntry?.QrPayments != null && fullEntry.QrPayments.Count > 0) ? fullEntry.QrPayments : qrPayments;

                bool hasExplicitPositiveCollections =
                    (effectivePayment != null && (effectivePayment.TotalDigitalPayments > 0 || effectivePayment.CashDeposit > 0 || effectivePayment.Others > 0)) ||
                    (effectiveDebits != null && effectiveDebits.Any(d => d.Amount > 0)) ||
                    (effectiveExpenses != null && effectiveExpenses.Any(e => e.Amount > 0)) ||
                    (effectiveCash != null && effectiveCash.Any(c => c.TotalAmount > 0)) ||
                    (effectiveQr != null && effectiveQr.Any(q => q.Amount > 0));

                bool isCalculationInputIncomplete = false;
                if (hasExplicitPositiveCollections && calc.TotalCollection == 0)
                {
                    isCalculationInputIncomplete = true;
                    _logger.Warning("Recalculation produced zero TotalCollection despite presence of positive child collection records for DsmEntryId {EntryId}. Overwrite of financial summaries prevented.", entry.DsmEntryId);
                }
                else if (calc.TotalCollection == 0 && entry.TotalCollection > 0 && !hasExplicitPositiveCollections &&
                         (effectiveDebits?.Count > 0 || effectiveExpenses?.Count > 0 || effectivePayment != null))
                {
                    isCalculationInputIncomplete = true;
                    _logger.Warning("Recalculation produced zero TotalCollection while existing entry has valid TotalCollection ({Existing}) for DsmEntryId {EntryId}. Overwrite of financial summaries prevented.", entry.TotalCollection, entry.DsmEntryId);
                }

                entry.GrossSales = calc.GrossSales + totalConnectedGross;
                if (!isCalculationInputIncomplete)
                {
                    entry.TotalInDirect = calc.TotalInDirect;
                    entry.TotalCreditors = calc.TotalCreditors;
                    entry.TotalCollection = calc.TotalCollection;
                }
                else
                {
                    _logger.Warning("Preserving existing financial summary values for DsmEntryId {EntryId}: TotalInDirect={Direct}, TotalCreditors={Creditors}, TotalCollection={Coll}",
                        entry.DsmEntryId, entry.TotalInDirect, entry.TotalCreditors, entry.TotalCollection);
                }

                var netGrossSales = entry.GrossSales - groupTesting;
                var manualOilDef = isUnifiedCalculation ? (oilSale + defSale) : 0m;
                var salesLiability = netGrossSales + effectiveProductSales + manualOilDef;
                entry.Mismatch = entry.TotalCollection - (salesLiability + settledDebtorRepayments);
                entry.OilSale = oilSale;
                entry.DefSale = defSale;
                entry.UpdatedAt = DateTime.Now;

                // Automatic DSM Loss (Personal Debtor) handling based on shortage (no tolerance)
                double totalShortage = entry.Mismatch < -0.005m ? (double)Math.Abs(entry.Mismatch) : 0;
                double dsmLossAmount = totalShortage;
                var allTrackedAutoLosses = context.Set<DsmPersonalDebtor>().Local
                    .Where(p => p.DsmEntryId == savedEntryId && p.Remarks != null && p.Remarks.Contains("Shortage", StringComparison.OrdinalIgnoreCase))
                    .Union(await context.Set<DsmPersonalDebtor>()
                        .Where(p => p.DsmEntryId == savedEntryId && p.Remarks != null && p.Remarks.Contains("Shortage"))
                        .ToListAsync())
                    .GroupBy(p => p.Id)
                    .Select(g => g.First())
                    .OrderBy(p => p.Id)
                    .ToList();

                var existingAutoLoss = allTrackedAutoLosses.FirstOrDefault();
                foreach (var extraLoss in allTrackedAutoLosses.Skip(1))
                {
                    bool extraHasRepayments = extraLoss.Id > 0 && await context.Set<DsmPersonalDebtorRepayment>()
                        .AsNoTracking()
                        .AnyAsync(r => r.DsmPersonalDebtorId == extraLoss.Id);
                    if (!extraHasRepayments)
                    {
                        context.Set<DsmPersonalDebtor>().Remove(extraLoss);
                    }
                }

                if (dsmLossAmount > 0.005)
                {
                    if (existingAutoLoss == null)
                    {
                        var autoLoss = new DsmPersonalDebtor
                        {
                            DsmEntryId = savedEntryId,
                            DsmName = dsmName,
                            Date = shift.ShiftDate,
                            Time = DateTime.Now.ToString("hh:mm tt"),
                            Amount = dsmLossAmount,
                            Remarks = $"Auto Shift Shortage (Pump {pumpId}, Shift {shiftType})",
                            PaymentMethod = "Cash"
                        };
                        context.Set<DsmPersonalDebtor>().Add(autoLoss);
                    }
                    else
                    {
                        existingAutoLoss.Amount = dsmLossAmount;
                        context.Entry(existingAutoLoss).State = EntityState.Modified;
                    }
                }
                else if (existingAutoLoss != null)
                {
                    bool hasRepayments = existingAutoLoss.Id > 0 && await context.Set<DsmPersonalDebtorRepayment>()
                        .AsNoTracking()
                        .AnyAsync(r => r.DsmPersonalDebtorId == existingAutoLoss.Id);
                    if (!hasRepayments)
                    {
                        context.Set<DsmPersonalDebtor>().Remove(existingAutoLoss);
                    }
                }

                context.Entry(entry).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            // Save connected pump entries (slaves)
            shiftEntries = await context.Set<DsmEntry>()
                .Include(e => e.DebitEntries)
                .Include(e => e.Expenses)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                .Include(e => e.TestingEntries)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Where(e => e.ShiftId == shift.ShiftId)
                .ToListAsync();
            var activeSlaveEntryIds = new HashSet<int>();

            foreach (var slavePumpId in effectiveConnectedPumps)
            {
                var existingConnectedEntry = shiftEntries.FirstOrDefault(e =>
                    entry.DsmEntryId != 0
                    && e.ReconciledToPumpId == entry.DsmEntryId
                    && e.PumpId == slavePumpId
                    && e.ShiftId == shift.ShiftId
                    && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

                DsmEntry connectedEntry;
                if (existingConnectedEntry != null)
                {
                    existingConnectedEntry.ReconciledToPumpId = entry.DsmEntryId;
                    existingConnectedEntry.DsmName = dsmName;
                    existingConnectedEntry.StartTime = startTime;
                    existingConnectedEntry.EndTime = endTime;
                    existingConnectedEntry.OilSale = 0m;
                    existingConnectedEntry.DefSale = 0m;
                    existingConnectedEntry.UpdatedAt = DateTime.Now;
                    connectedEntry = existingConnectedEntry;
                }
                else
                {
                    connectedEntry = new DsmEntry
                    {
                        ShiftId = shift.ShiftId,
                        DsmName = dsmName,
                        PumpId = slavePumpId,
                        ReconciledToPumpId = entry.DsmEntryId,
                        StartTime = startTime,
                        EndTime = endTime,
                        OilSale = 0m,
                        DefSale = 0m,
                        CreatedAt = DateTime.Now,
                        UpdatedAt = DateTime.Now
                    };
                    context.Set<DsmEntry>().Add(connectedEntry);
                }

                await context.SaveChangesAsync();
                var savedConnEntryId = connectedEntry.DsmEntryId;
                activeSlaveEntryIds.Add(savedConnEntryId);

                // Save nozzle readings for connected pump in place
                var slaveReadings = readingsByPump.TryGetValue(slavePumpId, out var sr) ? sr : new List<NozzleReading>();
                await ReconcileNozzleReadingsAsync(context, savedConnEntryId, slaveReadings);

                // Save empty child tables for connected pump to avoid null refs
                var existingConnPayment = await context.Set<PaymentCollection>().FirstOrDefaultAsync(p => p.DsmEntryId == savedConnEntryId);
                if (existingConnPayment == null)
                {
                    context.Set<PaymentCollection>().Add(new PaymentCollection { DsmEntryId = savedConnEntryId });
                }
                
                var existingConnDebits = (await context.Set<DebitEntry>().Where(d => d.DsmEntryId == savedConnEntryId).ToListAsync())
                    .Where(d => !DebitEntry.IsChequeBounceCharge(d))
                    .ToList();
                context.Set<DebitEntry>().RemoveRange(existingConnDebits);
                await ReconcileTestingEntriesAsync(context, savedConnEntryId, new List<TestingEntry>());
                var existingConnExpenses = await context.Set<Expense>().Where(e => e.DsmEntryId == savedConnEntryId).ToListAsync();
                context.Set<Expense>().RemoveRange(existingConnExpenses);
                await ReconcileCashDenominationsAsync(context, savedConnEntryId, new List<CashDenomination>());

                await context.SaveChangesAsync();

                // Recalculate totals for connected entry
                var fullConnEntry = await context.Set<DsmEntry>()
                    .Include(e => e.NozzleReadings)
                    .Include(e => e.PaymentCollection)
                    .Include(e => e.DebitEntries)
                    .Include(e => e.TestingEntries)
                    .Include(e => e.Expenses)
                    .Include(e => e.CashDenominations)
                    .Include(e => e.PersonalDebtors)
                    .Include(e => e.KhandharePetroleumEntries)
                    .FirstOrDefaultAsync(e => e.DsmEntryId == savedConnEntryId);

                if (fullConnEntry != null)
                {
                    var calc = _dsmCalculationService.Calculate(ToCalculationDto(fullConnEntry));
                    connectedEntry.GrossSales = calc.GrossSales;
                    connectedEntry.TotalInDirect = 0m;
                    connectedEntry.TotalCreditors = 0m;
                    connectedEntry.TotalCollection = 0m;
                    connectedEntry.Mismatch = 0m;
                    connectedEntry.UpdatedAt = DateTime.Now;
                    context.Entry(connectedEntry).State = EntityState.Modified;
                    await context.SaveChangesAsync();
                }
            }

            // Remove orphaned slave entries (including legacy pump-ID linked slaves removed during edit)
            var orphanedSlaves = shiftEntries.Where(e =>
                entry.DsmEntryId != 0
                && e.DsmEntryId != entry.DsmEntryId
                && e.ShiftId == shift.ShiftId
                && e.ReconciledToPumpId.HasValue
                && (e.ReconciledToPumpId == entry.DsmEntryId || (e.ReconciledToPumpId == pumpId && e.PumpId != pumpId))
                && string.Equals((e.DsmName ?? string.Empty).Trim(), (dsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                && !activeSlaveEntryIds.Contains(e.DsmEntryId)
                && !effectiveConnectedPumps.Contains(e.PumpId)).ToList();

            if (orphanedSlaves.Count > 0)
            {
                context.Set<DsmEntry>().RemoveRange(orphanedSlaves);
                await context.SaveChangesAsync();
            }

            // Sync ConnectedPumpId and ConnectedPumpIdsJson on saved primary entry
            var targetConnId = effectiveConnectedPumps.FirstOrDefault() > 0 ? effectiveConnectedPumps.FirstOrDefault() : (int?)null;
            var targetConnJson = effectiveConnectedPumps.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(effectiveConnectedPumps) : null;
            if (entry.ConnectedPumpId != targetConnId || entry.ConnectedPumpIdsJson != targetConnJson)
            {
                entry.ConnectedPumpId = targetConnId;
                entry.ConnectedPumpIdsJson = targetConnJson;
                context.Entry(entry).State = EntityState.Modified;
                await context.SaveChangesAsync();
            }

            // Propagate nozzle readings downstream
            await PropagateNozzleReadingsWithContextAsync(context, date, shiftType);

            _logger.Information("DSM entry saved successfully via transaction context: {DsmName} Pump {PumpId} with {SlaveCount} slaves", dsmName, pumpId, effectiveConnectedPumps.Count);
            return Result<DsmEntry>.Ok(entry);
        }
        catch (DbUpdateException)
        {
            throw; // Let the caller catch and log with complete details!
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save complete DSM entry with context");
            return Result<DsmEntry>.Fail($"Failed to save DSM entry: {ex.Message}");
        }
    }

    public async Task<Result> PropagateNozzleReadingsWithContextAsync(DbContext context, DateTime startDate, string startShiftType)
    {
        // Saved entries are finalized upon submission and must not be retroactively mutated.
        await Task.CompletedTask;
        return Result.Ok();
    }

    /// <summary>
    /// Updates existing NozzleReading rows in place by NozzleNumber so cross-computer edits
    /// preserve local primary keys and SyncIdMappings without delete/insert churn or duplicates.
    /// </summary>
    public static async Task ReconcileNozzleReadingsAsync(
        DbContext context,
        int dsmEntryId,
        List<NozzleReading>? incoming)
    {
        var existing = await context.Set<NozzleReading>()
            .Where(r => r.DsmEntryId == dsmEntryId)
            .OrderBy(r => r.NozzleReadingId)
            .ToListAsync();

        var existingByNozzle = new Dictionary<int, NozzleReading>();
        var duplicateRows = new List<NozzleReading>();
        foreach (var row in existing)
        {
            if (!existingByNozzle.ContainsKey(row.NozzleNumber))
            {
                existingByNozzle[row.NozzleNumber] = row;
            }
            else
            {
                duplicateRows.Add(row);
            }
        }

        if (duplicateRows.Count > 0)
        {
            context.Set<NozzleReading>().RemoveRange(duplicateRows);
        }

        var normalizedIncoming = new Dictionary<int, NozzleReading>();
        if (incoming != null)
        {
            foreach (var item in incoming)
            {
                if (item.ClosingReading < item.OpeningReading)
                {
                    throw new ArgumentException("Closing cannot be less than opening");
                }
                normalizedIncoming[item.NozzleNumber] = item;
            }
        }

        foreach (var (nozzleNo, item) in normalizedIncoming)
        {
            item.SaleLitres = item.ClosingReading - item.OpeningReading;
            item.Amount = item.SaleLitres * item.Rate;

            if (existingByNozzle.TryGetValue(nozzleNo, out var match))
            {
                match.FuelType = item.FuelType;
                match.OpeningReading = item.OpeningReading;
                match.ClosingReading = item.ClosingReading;
                match.SaleLitres = item.SaleLitres;
                match.Rate = item.Rate;
                match.Amount = item.Amount;
                match.IsManualOpeningOverride = item.IsManualOpeningOverride;
                if (context.Entry(match).State == EntityState.Unchanged)
                {
                    context.Entry(match).State = EntityState.Modified;
                }
            }
            else
            {
                item.NozzleReadingId = 0;
                item.DsmEntryId = dsmEntryId;
                item.DsmEntry = null;
                context.Set<NozzleReading>().Add(item);
            }
        }

        foreach (var (nozzleNo, row) in existingByNozzle)
        {
            if (!normalizedIncoming.ContainsKey(nozzleNo))
            {
                context.Set<NozzleReading>().Remove(row);
            }
        }
    }

    private static async Task ReconcileTestingEntriesAsync(
        DbContext context,
        int dsmEntryId,
        List<TestingEntry>? incoming)
    {
        var existing = await context.Set<TestingEntry>()
            .Where(t => t.DsmEntryId == dsmEntryId)
            .OrderBy(t => t.TestingId)
            .ToListAsync();

        var existingByFuel = new Dictionary<string, TestingEntry>(StringComparer.OrdinalIgnoreCase);
        var duplicateRows = new List<TestingEntry>();
        foreach (var row in existing)
        {
            var key = (row.FuelType ?? string.Empty).Trim();
            if (!existingByFuel.ContainsKey(key))
            {
                existingByFuel[key] = row;
            }
            else
            {
                duplicateRows.Add(row);
            }
        }

        if (duplicateRows.Count > 0)
        {
            context.Set<TestingEntry>().RemoveRange(duplicateRows);
        }

        var normalizedIncoming = new Dictionary<string, TestingEntry>(StringComparer.OrdinalIgnoreCase);
        if (incoming != null)
        {
            foreach (var item in incoming)
            {
                var key = (item.FuelType ?? string.Empty).Trim();
                normalizedIncoming[key] = item;
            }
        }

        foreach (var (fuelKey, item) in normalizedIncoming)
        {
            if (existingByFuel.TryGetValue(fuelKey, out var match))
            {
                match.FuelType = item.FuelType;
                match.Litres = item.Litres;
                match.Rate = item.Rate;
                match.Amount = item.Amount;
                if (context.Entry(match).State == EntityState.Unchanged)
                {
                    context.Entry(match).State = EntityState.Modified;
                }
            }
            else
            {
                item.TestingId = 0;
                item.DsmEntryId = dsmEntryId;
                item.DsmEntry = null;
                context.Set<TestingEntry>().Add(item);
            }
        }

        foreach (var (fuelKey, row) in existingByFuel)
        {
            if (!normalizedIncoming.ContainsKey(fuelKey))
            {
                context.Set<TestingEntry>().Remove(row);
            }
        }
    }

    /// <summary>
    /// Updates existing CashDenomination rows in place by CashType so edits neither violate
    /// the UNIQUE (DsmEntryId, CashType) index nor churn SyncIdMappings via delete+reinsert.
    /// </summary>
    private static async Task ReconcileCashDenominationsAsync(
        DbContext context,
        int dsmEntryId,
        List<CashDenomination> incoming)
    {
        var existing = await context.Set<CashDenomination>()
            .Where(c => c.DsmEntryId == dsmEntryId)
            .OrderBy(c => c.CashDenomId)
            .ToListAsync();

        var existingByType = new Dictionary<string, CashDenomination>(StringComparer.OrdinalIgnoreCase);
        var duplicateRows = new List<CashDenomination>();
        foreach (var row in existing)
        {
            var key = (row.CashType ?? string.Empty).Trim();
            if (!existingByType.ContainsKey(key))
            {
                existingByType[key] = row;
            }
            else
            {
                duplicateRows.Add(row);
            }
        }

        if (duplicateRows.Count > 0)
        {
            context.Set<CashDenomination>().RemoveRange(duplicateRows);
        }

        var normalizedIncoming = new Dictionary<string, CashDenomination>(StringComparer.OrdinalIgnoreCase);
        if (incoming != null)
        {
            foreach (var item in incoming)
            {
                var key = (item.CashType ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(key)) continue;
                normalizedIncoming[key] = item;
            }
        }

        foreach (var (cashTypeKey, item) in normalizedIncoming)
        {
            item.DsmEntryId = dsmEntryId;
            item.DsmEntry = null;
            item.CashType = cashTypeKey;
            item.RecalculateTotal();

            if (existingByType.TryGetValue(cashTypeKey, out var match))
            {
                match.CashType = cashTypeKey;
                match.Denom500 = item.Denom500;
                match.Denom200 = item.Denom200;
                match.Denom100 = item.Denom100;
                match.Denom50 = item.Denom50;
                match.Denom20 = item.Denom20;
                match.Denom10 = item.Denom10;
                match.Coins = item.Coins;
                match.TotalAmount = item.TotalAmount;
                if (context.Entry(match).State == EntityState.Unchanged)
                {
                    context.Entry(match).State = EntityState.Modified;
                }
            }
            else
            {
                context.Set<CashDenomination>().Add(item);
            }
        }

        foreach (var (cashTypeKey, row) in existingByType)
        {
            if (!normalizedIncoming.ContainsKey(cashTypeKey))
            {
                context.Set<CashDenomination>().Remove(row);
            }
        }
    }

    private async Task<string?> ValidateOpeningReadingEditPermissionAsync(
        DbContext? context,
        DateTime date,
        string shiftType,
        IReadOnlyList<NozzleReading> nozzleReadings,
        IReadOnlyCollection<int> effectivePumpIds,
        int? existingEntryId,
        IReadOnlyDictionary<int, double>? mobileSubmittedOpeningReadings)
    {
        var authService = _serviceProvider?.GetService<AuthService>();
        if (authService?.CurrentUser != null && authService.CurrentUser.ParsedRole == UserRole.Unknown)
        {
            return "Permission denied: Unrecognized user role cannot modify nozzle Opening Readings.";
        }
        if (authService?.CurrentUser == null || authService.IsDeveloper || authService.IsOwner || !authService.IsManager)
        {
            return null;
        }

        var featureToggleService = _serviceProvider?.GetService<IFeatureToggleService>();
        bool managerAllowed = featureToggleService?.IsFeatureEnabled("Operations_AllowManagerEditOpeningReadings", defaultIfMissing: false) ?? false;
        if (managerAllowed)
        {
            return null;
        }

        const string deniedPrefix = "Permission denied: Editing nozzle Opening Readings is disabled for Manager users by Developer configuration.";

        if (existingEntryId.HasValue && existingEntryId.Value > 0)
        {
            var storedOpenings = new Dictionary<int, double>();
            if (context != null)
            {
                var relatedIds = await context.Set<DsmEntry>()
                    .AsNoTracking()
                    .Where(e => e.DsmEntryId == existingEntryId.Value || e.ReconciledToPumpId == existingEntryId.Value)
                    .Select(e => e.DsmEntryId)
                    .ToListAsync();
                if (relatedIds.Count > 0)
                {
                    var storedRows = await context.Set<NozzleReading>()
                        .AsNoTracking()
                        .Where(r => relatedIds.Contains(r.DsmEntryId))
                        .ToListAsync();
                    foreach (var sr in storedRows)
                    {
                        storedOpenings[sr.NozzleNumber] = sr.OpeningReading;
                    }
                }
            }
            else
            {
                var full = await _dsmRepo.GetFullEntryAsync(existingEntryId.Value);
                if (full.Success && full.Data?.NozzleReadings != null)
                {
                    foreach (var sr in full.Data.NozzleReadings)
                    {
                        storedOpenings[sr.NozzleNumber] = sr.OpeningReading;
                    }
                }
            }

            foreach (var nr in nozzleReadings)
            {
                if (storedOpenings.TryGetValue(nr.NozzleNumber, out var existingOpening))
                {
                    if (Math.Abs(nr.OpeningReading - existingOpening) > 0.0001)
                    {
                        return $"{deniedPrefix} (Nozzle {nr.NozzleNumber} opening {nr.OpeningReading:F2} differs from stored {existingOpening:F2}).";
                    }
                }
                else if (nr.IsManualOpeningOverride)
                {
                    return $"{deniedPrefix} (Manual opening override attempted on Nozzle {nr.NozzleNumber}).";
                }
            }

            return null;
        }

        if (mobileSubmittedOpeningReadings != null)
        {
            foreach (var nr in nozzleReadings)
            {
                if (mobileSubmittedOpeningReadings.TryGetValue(nr.NozzleNumber, out var submittedOpening))
                {
                    if (Math.Abs(nr.OpeningReading - submittedOpening) > 0.0001)
                    {
                        return $"{deniedPrefix} (Nozzle {nr.NozzleNumber} opening {nr.OpeningReading:F2} differs from mobile submission {submittedOpening:F2}).";
                    }
                }
                else if (nr.IsManualOpeningOverride)
                {
                    return $"{deniedPrefix} (Manual opening override attempted on Nozzle {nr.NozzleNumber}).";
                }
            }

            return null;
        }

        var expectedAutoOpenings = await ResolveExpectedAutoOpeningReadingsAsync(date, shiftType, effectivePumpIds);
        foreach (var nr in nozzleReadings)
        {
            if (nr.IsManualOpeningOverride)
            {
                return $"{deniedPrefix} (Manual opening override attempted on Nozzle {nr.NozzleNumber}).";
            }

            if (expectedAutoOpenings.TryGetValue(nr.NozzleNumber, out var expectedAuto) &&
                Math.Abs(nr.OpeningReading - expectedAuto) > 0.0001)
            {
                return $"{deniedPrefix} (Nozzle {nr.NozzleNumber} opening {nr.OpeningReading:F2} does not match expected continuity reading {expectedAuto:F2}).";
            }
        }

        return null;
    }

    private async Task<Dictionary<int, double>> ResolveExpectedAutoOpeningReadingsAsync(
        DateTime date,
        string shiftType,
        IReadOnlyCollection<int> effectivePumpIds)
    {
        var previousClosings = new Dictionary<int, double>();
        foreach (var pId in effectivePumpIds)
        {
            var prev = await _nozzleRepo.GetPreviousShiftClosingsAsync(date, shiftType, pId);
            if (prev.Success && prev.Data != null)
            {
                foreach (var kvp in prev.Data)
                {
                    previousClosings[kvp.Key] = kvp.Value;
                }
            }
        }

        try
        {
            var shiftRes = await _shiftRepo.GetShiftAsync(date, shiftType);
            if (shiftRes.Success && shiftRes.Data != null)
            {
                var sameShiftEntries = await _dsmRepo.GetEntriesForShiftAsync(shiftRes.Data.ShiftId);
                if (sameShiftEntries.Success && sameShiftEntries.Data != null)
                {
                    foreach (var e in sameShiftEntries.Data.OrderBy(x => x.CreatedAt).ThenBy(x => x.ReconciledToPumpId ?? x.DsmEntryId))
                    {
                        if (e.NozzleReadings == null) continue;
                        foreach (var nr in e.NozzleReadings)
                        {
                            if (nr.ClosingReading > 0)
                            {
                                previousClosings[nr.NozzleNumber] = nr.ClosingReading;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not inspect same-shift closings while checking opening-reading permission.");
        }

        var expected = new Dictionary<int, double>();
        try
        {
            var agsRepo = _serviceProvider?.GetService<IAgsImportRepository>();
            if (agsRepo != null)
            {
                var currentImportRes = await agsRepo.GetActiveShiftImportAsync(date, shiftType);
                var currentShiftImport = currentImportRes.Success ? currentImportRes.Data : null;
                var currentAgsReadings = currentShiftImport?.NozzleReadings?.ToDictionary(r => r.NozzleNumber, r => r);

                var (prevDate, prevShift) = await _nozzleRepo.ResolvePreviousShiftAsync(date, shiftType);
                FuelPro.Core.Models.AGS.AgsShiftImport? prevShiftImport = null;
                if (!string.IsNullOrWhiteSpace(prevShift))
                {
                    var prevImportRes = await agsRepo.GetActiveShiftImportAsync(prevDate, prevShift);
                    if (prevImportRes.Success)
                    {
                        prevShiftImport = prevImportRes.Data;
                    }
                }
                var prevAgsClosings = prevShiftImport?.NozzleReadings?.ToDictionary(r => r.NozzleNumber, r => r.ClosingReading)
                    ?? new Dictionary<int, double>();

                var allNozzles = previousClosings.Keys
                    .Concat(currentAgsReadings?.Keys ?? Enumerable.Empty<int>())
                    .Concat(prevAgsClosings.Keys)
                    .Distinct();

                foreach (var n in allNozzles)
                {
                    double? opening = null;
                    if (previousClosings.TryGetValue(n, out var prevDsm) && prevDsm > 0)
                    {
                        opening = prevDsm;
                        if (currentAgsReadings != null && currentAgsReadings.TryGetValue(n, out var curAgs) && curAgs.OpeningReading > opening)
                        {
                            opening = curAgs.OpeningReading;
                        }
                        else if (prevAgsClosings.TryGetValue(n, out var prevAgs) && prevAgs > opening)
                        {
                            opening = prevAgs;
                        }
                    }
                    else if (currentAgsReadings != null && currentAgsReadings.TryGetValue(n, out var curAgs) && curAgs.OpeningReading > 0)
                    {
                        opening = curAgs.OpeningReading;
                    }
                    else if (prevAgsClosings.TryGetValue(n, out var prevAgs) && prevAgs > 0)
                    {
                        opening = prevAgs;
                    }

                    if (opening.HasValue)
                    {
                        expected[n] = opening.Value;
                    }
                }
                return expected;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not inspect AGS imports while checking opening-reading permission.");
        }

        foreach (var kvp in previousClosings)
        {
            if (kvp.Value > 0)
            {
                expected[kvp.Key] = kvp.Value;
            }
        }
        return expected;
    }
}


