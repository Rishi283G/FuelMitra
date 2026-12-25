using System;
using System.Collections.Generic;
using System.Linq;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;

namespace FuelPro.Core.Services;

/// <summary>
/// Shift-split flags controlling whether Shift A Night payment slots are active in calculation.
/// </summary>
public readonly record struct DsmPaymentSplitSettings(
    string ShiftType,
    bool IsMorningNightSplitEnabled,
    bool PhonePeEnableNight = true,
    bool CreditCardEnableNight = true,
    bool PetroCardEnableNight = true)
{
    public static DsmPaymentSplitSettings UnsplitOrAllSlots { get; } = new(string.Empty, true, true, true, true);
}

/// <summary>
/// Normalized, lossless calculation inputs shared identically by DSM Entry ViewModel and DsmEntryService
/// (Save, View Shift Entries summaries, and slave recalculation) so every screen feeds the exact same
/// DsmEntryDto into IDsmCalculationService.Calculate without duplicating financial formulas.
/// </summary>
public sealed class DsmCalculationInputs
{
    public int DsmEntryId { get; init; }
    public List<NozzleReadingDto> NozzleReadings { get; init; } = new();
    public List<TestingEntryDto> TestingEntries { get; init; } = new();
    public List<DebitEntryDto> DebitEntries { get; init; } = new();
    public List<ExpenseDto> Expenses { get; init; } = new();

    public decimal PurePhonePeScalar { get; init; }
    public decimal PhonePeCardScalar { get; init; }
    public decimal QrPaymentsTotal { get; init; }
    public decimal PhonePeTidTotal { get; init; }
    public decimal PhonePeOtpTotal { get; init; }
    public bool IsPhonePeTidOrOtp { get; init; }

    public decimal CreditCardScalar { get; init; }
    public decimal CreditCardTidTotal { get; init; }
    public decimal CreditCardOtpTotal { get; init; }
    public bool IsCreditCardTidOrOtp { get; init; }

    public decimal PetroCardScalar { get; init; }
    public decimal PetroCardTidTotal { get; init; }
    public decimal PetroCardOtpTotal { get; init; }
    public bool IsPetroCardTidOrOtp { get; init; }

    public decimal CashDeposit { get; init; }
    public decimal PhysicalCash { get; init; }
    public decimal Cash3 { get; init; }
    public decimal DynamicPayments { get; init; }
    public decimal Others { get; init; }
    public decimal CollectionReduction { get; init; }
    public string? CollectionReductionRemark { get; init; }

    public decimal ProductSales { get; init; }
    public decimal OilSale { get; init; }
    public decimal DefSale { get; init; }
    public decimal SettledDebtorRepayments { get; init; }
    public bool IncludeSettledDebtorRepaymentsInCollection { get; init; }
}

public static class DsmEntryCalculationBuilder
{
    /// <summary>
    /// Converts normalized inputs into the canonical DsmEntryDto consumed by IDsmCalculationService.Calculate.
    /// </summary>
    public static DsmEntryDto BuildDto(DsmCalculationInputs input)
    {
        decimal phonePeItemized = input.PhonePeTidTotal + input.PhonePeOtpTotal;
        decimal ccItemized = input.CreditCardTidTotal + input.CreditCardOtpTotal;
        decimal pcItemized = input.PetroCardTidTotal + input.PetroCardOtpTotal;

        decimal effectivePhonePe = ((input.IsPhonePeTidOrOtp || phonePeItemized > 0)
            ? Math.Max(phonePeItemized, input.PurePhonePeScalar)
            : input.PurePhonePeScalar)
            + input.PhonePeCardScalar
            + input.QrPaymentsTotal;

        decimal effectiveCreditCard = (input.IsCreditCardTidOrOtp || ccItemized > 0)
            ? (ccItemized > 0 ? ccItemized : input.CreditCardScalar)
            : input.CreditCardScalar;

        decimal effectivePetroCard = (input.IsPetroCardTidOrOtp || pcItemized > 0)
            ? Math.Max(pcItemized, input.PetroCardScalar)
            : input.PetroCardScalar;

        return new DsmEntryDto
        {
            DSMEntryId = input.DsmEntryId,
            NozzleReadings = input.NozzleReadings,
            PaymentCollection = new PaymentCollectionDto
            {
                PhonePe = effectivePhonePe,
                CreditCard = effectiveCreditCard,
                PetroCard = effectivePetroCard,
                CashDeposit = input.CashDeposit,
                PhysicalCash = input.PhysicalCash,
                Cash3 = input.Cash3,
                DynamicPayments = input.DynamicPayments,
                Others = input.Others,
                CollectionReduction = input.CollectionReduction,
                CollectionReductionRemark = input.CollectionReductionRemark
            },
            DebitEntries = input.DebitEntries,
            Expenses = input.Expenses,
            TestingEntries = input.TestingEntries,
            ProductSales = input.ProductSales,
            OilSale = input.OilSale,
            DefSale = input.DefSale,
            SettledDebtorRepayments = input.SettledDebtorRepayments,
            IncludeSettledDebtorRepaymentsInCollection = input.IncludeSettledDebtorRepaymentsInCollection
        };
    }

