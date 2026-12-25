using System;
using System.Collections.Generic;
using System.Linq;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;

namespace FuelPro.Core.Services;

/// <summary>
/// Dynamically builds the Manager's Daily Data Entry Sheet (MDES) print model from SQLite operational
/// records, active Dev PumpMappings, TankDefinitions, AGS shift dips/stocks, and FuelTanker receipts.
/// </summary>
public static class DayTotalMdesReportBuilder
{
    public static DayTotalMdesPrintData Build(
        DayReportDto dayReport,
        DateTime startDate,
        DateTime endDate,
        IReadOnlyCollection<DsmEntry> allEntries,
        IReadOnlyCollection<PumpMapping> pumpMappings,
        IReadOnlyCollection<TankDefinition> tankDefinitions,
        IReadOnlyCollection<AgsShiftImport> shiftImports,
        IReadOnlyCollection<FuelTanker> tankers,
        IReadOnlyCollection<Expense> shiftExpenses,
        IReadOnlyCollection<CreditorRepayment> repayments,
        Setting? settings,
        IReadOnlyCollection<CollectionTypeMaster>? collectionTypes = null)
    {
        var dateEntries = (allEntries ?? Array.Empty<DsmEntry>())
            .Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= startDate.Date && e.Shift.ShiftDate.Date <= endDate.Date)
            .OrderBy(e => e.Shift!.ShiftDate)
            .ThenBy(e => GetShiftOrder(e.Shift!.ShiftType))
            .ThenBy(e => e.DsmEntryId)
            .ToList();

        var dayEntries = dateEntries
            .Where(e => NormalizeShift(e.Shift?.ShiftType) == "A")
            .ToList();
        var nightEntries = dateEntries
            .Where(e =>
            {
                var st = NormalizeShift(e.Shift?.ShiftType);
                return st == "B" || st == "C";
            })
            .ToList();

        // 1. Resolve dynamic active pump/nozzle mappings (falls back to PumpConfiguration if unseeded)
        var effectiveMappings = ResolveEffectiveMappings(pumpMappings, startDate);

        // Deduplicate nozzle readings per (ShiftId, NozzleNumber) in operational shift order
        var dayNozzleReadings = CollectDeduplicatedNozzleReadings(dayEntries);
        var nightNozzleReadings = CollectDeduplicatedNozzleReadings(nightEntries);

        // Pre-compute per-entry, per-product testing so each nozzle's DaySale / NightSale nets out testing accurately
        var dayNozzleTesting = AllocateEntryTestingToNozzles(dayEntries, effectiveMappings, startDate);
        var nightNozzleTesting = AllocateEntryTestingToNozzles(nightEntries, effectiveMappings, startDate);

        // 2. Group active pumps dynamically into Bay Pairs (MPDs): (Pump 1 & 2), (Pump 3 & 4), ...
        var pumpsOrdered = effectiveMappings
            .Select(m => m.PumpId)
            .Distinct()
            .OrderBy(p => p)
            .ToList();

        var nozzleRows = new List<MdesNozzleRowDto>();
        var nozzleRateSamples = new Dictionary<string, List<(double Litres, double Rate, double Amount)>>(StringComparer.OrdinalIgnoreCase);

