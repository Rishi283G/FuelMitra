using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using Serilog;

namespace FuelPro.Core.Services;

/// <summary>
/// Aggregates all DSM entry data for a shift into the structures needed
/// by each table on the Final Calculation page.
/// </summary>
public class ShiftAggregationService : IShiftAggregationService
{
    private readonly ILogger _logger = Log.ForContext<ShiftAggregationService>();
    private readonly IShiftCycleService _shiftCycleService;
    private readonly ICollectionTypeService? _collectionTypeService;

    public ShiftAggregationService(
        IShiftCycleService? shiftCycleService = null,
        ICollectionTypeService? collectionTypeService = null)
    {
        _shiftCycleService = shiftCycleService ?? new ShiftCycleService();
        _collectionTypeService = collectionTypeService;
    }

    /// <summary>
    /// TABLE A — One row per DSM entry with all payment/cash/expense columns.
    /// </summary>
    public List<DsmSummaryRowDto> BuildDsmSummaryRows(List<DsmEntry> entries, IEnumerable<CollectionTypeMaster>? collectionTypes = null)
    {
        try
        {
            List<CollectionTypeMaster>? effectiveColTypes = collectionTypes?.ToList();
            if (effectiveColTypes == null && _collectionTypeService != null)
            {
                try
                {
                    var task = _collectionTypeService.GetAllCollectionTypesAsync();
                    task.Wait(1000);
                    if (task.IsCompletedSuccessfully)
                    {
                        effectiveColTypes = task.Result;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to load collection types in ShiftAggregationService");
                }
            }

            var rows = new List<DsmSummaryRowDto>();
            var primaryEntries = entries.Where(e => !e.ReconciledToPumpId.HasValue).OrderBy(e => e.DsmEntryId).ToList();
            var slaveEntries = entries.Where(e => e.ReconciledToPumpId.HasValue).ToList();
            var allPrimaryIds = new HashSet<int>(primaryEntries.Select(p => p.DsmEntryId));
            var usedSlaveIds = new HashSet<int>();

            foreach (var entry in primaryEntries)
            {
                var primaryConnectedPumps = entry.GetEffectiveConnectedPumpIds();
                var connectedSlaves = new List<DsmEntry>();

                static bool IsOperatorCompatible(string? a, string? b) =>
                    string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)
                    || string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

                bool IsClaimedByDifferentPrimary(DsmEntry slave)
                {
                    if (!slave.ReconciledToPumpId.HasValue) return false;
                    int reconId = slave.ReconciledToPumpId.Value;
                    if (reconId == entry.DsmEntryId || reconId == entry.PumpId) return false;

                    return primaryEntries.Any(other =>
                        other.DsmEntryId != entry.DsmEntryId
                        && (other.ShiftId == slave.ShiftId || other.ShiftId == 0 || slave.ShiftId == 0)
                        && IsOperatorCompatible(slave.DsmName, other.DsmName)
                        && (other.DsmEntryId == reconId || other.PumpId == reconId));
                }

                foreach (var slavePumpId in primaryConnectedPumps)
                {
                    var candidates = slaveEntries
                        .Where(s => !usedSlaveIds.Contains(s.DsmEntryId)
                            && s.PumpId == slavePumpId
                            && (s.ShiftId == entry.ShiftId || entry.ShiftId == 0 || s.ShiftId == 0)
                            && IsOperatorCompatible(s.DsmName, entry.DsmName)
                            && !IsClaimedByDifferentPrimary(s))
                        .ToList();

                    var bestSlave = candidates
                        .OrderBy(s => {
                            bool explicitEntryRecon = s.ReconciledToPumpId == entry.DsmEntryId;
                            bool explicitPumpRecon = s.ReconciledToPumpId == entry.PumpId;
                            bool notClaimed = !s.ReconciledToPumpId.HasValue || !primaryEntries.Any(p => p.DsmEntryId == s.ReconciledToPumpId.Value && p.DsmEntryId != entry.DsmEntryId);

                            if (explicitEntryRecon) return 0;
                            if (explicitPumpRecon) return 1;
                            if (notClaimed) return 2;
                            return 3;
                        })
                        .ThenBy(s => s.DsmEntryId >= entry.DsmEntryId ? (s.DsmEntryId - entry.DsmEntryId) : (100000 + Math.Abs(s.DsmEntryId - entry.DsmEntryId)))
                        .FirstOrDefault();

                    if (bestSlave != null)
                    {
                        usedSlaveIds.Add(bestSlave.DsmEntryId);
                        connectedSlaves.Add(bestSlave);
                    }
                }

                // Also attach any remaining explicit ReconciledToPumpId == entry.DsmEntryId slaves whose operator matches
                // when not already captured via primaryConnectedPumps.
                var extraExplicitSlaves = slaveEntries
                    .Where(s => !usedSlaveIds.Contains(s.DsmEntryId)
                        && (s.ShiftId == entry.ShiftId || entry.ShiftId == 0 || s.ShiftId == 0)
                        && s.ReconciledToPumpId == entry.DsmEntryId
                        && IsOperatorCompatible(s.DsmName, entry.DsmName))
                    .OrderBy(s => s.DsmEntryId)
                    .ToList();

                foreach (var s in extraExplicitSlaves)
                {
                    usedSlaveIds.Add(s.DsmEntryId);
                    connectedSlaves.Add(s);
                }

                // Fuel/nozzle sales: aggregate primary + ALL connected slaves using physical (PumpId, NozzleNumber) coordinates
                var allNozzleReadingsWithPump = new List<(int PumpId, NozzleReading Reading)>();
                if (entry.NozzleReadings != null)
                {
                    foreach (var nr in entry.NozzleReadings)
                    {
                        int pId = entry.PumpId > 0
                            ? entry.PumpId
                            : (PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, entry.Shift?.ShiftDate) is var resolvedId && resolvedId > 0
                                ? resolvedId
                                : 0);
                        allNozzleReadingsWithPump.Add((pId, nr));
                    }
                }
                foreach (var slave in connectedSlaves)
                {
                    if (slave.NozzleReadings != null)
                    {
                        foreach (var nr in slave.NozzleReadings)
                        {
                            int pId = slave.PumpId > 0
                                ? slave.PumpId
                                : (PumpConfiguration.GetPumpIdForNozzle(nr.NozzleNumber, slave.Shift?.ShiftDate ?? entry.Shift?.ShiftDate) is var resolvedId && resolvedId > 0
                                    ? resolvedId
                                    : 0);
                            allNozzleReadingsWithPump.Add((pId, nr));
                        }
                    }
                }

                var distinctNozzles = allNozzleReadingsWithPump
                    .GroupBy(pair => (pair.PumpId, pair.Reading.NozzleNumber))
                    .Select(g => g.First().Reading)
                    .ToList();

                double grossSales = distinctNozzles.Count > 0
                    ? distinctNozzles.Sum(n => (double)n.Amount)
                    : (double)(entry.GrossSales + connectedSlaves.Sum(s => s.GrossSales));

                // Financial collections: PRIMARY ONLY per Phase 3 rules, with graceful fallback to slave if primary is empty
                var primaryCashDenoms = entry.CashDenominations ?? new List<CashDenomination>();
                var cash1 = primaryCashDenoms.Where(c => c.CashType == "Cash1").Sum(c => c.TotalAmount);
                var cash2 = primaryCashDenoms.Where(c => c.CashType == "Cash2").Sum(c => c.TotalAmount);
                var cash3 = primaryCashDenoms.Where(c => c.CashType == "Cash3").Sum(c => c.TotalAmount);
                if (cash1 == 0 && cash2 == 0 && cash3 == 0 && connectedSlaves.Any(s => s.CashDenominations != null && s.CashDenominations.Count > 0))
                {
                    var slaveCashDenoms = connectedSlaves.SelectMany(s => s.CashDenominations ?? new List<CashDenomination>()).ToList();
                    cash1 = slaveCashDenoms.Where(c => c.CashType == "Cash1").Sum(c => c.TotalAmount);
                    cash2 = slaveCashDenoms.Where(c => c.CashType == "Cash2").Sum(c => c.TotalAmount);
                    cash3 = slaveCashDenoms.Where(c => c.CashType == "Cash3").Sum(c => c.TotalAmount);
                }

                var debSum = entry.DebitEntries?.Where(d => !DebitEntry.IsChequeBounceCharge(d)).Sum(d => d.Amount) ?? 0;
                if (debSum == 0 && connectedSlaves.Any(s => s.DebitEntries != null && s.DebitEntries.Any(d => !DebitEntry.IsChequeBounceCharge(d))))
                {
                    debSum = connectedSlaves.SelectMany(s => s.DebitEntries ?? new List<DebitEntry>()).Where(d => !DebitEntry.IsChequeBounceCharge(d)).Sum(d => d.Amount);
                }
                var totalDebit = debSum > 0 ? debSum : (double)entry.TotalCreditors;

                var expSum = entry.Expenses?.Sum(e => e.Amount) ?? 0;
                if (expSum == 0 && connectedSlaves.Any(s => s.Expenses != null && s.Expenses.Count > 0))
                {
                    expSum = connectedSlaves.SelectMany(s => s.Expenses ?? new List<Expense>()).Sum(e => e.Amount);
                }
                var kpSum = entry.KhandharePetroleumEntries != null ? entry.KhandharePetroleumEntries.Sum(kp => kp.Amount) : 0;
                if (kpSum == 0 && connectedSlaves.Any(s => s.KhandharePetroleumEntries != null && s.KhandharePetroleumEntries.Count > 0))
                {
                    kpSum = connectedSlaves.SelectMany(s => s.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>()).Sum(kp => kp.Amount);
                }
                var totalExpenses = expSum + kpSum;

                var allTestingList = new List<TestingEntry>();
                if (entry.TestingEntries != null) allTestingList.AddRange(entry.TestingEntries);
                foreach (var slave in connectedSlaves)
                {
                    if (slave.TestingEntries != null) allTestingList.AddRange(slave.TestingEntries);
                }
                var distinctTesting = allTestingList
                    .GroupBy(t => t.TestingId > 0 ? t.TestingId.ToString() : $"{t.DsmEntryId}_{t.FuelType}_{t.Litres}_{t.Amount}")
                    .Select(g => g.First())
                    .ToList();
                var totalTesting = distinctTesting.Sum(t => t.Amount);

                var p1 = entry.PaymentCollection ?? connectedSlaves.FirstOrDefault(s => s.PaymentCollection != null)?.PaymentCollection;

                var shiftType = !string.IsNullOrWhiteSpace(entry.Shift?.ShiftType)
                    ? _shiftCycleService.NormalizeShiftType(entry.Shift.ShiftType)
                    : "";
                bool isDay = shiftType == "B";
                bool isShiftC = shiftType == "C";
                bool isShiftA = shiftType == "A";
                bool isUnassigned = string.IsNullOrWhiteSpace(shiftType);

                double qrSum = entry.QrPayments?.Sum(q => q.Amount) ?? 0;
                double qrM = entry.QrPayments?.Where(q => q.Slot == "Morning" || (isDay && q.Slot == "Day") || string.IsNullOrEmpty(q.Slot)).Sum(q => q.Amount) ?? 0;
                double qrN = entry.QrPayments?.Where(q => q.Slot == "Night" || (isShiftC && string.IsNullOrEmpty(q.Slot))).Sum(q => q.Amount) ?? 0;

                double phM = p1?.PhonePeMorning ?? 0;
                double phD = p1?.PhonePeDay ?? 0;
                double phN = p1?.PhonePeNight ?? 0;
                double ph = p1?.PhonePe ?? 0;

                double ppcM = p1?.PhonePeCardMorning ?? 0;
                double ppcD = p1?.PhonePeCardDay ?? 0;
                double ppcN = p1?.PhonePeCardNight ?? 0;
                double ppc = p1?.PhonePeCard ?? 0;

                double ccM = p1?.CreditCardMorning ?? 0;
                double ccD = p1?.CreditCardDay ?? 0;
                double ccN = p1?.CreditCardNight ?? 0;
                double cc = p1?.CreditCard ?? 0;

                double petroM = p1?.PetroCardMorning ?? 0;
                double petroD = p1?.PetroCardDay ?? 0;
                double petroN = p1?.PetroCardNight ?? 0;
                double petro = petroM + petroD + petroN;

                double finalPhM, finalPhD, finalPhN, finalPh;
                double finalPpcM, finalPpcD, finalPpcN, finalPpc;
                double finalCcM, finalCcD, finalCcN, finalCc;
                double finalPetroM, finalPetroD, finalPetroN, finalPetro;

                if (isDay)
                {
                    finalPhD = (phD > 0 ? phD : ph) + qrSum;
                    finalPhM = 0; finalPhN = 0; finalPh = finalPhD;

                    finalPpcD = ppcD > 0 ? ppcD : ppc;
                    finalPpcM = 0; finalPpcN = 0; finalPpc = finalPpcD;

                    finalCcD = ccD > 0 ? ccD : cc;
                    finalCcM = 0; finalCcN = 0; finalCc = finalCcD;

                    finalPetroD = petroD > 0 ? petroD : petro;
                    finalPetroM = 0; finalPetroN = 0; finalPetro = finalPetroD;
                }
                else if (isShiftC)
                {
                    finalPhN = (phN > 0 ? phN : ph) + qrSum;
                    finalPhM = 0; finalPhD = 0; finalPh = finalPhN;

                    finalPpcN = ppcN > 0 ? ppcN : ppc;
                    finalPpcM = 0; finalPpcD = 0; finalPpc = finalPpcN;

                    finalCcN = ccN > 0 ? ccN : cc;
                    finalCcM = 0; finalCcD = 0; finalCc = finalCcN;

                    finalPetroN = petroN > 0 ? petroN : petro;
                    finalPetroM = 0; finalPetroD = 0; finalPetro = finalPetroN;
                }
                else
                {
                    // Shift A
                    finalPhM = (phM > 0 ? phM : (phN == 0 ? ph : 0)) + qrM;
                    finalPhN = (phN > 0 ? phN : 0) + qrN;
                    finalPhD = 0; finalPh = (ph > 0 ? ph + qrSum : (finalPhM + finalPhN));

                    finalPpcM = ppcM > 0 ? ppcM : (ppcN == 0 ? ppc : 0);
                    finalPpcN = ppcN;
                    finalPpcD = 0; finalPpc = (ppc > 0 ? ppc : (finalPpcM + finalPpcN));

                    finalCcM = ccM > 0 ? ccM : (ccN == 0 ? cc : 0);
                    finalCcN = ccN;
                    finalCcD = 0; finalCc = (cc > 0 ? cc : (finalCcM + finalCcN));

                    finalPetroM = petroM > 0 ? petroM : (petroN == 0 ? petro : 0);
                    finalPetroN = petroN;
                    finalPetroD = 0; finalPetro = (petro > 0 ? petro : (finalPetroM + finalPetroN));
                }

                var allItems = p1?.GetAllItems()?.ToList() ?? new List<PaymentCollectionItem>();

                // Also check items if scalar PhonePe was 0
                double phonePeFromItems = allItems
                    .Where(i => PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "PHONEPE")
                    .Sum(i => i.Amount);
                if (ph == 0 && phM == 0 && phD == 0 && phN == 0 && phonePeFromItems > 0)
                {
                    ph = phonePeFromItems;
                    if (isDay) { finalPhD = phonePeFromItems; finalPh = phonePeFromItems; }
                    else if (isShiftC) { finalPhN = phonePeFromItems; finalPh = phonePeFromItems; }
                    else { finalPhM = phonePeFromItems; finalPh = phonePeFromItems; }
                }

                // PineLabs Card detection from items
                static bool IsPineLabsCardItem(PaymentCollectionItem item)
                {
                    if (string.IsNullOrWhiteSpace(item.CollectionTypeCode)) return false;
                    var norm = PaymentCollection.NormalizeCollectionTypeCode(item.CollectionTypeCode);
                    if (norm is "PINELABS_CARD") return true;
                    string clean = item.CollectionTypeCode.ToUpperInvariant().Replace("_", "").Replace(" ", "");
                    return clean.Contains("PINELAB");
                }

                var pineLabsItems = allItems.Where(IsPineLabsCardItem).ToList();
                double pineLabsM = pineLabsItems.Where(i => i.Slot == "Morning" || ((isShiftA || isUnassigned) && string.IsNullOrWhiteSpace(i.Slot))).Sum(i => i.Amount);
                double pineLabsD = pineLabsItems.Where(i => i.Slot == "Day" || (isDay && string.IsNullOrWhiteSpace(i.Slot))).Sum(i => i.Amount);
                double pineLabsN = pineLabsItems.Where(i => i.Slot == "Night" || (isShiftC && string.IsNullOrWhiteSpace(i.Slot))).Sum(i => i.Amount);
                double pineLabsTotal = pineLabsItems.Sum(i => i.Amount);

                // If credit card was entered in items instead of scalar
                double ccFromItems = allItems
                    .Where(i => PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "CREDIT_CARD"
                                || (i.CollectionTypeCode?.ToUpperInvariant().Replace("_", "").Replace(" ", "").Contains("CREDITCARD") ?? false))
                    .Sum(i => i.Amount);
                if (finalCc == 0 && ccFromItems > 0)
                {
                    if (isDay) { finalCcD = ccFromItems; finalCc = ccFromItems; }
                    else if (isShiftC) { finalCcN = ccFromItems; finalCc = ccFromItems; }
                    else { finalCcM = ccFromItems; finalCc = ccFromItems; }
                }

                // Determine whether scalar finalCc should be attributed to Pine Labs Card per station/shift configuration
                if (effectiveColTypes != null && effectiveColTypes.Count > 0 && finalCc > 0)
                {
                    static bool IsShiftActive(CollectionTypeMaster type, string sType)
                    {
                        if (string.Equals(sType, "C", StringComparison.OrdinalIgnoreCase)) return type.EnableNight;
                        if (string.Equals(sType, "B", StringComparison.OrdinalIgnoreCase)) return type.EnableDay;
                        return type.EnableMorning;
                    }

                    bool isPineLabsConfiguredActive = effectiveColTypes.Any(c => c.IsActive && IsShiftActive(c, shiftType) &&
                        (PaymentCollection.NormalizeCollectionTypeCode(c.Code) == "PINELABS_CARD" ||
                         (c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", "").Contains("PINELAB") ?? false)));

                    bool isGenericCcConfiguredActive = effectiveColTypes.Any(c => c.IsActive && IsShiftActive(c, shiftType) &&
                        (PaymentCollection.NormalizeCollectionTypeCode(c.Code) == "CREDIT_CARD" ||
                         string.Equals(c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", ""), "CREDITCARD", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", ""), "CARD", StringComparison.OrdinalIgnoreCase)));

                    bool attributeScalarToPineLabs = false;
                    if (isPineLabsConfiguredActive && !isGenericCcConfiguredActive)
                    {
                        // Pine Labs Card is the active card provider, generic Credit Card is disabled: attribute scalar to Pine Labs
                        attributeScalarToPineLabs = true;
                    }
                    else if (isPineLabsConfiguredActive && isGenericCcConfiguredActive)
                    {
                        // Both are active. If items already contains itemized Pine Labs, keep finalCc as Credit Card!
                        if (pineLabsTotal == 0)
                        {
                            var primaryCard = effectiveColTypes
                                .Where(c => c.IsActive && IsShiftActive(c, shiftType))
                                .OrderBy(c => c.DisplayOrder)
                                .FirstOrDefault(c => 
                                    (PaymentCollection.NormalizeCollectionTypeCode(c.Code) == "CREDIT_CARD" ||
                                     string.Equals(c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", ""), "CREDITCARD", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", ""), "CARD", StringComparison.OrdinalIgnoreCase))
                                    ||
                                    (PaymentCollection.NormalizeCollectionTypeCode(c.Code) == "PINELABS_CARD" ||
                                     (c.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", "").Contains("PINELAB") ?? false)));

                            if (primaryCard != null && (primaryCard.Code?.ToUpperInvariant().Replace("_", "").Replace(" ", "").Contains("PINELAB") ?? false))
                            {
                                attributeScalarToPineLabs = true;
                            }
                        }
                    }

                    if (attributeScalarToPineLabs)
                    {
                        if (pineLabsTotal > 0 && Math.Abs(pineLabsTotal - finalCc) < 0.01)
                        {
                            // Duplicate representation of the exact same transaction in both scalar and items:
                            // Retain itemized pineLabsTotal, zero out finalCc to prevent double-counting
                            finalCc = 0; finalCcM = 0; finalCcD = 0; finalCcN = 0;
                        }
                        else if (pineLabsTotal > 0)
                        {
                            // Additional amount entered in scalar alongside items
                            pineLabsTotal += finalCc;
                            pineLabsM += finalCcM;
                            pineLabsD += finalCcD;
                            pineLabsN += finalCcN;
                            finalCc = 0; finalCcM = 0; finalCcD = 0; finalCcN = 0;
                        }
                        else
                        {
                            // Pure scalar entry for Pine Labs Card
                            pineLabsTotal = finalCc;
                            pineLabsM = finalCcM;
                            pineLabsD = finalCcD;
                            pineLabsN = finalCcN;
                            finalCc = 0; finalCcM = 0; finalCcD = 0; finalCcN = 0;
                        }
                    }
                }

                // PetroCard detection from items
                static bool IsPetroCardItem(PaymentCollectionItem item)
                {
                    if (string.IsNullOrWhiteSpace(item.CollectionTypeCode)) return false;
                    var norm = PaymentCollection.NormalizeCollectionTypeCode(item.CollectionTypeCode);
                    if (norm is "PETROCARD") return true;
                    string clean = item.CollectionTypeCode.ToUpperInvariant().Replace("_", "").Replace(" ", "");
                    return clean.Contains("PETROCARD") || clean == "PETRO";
                }

                var petroCardItems = allItems.Where(IsPetroCardItem).ToList();
                static bool IsBlankOrGeneralSlot(string? slot) =>
                    string.IsNullOrWhiteSpace(slot) || string.Equals(slot.Trim(), "General", StringComparison.OrdinalIgnoreCase);

                double petroItemsM = petroCardItems.Where(i => string.Equals(i.Slot, "Morning", StringComparison.OrdinalIgnoreCase) || ((isShiftA || isUnassigned) && IsBlankOrGeneralSlot(i.Slot))).Sum(i => i.Amount);
                double petroItemsD = petroCardItems.Where(i => string.Equals(i.Slot, "Day", StringComparison.OrdinalIgnoreCase) || (isDay && IsBlankOrGeneralSlot(i.Slot))).Sum(i => i.Amount);
                double petroItemsN = petroCardItems.Where(i => string.Equals(i.Slot, "Night", StringComparison.OrdinalIgnoreCase) || (isShiftC && IsBlankOrGeneralSlot(i.Slot))).Sum(i => i.Amount);
                double petroItemsTotal = petroCardItems.Sum(i => i.Amount);

                if (petroItemsTotal > 0)
                {
                    if (petro > 0 && Math.Abs(petro - petroItemsTotal) < 0.01)
                    {
                        // Identical total entered in both scalar and itemized form: keep scalar slots without double-counting
                        finalPetro = petro;
                    }
                    else
                    {
                        finalPetroM = (petroM > 0 && Math.Abs(petroM - petroItemsM) < 0.01) ? petroM : (petroM + petroItemsM);
                        finalPetroD = (petroD > 0 && Math.Abs(petroD - petroItemsD) < 0.01) ? petroD : (petroD + petroItemsD);
                        finalPetroN = (petroN > 0 && Math.Abs(petroN - petroItemsN) < 0.01) ? petroN : (petroN + petroItemsN);

                        // Include itemized PetroCard from any slot even on single-slot shifts (Shift B / Shift C)
                        if (isDay)
                        {
                            double activeDay = petroD > 0 ? finalPetroD : (finalPetroM + finalPetroN);
                            double otherSlotsItems = petroD > 0 ? (petroItemsM + petroItemsN) : 0;
                            finalPetro = activeDay + otherSlotsItems;
                        }
                        else if (isShiftC)
                        {
                            double activeNight = petroN > 0 ? finalPetroN : (finalPetroM + finalPetroD);
                            double otherSlotsItems = petroN > 0 ? (petroItemsM + petroItemsD) : 0;
                            finalPetro = activeNight + otherSlotsItems;
                        }
                        else
                        {
                            finalPetro = finalPetroM + finalPetroD + finalPetroN;
                        }
                    }
                }

                double sbiRedeem = allItems.Where(i => string.Equals(i.CollectionTypeCode?.Replace("_", "")?.Replace(" ", ""), "SBIREDEEM", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
                double paytm = allItems.Where(i => string.Equals(i.CollectionTypeCode, "PAYTM", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
                double qrPayment = allItems.Where(i => string.Equals(i.CollectionTypeCode, "QR", StringComparison.OrdinalIgnoreCase) || string.Equals(i.CollectionTypeCode?.Replace("_", "")?.Replace(" ", ""), "QRONLINE", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
                double mobikwik = allItems.Where(i => string.Equals(i.CollectionTypeCode, "MOBIKWIK", StringComparison.OrdinalIgnoreCase) || string.Equals(i.CollectionTypeCode, "MOBIKWICK", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
                bool pineLabsIsMainCard = false;

                var dynamicOnlyItems = allItems
                    .Where(i => !PaymentCollection.IsStandardCollectionCode(i.CollectionTypeCode) 
                                && PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) != "PHONEPE"
                                && PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) != "CREDIT_CARD"
                                && (!pineLabsIsMainCard || !IsPineLabsCardItem(i)))
                    .ToList();
                double dynTotal = dynamicOnlyItems.Sum(i => i.Amount);

                var dynDict = dynamicOnlyItems
                    .GroupBy(i => IsPineLabsCardItem(i) ? "PINELABS_CARD" : i.CollectionTypeCode, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.OrdinalIgnoreCase);

                if (!pineLabsIsMainCard && pineLabsTotal > 0)
                {
                    dynDict["PINELABS_CARD"] = pineLabsTotal;
                }

                if (cash2 == 0 && entry.TotalInDirect > 0)
                {
                    double directNonCash = (cash1 > 0 ? cash1 : (p1?.CashDeposit ?? 0)) + cash3 + finalPh + (finalCc + finalPpc) + finalPetro + dynDict.Values.Sum();
                    cash2 = Math.Max(0, (double)entry.TotalInDirect - directNonCash);
                }

                rows.Add(new DsmSummaryRowDto
                {
                    DsmName = entry.DsmName,
                    ShiftDate = entry.Shift?.ShiftDate ?? (entry.CreatedAt != default ? entry.CreatedAt.Date : (DateTime?)null),
                    Shift = entry.Shift?.ShiftType ?? "",
                    PumpId = entry.PumpId,
                    ConnectedPumpId = connectedSlaves.FirstOrDefault()?.PumpId ?? (string.IsNullOrWhiteSpace(entry.ConnectedPumpIdsJson) ? null : entry.ConnectedPumpId),
                    ConnectedPumpIdsJson = connectedSlaves.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(connectedSlaves.Select(s => s.PumpId).Distinct()) : (string.IsNullOrWhiteSpace(entry.ConnectedPumpIdsJson) ? null : entry.ConnectedPumpIdsJson),
                    PhonePeCard = finalPpc,
                    PhonePeCardMorning = finalPpcM,
                    PhonePeCardDay = finalPpcD,
                    PhonePeCardNight = finalPpcN,
                    PhonePe = finalPh,
                    PhonePeMorning = finalPhM,
                    PhonePeDay = finalPhD,
                    PhonePeNight = finalPhN,
                    CreditCard = finalCc,
                    CreditCardMorning = finalCcM,
                    CreditCardDay = finalCcD,
                    CreditCardNight = finalCcN,
                    PineLabsCard = pineLabsTotal,
                    PetroCard = finalPetro,
                    PetroCardMorning = finalPetroM,
                    PetroCardDay = finalPetroD,
                    PetroCardNight = finalPetroN,
                    Others = p1?.Others ?? 0,
                    DynamicCollectionsTotal = dynDict.Values.Sum(),
                    DynamicCollections = dynDict,
                    SbiRedeem = sbiRedeem,
                    Paytm = paytm,
                    QrPayment = qrPayment,
                    Mobikwik = mobikwik,
                    CashDeposit = cash1 > 0 ? cash1 : (p1?.CashDeposit ?? 0),
                    Debit = totalDebit,
                    Expenses = totalExpenses,
                    Testing = totalTesting,
                    CashInHand = cash2,
                    Cash3 = cash3,
                    CollectionReduction = p1?.CollectionReduction ?? 0,
                    StoredTotalCollection = entry.TotalCollection > 0 ? (double)(entry.TotalCollection + connectedSlaves.Sum(s => s.TotalCollection)) : (double?)null,
                    StoredMismatch = (entry.TotalCollection > 0 || entry.Mismatch != 0 || connectedSlaves.Count > 0) ? (double)(entry.Mismatch + connectedSlaves.Sum(s => s.Mismatch)) : (double?)null,
                    GrossSales = grossSales
                });
            }
            return rows;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to build DSM summary rows");
            return new List<DsmSummaryRowDto>();
        }
    }

    /// <summary>
    /// Builds the TOTAL row for Table A (column-wise sums).
    /// </summary>
    public DsmSummaryRowDto BuildDsmSummaryTotalRow(List<DsmSummaryRowDto> rows)
    {
        var totalDynDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            if (r.DynamicCollections != null)
            {
                foreach (var kvp in r.DynamicCollections)
                {
                    totalDynDict[kvp.Key] = (totalDynDict.TryGetValue(kvp.Key, out var val) ? val : 0) + kvp.Value;
                }
            }
        }

        return new DsmSummaryRowDto
        {
            DsmName = "TOTAL",
            PumpId = 0,
            PhonePeCard = rows.Sum(r => r.PhonePeCardTotal),
            PhonePeCardMorning = rows.Sum(r => r.PhonePeCardMorning),
            PhonePeCardDay = rows.Sum(r => r.PhonePeCardDay),
            PhonePeCardNight = rows.Sum(r => r.PhonePeCardNight),
            PhonePe = rows.Sum(r => r.PhonePeTotal),
            PhonePeMorning = rows.Sum(r => r.PhonePeMorning),
            PhonePeDay = rows.Sum(r => r.PhonePeDay),
            PhonePeNight = rows.Sum(r => r.PhonePeNight),
            CreditCard = rows.Sum(r => r.CreditCardPureTotal),
            CreditCardMorning = rows.Sum(r => r.CreditCardMorning),
            CreditCardDay = rows.Sum(r => r.CreditCardDay),
            CreditCardNight = rows.Sum(r => r.CreditCardNight),
            PineLabsCard = rows.Sum(r => r.PineLabsCard),
            PetroCard = rows.Sum(r => r.PetroCardTotal),
            PetroCardMorning = rows.Sum(r => r.PetroCardMorning),
            PetroCardDay = rows.Sum(r => r.PetroCardDay),
            PetroCardNight = rows.Sum(r => r.PetroCardNight),
            Others = rows.Sum(r => r.Others),
            DynamicCollectionsTotal = rows.Sum(r => r.DynamicCollectionsTotal),
            DynamicCollections = totalDynDict,
            SbiRedeem = rows.Sum(r => r.SbiRedeem),
            Paytm = rows.Sum(r => r.Paytm),
            QrPayment = rows.Sum(r => r.QrPayment),
            Mobikwik = rows.Sum(r => r.Mobikwik),
            CashDeposit = rows.Sum(r => r.CashDeposit),
            Debit = rows.Sum(r => r.Debit),
            Expenses = rows.Sum(r => r.Expenses),
            Testing = rows.Sum(r => r.Testing),
            CashInHand = rows.Sum(r => r.CashInHand),
            Cash3 = rows.Sum(r => r.Cash3),
            CollectionReduction = rows.Sum(r => r.CollectionReduction),
            GrossSales = rows.Sum(r => r.GrossSales),
            StoredTotalCollection = rows.Sum(r => r.TotalCollection),
            StoredMismatch = rows.Sum(r => r.Difference)
        };
    }


    /// <summary>
    /// Aggregates individual DSM summary rows by DSM Name for shift-level DSM totals.
    /// </summary>
    public List<DsmShiftTotalDto> BuildDsmShiftTotals(List<DsmSummaryRowDto> rows)
    {
        if (rows == null || rows.Count == 0) return new List<DsmShiftTotalDto>();

        return rows
            .GroupBy(r => new
            {
                DsmKey = (r.DsmName ?? string.Empty).Trim().ToUpperInvariant(),
                Date = r.ShiftDate?.Date
            })
            .Select(g =>
            {
                var dsmName = g.First().DsmName?.Trim() ?? string.Empty;
                var shiftDate = g.Key.Date;
                var pumpsList = g.Select(r => r.PumpLabel).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
                var pumpsDisplay = string.Join(", ", pumpsList);

                double grossSales = g.Sum(r => r.GrossSales);
                double cashDeposit = g.Sum(r => r.CashDeposit);
                double cashInHand = g.Sum(r => r.CashInHand);
                double cash3 = g.Sum(r => r.Cash3);
                double collectionReduction = g.Sum(r => r.CollectionReduction);
                double phonePe = g.Sum(r => r.PhonePeTotal);
                double phonePeCard = g.Sum(r => r.PhonePeCardTotal);
                double creditCard = g.Sum(r => r.CreditCardPureTotal);
                double petroCard = g.Sum(r => r.PetroCardTotal);
                double pineLabsCard = g.Sum(r => r.PineLabsCard);
                double others = g.Sum(r => r.Others);
                double debit = g.Sum(r => r.Debit);
                double expenses = g.Sum(r => r.Expenses);
                double testing = g.Sum(r => r.Testing);

                double dynamicTotal = g.Sum(r => r.DynamicCollectionsTotal);
                var dynDict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in g)
                {
                    if (r.DynamicCollections != null)
                    {
                        foreach (var kvp in r.DynamicCollections)
                        {
                            dynDict[kvp.Key] = (dynDict.TryGetValue(kvp.Key, out var existing) ? existing : 0) + kvp.Value;
                        }
                    }
                }

                double netGrossSales = grossSales - testing;
                double totalCollection = g.Any(r => r.StoredTotalCollection.HasValue && r.StoredTotalCollection.Value > 0)
                    ? g.Sum(r => r.TotalCollection)
                    : (cashDeposit + cashInHand + cash3 + phonePe + phonePeCard + creditCard + petroCard + dynamicTotal + debit + expenses - collectionReduction);
                double mismatch = g.Any(r => r.StoredMismatch.HasValue)
                    ? g.Sum(r => r.Mismatch)
                    : (totalCollection - netGrossSales);

                return new DsmShiftTotalDto
                {
                    DsmName = dsmName,
                    ShiftDate = shiftDate,
                    SessionsCount = g.Count(),
                    AssignedPumpsDisplay = pumpsDisplay,
                    GrossSales = grossSales,
                    TotalCollection = totalCollection,
                    CashDeposit = cashDeposit,
                    CashInHand = cashInHand,
                    Cash3 = cash3,
                    CollectionReduction = collectionReduction,
                    Others = others,
                    PhonePe = phonePe,
                    PhonePeCard = phonePeCard,
                    CreditCard = creditCard,
                    PetroCard = petroCard,
                    PineLabsCard = pineLabsCard,
                    DynamicCollectionsTotal = dynamicTotal,
                    DynamicCollections = dynDict,
                    Debit = debit,
                    Expenses = expenses,
                    Testing = testing,
                    Mismatch = mismatch
                };
            })
            .OrderBy(s => s.ShiftDate)
            .ThenBy(s => s.DsmName)
            .ToList();
    }

    /// <summary>
    /// TABLE B — Aggregates cash denomination counts across all DSMs for a given cash type.
    /// For Cash1 (Bank Deposit), the CashDeposit amount from the payment collection is also included.
    /// </summary>
    public CashAggregateDto AggregateCash(List<DsmEntry> entries, string cashType)
    {
        try
        {
            var denoms = entries
                .SelectMany(e => e.CashDenominations)
                .Where(c => c.CashType == cashType)
                .ToList();

            var dto = new CashAggregateDto
            {
                Total500 = denoms.Sum(d => d.Denom500),
                Total200 = denoms.Sum(d => d.Denom200),
                Total100 = denoms.Sum(d => d.Denom100),
                Total50  = cashType == "Cash1" ? 0 : denoms.Sum(d => d.Denom50),
                Total20  = cashType == "Cash1" ? 0 : denoms.Sum(d => d.Denom20),
                Total10  = cashType == "Cash1" ? 0 : denoms.Sum(d => d.Denom10),
                TotalCoins = cashType == "Cash1" ? 0 : denoms.Sum(d => d.Coins)
            };

            double physicalTotal = denoms.Sum(d => d.TotalAmount);

            // For Cash1 (Bank Deposit), resolve per-entry: physical denominations when entered (> 0), else scalar CashDeposit fallback
            if (cashType == "Cash1")
            {
                dto.CashDepositTotal = entries.Sum(e => e.PaymentCollection?.CashDeposit ?? 0);
                dto.GrandTotal = entries.Sum(e =>
                {
                    double entryPhysical = e.CashDenominations?
                        .Where(c => c.CashType == "Cash1")
                        .Sum(c => c.TotalAmount) ?? 0;
                    return entryPhysical > 0 ? entryPhysical : (e.PaymentCollection?.CashDeposit ?? 0);
                });
            }
            else
            {
                dto.GrandTotal = physicalTotal;
            }
            return dto;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to aggregate cash for type {CashType}", cashType);
            return new CashAggregateDto();
        }
    }

    /// <summary>
    /// TABLE C — Flat list of all debit/creditor entries across all DSMs.
    /// </summary>
    public List<DebitRegisterRowDto> BuildCreditorRows(List<DsmEntry> entries)
    {
        try
        {
            var rows = new List<DebitRegisterRowDto>();
            foreach (var entry in entries)
            {
                var shiftDebits = entry.DebitEntries?.Where(d => !DebitEntry.IsChequeBounceCharge(d)).ToList();
                if (shiftDebits != null && shiftDebits.Count > 0)
                {
                    foreach (var debit in shiftDebits)
                    {
                        rows.Add(new DebitRegisterRowDto
                        {
                            DsmName = entry.DsmName,
                            PumpId = entry.PumpId,
                            DebtorName = debit.DebtorName,
                            VehicleNumber = debit.VehicleNumber,
                            Amount = debit.Amount,
                            ChequeNo = debit.ChequeNo
                        });
                    }
                }
                else if (entry.TotalCreditors > 0 && !entry.ReconciledToPumpId.HasValue)
                {
                    rows.Add(new DebitRegisterRowDto
                    {
                        DsmName = entry.DsmName,
                        PumpId = entry.PumpId,
                        DebtorName = "Debtors Total",
                        Amount = (double)entry.TotalCreditors,
                        ChequeNo = ""
                    });
                }
            }
            return rows.OrderBy(r => r.DsmName).ToList();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to build creditor rows");
            return new List<DebitRegisterRowDto>();
        }
    }

    /// <summary>
    /// TABLE D — All expenses: DSM-level (read-only) + shift-level (editable).
    /// </summary>
    public List<ExpenseRegisterRowDto> BuildExpenseRows(List<DsmEntry> entries, List<Expense> shiftExpenses)
    {
        try
        {
            var rows = new List<ExpenseRegisterRowDto>();

            // DSM-level expenses & drawings
            foreach (var entry in entries)
            {
                foreach (var expense in entry.Expenses)
                {
                    rows.Add(new ExpenseRegisterRowDto
                    {
                        ExpenseId = expense.ExpenseId,
                        DsmName = entry.DsmName,
                        PumpId = entry.PumpId,
                        Description = expense.Description,
                        Amount = expense.Amount,
                        IsShiftLevel = false,
                        CanDelete = false
                    });
                }
            }

            // Shift-level expenses
            foreach (var expense in shiftExpenses)
            {
                rows.Add(new ExpenseRegisterRowDto
                {
                    ExpenseId = expense.ExpenseId,
                    DsmName = "— Shift —",
                    PumpId = 0,
                    Description = expense.Description,
                    Amount = expense.Amount,
                    IsShiftLevel = true,
                    CanDelete = true
                });
            }

            return rows;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to build expense rows");
            return new List<ExpenseRegisterRowDto>();
        }
    }

    /// <summary>
    /// TABLE E — Calculates total litres and amount for a fuel type from all DSM nozzle readings.
    /// Classifies each reading by PumpConfiguration (nozzle number) rather than the stored
    /// FuelType string, so old entries with stale labels are handled correctly.
    /// Optionally applies an override rate; if null, uses the rate stored on each reading.
    /// </summary>
    public (double litres, double amount) GetFuelTotals(List<DsmEntry> entries, string fuelType, double? overrideRate)
    {
        try
        {
            var shiftDate = entries.FirstOrDefault()?.Shift?.ShiftDate;
            var isCngTarget = string.Equals(fuelType, "CNG", StringComparison.OrdinalIgnoreCase) || fuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase);

            var readings = entries
                .SelectMany(e => (e.NozzleReadings ?? new List<NozzleReading>()).Select(r => new { ShiftId = e.ShiftId, e.PumpId, Reading = r, ShiftDate = e.Shift?.ShiftDate ?? shiftDate }))
                .Where(x => 
                {
                    var canon = PumpConfiguration.GetFuelTypeDisplayName(x.PumpId, x.Reading.NozzleNumber, x.ShiftDate);
                    if (string.Equals(canon, fuelType, StringComparison.OrdinalIgnoreCase)) return true;
                    if (isCngTarget)
                    {
                        if (canon.Contains("CNG", StringComparison.OrdinalIgnoreCase)) return true;
                        if (x.Reading.FuelType != null && x.Reading.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                })
                .Select(x => x.Reading)
                .ToList();

            var litres = readings.Sum(r => r.SaleLitres);

            double amount;
            if (overrideRate.HasValue && overrideRate.Value > 0)
            {
                amount = litres * overrideRate.Value;
            }
            else
            {
                amount = readings.Sum(r => r.Amount);
                if (amount == 0 && litres > 0 && overrideRate.HasValue)
                {
                    amount = litres * overrideRate.Value;
                }
            }

            return (litres, amount);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get fuel totals for {FuelType}", fuelType);
            return (0, 0);
        }
    }

    /// <summary>
    /// Returns total litres dispensed for a given fuel type across all readings.
    /// </summary>
    public double GetTotalLitresByFuelType(List<NozzleReading> allReadings, string fuelType)
    {
        var isCngTarget = string.Equals(fuelType, "CNG", StringComparison.OrdinalIgnoreCase) || fuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase);
        return allReadings
            .Where(r => 
            {
                int pumpId = r.DsmEntry?.PumpId ?? 0;
                if (pumpId == 0)
                {
                    var match = PumpConfiguration.PumpNozzleMapping.FirstOrDefault(kv => kv.Value.Contains(r.NozzleNumber));
                    pumpId = match.Key;
                }
                var canon = PumpConfiguration.GetFuelTypeDisplayName(pumpId, r.NozzleNumber, r.DsmEntry?.Shift?.ShiftDate);
                if (string.Equals(canon, fuelType, StringComparison.OrdinalIgnoreCase)) return true;
                if (isCngTarget)
                {
                    if (canon.Contains("CNG", StringComparison.OrdinalIgnoreCase)) return true;
                    if (r.FuelType != null && r.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }).Sum(r => r.SaleLitres);
    }

    /// <summary>
    /// TABLE F — Builds reconciliation line items.
    /// </summary>
    public List<ReconciliationRowDto> BuildReconciliationRows(
        double msTesting, double hsdTesting, double hsdTesting2, double cngTesting, double phonePeCardMorning, double phonePeCardNight, double phonePeMorning, double phonePeNight, double petroCard,
        double debit, double creditCardMorning, double creditCardNight, double bankCash, double cashInHand,
        double expenses, Dictionary<string, double>? dynamicCollections = null, double others = 0)
    {
        var rows = new List<ReconciliationRowDto>
        {
            new() { Description = "Bank Cash", Amount = bankCash },
            new() { Description = "Cash In Hand", Amount = cashInHand },
            new() { Description = "PhonePe", Amount = phonePeMorning + phonePeNight },
            new() { Description = "PineLab Card", Amount = creditCardMorning + creditCardNight + phonePeCardMorning + phonePeCardNight },
            new() { Description = "PetroCard", Amount = petroCard },
            new() { Description = "Debtors", Amount = debit },
            new() { Description = "Expenses", Amount = expenses }
        };

        if (msTesting > 0) rows.Add(new() { Description = "MS Testing", Amount = msTesting });
        if (hsdTesting > 0) rows.Add(new() { Description = "HSD Testing I", Amount = hsdTesting });
        if (hsdTesting2 > 0) rows.Add(new() { Description = "HSD Testing II", Amount = hsdTesting2 });
        if (cngTesting > 0) rows.Add(new() { Description = "CNG Testing", Amount = cngTesting });

        if (dynamicCollections != null)
        {
            foreach (var kvp in dynamicCollections.Where(k => k.Value > 0 &&
                !string.Equals(k.Key?.Replace("_", "").Replace(" ", ""), "CASHDEPOSIT", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(k.Key?.Replace("_", "").Replace(" ", ""), "BANKCASH", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(k.Key?.Replace("_", "").Replace(" ", ""), "CASHINHAND", StringComparison.OrdinalIgnoreCase) &&
                !(others > 0 && (string.Equals(k.Key?.Replace("_", "").Replace(" ", ""), "OTHERS", StringComparison.OrdinalIgnoreCase) || string.Equals(k.Key?.Replace("_", "").Replace(" ", ""), "OTHER", StringComparison.OrdinalIgnoreCase)))))
            {
                rows.Add(new ReconciliationRowDto
                {
                    Description = kvp.Key,
                    Amount = kvp.Value
                });
            }
        }

        if (others > 0)
        {
            rows.Add(new ReconciliationRowDto
            {
                Description = "Others (Record)",
                Amount = others
            });
        }

        return rows;
    }


    /// <summary>
    /// Calculates the difference between gross fuel sale and reconciliation total.
    /// Positive = short, Negative = excess, Zero = balanced.
    /// </summary>
    public double CalculateDifference(double grossSaleFuel, double reconciliationTotal)
    {
        return reconciliationTotal - grossSaleFuel;
    }
}