    /// <summary>
    /// Returns the physical pump IDs in scope for a primary entry and its connected slaves:
    /// primary pump, linked slave pumps, and explicitly configured connected pumps.
    /// </summary>
    public static HashSet<int> GetAllowedPumpIdsForGroup(IReadOnlyCollection<DsmEntry> group)
    {
        var allowed = new HashSet<int>();
        if (group == null || group.Count == 0)
            return allowed;

        var primary = group.First();
        if (primary.PumpId > 0)
            allowed.Add(primary.PumpId);

        foreach (var entry in group.Skip(1))
        {
            if (entry.PumpId > 0)
                allowed.Add(entry.PumpId);
        }

        foreach (var connPumpId in primary.GetEffectiveConnectedPumpIds())
        {
            if (connPumpId > 0)
                allowed.Add(connPumpId);
        }

        return allowed;
    }

    public static int ResolvePhysicalPumpId(
        int nozzleNumber,
        DateTime? shiftDate,
        IReadOnlyDictionary<int, int>? dbNozzleToPump = null)
    {
        if (dbNozzleToPump != null &&
            dbNozzleToPump.Count > 0 &&
            (!shiftDate.HasValue || shiftDate.Value.Date >= PumpConfiguration.Legacy22PumpCutoffDate) &&
            dbNozzleToPump.TryGetValue(nozzleNumber, out var dbPumpId) &&
            dbPumpId > 0)
        {
            return dbPumpId;
        }

        return PumpConfiguration.GetPumpIdForNozzle(nozzleNumber, shiftDate);
    }