        int srNo = 1;
        int mpdIndex = 1;
        for (int i = 0; i < pumpsOrdered.Count; i += 2)
        {
            var mpdPumpIds = pumpsOrdered.Skip(i).Take(2).ToList();
            string mpdLabel = mpdPumpIds.Count == 2
                ? $"MPD {mpdIndex} (Pump {mpdPumpIds[0]} & {mpdPumpIds[1]})"
                : $"MPD {mpdIndex} (Pump {mpdPumpIds[0]})";

            var mpdNozzles = effectiveMappings
                .Where(m => mpdPumpIds.Contains(m.PumpId))
                .OrderBy(m => m.NozzleNumber)
                .ToList();

            for (int nIdx = 0; nIdx < mpdNozzles.Count; nIdx++)
            {
                var map = mpdNozzles[nIdx];
                var productLabel = CanonicalProductLabel(map.FuelType);

                var dList = dayNozzleReadings.TryGetValue(map.NozzleNumber, out var dl) ? dl : new List<NozzleReading>();
                var nList = nightNozzleReadings.TryGetValue(map.NozzleNumber, out var nl) ? nl : new List<NozzleReading>();

                double dayOpening = dList.Count > 0 ? dList.First().OpeningReading : 0d;
                double dayClosing = dList.Count > 0 ? dList.Last().ClosingReading : 0d;
                double dayTesting = dayNozzleTesting.TryGetValue(map.NozzleNumber, out var dt) ? dt : 0d;
                double dayRawLitres = dList.Sum(r => Math.Max(0d, r.ClosingReading - r.OpeningReading));
                double daySale = Math.Max(0d, dayRawLitres - dayTesting);

                double nightOpening;
                double nightClosing;
                double nightTesting = nightNozzleTesting.TryGetValue(map.NozzleNumber, out var nt) ? nt : 0d;
                double nightSale;

                if (nList.Count > 0)
                {
                    nightOpening = nList.First().OpeningReading;
                    nightClosing = nList.Last().ClosingReading;
                    double nightRawLitres = nList.Sum(r => Math.Max(0d, r.ClosingReading - r.OpeningReading));
                    nightSale = Math.Max(0d, nightRawLitres - nightTesting);
                }
                else
                {
                    // When night shift has no reading for this MPD/nozzle (e.g. closed overnight), closing = opening = dayClosing
                    nightOpening = dayClosing;
                    nightClosing = dayClosing;
                    nightSale = 0d;
                }

                double totalSale = daySale + nightSale;

                // Accumulate actual rates & net amounts per product from readings
                double weightedRate = ResolveReadingRate(dList, nList, settings, tankDefinitions, map.FuelType);
                double rowAmount = 0d;
                foreach (var r in dList)
                {
                    double raw = Math.Max(0d, r.ClosingReading - r.OpeningReading);
                    double rRate = r.Rate > 0 ? r.Rate : weightedRate;
                    rowAmount += raw * rRate;
                }
                rowAmount -= dayTesting * (dList.LastOrDefault(r => r.Rate > 0)?.Rate ?? weightedRate);
                foreach (var r in nList)
                {
                    double raw = Math.Max(0d, r.ClosingReading - r.OpeningReading);
                    double rRate = r.Rate > 0 ? r.Rate : weightedRate;
                    rowAmount += raw * rRate;
                }
                rowAmount -= nightTesting * (nList.LastOrDefault(r => r.Rate > 0)?.Rate ?? weightedRate);
                rowAmount = Math.Max(0d, rowAmount);

                if (!nozzleRateSamples.TryGetValue(productLabel, out var list))
                {
                    list = new List<(double, double, double)>();
                    nozzleRateSamples[productLabel] = list;
                }
                list.Add((totalSale, weightedRate, rowAmount));

                nozzleRows.Add(new MdesNozzleRowDto
                {
                    SrNo = srNo++,
                    MpdLabel = mpdLabel,
                    IsFirstInMpd = nIdx == 0,
                    MpdRowSpan = nIdx == 0 ? mpdNozzles.Count : 0,
                    PumpId = map.PumpId,
                    NozzleNumber = map.NozzleNumber,
                    Product = productLabel,
                    DayClosing = Math.Round(dayClosing, 2),
                    DayOpening = Math.Round(dayOpening, 2),
                    DayTesting = Math.Round(dayTesting, 2),
                    DaySale = Math.Round(daySale, 2),
                    NightClosing = Math.Round(nightClosing, 2),
                    NightOpening = Math.Round(nightOpening, 2),
                    NightTesting = Math.Round(nightTesting, 2),
                    NightSale = Math.Round(nightSale, 2),
                    TotalSaleAccToMeter = Math.Round(totalSale, 2)
                });
            }

            mpdIndex++;
        }

        // 3. Active product rates header badges (matching dynamic configured products)
        var orderedProducts = ResolveOrderedProducts(effectiveMappings, tankDefinitions, nozzleRows);
        var productRates = new List<MdesFuelRateBadgeDto>();
        foreach (var prod in orderedProducts)
        {
            double rate = ResolveEffectiveProductRate(prod, nozzleRateSamples, settings, tankDefinitions);
            productRates.Add(new MdesFuelRateBadgeDto
            {
                Product = prod,
                Rate = Math.Round(rate, 2)
            });
        }

        // 4. Financial Day vs Night Breakdown (anchored to DayReportDto totals so totals never diverge)
        var (financialRows, totalCollection, expectedCollection, difference) = BuildFinancialBreakdown(
            dayReport,
            dateEntries,
            dayEntries,
            nightEntries,
            shiftExpenses ?? Array.Empty<Expense>(),
            repayments ?? Array.Empty<CreditorRepayment>(),
            startDate,
            endDate,
            collectionTypes);

        // 5. Creditor Descriptions table (DSM | Debtor / Vehicle / Slip | Amount)
        var rawDebitRows = dateEntries
            .SelectMany(e => (e.DebitEntries ?? Enumerable.Empty<DebitEntry>())
                .Where(d => !DebitEntry.IsChequeBounceCharge(d))
                .Select(d => new { e.DsmName, ShiftType = e.Shift?.ShiftType ?? "", Debit = d }))
            .ToList();