    /// <summary>
    /// Collects distinct NozzleReading entities across [primary, ...slaves], excluding any stray
    /// foreign-pump nozzle readings whose physical pump is outside the entry's allowed pump scope.
    /// </summary>
    public static List<NozzleReading> CollectScopedDistinctNozzleReadings(
        IReadOnlyCollection<DsmEntry> group,
        DateTime? fallbackShiftDate = null,
        IReadOnlyDictionary<int, int>? dbNozzleToPump = null)
    {
        if (group == null || group.Count == 0)
            return new List<NozzleReading>();

        var allowedPumps = GetAllowedPumpIdsForGroup(group);
        var defaultDate = group.Select(e => e.Shift?.ShiftDate).FirstOrDefault(d => d.HasValue) ?? fallbackShiftDate;

        return group
            .SelectMany(e => (e.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                .Select(n =>
                {
                    int mappedPumpId = ResolvePhysicalPumpId(n.NozzleNumber, e.Shift?.ShiftDate ?? defaultDate, dbNozzleToPump);
                    int effectivePumpId = mappedPumpId > 0 ? mappedPumpId : e.PumpId;
                    bool isInScope = mappedPumpId <= 0 || allowedPumps.Count == 0 || allowedPumps.Contains(mappedPumpId);
                    return (EffectivePumpId: effectivePumpId, Reading: n, IsInScope: isInScope);
                }))
            .Where(x => x.IsInScope)
            .GroupBy(x => (x.EffectivePumpId, x.Reading.NozzleNumber))
            .Select(g => g.FirstOrDefault(x => x.Reading.Amount > 0 || x.Reading.ClosingReading > 0).Reading
                         ?? g.First().Reading)
            .ToList();
    }

    /// <summary>
    /// Builds a canonical DsmEntryDto from a persisted primary DSM entry and its connected slaves
    /// without double-counting child rows or falling back to stale summary columns.
    /// </summary>
    public static DsmEntryDto FromEntryGroup(
        IReadOnlyCollection<DsmEntry> group,
        DsmPaymentSplitSettings? splitSettings = null,
        PaymentCollection? paymentFallback = null,
        List<DebitEntry>? debitsFallback = null,
        List<TestingEntry>? testingFallback = null,
        List<Expense>? expensesFallback = null,
        List<CashDenomination>? cashFallback = null,
        List<KhandharePetroleumEntry>? kpFallback = null,
        List<DsmQrPaymentEntry>? qrFallback = null,
        decimal productSales = 0m,
        decimal settledDebtorRepayments = 0m,
        IReadOnlyDictionary<int, int>? dbNozzleToPump = null,
        decimal? oilSale = null,
        decimal? defSale = null,
        bool includeSettledDebtorRepaymentsInCollection = false)
    {
        var primary = group.First();

        // 1. Distinct nozzle readings across [primary, ...slaves] scoped to primary/slave/connected pumps only
        var distinctNozzles = CollectScopedDistinctNozzleReadings(group, dbNozzleToPump: dbNozzleToPump)
            .Select(n => new NozzleReadingDto { Amount = (decimal)n.Amount })
            .ToList();

        // 2. Testing entries across [primary, ...slaves] (include slave testing without double-counting)
        var collectedTesting = CollectDistinct(
            group.SelectMany(e => e.TestingEntries ?? Enumerable.Empty<TestingEntry>()),
            t => t.TestingId);
        if (collectedTesting.Count == 0 && testingFallback != null)
        {
            collectedTesting = testingFallback;
        }

        // 3. PaymentCollection (primary first, fallback parameter, then slave if needed)
        var effectivePayment = primary.PaymentCollection
            ?? paymentFallback
            ?? group.Skip(1).Select(e => e.PaymentCollection).FirstOrDefault(p => p != null);

        var items = effectivePayment?.GetAllItems()?.ToList() ?? new List<PaymentCollectionItem>();

        var effectiveQr = (primary.QrPayments != null && primary.QrPayments.Count > 0)
            ? primary.QrPayments.ToList()
            : (qrFallback != null && qrFallback.Count > 0
                ? qrFallback
                : CollectDistinct(group.SelectMany(e => e.QrPayments ?? Enumerable.Empty<DsmQrPaymentEntry>()), q => q.Id));

        // 4. Cash denominations: prefer primary row per CashType; never cross-sum duplicate CashType from slaves
        var allGroupCash = CollectDistinct(
            group.SelectMany(e => e.CashDenominations ?? Enumerable.Empty<CashDenomination>()),
            c => c.CashDenomId);
        var effectiveCash = allGroupCash.Count > 0
            ? allGroupCash
            : (cashFallback ?? new List<CashDenomination>());

        CashDenomination? GetCashRow(string cashType) =>
            primary.CashDenominations?.FirstOrDefault(c => string.Equals(c.CashType, cashType, StringComparison.OrdinalIgnoreCase))
            ?? effectiveCash.FirstOrDefault(c => string.Equals(c.CashType, cashType, StringComparison.OrdinalIgnoreCase));

        var cash1Row = GetCashRow("Cash1");
        var cash2Row = GetCashRow("Cash2");
        var cash3Row = GetCashRow("Cash3");

        double cash1Total = cash1Row?.TotalAmount ?? 0;
        double cash2Total = cash2Row?.TotalAmount ?? 0;
        double cash3Total = cash3Row?.TotalAmount ?? 0;

        // 5. Standard itemized TID & OTP items (must match BuildCalculationDto behavior)
        decimal SumTid(string normCode) => (decimal)items
            .Where(i => !i.IsSyntheticSummary
                        && string.IsNullOrWhiteSpace(i.Otp)
                        && !(i.TransactionId != null && i.TransactionId.StartsWith("manual-scalar-", StringComparison.OrdinalIgnoreCase))
                        && string.Equals(PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode), normCode, StringComparison.OrdinalIgnoreCase))
            .Sum(i => i.Amount);

        decimal SumOtp(string normCode) => (decimal)items
            .Where(i => !string.IsNullOrWhiteSpace(i.Otp)
                        && string.Equals(PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode), normCode, StringComparison.OrdinalIgnoreCase))
            .Sum(i => i.Amount);

        decimal phTid = SumTid("PHONEPE");
        decimal phOtp = SumOtp("PHONEPE");
        decimal ccTid = SumTid("CREDIT_CARD");
        decimal ccOtp = SumOtp("CREDIT_CARD");
        decimal pcTid = SumTid("PETROCARD");
        decimal pcOtp = SumOtp("PETROCARD");

        // 6. Standard slot scalars obeying shift/MorningNight split settings
        var split = splitSettings ?? DsmPaymentSplitSettings.UnsplitOrAllSlots;
        string shiftNorm = NormalizeShiftCode(split.ShiftType);
        bool isShiftB = shiftNorm == "B";
        bool isShiftC = shiftNorm == "C";
        bool isExplicitShiftA = shiftNorm == "A";

        static decimal ResolveScalarSlots(double morning, double day, double night, bool isB, bool isC, bool isA, bool includeANight)
        {
            if (isB) return (decimal)(day > 0 ? day : (morning > 0 ? morning : 0));
            if (isC) return (decimal)(night > 0 ? night : (morning > 0 ? morning : 0));
            if (isA) return (decimal)(morning + day + (includeANight ? night : 0));
            return (decimal)(morning + day + night);
        }

        decimal purePhonePeScalar = effectivePayment == null ? 0m : ResolveScalarSlots(
            effectivePayment.PhonePeMorning, effectivePayment.PhonePeDay, effectivePayment.PhonePeNight,
            isShiftB, isShiftC, isExplicitShiftA,
            split.IsMorningNightSplitEnabled && split.PhonePeEnableNight);

        decimal phonePeCardScalar = effectivePayment == null ? 0m : ResolveScalarSlots(
            effectivePayment.PhonePeCardMorning, effectivePayment.PhonePeCardDay, effectivePayment.PhonePeCardNight,
            isShiftB, isShiftC, isExplicitShiftA,
            split.IsMorningNightSplitEnabled && split.PhonePeEnableNight);

        decimal creditCardScalar = effectivePayment == null ? 0m : ResolveScalarSlots(
            effectivePayment.CreditCardMorning, effectivePayment.CreditCardDay, effectivePayment.CreditCardNight,
            isShiftB, isShiftC, isExplicitShiftA,
            split.IsMorningNightSplitEnabled && split.CreditCardEnableNight);

        decimal petroCardScalar = effectivePayment == null ? 0m : ResolveScalarSlots(
            effectivePayment.PetroCardMorning, effectivePayment.PetroCardDay, effectivePayment.PetroCardNight,
            isShiftB, isShiftC, isExplicitShiftA,
            split.IsMorningNightSplitEnabled && split.PetroCardEnableNight);

        decimal qrSum = (decimal)effectiveQr.Sum(q => q.Amount);
        decimal cashDeposit = (decimal)(cash1Total > 0 ? cash1Total : (effectivePayment?.CashDeposit ?? 0));
        decimal cash3 = (decimal)cash3Total;
        decimal dynamicPayments = (decimal)(effectivePayment?.DynamicItemsTotal ?? 0);

        // Preserve Cash2 == 0 whenever CashDenominations rows or a PaymentCollection record exist.
        // Only fall back to historical entry.TotalInDirect for legacy summary-only DB records with no child tables.
        bool hasChildCashOrPayment = effectiveCash.Count > 0 || effectivePayment != null;
        decimal physicalCash;
        if (cash2Total > 0 || hasChildCashOrPayment)
        {
            physicalCash = (decimal)cash2Total;
        }
        else
        {
            decimal provisionalPhonePe = Math.Max(phTid + phOtp, purePhonePeScalar) + phonePeCardScalar + qrSum;
            decimal provisionalCc = (ccTid + ccOtp) > 0 ? (ccTid + ccOtp) : creditCardScalar;
            decimal provisionalPc = Math.Max(pcTid + pcOtp, petroCardScalar);
            physicalCash = Math.Max(0m, primary.TotalInDirect - (provisionalPhonePe + provisionalCc + provisionalPc + cashDeposit + cash3 + dynamicPayments));
        }

        // 7. Debits, Expenses, Khandhare Petroleum across [primary, ...slaves]
        var collectedDebits = CollectDistinct(
            group.SelectMany(e => (e.DebitEntries ?? Enumerable.Empty<DebitEntry>()).Where(d => !DebitEntry.IsChequeBounceCharge(d))),
            d => d.DebitId);
        if (collectedDebits.Count == 0 && debitsFallback != null)
        {
            collectedDebits = debitsFallback.Where(d => !DebitEntry.IsChequeBounceCharge(d)).ToList();
        }

        var collectedExpenses = CollectDistinct(
            group.SelectMany(e => e.Expenses ?? Enumerable.Empty<Expense>()),
            ex => ex.ExpenseId);
        if (collectedExpenses.Count == 0 && expensesFallback != null)
        {
            collectedExpenses = expensesFallback;
        }

        var collectedKp = CollectDistinct(
            group.SelectMany(e => e.KhandharePetroleumEntries ?? Enumerable.Empty<KhandharePetroleumEntry>()),
            kp => kp.Id);
        if (collectedKp.Count == 0 && kpFallback != null)
        {
            collectedKp = kpFallback;
        }