        var creditorDescriptions = rawDebitRows.Count > 0
            ? rawDebitRows.Select(x =>
            {
                var d = x.Debit;
                var descParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(d.DebtorName)) descParts.Add(d.DebtorName.Trim());
                if (!string.IsNullOrWhiteSpace(d.VehicleNumber) && d.VehicleNumber != "—") descParts.Add(d.VehicleNumber.Trim());
                var slipOrCheque = !string.IsNullOrWhiteSpace(d.SlipNumber) ? d.SlipNumber.Trim() : d.ChequeNo?.Trim();
                if (!string.IsNullOrWhiteSpace(slipOrCheque) && slipOrCheque != "—") descParts.Add($"#{slipOrCheque}");
                return new MdesCreditorDescriptionRowDto
                {
                    Dsm = $"{x.ShiftType} | {x.DsmName}".Trim(' ', '|'),
                    Description = string.Join(" - ", descParts),
                    Amount = Math.Round((double)d.Amount, 2)
                };
            }).ToList()
            : (dayReport.CreditorRows ?? new List<DebitRegisterRowDto>())
                .Select(c =>
                {
                    var descParts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(c.DebtorName)) descParts.Add(c.DebtorName.Trim());
                    if (!string.IsNullOrWhiteSpace(c.ChequeNo) && c.ChequeNo != "—") descParts.Add($"#{c.ChequeNo.Trim()}");
                    return new MdesCreditorDescriptionRowDto
                    {
                        Dsm = c.DsmName ?? "",
                        Description = string.Join(" - ", descParts),
                        Amount = Math.Round(c.Amount, 2)
                    };
                }).ToList();

        // 6. Bottom Product Stock & Dip Table (1..9 + Rate + Total Amount)
        var productStockRows = BuildProductStockRows(
            orderedProducts,
            nozzleRows,
            nozzleRateSamples,
            tankDefinitions ?? Array.Empty<TankDefinition>(),
            shiftImports ?? Array.Empty<AgsShiftImport>(),
            tankers ?? Array.Empty<FuelTanker>(),
            dayReport.TankSummary,
            startDate,
            endDate,
            settings);

        return new DayTotalMdesPrintData
        {
            StationName = !string.IsNullOrWhiteSpace(dayReport.StationName)
                ? dayReport.StationName
                : (settings?.PumpStationName ?? "PETROLEUM"),
            StationSubtitle = settings?.StationSubtitle ?? string.Empty,
            StationAddress = settings?.StationAddress ?? string.Empty,
            StationContact = settings?.StationContact ?? string.Empty,
            DateString = dayReport.DateString,
            PrintedAt = DateTime.Now.ToString("dd-MMM-yyyy hh:mm tt"),
            Shift1Manager = dayReport.Shift1Manager ?? string.Empty,
            Shift2Manager = dayReport.Shift2Manager ?? string.Empty,
            Shift3Manager = dayReport.Shift3Manager ?? string.Empty,
            ProductRates = productRates,
            NozzleRows = nozzleRows,
            FinancialRows = financialRows,
            TotalCollection = Math.Round(totalCollection, 2),
            ExpectedCollection = Math.Round(expectedCollection, 2),
            Difference = Math.Round(difference, 2),
            CreditorDescriptions = creditorDescriptions,
            CreditorsDescriptionTotal = Math.Round(creditorDescriptions.Sum(x => x.Amount), 2),
            ProductStockRows = productStockRows,
            TotalDaySaleLitres = Math.Round(productStockRows.Sum(p => p.DaySaleMeter), 2),
            TotalNightSaleLitres = Math.Round(productStockRows.Sum(p => p.NightSaleMeter), 2),
            GrandTotalSaleLitres = Math.Round(productStockRows.Sum(p => p.TotalSaleMeter), 2),
            GrandTotalFuelAmount = Math.Round(productStockRows.Sum(p => p.TotalAmount), 2)
        };
    }

    private static List<PumpMapping> ResolveEffectiveMappings(
        IReadOnlyCollection<PumpMapping> pumpMappings,
        DateTime refDate)
    {
        var active = (pumpMappings ?? Array.Empty<PumpMapping>())
            .Where(m => m.IsActive)
            .OrderBy(m => m.PumpId)
            .ThenBy(m => m.NozzleNumber)
            .ToList();

        if (active.Count > 0)
            return active;

        var fallback = new List<PumpMapping>();
        foreach (var item in PumpConfiguration.GetPumpDisplayItems(refDate))
        {
            var nozzles = PumpConfiguration.GetNozzlesForPump(item.PumpId, refDate) ?? Array.Empty<int>();
            foreach (var n in nozzles)
            {
                string fuel = PumpConfiguration.NozzleFuelStringMap.TryGetValue((item.PumpId, n), out var mappedFuel) && !string.IsNullOrWhiteSpace(mappedFuel)
                    ? mappedFuel
                    : PumpConfiguration.GetFuelTypeDisplayName(item.PumpId, n, refDate);
                fallback.Add(new PumpMapping
                {
                    PumpId = item.PumpId,
                    NozzleNumber = n,
                    FuelType = fuel,
                    TankName = PumpConfiguration.GetTankName(item.PumpId, n, refDate),
                    IsActive = true
                });
            }
        }
        return fallback.OrderBy(m => m.PumpId).ThenBy(m => m.NozzleNumber).ToList();
    }

    private static Dictionary<int, List<NozzleReading>> CollectDeduplicatedNozzleReadings(List<DsmEntry> entries)
    {
        var dedupByShiftNozzle = new Dictionary<(int ShiftId, int NozzleNumber), NozzleReading>();
        foreach (var entry in entries)
        {
            if (entry.NozzleReadings == null) continue;
            foreach (var nr in entry.NozzleReadings)
            {
                var key = (entry.ShiftId, nr.NozzleNumber);
                if (!dedupByShiftNozzle.TryGetValue(key, out var existing))
                {
                    dedupByShiftNozzle[key] = nr;
                }
                else
                {
                    double existingDiff = Math.Max(0, existing.ClosingReading - existing.OpeningReading);
                    double newDiff = Math.Max(0, nr.ClosingReading - nr.OpeningReading);
                    if (newDiff > existingDiff || (nr.ClosingReading > existing.ClosingReading && existing.ClosingReading <= 0))
                    {
                        dedupByShiftNozzle[key] = nr;
                    }
                }
            }
        }

        return dedupByShiftNozzle.Values
            .GroupBy(n => n.NozzleNumber)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(r => r.DsmEntry?.Shift?.ShiftDate ?? DateTime.MinValue)
                      .ThenBy(r => GetShiftOrder(r.DsmEntry?.Shift?.ShiftType))
                      .ThenBy(r => r.NozzleReadingId)
                      .ToList());
    }

    private static Dictionary<int, double> AllocateEntryTestingToNozzles(
        List<DsmEntry> entries,
        List<PumpMapping> mappings,
        DateTime refDate)
    {
        var result = new Dictionary<int, double>();
        var nozzleFuelMap = mappings.ToDictionary(m => m.NozzleNumber, m => CanonicalProductLabel(m.FuelType));

        foreach (var entry in entries)
        {
            if (entry.TestingEntries == null || entry.TestingEntries.Count == 0) continue;

            var entryNozzles = (entry.NozzleReadings ?? Enumerable.Empty<NozzleReading>())
                .OrderBy(n => n.NozzleNumber)
                .ToList();
            if (entryNozzles.Count == 0) continue;

            foreach (var t in entry.TestingEntries)
            {
                var tankName = PumpConfiguration.GetTestingTankCategory(t.FuelType, entry.PumpId, entry.Shift?.ShiftDate ?? refDate);
                if (!PumpConfiguration.IsTestingEnabledForTank(tankName))
                    continue;

                if (t.Litres <= 0) continue;

                var testingProd = CanonicalProductLabel(t.FuelType);
                var matchingNozzles = entryNozzles
                    .Where(n =>
                    {
                        var np = nozzleFuelMap.TryGetValue(n.NozzleNumber, out var mappedProd)
                            ? mappedProd
                            : CanonicalProductLabel(n.FuelType);
                        return FuelsMatchNormalized(np, testingProd);
                    })
                    .ToList();

                if (matchingNozzles.Count == 0)
                    matchingNozzles = entryNozzles;

                // Prefer nozzle that actually has enough positive meter diff so Day/Night sale stays non-negative
                var target = matchingNozzles
                    .OrderByDescending(n => Math.Max(0, n.ClosingReading - n.OpeningReading))
                    .First();

                result[target.NozzleNumber] = result.TryGetValue(target.NozzleNumber, out var cur)
                    ? cur + t.Litres
                    : t.Litres;
            }
        }

        return result;
    }

    private static (List<MdesFinancialRowDto> Rows, double Total, double Expected, double Difference) BuildFinancialBreakdown(
        DayReportDto dayReport,
        List<DsmEntry> allEntries,
        List<DsmEntry> dayEntries,
        List<DsmEntry> nightEntries,
        IReadOnlyCollection<Expense> shiftExpenses,
        IReadOnlyCollection<CreditorRepayment> repayments,
        DateTime startDate,
        DateTime endDate,
        IReadOnlyCollection<CollectionTypeMaster>? collectionTypes)
    {
        static double EffectiveCash(List<DsmEntry> scopeEntries, string cashType)
        {
            double denomSum = scopeEntries
                .SelectMany(e => e.CashDenominations ?? Enumerable.Empty<CashDenomination>())
                .Where(c => string.Equals(c.CashType, cashType, StringComparison.OrdinalIgnoreCase))
                .Sum(c => c.TotalAmount);
            if (denomSum > 0) return denomSum;

            if (string.Equals(cashType, "Cash1", StringComparison.OrdinalIgnoreCase))
                return scopeEntries.Sum(e => e.PaymentCollection?.CashDeposit ?? 0);
            if (string.Equals(cashType, "Cash2", StringComparison.OrdinalIgnoreCase))
                return scopeEntries.Sum(e => e.Cash2TotalFromPaymentOrZero());
            if (string.Equals(cashType, "Cash3", StringComparison.OrdinalIgnoreCase))
                return 0;
            return 0;
        }

        double cash1Day = EffectiveCash(dayEntries, "Cash1");
        double cash23Day = EffectiveCash(dayEntries, "Cash2") + EffectiveCash(dayEntries, "Cash3");
        double cash1Night = EffectiveCash(nightEntries, "Cash1");
        double cash23Night = EffectiveCash(nightEntries, "Cash2") + EffectiveCash(nightEntries, "Cash3");

        // Scale Day/Night Cash1/Cash2+3 seamlessly if DayReportDto applied Cash1/Cash2 overrides
        double totalRawCash1 = cash1Day + cash1Night;
        double reportCash1 = dayReport.Cash1?.GrandTotal ?? totalRawCash1;
        if (Math.Abs(reportCash1 - totalRawCash1) > 0.01)
        {
            if (totalRawCash1 <= 0.01) cash1Day = reportCash1;
            else
            {
                double ratio = reportCash1 / totalRawCash1;
                cash1Day *= ratio;
                cash1Night *= ratio;
            }
        }

        double totalRawCash23 = cash23Day + cash23Night;
        double reportCash23 = (dayReport.Cash2?.GrandTotal ?? 0) + (dayReport.Cash3?.GrandTotal ?? 0);
        if (Math.Abs(reportCash23 - totalRawCash23) > 0.01 && totalRawCash23 <= 0.01)
        {
            cash23Day = reportCash23;
        }

        var daySplit = SplitDigitalCollections(dayEntries);
        var nightSplit = SplitDigitalCollections(nightEntries);

        double credDay = dayEntries.SelectMany(e => e.DebitEntries ?? Enumerable.Empty<DebitEntry>()).Where(d => !DebitEntry.IsChequeBounceCharge(d)).Sum(d => (double)d.Amount);
        double credNight = nightEntries.SelectMany(e => e.DebitEntries ?? Enumerable.Empty<DebitEntry>()).Where(d => !DebitEntry.IsChequeBounceCharge(d)).Sum(d => (double)d.Amount);

        double expDay = dayEntries.SelectMany(e => e.Expenses ?? Enumerable.Empty<Expense>()).Sum(x => (double)x.Amount);
        double expNight = nightEntries.SelectMany(e => e.Expenses ?? Enumerable.Empty<Expense>()).Sum(x => (double)x.Amount);

        // Shift-level expenses (not tied to a DsmEntry)
        foreach (var se in shiftExpenses.Where(x => x.DsmEntryId == null && x.Shift != null && x.Shift.ShiftDate.Date >= startDate.Date && x.Shift.ShiftDate.Date <= endDate.Date))
        {
            if (NormalizeShift(se.Shift?.ShiftType) == "A") expDay += (double)se.Amount;
            else expNight += (double)se.Amount;
        }

        // Receipts / Repayments (direct office recoveries by shift + DSM settled repayments if any)
        double recDay = 0;
        double recNight = 0;
        foreach (var r in repayments)
        {
            var d = r.RepaymentDate.Date;
            if (d < startDate.Date || d > endDate.Date) continue;
            if (r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)) continue;
            var st = (r.ShiftNumber ?? string.Empty).Trim().ToUpperInvariant();
            if (st == "B" || st == "C" || st == "NIGHT") recNight += r.Amount;
            else recDay += r.Amount;
        }

        var rows = new List<MdesFinancialRowDto>
        {
            new() { Description = "CASH Advance", Amount = Math.Round(cash1Day, 2) },
            new() { Description = "CASH (Ev 8 PM)", Amount = Math.Round(cash23Day, 2) },
            new() { Description = "CASH Ngt Shift Adv", Amount = Math.Round(cash1Night, 2) },
            new() { Description = "CASH (Morn 8 AM)", Amount = Math.Round(cash23Night, 2) },
            new() { Description = "MOBIKWIK / PHONEPE (Day)", Amount = Math.Round(daySplit.PhonePe, 2) },
            new() { Description = "PHONE PAY (Ngt)", Amount = Math.Round(nightSplit.PhonePe, 2) },
            new() { Description = "PINELABS (Day)", Amount = Math.Round(daySplit.PineLabs, 2) },
            new() { Description = "PINELABS (Ngt)", Amount = Math.Round(nightSplit.PineLabs, 2) },
            new() { Description = "OTP (DAY 8am-8pm)", Amount = Math.Round(daySplit.OtpAndDynamic, 2) },
            new() { Description = "OTP (NGT 8pm-8am)", Amount = Math.Round(nightSplit.OtpAndDynamic, 2) },
            new() { Description = "PETRO CARD (DAY)", Amount = Math.Round(daySplit.PetroCard, 2) },
            new() { Description = "PETRO CARD (NGT)", Amount = Math.Round(nightSplit.PetroCard, 2) },
            new() { Description = "CREDITORS (DAY)", Amount = Math.Round(credDay, 2) },
            new() { Description = "CREDITORS (NGT)", Amount = Math.Round(credNight, 2) },
            new() { Description = "EXPENSES (DAY)", Amount = Math.Round(expDay, 2) },
            new() { Description = "EXPENSES (NIGHT)", Amount = Math.Round(expNight, 2) },
            new() { Description = "RECEIPTS (DAY)", Amount = Math.Round(recDay, 2) },
            new() { Description = "RECEIPTS (NIGHT)", Amount = Math.Round(recNight, 2) }
        };

        if (dayReport.CollectionReduction > 0.005)
        {
            rows.Add(new MdesFinancialRowDto
            {
                Description = "Collection Reduction (−)",
                Amount = -Math.Round(dayReport.CollectionReduction, 2)
            });
        }

        // Keep total aligned with DayReportDto.ActualCollection when DayReportDto has Oil/DEF or special modes
        double total = dayReport.ActualCollection > 0 ? dayReport.ActualCollection : rows.Sum(r => r.Amount);
        double expected = dayReport.ExpectedCollection;
        double diff = dayReport.Difference;

        return (rows, total, expected, diff);
    }

    private static (double PhonePe, double PineLabs, double OtpAndDynamic, double PetroCard) SplitDigitalCollections(List<DsmEntry> entries)
    {
        double ph = 0, pl = 0, otpDyn = 0, pc = 0;

        foreach (var entry in entries)
        {
            var pay = entry.PaymentCollection;
            double qrSum = entry.QrPayments?.Sum(q => q.Amount) ?? 0;

            if (pay == null)
            {
                ph += qrSum;
                continue;
            }

            var items = pay.GetAllItems();
            double scalarPh = pay.PhonePeMorning + pay.PhonePeNight + pay.PhonePeDay + pay.PhonePe +
                              pay.PhonePeCardMorning + pay.PhonePeCardNight + pay.PhonePeCardDay;
            double scalarPl = pay.CreditCardMorning + pay.CreditCardNight + pay.CreditCardDay + pay.CreditCard;
            double scalarPc = pay.PetroCardMorning + pay.PetroCardNight + pay.PetroCardDay + pay.PetroCard;

            double phTidItems = 0, phOtp = 0, plTidItems = 0, plOtp = 0, pcTidItems = 0, pcOtp = 0, extraDyn = 0;
            bool hasPhItems = false, hasPlItems = false, hasPcItems = false;

            foreach (var item in items)
            {
                if (item.IsSyntheticSummary) continue;
                var normCode = PaymentCollection.NormalizeCollectionTypeCode(item.CollectionTypeCode);
                bool isOtpItem = !string.IsNullOrWhiteSpace(item.Otp);

                if (normCode == "PHONEPE")
                {
                    hasPhItems = true;
                    if (isOtpItem) phOtp += item.Amount;
                    else phTidItems += item.Amount;
                }
                else if (normCode == "CREDIT_CARD" || normCode == "PINELABS" || normCode == "PINELAB_CARD")
                {
                    hasPlItems = true;
                    if (isOtpItem) plOtp += item.Amount;
                    else plTidItems += item.Amount;
                }
                else if (normCode == "PETROCARD")
                {
                    hasPcItems = true;
                    if (isOtpItem) pcOtp += item.Amount;
                    else pcTidItems += item.Amount;
                }
                else
                {
                    extraDyn += item.Amount;
                }
            }

            ph += (hasPhItems ? Math.Max(phTidItems, Math.Max(0, scalarPh - phOtp)) : scalarPh) + qrSum;
            pl += hasPlItems ? Math.Max(plTidItems, Math.Max(0, scalarPl - plOtp)) : scalarPl;
            pc += hasPcItems ? Math.Max(pcTidItems, Math.Max(0, scalarPc - pcOtp)) : scalarPc;

            // Include OTP and dynamic items not already counted in PhonePe/CreditCard/PetroCard
            otpDyn += phOtp + plOtp + pcOtp + (extraDyn > 0 ? extraDyn : pay.DynamicItemsTotal) + pay.Others;
        }

        return (ph, pl, otpDyn, pc);
    }

    private static List<MdesProductStockRowDto> BuildProductStockRows(
        List<string> orderedProducts,
        List<MdesNozzleRowDto> nozzleRows,
        Dictionary<string, List<(double Litres, double Rate, double Amount)>> nozzleRateSamples,
        IReadOnlyCollection<TankDefinition> tankDefinitions,
        IReadOnlyCollection<AgsShiftImport> shiftImports,
        IReadOnlyCollection<FuelTanker> tankers,
        List<NozzleGroupDto>? tankSummary,
        DateTime startDate,
        DateTime endDate,
        Setting? settings)
    {
        var dayImport = shiftImports
            .Where(i => i.ImportDate.Date == startDate.Date && NormalizeShift(i.ShiftType) == "A")
            .OrderByDescending(i => i.ImportedAt)
            .FirstOrDefault();

        var prevNightImport = shiftImports
            .Where(i => i.ImportDate.Date == startDate.AddDays(-1).Date &&
                       (NormalizeShift(i.ShiftType) == "C" || NormalizeShift(i.ShiftType) == "B"))
            .OrderByDescending(i => GetShiftOrder(i.ShiftType))
            .ThenByDescending(i => i.ImportedAt)
            .FirstOrDefault();

        var endNightImport = shiftImports
            .Where(i => i.ImportDate.Date == endDate.Date &&
                       (NormalizeShift(i.ShiftType) == "C" || NormalizeShift(i.ShiftType) == "B"))
            .OrderByDescending(i => GetShiftOrder(i.ShiftType))
            .ThenByDescending(i => i.ImportedAt)
            .FirstOrDefault();

        var rows = new List<MdesProductStockRowDto>();
        foreach (var prod in orderedProducts)
        {
            var prodNozzles = nozzleRows.Where(r => FuelsMatchNormalized(r.Product, prod)).ToList();
            double daySale = prodNozzles.Sum(r => r.DaySale);
            double nightSale = prodNozzles.Sum(r => r.NightSale);
            double totalSale = daySale + nightSale;

            double rate = ResolveEffectiveProductRate(prod, nozzleRateSamples, settings, tankDefinitions);
            double totalAmount = nozzleRateSamples.TryGetValue(prod, out var samples) && samples.Count > 0
                ? samples.Sum(s => s.Amount)
                : totalSale * rate;

            // Morning Stock Acc to Meter Reading (1)
            var dayStocks = dayImport?.TankStocks?.Where(ts => FuelsMatchNormalized(ts.FuelType, prod)).ToList()
                            ?? new List<AgsTankStock>();
            var matchingTankGroups = (tankSummary ?? new List<NozzleGroupDto>())
                .Where(g => FuelsMatchNormalized(g.FuelType, prod))
                .ToList();

            double morningMeter = dayStocks.Count > 0
                ? dayStocks.Sum(s => s.OpeningStockLitres)
                : (matchingTankGroups.Count > 0 ? matchingTankGroups.Sum(g => g.OpeningStock) : 0);

            // Morning Dip & Stock (2)
            double? morningDipMm = null;
            double? morningDipStock = null;
            var prevStocks = prevNightImport?.TankStocks?.Where(ts => FuelsMatchNormalized(ts.FuelType, prod)).ToList()
                             ?? new List<AgsTankStock>();

            if (dayStocks.Any(s => s.OpeningDipMM > 0.001))
            {
                morningDipMm = Math.Round(dayStocks.Where(s => s.OpeningDipMM > 0.001).Average(s => s.OpeningDipMM), 2);
                morningDipStock = Math.Round(dayStocks.Sum(s => s.OpeningStockLitres), 2);
            }
            else if (prevStocks.Any(s => s.HasPhysicalDip || s.ClosingDipMM > 0.001))
            {
                morningDipMm = Math.Round(prevStocks.Average(s => s.ClosingDipMM), 2);
                morningDipStock = Math.Round(prevStocks.Sum(s => s.ClosingStockLitres), 2);
            }

            double? morningVariation = morningDipStock.HasValue
                ? Math.Round(morningDipStock.Value - morningMeter, 2)
                : null;

            // Today's Receipt (3) from FuelTankers (+ AgsTankStock receipts if no tankers logged)
            double tankerReceipts = tankers
                .Where(t => t.TankerDate.Date >= startDate.Date && t.TankerDate.Date <= endDate.Date &&
                            FuelsMatchNormalized(t.FuelType, prod))
                .Sum(t => t.Quantity);
            double agsReceipts = dayStocks.Sum(s => s.ReceiptLitres) +
                                 (endNightImport?.TankStocks?.Where(ts => FuelsMatchNormalized(ts.FuelType, prod)).Sum(s => s.ReceiptLitres) ?? 0);
            double receipt = tankerReceipts > 0 ? tankerReceipts : (matchingTankGroups.Sum(g => g.Receipts) > 0 ? matchingTankGroups.Sum(g => g.Receipts) : agsReceipts);

            // (5) Night Stock Acc to Meter Reading = (1) or (2) + (3) - (4)
            double baseMorningStock = morningDipStock ?? morningMeter;
            double nightMeter = baseMorningStock + receipt - daySale;

            // (6) Night Dip & Stock (Shift A closing physical measurement or DayReport TankGroup dip)
            double? nightDipMm = null;
            double? nightDipStock = null;
            if (dayStocks.Any(s => s.HasPhysicalDip || s.ClosingDipMM > 0.001))
            {
                nightDipMm = Math.Round(dayStocks.Average(s => s.ClosingDipMM), 2);
                nightDipStock = Math.Round(dayStocks.Sum(s => s.ClosingStockLitres), 2);
            }
            else if (matchingTankGroups.Any(g => g.HasMeasurement))
            {
                var measured = matchingTankGroups.Where(g => g.HasMeasurement).ToList();
                nightDipMm = Math.Round(measured.Average(g => g.DipMm), 2);
                nightDipStock = Math.Round(measured.Sum(g => g.PhysicalStock ?? 0), 2);
            }

            double? nightVariation = nightDipStock.HasValue
                ? Math.Round(nightDipStock.Value - nightMeter, 2)
                : null;

            // (8) Next Morning Stock Acc to Meter Reading = (5) - (7)
            double nextMorningMeter = nightMeter - nightSale;

            rows.Add(new MdesProductStockRowDto
            {
                Product = prod,
                MorningMeterStock = Math.Round(morningMeter, 2),
                MorningDipMm = morningDipMm,
                MorningDipStock = morningDipStock,
                MorningVariation = morningVariation,
                TodayReceipt = Math.Round(receipt, 2),
                DaySaleMeter = Math.Round(daySale, 2),
                NightMeterStock = Math.Round(nightMeter, 2),
                NightDipMm = nightDipMm,
                NightDipStock = nightDipStock,
                NightVariation = nightVariation,
                NightSaleMeter = Math.Round(nightSale, 2),
                NextMorningMeterStock = Math.Round(nextMorningMeter, 2),
                TotalSaleMeter = Math.Round(totalSale, 2),
                Rate = Math.Round(rate, 2),
                TotalAmount = Math.Round(totalAmount, 2)
            });
        }

        return rows;
    }

    private static List<string> ResolveOrderedProducts(
        List<PumpMapping> mappings,
        IReadOnlyCollection<TankDefinition> tanks,
        List<MdesNozzleRowDto> nozzleRows)
    {
        var products = nozzleRows
            .Select(n => n.Product)
            .Concat(mappings.Select(m => CanonicalProductLabel(m.FuelType)))
            .Concat((tanks ?? Array.Empty<TankDefinition>()).Select(t => CanonicalProductLabel(t.FuelType)))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => GetProductSortRank(p))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return products;
    }

    private static int GetProductSortRank(string p)
    {
        var u = p.Trim().ToUpperInvariant();
        if (u == "HSD" || u == "DIESEL") return 0;
        if (u == "SPEED" || u == "MS-II" || u == "POWER" || u == "XP") return 1;
        if (u == "MS" || u == "MS-I" || u == "PETROL") return 2;
        if (u == "CNG") return 3;
        return 10;
    }

    private static double ResolveReadingRate(
        List<NozzleReading> dayList,
        List<NozzleReading> nightList,
        Setting? settings,
        IReadOnlyCollection<TankDefinition>? tanks,
        string fuelType)
    {
        var sample = nightList.Concat(dayList).LastOrDefault(r => r.Rate > 0);
        if (sample != null) return sample.Rate;

        return ResolveRateFromSettingsOrTank(CanonicalProductLabel(fuelType), settings, tanks);
    }

    private static double ResolveEffectiveProductRate(
        string product,
        Dictionary<string, List<(double Litres, double Rate, double Amount)>> samples,
        Setting? settings,
        IReadOnlyCollection<TankDefinition>? tanks)
    {
        if (samples.TryGetValue(product, out var list) && list.Count > 0)
        {
            double totLitres = list.Sum(x => x.Litres);
            double totAmt = list.Sum(x => x.Amount);
            if (totLitres > 0.001 && totAmt > 0)
                return Math.Round(totAmt / totLitres, 2);

            var explicitRate = list.FirstOrDefault(x => x.Rate > 0).Rate;
            if (explicitRate > 0) return explicitRate;
        }
        return ResolveRateFromSettingsOrTank(product, settings, tanks);
    }

    private static double ResolveRateFromSettingsOrTank(
        string product,
        Setting? settings,
        IReadOnlyCollection<TankDefinition>? tanks)
    {
        var tankMatch = tanks?.FirstOrDefault(t => FuelsMatchNormalized(t.FuelType, product) && t.Rate is > 0);
        if (tankMatch?.Rate is > 0) return tankMatch.Rate.Value;

        if (settings != null)
        {
            if (settings.FuelRates != null)
            {
                foreach (var kv in settings.FuelRates)
                {
                    if (kv.Value > 0 && FuelsMatchNormalized(kv.Key, product))
                        return kv.Value;
                }
            }

            var u = product.Trim().ToUpperInvariant();
            if (u == "HSD" || u == "DIESEL") return settings.HsdRate;
            if (u == "SPEED" || u == "MS-II") return settings.MsIIRate;
            if (u == "MS" || u == "MS-I" || u == "PETROL") return settings.MsIRate;
            if (u == "CNG") return settings.CngRate;
        }

        return 0;
    }

    private static string CanonicalProductLabel(string? raw)
    {
        var u = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (u == "MS-I" || u == "MS I" || u == "PETROL" || u == "MS - 20KL") return "MS";
        if (u == "MS-II" || u == "MS II" || u == "SPEED" || u == "HSD - 20KL II" || u == "MS - 20KL II" || u.Contains("SPEED") || u.Contains("MS-II")) return "SPEED";
        if (u == "HSD" || u == "DIESEL" || u == "HSD - 20KL") return "HSD";
        if (u == "CNG") return "CNG";
        return string.IsNullOrWhiteSpace(raw) ? "HSD" : raw.Trim().ToUpperInvariant();
    }

    private static bool FuelsMatchNormalized(string? a, string? b)
        => AgsInventoryService.FuelMatches(a, b)
           || string.Equals(CanonicalProductLabel(a), CanonicalProductLabel(b), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeShift(string? shiftType) => (shiftType ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "I" or "SHIFT I" => "A",
        "II" or "SHIFT II" => "B",
        "III" or "SHIFT III" => "C",
        var other => other
    };

    private static int GetShiftOrder(string? shiftType) => NormalizeShift(shiftType) switch
    {
        "A" => 0,
        "B" => 1,
        "C" => 2,
        _ => 9
    };
}

internal static class MdesEntryExtensions
{
    internal static double Cash2TotalFromPaymentOrZero(this DsmEntry entry)
    {
        if (entry.CashDenominations != null && entry.CashDenominations.Count > 0)
            return entry.CashDenominations.Where(c => string.Equals(c.CashType, "Cash2", StringComparison.OrdinalIgnoreCase)).Sum(c => c.TotalAmount);
        return 0;
    }
}