        var inputs = new DsmCalculationInputs
        {
            DsmEntryId = primary.DsmEntryId,
            NozzleReadings = distinctNozzles,
            TestingEntries = collectedTesting.Select(t => new TestingEntryDto
            {
                FuelType = t.FuelType,
                Litres = (decimal)t.Litres,
                Rate = (decimal)t.Rate,
                Amount = (decimal)t.Amount
            }).ToList(),
            DebitEntries = collectedDebits.Select(d => new DebitEntryDto
            {
                Amount = (decimal)d.Amount,
                ChequeNo = d.ChequeNo
            }).ToList(),
            Expenses = collectedExpenses.Select(e => new ExpenseDto { Amount = (decimal)e.Amount })
                .Concat(collectedKp.Select(kp => new ExpenseDto { Amount = (decimal)kp.Amount }))
                .ToList(),
            PurePhonePeScalar = purePhonePeScalar,
            PhonePeCardScalar = phonePeCardScalar,
            QrPaymentsTotal = qrSum,
            PhonePeTidTotal = phTid,
            PhonePeOtpTotal = phOtp,
            IsPhonePeTidOrOtp = (phTid + phOtp) > 0,
            CreditCardScalar = creditCardScalar,
            CreditCardTidTotal = ccTid,
            CreditCardOtpTotal = ccOtp,
            IsCreditCardTidOrOtp = (ccTid + ccOtp) > 0,
            PetroCardScalar = petroCardScalar,
            PetroCardTidTotal = pcTid,
            PetroCardOtpTotal = pcOtp,
            IsPetroCardTidOrOtp = (pcTid + pcOtp) > 0,
            CashDeposit = cashDeposit,
            PhysicalCash = physicalCash,
            Cash3 = cash3,
            DynamicPayments = dynamicPayments,
            Others = (decimal)(effectivePayment?.Others ?? 0),
            CollectionReduction = (decimal)(effectivePayment?.CollectionReduction ?? 0),
            CollectionReductionRemark = effectivePayment?.CollectionReductionRemark,
            ProductSales = productSales,
            OilSale = oilSale ?? primary.OilSale,
            DefSale = defSale ?? primary.DefSale,
            SettledDebtorRepayments = settledDebtorRepayments,
            IncludeSettledDebtorRepaymentsInCollection = includeSettledDebtorRepaymentsInCollection
        };

        return BuildDto(inputs);
    }

    /// <summary>
    /// Resolves whether a DSM entry or submission uses Unified daily calculation rules
    /// (adding settled debtor repayments and manual Oil/DEF totals into TotalCollection).
    /// Historical single-pump entries remain legacy-scoped even when the global toggle is enabled.
    /// </summary>
    public static bool ResolveIsUnifiedCalculation(
        bool unifiedToggleEnabled,
        string? dsmName,
        int primaryPumpId,
        IReadOnlyCollection<int>? connectedPumpIds,
        DateTime? shiftDate)
    {
        if (!unifiedToggleEnabled)
            return false;

        if (string.Equals((dsmName ?? string.Empty).Trim(), "Unified", StringComparison.OrdinalIgnoreCase))
            return true;

        var configuredPumps = PumpConfiguration.GetPumpDisplayItems(shiftDate ?? DateTime.Today)
            .Select(p => p.PumpId)
            .Distinct()
            .ToList();
        if (configuredPumps.Count == 0)
            return false;

        var entryPumps = new HashSet<int>(connectedPumpIds ?? Array.Empty<int>());
        if (primaryPumpId > 0) entryPumps.Add(primaryPumpId);
        return configuredPumps.All(id => entryPumps.Contains(id));
    }

    private static List<T> CollectDistinct<T>(IEnumerable<T> source, Func<T, int> idSelector)
    {
        var result = new List<T>();
        var seenIds = new HashSet<int>();
        foreach (var item in source)
        {
            int id = idSelector(item);
            if (id > 0)
            {
                if (seenIds.Add(id))
                {
                    result.Add(item);
                }
            }
            else
            {
                result.Add(item);
            }
        }
        return result;
    }

    private static string NormalizeShiftCode(string? shiftType)
    {
        if (string.IsNullOrWhiteSpace(shiftType)) return string.Empty;
        var s = shiftType.Trim().ToUpperInvariant();
        if (s is "I" or "1" or "A" or "MORNING") return "A";
        if (s is "II" or "2" or "B" or "DAY") return "B";
        if (s is "III" or "3" or "C" or "NIGHT") return "C";
        return s;
    }
}
