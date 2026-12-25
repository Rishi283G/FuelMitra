using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using Serilog;

namespace FuelPro.Core.Services;

public class ReportService : IReportService
{
    private readonly IShiftAggregationService _aggregation;
    private readonly IServiceProvider? _serviceProvider;
    private readonly IShiftCycleService _shiftCycleService;
    private readonly ILogger _logger = Log.ForContext<ReportService>();

    public ReportService(IShiftAggregationService aggregation, IServiceProvider? serviceProvider = null)
    {
        _aggregation = aggregation;
        _serviceProvider = serviceProvider;
        _shiftCycleService = serviceProvider?.GetService<IShiftCycleService>() ?? new ShiftCycleService();
    }

    public ShiftReportDto CalculateShiftReport(
        DateTime date,
        string shiftType,
        List<DsmEntry> entries,
        List<Expense> shiftExpenses,
        List<ShiftOtherCash> otherCashList,
        List<CreditorRepayment> repayments,
        double hsdRate, double msIRate, double msIIRate, double cngRate,
        BusinessDayTidSheet todayTid, BusinessDayTidSheet tomorrowTid,
        string stationName)
    {
        var dto = new ShiftReportDto
        {
            Date = date,
            DateString = date.ToString("dd/MM/yyyy"),
            ShiftLabel = _shiftCycleService.NormalizeShiftType(shiftType) == "A" ? "I" : _shiftCycleService.NormalizeShiftType(shiftType) == "B" ? "II" : "III",
            StationName = stationName
        };

        // 1. Fuel Sales (Table E / DSR)
        var entriesList = MergeConnectedPumpEntries(entries ?? new List<DsmEntry>());
        dto.FuelSales = BuildDynamicFuelSales(entriesList, hsdRate, msIRate, msIIRate, cngRate, date);
        dto.TotalFuelLitres = dto.FuelSales.Sum(f => f.Litres);
        dto.TotalFuelAmount = dto.FuelSales.Sum(f => f.Amount);
        dto.OtherCashTotal = otherCashList != null ? otherCashList.Sum(o => o.Amount) : 0;
        dto.GrandTotalSaleAmount = dto.TotalFuelAmount;

        // 2. DSM Summary (Table A)
        var colService = _serviceProvider?.GetService<ICollectionTypeService>();
        List<CollectionTypeMaster> allColTypes = new();
        if (colService != null)
        {
            try
            {
                var task = colService.GetAllCollectionTypesAsync();
                task.Wait(1000);
                if (task.IsCompletedSuccessfully)
                {
                    allColTypes = task.Result ?? new List<CollectionTypeMaster>();
                }
            }
            catch { }
        }

        var summaryRows = _aggregation.BuildDsmSummaryRows(entriesList, allColTypes);
        dto.DsmSummaryRows = summaryRows;
        dto.DsmSummaryTotals = _aggregation.BuildDsmSummaryTotalRow(summaryRows);
        dto.DsmShiftTotals = _aggregation.BuildDsmShiftTotals(summaryRows);

        // 3. Cash Summary (Table B)
        dto.Cash1 = _aggregation.AggregateCash(entriesList, "Cash1");
        dto.Cash2 = _aggregation.AggregateCash(entriesList, "Cash2");
        dto.Cash3 = _aggregation.AggregateCash(entriesList, "Cash3");

        // 4. Debtors (Table C)
        dto.CreditorRows = _aggregation.BuildCreditorRows(entriesList);
        dto.CreditorsTotal = dto.CreditorRows.Sum(c => c.Amount);

        // 5. Expenses (Table D)
        var shiftExpensesList = shiftExpenses ?? new List<Expense>();
        dto.ExpenseRows = _aggregation.BuildExpenseRows(entriesList, shiftExpensesList);
        dto.ExpensesTotal = dto.ExpenseRows.Where(r => !r.IsShiftLevel).Sum(e => e.Amount);

        // 6. Debtor Repayments
        var rawRepaymentsList = new List<CreditorRepayment>();
        var normShift = _shiftCycleService.NormalizeShiftType(shiftType);
        if (repayments != null)
        {
            foreach (var r in repayments)
            {
                if (!IsValidSettledRepayment(r)) continue;
                var classified = SettlementWindowResolver.Classify(r);
                DateTime repDate = classified.IsValid ? classified.BusinessDate : r.RepaymentDate.Date;
                if (repDate == date.Date)
                {
                    bool match = false;
                    var rShiftNorm = !string.IsNullOrWhiteSpace(r.ShiftNumber) ? _shiftCycleService.NormalizeShiftType(r.ShiftNumber) : null;
                    if (rShiftNorm != null)
                    {
                        match = string.Equals(rShiftNorm, normShift, StringComparison.OrdinalIgnoreCase);
                    }
                    else if (normShift == "B" && classified.SettlementWindow == "Day")
                    {
                        match = true;
                    }
                    else if (normShift == "C" && classified.SettlementWindow == "Night")
                    {
                        match = true;
                    }
                    else if (normShift == "A" && classified.SettlementWindow == "Morning")
                    {
                        match = true;
                    }

                    if (match)
                    {
                        rawRepaymentsList.Add(r);
                    }
                }
            }
        }
        var repaymentsList = DeduplicateRepayments(rawRepaymentsList);
        dto.DebtorRepaymentsTotal = repaymentsList.Sum(r => r.Amount);
        dto.DebtorRecoveriesTotal = repaymentsList.Where(r => !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
        dto.DsmRecoveriesTotal = repaymentsList.Where(r => r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
        double cashRep = 0, phonePeRep = 0, creditCardRep = 0, petroCardRep = 0, bankCashRep = 0;
        foreach (var r in repaymentsList)
        {
            AccumulateRepaymentModeTotals(
                r,
                ref cashRep,
                ref phonePeRep,
                ref creditCardRep,
                ref petroCardRep,
                ref bankCashRep);

            string refNo = "";
            if (!string.IsNullOrWhiteSpace(r.ReferenceDisplay) && r.ReferenceDisplay != "—")
            {
                refNo = r.ReferenceDisplay;
            }
            else
            {
                if (string.Equals(r.PaymentMode, "PhonePe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "Credit Card", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "PineLabs Card", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "PetroCard", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "Petro Card", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(r.CardTid)) parts.Add($"TID: {r.CardTid}");
                    if (!string.IsNullOrWhiteSpace(r.CardBatch)) parts.Add($"Batch: {r.CardBatch}");
                    refNo = parts.Count > 0 ? string.Join(", ", parts) : "";
                }
                else if (string.Equals(r.PaymentMode, "Bank Transfer", StringComparison.OrdinalIgnoreCase))
                {
                    refNo = !string.IsNullOrWhiteSpace(r.CardTid) ? $"Ref: {r.CardTid}" : "";
                }
                else if (string.Equals(r.PaymentMode, "Cheque", StringComparison.OrdinalIgnoreCase))
                {
                    refNo = !string.IsNullOrWhiteSpace(r.ChequeNo) ? $"Chq: {r.ChequeNo}" : (!string.IsNullOrWhiteSpace(r.CardTid) ? $"Chq: {r.CardTid}" : "");
                }
            }

            if (!r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase))
            {
                dto.DebtorRepayments.Add(new CreditorRepaymentPrintDto
                {
                    DebtorName = r.CreditorName,
                    CreditorName = r.CreditorName,
                    PaymentMode = r.PaymentMode,
                    RefNo = refNo,
                    ReferenceDisplay = refNo,
                    CardTid = r.CardTid ?? "",
                    CardBatch = r.CardBatch ?? "",
                    Tid = r.CardTid ?? "",
                    Batch = r.CardBatch ?? "",
                    ChequeNo = r.ChequeNo ?? "",
                    Amount = (decimal)r.Amount
                });
            }
        }

        // Build generic RepaymentBreakdown
        dto.CashRepayments = cashRep;
        dto.PhonePeRepayments = phonePeRep;
        dto.CreditCardRepayments = creditCardRep;
        dto.PetroCardRepayments = petroCardRep;
        dto.BankCashRepayments = bankCashRep;
        dto.RepaymentBreakdown = repaymentsList
            .GroupBy(r => r.PaymentMode ?? "Unknown")
            .Select(g => new RepaymentBreakdownDto
            {
                PaymentMethod = g.Key,
                Amount = g.Sum(x => x.Amount),
                IsReconcilable = IsReconcilableMode(g.Key)
            }).ToList();

        double reconcilableRecoveriesTotal = dto.CashRepayments + dto.PhonePeRepayments
            + dto.CreditCardRepayments + dto.PetroCardRepayments;

        // 7. Oil & DEF Sales (Phase 3/4 Product Sales vs Unified Informational Oil/DEF)
        var featureService = _serviceProvider?.GetService<IFeatureToggleService>();
        bool isUnifiedMode = featureService?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;
        bool includeDebtorRepayment = featureService?.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false) ?? false;

        dto.ManualOilSaleTotal = isUnifiedMode
            ? entriesList.Where(e => !e.ReconciledToPumpId.HasValue).Sum(e => (double)e.OilSale)
            : 0;
        dto.ManualDefSaleTotal = isUnifiedMode
            ? entriesList.Where(e => !e.ReconciledToPumpId.HasValue).Sum(e => (double)e.DefSale)
            : 0;

        bool suppressLegacyOilDefLogs = isUnifiedMode && (dto.ManualOilSaleTotal > 0.005 || dto.ManualDefSaleTotal > 0.005
            || entriesList.All(e => string.Equals((e.DsmName ?? string.Empty).Trim(), "Unified", StringComparison.OrdinalIgnoreCase)));
        if (!suppressLegacyOilDefLogs)
        {
            var oilDefResult = ExtractOilDefSales(
                entriesList,
                date,
                _serviceProvider,
                filterToEntryShifts: true,
                reportShiftType: shiftType);
            dto.OilDefSales = oilDefResult.Rows;
            dto.OilDefSalesTotal = oilDefResult.Total;
        }

        // 8. Aggregated Digital Collections from DB Entries
        double phonePeMorning = 0;
        double phonePeNight = 0;
        double phonePeCardMorning = 0;
        double phonePeCardNight = 0;
        double creditCardMorning = 0;
        double creditCardNight = 0;
        double petroCardMorning = 0;
        double petroCardNight = 0;
        double petroCard = 0;

        foreach (var entry in entriesList)
        {
            var pc = entry.PaymentCollection;
            double qrSum = entry.QrPayments?.Sum(q => q.Amount) ?? 0;
            double qrM = entry.QrPayments?.Where(q => q.Slot == "Morning" || q.Slot == "Day" || string.IsNullOrEmpty(q.Slot)).Sum(q => q.Amount) ?? 0;
            double qrN = entry.QrPayments?.Where(q => q.Slot == "Night" || (normShift == "C" && string.IsNullOrEmpty(q.Slot))).Sum(q => q.Amount) ?? 0;

            if (normShift == "B")
            {
                phonePeMorning += (pc?.PhonePeDay ?? 0) + qrSum;
                phonePeCardMorning += pc?.PhonePeCardDay ?? 0;
                creditCardMorning += pc?.CreditCardDay ?? 0;
                petroCardMorning += (pc?.PetroCardDay ?? 0) > 0 ? pc.PetroCardDay : (pc?.PetroCardMorning ?? 0);
                petroCard += (pc?.PetroCardDay ?? 0) > 0 ? pc.PetroCardDay : (pc?.PetroCardMorning ?? 0);
            }
            else if (normShift == "C")
            {
                phonePeNight += (pc?.PhonePeNight ?? 0) + qrSum;
                phonePeCardNight += pc?.PhonePeCardNight ?? 0;
                creditCardNight += pc?.CreditCardNight ?? 0;
                petroCardNight += (pc?.PetroCardNight ?? 0) > 0 ? pc.PetroCardNight : (pc?.PetroCardMorning ?? 0);
                petroCard += (pc?.PetroCardNight ?? 0) > 0 ? pc.PetroCardNight : (pc?.PetroCardMorning ?? 0);
            }
            else
            {
                phonePeMorning += (pc?.PhonePeMorning ?? 0) + qrM;
                phonePeNight += (pc?.PhonePeNight ?? 0) + qrN;
                phonePeCardMorning += pc?.PhonePeCardMorning ?? 0;
                phonePeCardNight += pc?.PhonePeCardNight ?? 0;
                creditCardMorning += pc?.CreditCardMorning ?? 0;
                creditCardNight += pc?.CreditCardNight ?? 0;
                petroCardMorning += pc?.PetroCardMorning ?? 0;
                petroCardNight += pc?.PetroCardNight ?? 0;
                petroCard += (pc?.PetroCardMorning ?? 0) + (pc?.PetroCardNight ?? 0);
            }
        }

        dto.PetroCardMorning = petroCardMorning;
        dto.PetroCardNight = petroCardNight;

        double shiftPetroTotal = summaryRows.Sum(r => r.PetroCardTotal);
        if (shiftPetroTotal > 0)
        {
            petroCard = shiftPetroTotal;
            dto.PetroCardMorning = summaryRows.Sum(r => r.PetroCardMorning + r.PetroCardDay);
            dto.PetroCardNight = summaryRows.Sum(r => r.PetroCardNight);
        }

        // Debtor repayments excluded from operational sales totals per client specification
        double finalCashDeposit = ResolveEffectiveCash1Total(entriesList, dto.Cash1.GrandTotal);
        dto.Cash1.GrandTotal = finalCashDeposit;
        double finalCashInHand = ResolveEffectiveCash2Total(entriesList, summaryRows, dto.Cash2.GrandTotal);
        dto.Cash2.GrandTotal = finalCashInHand;
        double finalPhonePeMorning = phonePeMorning;
        double finalPhonePeNight = phonePeNight;
        double finalCreditCardMorning = creditCardMorning;
        double finalCreditCardNight = creditCardNight;
        double finalPetroCard = petroCard;
        double finalPhonePeCardMorning = phonePeCardMorning;
        double finalPhonePeCardNight = phonePeCardNight;

        // 9. Testing summary totals (Tank-Wise, excluding disabled testing / CNG)
        var testingByTank = new Dictionary<string, (double Amount, double Volume, double Rate, string FuelType)>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entriesList)
        {
            var distinctTesting = (entry.TestingEntries ?? new List<TestingEntry>())
                .GroupBy(t => !string.IsNullOrWhiteSpace(t.FuelType) && t.FuelType != "MS" && t.FuelType != "HSD" ? t.FuelType.Trim().ToUpperInvariant() : t.TestingId.ToString())
                .Select(g => g.Last())
                .ToList();

            foreach (var t in distinctTesting)
            {
                var tankName = PumpConfiguration.GetTestingTankCategory(t.FuelType, entry.PumpId, date.Date);
                if (!PumpConfiguration.IsTestingEnabledForTank(tankName))
                {
                    continue; // Skip tanks with HasTesting == false (e.g. CNG)
                }

                double tAmt = t.Amount > 0 ? (double)t.Amount : (double)(t.Litres * t.Rate);
                double tVol = (double)t.Litres;
                double tRate = t.Rate > 0 ? (double)t.Rate : (tVol > 0 ? tAmt / tVol : 0);

                if (testingByTank.TryGetValue(tankName, out var existing))
                {
                    testingByTank[tankName] = (existing.Amount + tAmt, existing.Volume + tVol, tRate > 0 ? tRate : existing.Rate, existing.FuelType);
                }
                else
                {
                    var fuelType = PumpConfiguration.GetFuelTypeDisplayName(entry.PumpId, int.TryParse(t.FuelType, out var n) ? n : 1, date.Date);
                    testingByTank[tankName] = (tAmt, tVol, tRate, fuelType);
                }
            }
        }

        var testingSummaryList = new List<TestingSummaryItem>();
        foreach (var kvp in testingByTank)
        {
            testingSummaryList.Add(new TestingSummaryItem
            {
                TankName = kvp.Key,
                FuelType = kvp.Value.FuelType,
                VolumeLitres = kvp.Value.Volume,
                Rate = kvp.Value.Rate,
                Amount = kvp.Value.Amount
            });
        }
        dto.TestingSummaryItems = testingSummaryList;
        double testingTotal = testingSummaryList.Sum(t => t.Amount);

        // DSR Presentation (Actual Customer Sales = Gross Meter Sales - Correctly Matched Testing)
        var (dsrSales, dsrLitres, dsrAmount) = BuildDsrFuelSales(dto.FuelSales, testingSummaryList);
        dto.DsrFuelSales = dsrSales;
        dto.DsrTotalFuelLitres = dsrLitres;
        dto.DsrTotalFuelAmount = dsrAmount;

        // 10. DSM Short calculation
        double totalDsmShort = CalculateDsmShort(entriesList);
        dto.TotalDsmShort = totalDsmShort;

        // 11. Standardized dynamic collection categories with audit breakdown (Oil & DEF sales excluded from Final Reconciliation)
        if (allColTypes.Count == 0 && colService != null)
        {
            try
            {
                var task = colService.GetAllCollectionTypesAsync();
                task.Wait(1000);
                if (task.IsCompletedSuccessfully)
                {
                    allColTypes = task.Result ?? new List<CollectionTypeMaster>();
                }
            }
            catch { }
        }

        var phType = allColTypes.FirstOrDefault(c => c.IsActive && string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "PHONEPE", StringComparison.OrdinalIgnoreCase))
            ?? allColTypes.FirstOrDefault(c => string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "PHONEPE", StringComparison.OrdinalIgnoreCase));

        var ccType = allColTypes.FirstOrDefault(c => c.IsActive && (
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CREDITCARD" ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CREDITDEBITCARD" ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CARD"))
            ?? allColTypes.FirstOrDefault(c => {
                string nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc == "CREDITCARD" || nc == "CREDITDEBITCARD" || nc == "CARD";
            });

        var pcType = allColTypes.FirstOrDefault(c => c.IsActive && (
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "").Contains("PETROCARD") ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "PETRO"))
            ?? allColTypes.FirstOrDefault(c => {
                string nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc.Contains("PETROCARD") || nc == "PETRO";
            });

        var cdType = allColTypes.FirstOrDefault(c => c.IsActive && string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "CASHDEPOSIT", StringComparison.OrdinalIgnoreCase))
            ?? allColTypes.FirstOrDefault(c => string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "CASHDEPOSIT", StringComparison.OrdinalIgnoreCase));

        bool phActive = phType?.IsActive ?? (allColTypes.Count == 0);
        bool ccActive = ccType != null ? ccType.IsActive : (allColTypes.Count == 0);
        bool pcActive = pcType?.IsActive ?? (allColTypes.Count == 0);
        bool cdActive = cdType?.IsActive ?? true;

        string phName = phType?.DisplayName ?? "PhonePe";
        string ccName = ccType?.DisplayName ?? "Credit / Debit Card";
        string pcName = pcType?.DisplayName ?? "PetroCard";
        string cdName = cdType?.DisplayName ?? "Cash Deposit";

        var breakdownList = new List<CollectionCategoryDto>();

        if (cdActive)
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = cdType?.DisplayName ?? "Cash Deposit",
                Amount = finalCashDeposit,
                BaseAmount = dto.Cash1.GrandTotal,
                RecoveryAmount = 0
            });
        }
        breakdownList.Add(new CollectionCategoryDto
        {
            Category = "Cash In Hand",
            Amount = finalCashInHand,
            BaseAmount = dto.Cash2.GrandTotal,
            RecoveryAmount = dto.CashRepayments
        });

        if (dto.Cash3.GrandTotal > 0)
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "Cash 3",
                Amount = dto.Cash3.GrandTotal,
                BaseAmount = dto.Cash3.GrandTotal,
                RecoveryAmount = 0
            });
        }

        if (phActive)
        {
            double shiftPhonePe = summaryRows.Sum(r => r.PhonePeTotal);
            if (shiftPhonePe == 0) shiftPhonePe = finalPhonePeMorning + finalPhonePeNight;

            breakdownList.Add(new CollectionCategoryDto
            {
                Category = phType?.DisplayName ?? "PhonePe Direct",
                Amount = shiftPhonePe,
                BaseAmount = shiftPhonePe,
                RecoveryAmount = dto.PhonePeRepayments
            });
        }

        if (ccActive)
        {
            double shiftCard = summaryRows.Sum(r => r.CreditCardPureTotal);
            if (shiftCard == 0) shiftCard = finalCreditCardMorning + finalCreditCardNight;

            if (shiftCard > 0 || dto.CreditCardRepayments > 0 || ccType != null)
            {
                breakdownList.Add(new CollectionCategoryDto
                {
                    Category = ccName,
                    Amount = shiftCard,
                    BaseAmount = shiftCard,
                    RecoveryAmount = dto.CreditCardRepayments
                });
            }
        }

        double shiftPineLabs = ReportReconciliationHelper.ComputeDsmPineLabTotal(summaryRows);
        if (shiftPineLabs > 0 && !allColTypes.Any(t => t.IsActive && ReportReconciliationHelper.IsPineLabCollectionType(t)))
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "PineLab Card",
                Amount = shiftPineLabs,
                BaseAmount = shiftPineLabs
            });
        }

        if (pcActive)
        {
            if (finalPetroCard > 0 || dto.PetroCardRepayments > 0 || pcType != null)
            {
                breakdownList.Add(new CollectionCategoryDto
                {
                    Category = pcType?.DisplayName ?? "PetroCard",
                    Amount = finalPetroCard,
                    BaseAmount = petroCard,
                    RecoveryAmount = dto.PetroCardRepayments
                });
            }
        }

        // All other enabled dynamic collection types from Dev side (always show with 0 if no entries)
        var builtInCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
        { 
            "PHONEPE", "PETROCARD", "CASH_DEPOSIT", "CREDIT_CARD", "CREDITCARD" 
        };
        if (ccType != null)
        {
            builtInCodes.Add(ccType.Code);
            builtInCodes.Add(ccType.Code.Replace("_", ""));
        }

        var dynamicActiveTypes = allColTypes
            .Where(t => t.IsActive 
                && !builtInCodes.Contains(t.Code) 
                && (ccType == null || !string.Equals(t.Code, ccType.Code, StringComparison.OrdinalIgnoreCase))
                && (phType == null || !string.Equals(t.Code, phType.Code, StringComparison.OrdinalIgnoreCase))
                && (pcType == null || !string.Equals(t.Code, pcType.Code, StringComparison.OrdinalIgnoreCase))
                && (cdType == null || !string.Equals(t.Code, cdType.Code, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.DisplayOrder)
            .ToList();

        var entryDynamicItems = entriesList
            .SelectMany(e => e.PaymentCollection?.GetAllItems() ?? Enumerable.Empty<PaymentCollectionItem>())
            .ToList();

        foreach (var t in dynamicActiveTypes)
        {
            var cleanTCode = t.Code?.Replace("_", "")?.Replace(" ", "") ?? "";
            bool isPineLabType = ReportReconciliationHelper.IsPineLabCollectionType(t);
            double sum = entryDynamicItems
                .Where(i => string.Equals(i.CollectionTypeCode, t.Code, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(i.CollectionTypeCode?.Replace("_", "")?.Replace(" ", ""), cleanTCode, StringComparison.OrdinalIgnoreCase) ||
                            (isPineLabType && (PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "PINELABS_CARD" || ReportReconciliationHelper.IsPineLabCodeOrName(i.CollectionTypeCode))))
                .Sum(x => x.Amount);

            if (isPineLabType)
            {
                double summaryPine = ReportReconciliationHelper.ComputeDsmPineLabTotal(summaryRows);
                bool hasCompleteSummary = summaryRows.Count >= entriesList.Count && summaryRows.Count > 0;

                if (summaryPine > 0)
                {
                    if (sum > 0 && Math.Abs(sum - summaryPine) > 0.01)
                    {
                        _logger.Warning("Shift Report (Shift {ShiftType}, {Date:yyyy-MM-dd}): Pine Labs Card discrepancy detected between raw dynamic items (₹{ItemSum}) and DSM summary rows (₹{SummarySum}). Using authoritative DSM summary total.", 
                            shiftType, date, sum, summaryPine);
                    }
                    sum = summaryPine;
                }
                else if (sum > 0)
                {
                    _logger.Warning("Shift Report (Shift {ShiftType}, {Date:yyyy-MM-dd}): Pine Labs Card has ₹{ItemSum} in dynamic collection items, but DSM summary rows total is ₹0. Retaining dynamic items amount for breakdown.",
                        shiftType, date, sum);
                }
            }

            double dynamicRecovery = repaymentsList
                .Where(r => DebtorRepaymentAccountingHelper.MatchesCollectionType(r.PaymentMode, t))
                .Sum(r => r.Amount);

            breakdownList.Add(new CollectionCategoryDto
            {
                Category = t.DisplayName,
                Amount = sum,
                BaseAmount = sum,
                RecoveryAmount = dynamicRecovery
            });
        }


        if (dto.BankCashRepayments > 0 && !breakdownList.Any(c => c.Category.IndexOf("Bank Transfer", StringComparison.OrdinalIgnoreCase) >= 0 || c.Category.IndexOf("Cheque", StringComparison.OrdinalIgnoreCase) >= 0 || c.Category.IndexOf("Bank Deposit", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "Bank / Cheque Recovery",
                Amount = dto.BankCashRepayments,
                BaseAmount = 0,
                RecoveryAmount = dto.BankCashRepayments,
                IsInformational = true
            });
        }

        // Include legacy Others (for record purpose only if not active as a dynamic collection)
        double totalOthers = entriesList.Sum(e => e.PaymentCollection?.Others ?? 0);
        if (totalOthers > 0 && !allColTypes.Any(t => (string.Equals(t.Code?.Replace("_", ""), "OTHERS", StringComparison.OrdinalIgnoreCase) || string.Equals(t.Code?.Replace("_", ""), "OTHER", StringComparison.OrdinalIgnoreCase)) && t.IsActive))
        {
            var othType = allColTypes.FirstOrDefault(t => string.Equals(t.Code?.Replace("_", ""), "OTHERS", StringComparison.OrdinalIgnoreCase) || string.Equals(t.Code?.Replace("_", ""), "OTHER", StringComparison.OrdinalIgnoreCase));
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = othType?.DisplayName ?? "Others",
                Amount = totalOthers,
                BaseAmount = totalOthers,
                RecoveryAmount = 0,
                IsInformational = true
            });
        }

        breakdownList.Add(new() { Category = "Debtors", Amount = dto.CreditorsTotal, BaseAmount = dto.CreditorsTotal, RecoveryAmount = 0 });
        double khandhareTotal = entriesList.SelectMany(e => e.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>()).Sum(k => k.Amount);
        breakdownList.Add(new() { Category = "Expenses", Amount = dto.ExpensesTotal, BaseAmount = dto.ExpensesTotal, RecoveryAmount = 0 });
        if (khandhareTotal > 0)
        {
            breakdownList.Add(new() { Category = GetPersonalLedgerCategory(), Amount = khandhareTotal, BaseAmount = khandhareTotal, RecoveryAmount = 0 });
        }

        foreach (var testItem in testingSummaryList.Where(t => t.Amount > 0 || t.VolumeLitres > 0))
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = $"{testItem.TankName} Testing",
                Amount = testItem.Amount,
                BaseAmount = testItem.Amount,
                RecoveryAmount = 0,
                Volume = testItem.VolumeLitres,
                IsInformational = true
            });
        }

        double totalReduction = entriesList.Sum(e => e.PaymentCollection?.CollectionReduction ?? 0);
        var reductionRemarks = entriesList
            .Where(e => !string.IsNullOrWhiteSpace(e.PaymentCollection?.CollectionReductionRemark))
            .Select(e => e.PaymentCollection!.CollectionReductionRemark!.Trim())
            .Distinct()
            .ToList();
        dto.CollectionReduction = totalReduction;
        dto.CollectionReductionRemark = reductionRemarks.Count > 0 ? string.Join("; ", reductionRemarks) : null;

        if (dto.CollectionReduction > 0)
        {
            string desc = string.IsNullOrWhiteSpace(dto.CollectionReductionRemark)
                ? "Collection Reduction"
                : $"Collection Reduction ({dto.CollectionReductionRemark})";
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "Collection Reduction",
                DescriptionWithBreakdown = desc,
                Amount = -dto.CollectionReduction,
                BaseAmount = -dto.CollectionReduction,
                RecoveryAmount = 0
            });
        }

        var (dsmSettledRepayments, includedDebtorRepayments) = AppendDsmRepaymentOffsetAndOilDefBreakdown(
            breakdownList,
            repaymentsList,
            allColTypes,
            dto.OilDefSalesTotal,
            dto.DsrTotalFuelAmount,
            entriesList,
            dayOilDefRows: null,
            isUnifiedMode: isUnifiedMode,
            includeDebtorRepayment: includeDebtorRepayment,
            manualOilSaleTotal: dto.ManualOilSaleTotal,
            manualDefSaleTotal: dto.ManualDefSaleTotal);
        dto.DsmSettledRepaymentsTotal = dsmSettledRepayments;
        dto.IncludedDebtorRepaymentsTotal = includedDebtorRepayments;

        // totalDsmShort is preserved on DTO metadata (TotalDsmShort), excluded from CollectionBreakdown

        dto.CollectionBreakdown = breakdownList;
        dto.CollectionTypes = allColTypes;

        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(dto);

        var personalDebtorsList = new List<DsmPersonalDebtorPrintDto>();
        foreach (var e in entriesList)
        {
            if (e.PersonalDebtors != null && e.PersonalDebtors.Count > 0)
            {
                personalDebtorsList.AddRange(e.PersonalDebtors.Select(pd => new DsmPersonalDebtorPrintDto
                {
                    DsmName = pd.DsmName,
                    FuelProduct = pd.FuelProduct ?? string.Empty,
                    Remarks = pd.Remarks ?? string.Empty,
                    Amount = pd.Amount
                }));
            }
            else
            {
                var (_, _, mismatch) = CalculateEntryTotals(e);
                if (mismatch < -0.01 && !e.ReconciledToPumpId.HasValue)
                {
                    personalDebtorsList.Add(new DsmPersonalDebtorPrintDto
                    {
                        DsmName = e.DsmName,
                        FuelProduct = "Fuel",
                        Remarks = $"Shift Shortage (Pump {e.PumpId})",
                        Amount = Math.Abs(mismatch)
                    });
                }
            }
        }
        dto.PersonalDebtors = personalDebtorsList;

        dto.KhandhareEntries = entriesList
            .SelectMany(e => e.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>())
            .Select(kp => new KhandharePetroleumPrintDto
            {
                Name = kp.Name,
                VehicleNumber = kp.VehicleNumber ?? string.Empty,
                SlipNumber = kp.SlipNumber,
                Amount = kp.Amount
            })
            .ToList();

        dto.QrPayments = entriesList
            .SelectMany(e => e.QrPayments ?? new List<DsmQrPaymentEntry>())
            .Select(q => new DsmQrPaymentPrintDto
            {
                DsmName = q.DsmName,
                TargetDsmName = q.TargetDsmName,
                Amount = q.Amount,
                Tid = q.Tid ?? string.Empty,
                Batch = q.Batch ?? string.Empty,
                Slot = q.Slot ?? string.Empty
            })
            .ToList();

        dto.PersonalDebtorRepayments = repaymentsList
            .Where(r => r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase))
            .Select(r =>
            {
                string dsmName = (r.CreditorName ?? "")
                    .Replace("(DSM Loss)", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("DSM Loss", "", StringComparison.OrdinalIgnoreCase)
                    .Trim(' ', '(', ')');
                return new DsmPersonalDebtorRepaymentPrintDto
                {
                    DsmName = string.IsNullOrEmpty(dsmName) ? "DSM" : dsmName,
                    PaymentMethod = r.PaymentMode ?? "Cash",
                    RefNo = r.ReferenceDisplay ?? "",
                    Amount = r.Amount
                };
            })
            .ToList();

        return dto;
    }

    public DayReportDto CalculateDayReport(
        DateTime startDate,
        DateTime endDate,
        List<DsmEntry> entries,
        List<Expense> allExpenses,
        List<CreditorRepayment> repayments,
        double hsdRate, double msIRate, double msIIRate, double cngRate,
        string stationName)
    {
        var dto = new DayReportDto
        {
            StartDate = startDate,
            EndDate = endDate,
            DateString = startDate.Date == endDate.Date ? startDate.ToString("dd/MM/yyyy") : $"{startDate:dd/MM/yyyy} to {endDate:dd/MM/yyyy}",
            StationName = stationName
        };

        // 1. Fuel Sales (Table E / DSR)
        var entriesList = MergeConnectedPumpEntries(entries ?? new List<DsmEntry>());
        var todayEntries = entriesList.Where(e => {
            if (e.Shift != null)
                return e.Shift.ShiftDate.Date >= startDate.Date && e.Shift.ShiftDate.Date <= endDate.Date;
            return true;
        }).ToList();

        dto.FuelSales = BuildDynamicFuelSales(todayEntries, hsdRate, msIRate, msIIRate, cngRate, startDate);
        dto.TotalFuelLitres = dto.FuelSales.Sum(f => f.Litres);
        dto.TotalFuelAmount = dto.FuelSales.Sum(f => f.Amount);
        dto.GrandTotalSaleAmount = dto.TotalFuelAmount;

        // 2. DSM Summary (Table A)
        var dayColService = _serviceProvider?.GetService<ICollectionTypeService>();
        List<CollectionTypeMaster> dayColTypes = new();
        if (dayColService != null)
        {
            try
            {
                var task = dayColService.GetAllCollectionTypesAsync();
                task.Wait(1000);
                if (task.IsCompletedSuccessfully)
                {
                    dayColTypes = task.Result ?? new List<CollectionTypeMaster>();
                }
            }
            catch { }
        }

        var summaryRows = _aggregation.BuildDsmSummaryRows(todayEntries, dayColTypes);
        dto.DsmSummaryRows = summaryRows;
        dto.DsmSummaryTotals = _aggregation.BuildDsmSummaryTotalRow(summaryRows);
        dto.DsmShiftTotals = _aggregation.BuildDsmShiftTotals(summaryRows);

        // 3. Cash Summary (Table B)
        dto.Cash1 = _aggregation.AggregateCash(todayEntries, "Cash1");
        dto.Cash1.GrandTotal = ResolveEffectiveCash1Total(todayEntries, dto.Cash1.GrandTotal);
        dto.Cash2 = _aggregation.AggregateCash(todayEntries, "Cash2");
        dto.Cash2.GrandTotal = ResolveEffectiveCash2Total(todayEntries, summaryRows, dto.Cash2.GrandTotal);
        dto.Cash3 = _aggregation.AggregateCash(todayEntries, "Cash3");

        // 4. Debtors (Table C)
        dto.CreditorRows = _aggregation.BuildCreditorRows(todayEntries);
        dto.CreditorsTotal = dto.CreditorRows.Sum(c => c.Amount);

        // 5. Expenses (Table D)
        var expensesList = allExpenses ?? new List<Expense>();
        dto.ExpenseRows = _aggregation.BuildExpenseRows(todayEntries, expensesList);
        dto.ExpensesTotal = dto.ExpenseRows.Where(r => !r.IsShiftLevel).Sum(e => e.Amount);

        // 6. Debtor Repayments
        var rawRepaymentsList = new List<CreditorRepayment>();
        if (repayments != null)
        {
            foreach (var r in repayments)
            {
                if (!IsValidSettledRepayment(r)) continue;
                var classified = SettlementWindowResolver.Classify(r);
                DateTime repDate = classified.IsValid ? classified.BusinessDate : r.RepaymentDate.Date;
                if (repDate >= startDate.Date && repDate <= endDate.Date)
                {
                    rawRepaymentsList.Add(r);
                }
            }
        }
        var repaymentsList = DeduplicateRepayments(rawRepaymentsList);
        dto.DebtorRepaymentsTotal = repaymentsList.Sum(r => r.Amount);
        dto.DebtorRecoveriesTotal = repaymentsList.Where(r => !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
        dto.DsmRecoveriesTotal = repaymentsList.Where(r => r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
        double cashRep = 0, phonePeRep = 0, creditCardRep = 0, petroCardRep = 0, bankCashRep = 0;
        foreach (var r in repaymentsList)
        {
            AccumulateRepaymentModeTotals(
                r,
                ref cashRep,
                ref phonePeRep,
                ref creditCardRep,
                ref petroCardRep,
                ref bankCashRep);

            string refNo = "";
            if (!string.IsNullOrWhiteSpace(r.ReferenceDisplay) && r.ReferenceDisplay != "—")
            {
                refNo = r.ReferenceDisplay;
            }
            else
            {
                if (string.Equals(r.PaymentMode, "PhonePe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "Credit Card", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "PineLabs Card", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "PetroCard", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.PaymentMode, "Petro Card", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(r.CardTid)) parts.Add($"TID: {r.CardTid}");
                    if (!string.IsNullOrWhiteSpace(r.CardBatch)) parts.Add($"Batch: {r.CardBatch}");
                    refNo = parts.Count > 0 ? string.Join(", ", parts) : "";
                }
                else if (string.Equals(r.PaymentMode, "Bank Transfer", StringComparison.OrdinalIgnoreCase))
                {
                    refNo = !string.IsNullOrWhiteSpace(r.CardTid) ? $"Ref: {r.CardTid}" : "";
                }
                else if (string.Equals(r.PaymentMode, "Cheque", StringComparison.OrdinalIgnoreCase))
                {
                    refNo = !string.IsNullOrWhiteSpace(r.ChequeNo) ? $"Chq: {r.ChequeNo}" : (!string.IsNullOrWhiteSpace(r.CardTid) ? $"Chq: {r.CardTid}" : "");
                }
            }

            if (!r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase))
            {
                dto.DebtorRepayments.Add(new CreditorRepaymentPrintDto
                {
                    DebtorName = r.CreditorName,
                    CreditorName = r.CreditorName,
                    PaymentMode = r.PaymentMode,
                    RefNo = refNo,
                    ReferenceDisplay = refNo,
                    CardTid = r.CardTid ?? "",
                    CardBatch = r.CardBatch ?? "",
                    Tid = r.CardTid ?? "",
                    Batch = r.CardBatch ?? "",
                    ChequeNo = r.ChequeNo ?? "",
                    Amount = (decimal)r.Amount
                });
            }
        }

        // Build generic RepaymentBreakdown
        dto.CashRepayments = cashRep;
        dto.PhonePeRepayments = phonePeRep;
        dto.CreditCardRepayments = creditCardRep;
        dto.PetroCardRepayments = petroCardRep;
        dto.BankCashRepayments = bankCashRep;
        dto.RepaymentBreakdown = repaymentsList
            .GroupBy(r => r.PaymentMode ?? "Unknown")
            .Select(g => new RepaymentBreakdownDto
            {
                PaymentMethod = g.Key,
                Amount = g.Sum(x => x.Amount),
                IsReconcilable = IsReconcilableMode(g.Key)
            }).ToList();

        double reconcilableRecoveriesTotal = dto.CashRepayments + dto.PhonePeRepayments
            + dto.CreditCardRepayments + dto.PetroCardRepayments;

        // 7. Oil & DEF Sales (Phase 3/4 Product Sales)
        dto.OilDefSales = new List<OilDefSaleDisplayRow>();
        dto.OilDefSalesTotal = 0;

        // 8. Standard Day-Level Aggregated Digital Collections
        double phonePeDirectMorning = 0;
        double phonePeDirectDay = 0;
        double phonePeDirectNight = 0;
        double phonePeCardMorning = 0;
        double phonePeCardDay = 0;
        double phonePeCardNight = 0;
        double creditCardMorning = 0;
        double creditCardDay = 0;
        double creditCardNight = 0;
        double petroCardMorning = 0;
        double petroCardDay = 0;
        double petroCardNight = 0;

        foreach (var entry in todayEntries)
        {
            var pc = entry.PaymentCollection;
            double qrSum = entry.QrPayments?.Sum(q => q.Amount) ?? 0;
            double qrM = entry.QrPayments?.Where(q => q.Slot == "Morning" || q.Slot == "Day" || string.IsNullOrEmpty(q.Slot)).Sum(q => q.Amount) ?? 0;
            double qrN = entry.QrPayments?.Where(q => q.Slot == "Night").Sum(q => q.Amount) ?? 0;

            var sType = _shiftCycleService.NormalizeShiftType(entry.Shift?.ShiftType ?? "");

            if (sType == "B")
            {
                phonePeDirectDay += (pc?.PhonePeDay ?? 0) + qrSum;
            }
            else if (sType == "C")
            {
                phonePeDirectNight += (pc?.PhonePeNight ?? 0) + qrSum;
            }
            else
            {
                phonePeDirectMorning += (pc?.PhonePeMorning ?? 0) + qrM;
                phonePeDirectNight += (pc?.PhonePeNight ?? 0) + qrN;
            }

            phonePeCardMorning += pc?.PhonePeCardMorning ?? 0;
            creditCardMorning += pc?.CreditCardMorning ?? 0;
            petroCardMorning += pc?.PetroCardMorning ?? 0;
            phonePeCardNight += pc?.PhonePeCardNight ?? 0;
            creditCardNight += pc?.CreditCardNight ?? 0;
            petroCardNight += pc?.PetroCardNight ?? 0;
            phonePeCardDay += pc?.PhonePeCardDay ?? 0;
            creditCardDay += pc?.CreditCardDay ?? 0;
            petroCardDay += pc?.PetroCardDay ?? 0;
        }

        // Standardize categories for Day (Aggregates Morning+Day as Morning, and Night as Night)
        double finalPhonePeMorning = phonePeDirectMorning + phonePeDirectDay;
        double finalPhonePeNight = phonePeDirectNight;
        double finalPhonePeCardMorning = phonePeCardMorning + phonePeCardDay;
        double finalPhonePeCardNight = phonePeCardNight;
        double finalCreditCardMorning = creditCardMorning + creditCardDay;
        double finalCreditCardNight = creditCardNight;
        double finalPetroCard = petroCardMorning + petroCardDay + petroCardNight;
        double dayPetroTotal = summaryRows.Sum(r => r.PetroCardTotal);
        if (dayPetroTotal > 0)
        {
            finalPetroCard = dayPetroTotal;
            petroCardMorning = summaryRows.Sum(r => r.PetroCardMorning);
            petroCardDay = summaryRows.Sum(r => r.PetroCardDay);
            petroCardNight = summaryRows.Sum(r => r.PetroCardNight);
        }
        dto.PetroCardMorning = petroCardMorning + petroCardDay;
        dto.PetroCardNight = petroCardNight;

        // 9. Testing summary totals (Tank-Wise, excluding disabled testing / CNG)
        var dayTestingByTank = new Dictionary<string, (double Amount, double Volume, double Rate, string FuelType)>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in todayEntries)
        {
            var distinctTesting = (entry.TestingEntries ?? new List<TestingEntry>())
                .GroupBy(t => !string.IsNullOrWhiteSpace(t.FuelType) && t.FuelType != "MS" && t.FuelType != "HSD" ? t.FuelType.Trim().ToUpperInvariant() : t.TestingId.ToString())
                .Select(g => g.Last())
                .ToList();

            foreach (var t in distinctTesting)
            {
                var tankName = PumpConfiguration.GetTestingTankCategory(t.FuelType, entry.PumpId, startDate.Date);
                if (!PumpConfiguration.IsTestingEnabledForTank(tankName))
                {
                    continue; // Skip tanks with HasTesting == false (e.g. CNG)
                }

                double tAmt = t.Amount > 0 ? (double)t.Amount : (double)(t.Litres * t.Rate);
                double tVol = (double)t.Litres;
                double tRate = t.Rate > 0 ? (double)t.Rate : (tVol > 0 ? tAmt / tVol : 0);

                if (dayTestingByTank.TryGetValue(tankName, out var existing))
                {
                    dayTestingByTank[tankName] = (existing.Amount + tAmt, existing.Volume + tVol, tRate > 0 ? tRate : existing.Rate, existing.FuelType);
                }
                else
                {
                    var fuelType = PumpConfiguration.GetFuelTypeDisplayName(entry.PumpId, int.TryParse(t.FuelType, out var n) ? n : 1, startDate.Date);
                    dayTestingByTank[tankName] = (tAmt, tVol, tRate, fuelType);
                }
            }
        }

        var dayTestingSummaryList = new List<TestingSummaryItem>();
        foreach (var kvp in dayTestingByTank)
        {
            dayTestingSummaryList.Add(new TestingSummaryItem
            {
                TankName = kvp.Key,
                FuelType = kvp.Value.FuelType,
                VolumeLitres = kvp.Value.Volume,
                Rate = kvp.Value.Rate,
                Amount = kvp.Value.Amount
            });
        }
        dto.TestingSummaryItems = dayTestingSummaryList;
        double testingTotal = dayTestingSummaryList.Sum(t => t.Amount);

        // Day DSR Presentation (Actual Customer Sales = Gross Meter Sales - Correctly Matched Testing)
        var (dayDsrSales, dayDsrLitres, dayDsrAmount) = BuildDsrFuelSales(dto.FuelSales, dayTestingSummaryList);
        dto.DsrFuelSales = dayDsrSales;
        dto.DsrTotalFuelLitres = dayDsrLitres;
        dto.DsrTotalFuelAmount = dayDsrAmount;

        // 10. DSM Short calculation
        double totalDsmShort = CalculateDsmShort(todayEntries);
        dto.TotalDsmShort = totalDsmShort;

        // 11. Oil & DEF Sales
        var dayFeatureService = _serviceProvider?.GetService<IFeatureToggleService>();
        bool isUnifiedDayMode = dayFeatureService?.IsFeatureEnabled("UnifiedDsmEntryEnabled", false) ?? false;
        bool includeDayDebtorRepayment = dayFeatureService?.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false) ?? false;

        dto.ManualOilSaleTotal = isUnifiedDayMode
            ? todayEntries.Where(e => !e.ReconciledToPumpId.HasValue).Sum(e => (double)e.OilSale)
            : 0;
        dto.ManualDefSaleTotal = isUnifiedDayMode
            ? todayEntries.Where(e => !e.ReconciledToPumpId.HasValue).Sum(e => (double)e.DefSale)
            : 0;

        bool suppressLegacyDayOilDefLogs = isUnifiedDayMode && (dto.ManualOilSaleTotal > 0.005 || dto.ManualDefSaleTotal > 0.005
            || (todayEntries.Count > 0 && todayEntries.All(e => string.Equals((e.DsmName ?? string.Empty).Trim(), "Unified", StringComparison.OrdinalIgnoreCase))));
        if (!suppressLegacyDayOilDefLogs)
        {
            var oilDefResult = ExtractOilDefSales(todayEntries, startDate, _serviceProvider, endDate: endDate);
            dto.OilDefSales = oilDefResult.Rows;
            dto.OilDefSalesTotal = oilDefResult.Total;
        }

        // 12. Build standardized dynamic collection categories with audit breakdown (Oil & DEF sales excluded from Final Reconciliation)
        var allColTypes = dayColTypes;
        if (allColTypes.Count == 0 && dayColService != null)
        {
            try
            {
                var task = dayColService.GetAllCollectionTypesAsync();
                task.Wait(1000);
                if (task.IsCompletedSuccessfully)
                {
                    allColTypes = task.Result ?? new List<CollectionTypeMaster>();
                }
            }
            catch { }
        }

        var phType = allColTypes.FirstOrDefault(c => c.IsActive && string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "PHONEPE", StringComparison.OrdinalIgnoreCase))
            ?? allColTypes.FirstOrDefault(c => string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "PHONEPE", StringComparison.OrdinalIgnoreCase));

        var ccType = allColTypes.FirstOrDefault(c => c.IsActive && (
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CREDITCARD" ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CREDITDEBITCARD" ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "CARD"))
            ?? allColTypes.FirstOrDefault(c => {
                string nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc == "CREDITCARD" || nc == "CREDITDEBITCARD" || nc == "CARD";
            });

        var pcType = allColTypes.FirstOrDefault(c => c.IsActive && (
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "").Contains("PETROCARD") ||
            (c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "") == "PETRO"))
            ?? allColTypes.FirstOrDefault(c => {
                string nc = c.Code?.ToUpper().Replace("_", "").Replace(" ", "") ?? "";
                return nc.Contains("PETROCARD") || nc == "PETRO";
            });

        var cdType = allColTypes.FirstOrDefault(c => c.IsActive && string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "CASHDEPOSIT", StringComparison.OrdinalIgnoreCase))
            ?? allColTypes.FirstOrDefault(c => string.Equals(c.Code?.Replace("_", "")?.Replace(" ", ""), "CASHDEPOSIT", StringComparison.OrdinalIgnoreCase));

        bool phActive = phType?.IsActive ?? (allColTypes.Count == 0);
        bool ccActive = ccType != null ? ccType.IsActive : (allColTypes.Count == 0);
        bool pcActive = pcType?.IsActive ?? (allColTypes.Count == 0);
        bool cdActive = cdType?.IsActive ?? true;

        string phName = phType?.DisplayName ?? "PhonePe Direct";
        string ccName = ccType?.DisplayName ?? "Credit / Debit Card";
        string pcName = pcType?.DisplayName ?? "PetroCard";
        string cdName = cdType?.DisplayName ?? "Cash Deposit";

        var dayBreakdown = new List<CollectionCategoryDto>();
        if (cdActive)
        {
            dayBreakdown.Add(new() { Category = cdName, Amount = dto.Cash1.GrandTotal, BaseAmount = dto.Cash1.GrandTotal, RecoveryAmount = 0 });
        }
        dayBreakdown.Add(new() { Category = "Cash In Hand", Amount = dto.Cash2.GrandTotal, BaseAmount = dto.Cash2.GrandTotal, RecoveryAmount = dto.CashRepayments });

        if (dto.Cash3.GrandTotal > 0)
        {
            dayBreakdown.Add(new() { Category = "Cash 3", Amount = dto.Cash3.GrandTotal, BaseAmount = dto.Cash3.GrandTotal, RecoveryAmount = 0 });
        }

        if (phActive)
        {
            double phTotal = summaryRows.Sum(r => r.PhonePeTotal);
            if (phTotal == 0) phTotal = finalPhonePeMorning + finalPhonePeNight;

            dayBreakdown.Add(new() { Category = phName, Amount = phTotal, BaseAmount = phTotal, RecoveryAmount = dto.PhonePeRepayments });
        }

        if (ccActive)
        {
            double ccTotal = summaryRows.Sum(r => r.CreditCardPureTotal);
            if (ccTotal == 0) ccTotal = finalCreditCardMorning + finalCreditCardNight;

            if (ccTotal > 0 || dto.CreditCardRepayments > 0 || ccType != null)
            {
                dayBreakdown.Add(new() { Category = ccName, Amount = ccTotal, BaseAmount = ccTotal, RecoveryAmount = dto.CreditCardRepayments });
            }
        }

        double dayPineLabs = ReportReconciliationHelper.ComputeDsmPineLabTotal(summaryRows);
        if (dayPineLabs > 0 && !allColTypes.Any(t => t.IsActive && ReportReconciliationHelper.IsPineLabCollectionType(t)))
        {
            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = "PineLab Card",
                Amount = dayPineLabs,
                BaseAmount = dayPineLabs
            });
        }

        if (pcActive)
        {
            double pcTotal = summaryRows.Sum(r => r.PetroCardTotal);
            if (pcTotal == 0) pcTotal = dto.PetroCardMorning + dto.PetroCardNight;
            double basePc = pcTotal > 0 ? pcTotal : (petroCardMorning + petroCardDay + petroCardNight);
            if (pcTotal > 0 || dto.PetroCardRepayments > 0 || pcType != null)
            {
                dayBreakdown.Add(new() { Category = pcName, Amount = pcTotal, BaseAmount = basePc, RecoveryAmount = dto.PetroCardRepayments });
            }
        }

        // All other enabled dynamic collection types from Dev side (always show with 0 if no entries)
        var builtInCodesDay = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
        { 
            "PHONEPE", "PETROCARD", "CASH_DEPOSIT", "CREDIT_CARD", "CREDITCARD" 
        };
        if (ccType != null)
        {
            builtInCodesDay.Add(ccType.Code);
            builtInCodesDay.Add(ccType.Code.Replace("_", ""));
        }

        var dynamicActiveTypesDay = allColTypes
            .Where(t => t.IsActive 
                && !builtInCodesDay.Contains(t.Code) 
                && (ccType == null || !string.Equals(t.Code, ccType.Code, StringComparison.OrdinalIgnoreCase))
                && (phType == null || !string.Equals(t.Code, phType.Code, StringComparison.OrdinalIgnoreCase))
                && (pcType == null || !string.Equals(t.Code, pcType.Code, StringComparison.OrdinalIgnoreCase))
                && (cdType == null || !string.Equals(t.Code, cdType.Code, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.DisplayOrder)
            .ToList();

        var todayDynamicItems = todayEntries
            .SelectMany(e => e.PaymentCollection?.GetAllItems() ?? Enumerable.Empty<PaymentCollectionItem>())
            .ToList();

        foreach (var t in dynamicActiveTypesDay)
        {
            var cleanTCode = t.Code?.Replace("_", "")?.Replace(" ", "") ?? "";
            bool isPineLabType = ReportReconciliationHelper.IsPineLabCollectionType(t);
            double sum = todayDynamicItems
                .Where(i => string.Equals(i.CollectionTypeCode, t.Code, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(i.CollectionTypeCode?.Replace("_", "")?.Replace(" ", ""), cleanTCode, StringComparison.OrdinalIgnoreCase) ||
                            (isPineLabType && (PaymentCollection.NormalizeCollectionTypeCode(i.CollectionTypeCode) == "PINELABS_CARD" || ReportReconciliationHelper.IsPineLabCodeOrName(i.CollectionTypeCode))))
                .Sum(x => x.Amount);

            if (isPineLabType)
            {
                double summaryPine = ReportReconciliationHelper.ComputeDsmPineLabTotal(summaryRows);
                bool hasCompleteSummary = summaryRows.Count >= todayEntries.Count && summaryRows.Count > 0;

                if (summaryPine > 0)
                {
                    if (sum > 0 && Math.Abs(sum - summaryPine) > 0.01)
                    {
                        _logger.Warning("Day Report ({Date:yyyy-MM-dd}): Pine Labs Card discrepancy detected between raw dynamic items (₹{ItemSum}) and DSM summary rows (₹{SummarySum}). Using authoritative DSM summary total.", 
                            startDate, sum, summaryPine);
                    }
                    sum = summaryPine;
                }
                else if (sum > 0)
                {
                    _logger.Warning("Day Report ({Date:yyyy-MM-dd}): Pine Labs Card has ₹{ItemSum} in dynamic collection items, but DSM summary rows total is ₹0. Retaining dynamic items amount for breakdown.",
                        startDate, sum);
                }
            }

            double dynamicRecovery = repaymentsList
                .Where(r => DebtorRepaymentAccountingHelper.MatchesCollectionType(r.PaymentMode, t))
                .Sum(r => r.Amount);

            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = t.DisplayName,
                Amount = sum,
                BaseAmount = sum,
                RecoveryAmount = dynamicRecovery
            });
        }


        if (dto.BankCashRepayments > 0 && !dayBreakdown.Any(c => c.Category.IndexOf("Bank Transfer", StringComparison.OrdinalIgnoreCase) >= 0 || c.Category.IndexOf("Cheque", StringComparison.OrdinalIgnoreCase) >= 0 || c.Category.IndexOf("Bank Deposit", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = "Bank / Cheque Recovery",
                Amount = dto.BankCashRepayments,
                BaseAmount = 0,
                RecoveryAmount = dto.BankCashRepayments,
                IsInformational = true
            });
        }

        // Include legacy Others (for record purpose only if not active as a dynamic collection)
        double totalDayOthers = todayEntries.Sum(e => e.PaymentCollection?.Others ?? 0);
        if (totalDayOthers > 0 && !allColTypes.Any(t => (string.Equals(t.Code?.Replace("_", ""), "OTHERS", StringComparison.OrdinalIgnoreCase) || string.Equals(t.Code?.Replace("_", ""), "OTHER", StringComparison.OrdinalIgnoreCase)) && t.IsActive))
        {
            var othType = allColTypes.FirstOrDefault(t => string.Equals(t.Code?.Replace("_", ""), "OTHERS", StringComparison.OrdinalIgnoreCase) || string.Equals(t.Code?.Replace("_", ""), "OTHER", StringComparison.OrdinalIgnoreCase));
            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = othType?.DisplayName ?? "Others",
                Amount = totalDayOthers,
                BaseAmount = totalDayOthers,
                RecoveryAmount = 0,
                IsInformational = true
            });
        }

        dayBreakdown.Add(new() { Category = "Debtors", Amount = dto.CreditorsTotal, BaseAmount = dto.CreditorsTotal, RecoveryAmount = 0 });
        dayBreakdown.Add(new() { Category = "Expenses", Amount = dto.ExpensesTotal, BaseAmount = dto.ExpensesTotal, RecoveryAmount = 0 });

        foreach (var testItem in dayTestingSummaryList.Where(t => t.Amount > 0 || t.VolumeLitres > 0))
        {
            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = $"{testItem.TankName} Testing",
                Amount = testItem.Amount,
                BaseAmount = testItem.Amount,
                RecoveryAmount = 0,
                Volume = testItem.VolumeLitres,
                IsInformational = true
            });
        }

        double totalDayReduction = todayEntries.Sum(e => e.PaymentCollection?.CollectionReduction ?? 0);
        var dayReductionRemarks = todayEntries
            .Where(e => !string.IsNullOrWhiteSpace(e.PaymentCollection?.CollectionReductionRemark))
            .Select(e => e.PaymentCollection!.CollectionReductionRemark!.Trim())
            .Distinct()
            .ToList();
        dto.CollectionReduction = totalDayReduction;
        dto.CollectionReductionRemark = dayReductionRemarks.Count > 0 ? string.Join("; ", dayReductionRemarks) : null;

        if (dto.CollectionReduction > 0)
        {
            string desc = string.IsNullOrWhiteSpace(dto.CollectionReductionRemark)
                ? "Collection Reduction"
                : $"Collection Reduction ({dto.CollectionReductionRemark})";
            dayBreakdown.Add(new CollectionCategoryDto
            {
                Category = "Collection Reduction",
                DescriptionWithBreakdown = desc,
                Amount = -dto.CollectionReduction,
                BaseAmount = -dto.CollectionReduction,
                RecoveryAmount = 0
            });
        }

        if (totalDsmShort != 0) dayBreakdown.Add(new() { Category = "DSM Short", Amount = totalDsmShort, BaseAmount = totalDsmShort, RecoveryAmount = 0 });

        double khandhareTotal = todayEntries.SelectMany(e => e.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>()).Sum(k => k.Amount);
        if (khandhareTotal > 0)
        {
            dayBreakdown.Add(new() { Category = GetPersonalLedgerCategory(), Amount = khandhareTotal, BaseAmount = khandhareTotal, RecoveryAmount = 0 });
        }

        var (dayDsmSettledRepayments, dayIncludedDebtorRepayments) = AppendDsmRepaymentOffsetAndOilDefBreakdown(
            dayBreakdown,
            repaymentsList,
            allColTypes,
            dto.OilDefSalesTotal,
            dto.DsrTotalFuelAmount,
            todayEntries,
            dto.OilDefSales,
            isUnifiedMode: isUnifiedDayMode,
            includeDebtorRepayment: includeDayDebtorRepayment,
            manualOilSaleTotal: dto.ManualOilSaleTotal,
            manualDefSaleTotal: dto.ManualDefSaleTotal);
        dto.DsmSettledRepaymentsTotal = dayDsmSettledRepayments;
        dto.IncludedDebtorRepaymentsTotal = dayIncludedDebtorRepayments;

        dto.CollectionBreakdown = dayBreakdown;
        dto.CollectionTypes = allColTypes;

        // 12. Final Reconciliation
        ReportReconciliationHelper.EnsureDayReportReconciliationParity(dto);

        var dayPersonalDebtorsList = new List<DsmPersonalDebtorPrintDto>();
        foreach (var e in todayEntries)
        {
            if (e.PersonalDebtors != null && e.PersonalDebtors.Count > 0)
            {
                dayPersonalDebtorsList.AddRange(e.PersonalDebtors.Select(pd => new DsmPersonalDebtorPrintDto
                {
                    DsmName = pd.DsmName,
                    FuelProduct = pd.FuelProduct ?? string.Empty,
                    Remarks = pd.Remarks ?? string.Empty,
                    Amount = pd.Amount
                }));
            }
            else
            {
                var (_, _, mismatch) = CalculateEntryTotals(e);
                if (mismatch < -0.01 && !e.ReconciledToPumpId.HasValue)
                {
                    dayPersonalDebtorsList.Add(new DsmPersonalDebtorPrintDto
                    {
                        DsmName = e.DsmName,
                        FuelProduct = "Fuel",
                        Remarks = $"Shift Shortage (Pump {e.PumpId})",
                        Amount = Math.Abs(mismatch)
                    });
                }
            }
        }
        dto.PersonalDebtors = dayPersonalDebtorsList;

        dto.KhandhareEntries = todayEntries
            .SelectMany(e => e.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>())
            .Select(kp => new KhandharePetroleumPrintDto
            {
                Name = kp.Name,
                VehicleNumber = kp.VehicleNumber ?? string.Empty,
                SlipNumber = kp.SlipNumber,
                Amount = kp.Amount
            })
            .ToList();

        dto.QrPayments = todayEntries
            .SelectMany(e => e.QrPayments ?? new List<DsmQrPaymentEntry>())
            .Select(q => new DsmQrPaymentPrintDto
            {
                DsmName = q.DsmName,
                TargetDsmName = q.TargetDsmName,
                Amount = q.Amount,
                Tid = q.Tid ?? string.Empty,
                Batch = q.Batch ?? string.Empty,
                Slot = q.Slot ?? string.Empty
            })
            .ToList();

        dto.PersonalDebtorRepayments = repaymentsList
            .Where(r => r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase))
            .Select(r =>
            {
                string dsmName = (r.CreditorName ?? "")
                    .Replace("(DSM Loss)", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("DSM Loss", "", StringComparison.OrdinalIgnoreCase)
                    .Trim(' ', '(', ')');
                return new DsmPersonalDebtorRepaymentPrintDto
                {
                    DsmName = string.IsNullOrEmpty(dsmName) ? "DSM" : dsmName,
                    PaymentMethod = r.PaymentMode ?? "Cash",
                    RefNo = r.ReferenceDisplay ?? "",
                    Amount = r.Amount
                };
            })
            .ToList();

        return dto;
    }

    public static (double GrossSales, double TotalCollection, double Mismatch) CalculateEntryTotals(DsmEntry e)
    {
        double gs = (double)e.GrossSales > 0 
            ? (double)e.GrossSales 
            : (e.NozzleReadings != null && e.NozzleReadings.Count > 0 ? e.NozzleReadings.Sum(n => n.Amount) : 0);

        double testing = e.TestingEntries?.Sum(t => t.Amount) ?? 0;
        double netGrossSales = (e.NetGrossSales > 0) ? (double)e.NetGrossSales : (gs - testing);

        if (e.TotalCollection > 0)
        {
            double storedMismatch = e.IsRepaymentAddedSeparately
                ? (double)e.Mismatch
                : ((e.Mismatch != 0 && Math.Abs((double)e.Mismatch - ((double)e.TotalCollection - netGrossSales)) < 0.01)
                    ? (double)e.Mismatch
                    : ((double)e.TotalCollection - netGrossSales));
            return (gs, (double)e.TotalCollection, storedMismatch);
        }

        double cash1 = e.CashDenominations != null && e.CashDenominations.Any(c => c.CashType == "Cash1")
            ? e.CashDenominations.Where(c => c.CashType == "Cash1").Sum(c => c.TotalAmount)
            : (e.PaymentCollection?.CashDeposit ?? 0);

        double cash2 = e.CashDenominations != null && e.CashDenominations.Any(c => c.CashType == "Cash2")
            ? e.CashDenominations.Where(c => c.CashType == "Cash2").Sum(c => c.TotalAmount)
            : 0;

        double cash3 = e.CashDenominations != null && e.CashDenominations.Any(c => c.CashType == "Cash3")
            ? e.CashDenominations.Where(c => c.CashType == "Cash3").Sum(c => c.TotalAmount)
            : 0;

        double phM = e.PaymentCollection?.PhonePeMorning ?? 0;
        double phD = e.PaymentCollection?.PhonePeDay ?? 0;
        double phN = e.PaymentCollection?.PhonePeNight ?? 0;
        double ph = e.PaymentCollection?.PhonePe ?? 0;
        double phTotal = (phM + phD + phN) > 0 ? (phM + phD + phN) : ph;

        double ppcM = e.PaymentCollection?.PhonePeCardMorning ?? 0;
        double ppcD = e.PaymentCollection?.PhonePeCardDay ?? 0;
        double ppcN = e.PaymentCollection?.PhonePeCardNight ?? 0;
        double ppc = e.PaymentCollection?.PhonePeCard ?? 0;
        double ppcTotal = (ppcM + ppcD + ppcN) > 0 ? (ppcM + ppcD + ppcN) : ppc;

        double ccM = e.PaymentCollection?.CreditCardMorning ?? 0;
        double ccD = e.PaymentCollection?.CreditCardDay ?? 0;
        double ccN = e.PaymentCollection?.CreditCardNight ?? 0;
        double cc = e.PaymentCollection?.CreditCard ?? 0;
        double ccTotal = (ccM + ccD + ccN) > 0 ? (ccM + ccD + ccN) : cc;

        double petroM = e.PaymentCollection?.PetroCardMorning ?? 0;
        double petroD = e.PaymentCollection?.PetroCardDay ?? 0;
        double petroN = e.PaymentCollection?.PetroCardNight ?? 0;
        double petro = e.PaymentCollection?.PetroCard ?? 0;
        double petroTotal = (petroM + petroD + petroN) > 0 ? (petroM + petroD + petroN) : petro;

        double dynamicColl = e.PaymentCollection?.DynamicItemsTotal ?? 0;
        double debits = e.DebitEntries?.Where(d => !DebitEntry.IsChequeBounceCharge(d)).Sum(d => d.Amount) ?? 0;
        double expenses = (e.Expenses?.Sum(x => x.Amount) ?? 0) + (e.KhandharePetroleumEntries?.Sum(kp => kp.Amount) ?? 0);
        double reduction = e.PaymentCollection?.CollectionReduction ?? 0;

        if (cash2 == 0 && e.TotalInDirect > 0)
        {
            double directNonCash = cash1 + cash3 + phTotal + ppcTotal + ccTotal + petroTotal + dynamicColl;
            cash2 = Math.Max(0, (double)e.TotalInDirect - directNonCash);
        }

        double totalCollection = cash1 + cash2 + cash3 + phTotal + ppcTotal + ccTotal + petroTotal + dynamicColl + debits + expenses - reduction;
        double mismatch = totalCollection - netGrossSales;

        return (gs, totalCollection, mismatch);
    }

    private double CalculateDsmShort(List<DsmEntry> entries)
    {
        double totalDsmShort = 0;
        var merged = MergeConnectedPumpEntries(entries);
        foreach (var e in merged)
        {
            var (_, _, mismatch) = CalculateEntryTotals(e);

            if (mismatch < -0.01)
            {
                totalDsmShort += Math.Abs(mismatch);
            }
        }
        return totalDsmShort;
    }



    private static bool IsReconcilableMode(string mode)
    {
        if (string.IsNullOrEmpty(mode)) return false;
        string bucket = DebtorRepaymentAccountingHelper.NormalizeModeBucket(mode);
        return bucket is "CASH" or "PHONEPE" or "CREDIT_CARD" or "PINELABS_CARD" or "PETROCARD";
    }

    private static void AccumulateRepaymentModeTotals(
        CreditorRepayment r,
        ref double cashRep,
        ref double phonePeRep,
        ref double creditCardRep,
        ref double petroCardRep,
        ref double bankCashRep)
    {
        string bucket = DebtorRepaymentAccountingHelper.NormalizeModeBucket(r.PaymentMode);
        switch (bucket)
        {
            case "CASH":
                cashRep += r.Amount;
                break;
            case "PHONEPE":
                phonePeRep += r.Amount;
                break;
            case "CREDIT_CARD":
            case "PINELABS_CARD":
                creditCardRep += r.Amount;
                break;
            case "PETROCARD":
                petroCardRep += r.Amount;
                break;
            case "BANK_OR_CHEQUE":
                bankCashRep += r.Amount;
                break;
        }
    }

    private static bool IsValidSettledRepayment(CreditorRepayment? r)
    {
        if (r == null || r.Amount <= 0.0001) return false;
        string cheque = (r.ChequeNo ?? string.Empty).Trim();
        string mode = (r.PaymentMode ?? string.Empty).Trim();
        if (cheque.Contains("[Pending]", StringComparison.OrdinalIgnoreCase)
            || cheque.Contains("[Rejected]", StringComparison.OrdinalIgnoreCase)
            || cheque.Contains("[Cancelled]", StringComparison.OrdinalIgnoreCase)
            || cheque.Contains("[Canceled]", StringComparison.OrdinalIgnoreCase)
            || cheque.Contains("[Unsettled]", StringComparison.OrdinalIgnoreCase)
            || cheque.Contains("[Draft]", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(mode, "Pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "Rejected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "Cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "Canceled", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static List<CreditorRepayment> DeduplicateRepayments(List<CreditorRepayment> repayments)
    {
        var result = new List<CreditorRepayment>();
        var seenIds = new HashSet<int>();
        var seenLineageTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in repayments)
        {
            bool isSyntheticDsmLoss = r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase);
            if (!isSyntheticDsmLoss && r.CreditorRepaymentId > 0)
            {
                if (!seenIds.Add(r.CreditorRepaymentId))
                {
                    continue;
                }
            }

            if (!isSyntheticDsmLoss && !string.IsNullOrWhiteSpace(r.ChequeNo))
            {
                var match = System.Text.RegularExpressions.Regex.Match(r.ChequeNo, @"\[(?:Entry|Sub):[^\]]+\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    string lineageKey = $"{match.Value.ToUpperInvariant()}|{r.CreditorName.Trim().ToUpperInvariant()}|{r.Amount:F2}";
                    if (!seenLineageTags.Add(lineageKey))
                    {
                        continue;
                    }
                }
            }

            result.Add(r);
        }

        return result;
    }

    private static double ResolveRepaymentsAlreadyInBaseCollections(
        List<CreditorRepayment> customerRepayments,
        List<CollectionTypeMaster> allColTypes,
        List<DsmEntry>? scopedEntries,
        bool isUnifiedMode)
    {
        double totalAlreadyInBase = 0;
        var entryLookup = (scopedEntries ?? new List<DsmEntry>())
            .Where(e => e.DsmEntryId > 0)
            .GroupBy(e => e.DsmEntryId)
            .ToDictionary(g => g.Key, g => g.First());

        bool allEntriesAreSeparatelyAdded = scopedEntries != null
            && scopedEntries.Count > 0
            && scopedEntries.All(e => e.IsRepaymentAddedSeparately);

        bool allEntriesAreLegacy = scopedEntries != null
            && scopedEntries.Count > 0
            && scopedEntries.All(e => !e.IsRepaymentAddedSeparately
                && !string.Equals((e.DsmName ?? string.Empty).Trim(), "Unified", StringComparison.OrdinalIgnoreCase));

        foreach (var r in customerRepayments)
        {
            if (!DebtorRepaymentAccountingHelper.IsDsmCollectedRepayment(r)
                || !DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode(r.PaymentMode, allColTypes))
            {
                continue;
            }

            if (allEntriesAreSeparatelyAdded)
            {
                continue;
            }

            var entryMatch = System.Text.RegularExpressions.Regex.Match(r.ChequeNo ?? string.Empty, @"\[Entry:(\d+):", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (entryMatch.Success && int.TryParse(entryMatch.Groups[1].Value, out int entryId) && entryLookup.TryGetValue(entryId, out var matchedEntry))
            {
                if (!matchedEntry.IsRepaymentAddedSeparately)
                {
                    totalAlreadyInBase += r.Amount;
                }
                continue;
            }

            if (allEntriesAreLegacy || (!isUnifiedMode && !(scopedEntries?.Any(e => e.IsRepaymentAddedSeparately) ?? false)))
            {
                totalAlreadyInBase += r.Amount;
            }
            else if (scopedEntries != null && !string.IsNullOrWhiteSpace(r.ChequeNo))
            {
                bool matchedLegacyByName = scopedEntries.Any(e =>
                    !e.IsRepaymentAddedSeparately
                    && !string.IsNullOrWhiteSpace(e.DsmName)
                    && !string.Equals(e.DsmName.Trim(), "Unified", StringComparison.OrdinalIgnoreCase)
                    && r.ChequeNo.Contains($"DSM: {e.DsmName.Trim()}", StringComparison.OrdinalIgnoreCase));
                if (matchedLegacyByName)
                {
                    totalAlreadyInBase += r.Amount;
                }
            }
        }

        return totalAlreadyInBase;
    }

    private (double DsmSettledRepayments, double IncludedDebtorRepayments) AppendDsmRepaymentOffsetAndOilDefBreakdown(
        List<CollectionCategoryDto> breakdownList,
        List<CreditorRepayment> repaymentsList,
        List<CollectionTypeMaster> allColTypes,
        double oilDefSalesTotal,
        double dsrTotalFuelAmount,
        List<DsmEntry>? dayEntries = null,
        List<OilDefSaleDisplayRow>? dayOilDefRows = null,
        bool isUnifiedMode = false,
        bool includeDebtorRepayment = false,
        double manualOilSaleTotal = 0,
        double manualDefSaleTotal = 0)
    {
        var customerRepayments = repaymentsList
            .Where(r => !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase))
            .ToList();
        double allSettledDebtorRepayments = customerRepayments.Sum(r => r.Amount);
        double dsmSettledRepayments = DebtorRepaymentAccountingHelper.SumSettledDsmRepayments(customerRepayments, allColTypes);
        double repaymentsAlreadyInBase = ResolveRepaymentsAlreadyInBaseCollections(
            customerRepayments, allColTypes, dayEntries, isUnifiedMode);

        if (repaymentsAlreadyInBase > 0.005)
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "DSM Debtor Recoveries Offset",
                DescriptionWithBreakdown = "Less: DSM Debtor Recoveries (in Collections)",
                Amount = -repaymentsAlreadyInBase,
                BaseAmount = -repaymentsAlreadyInBase,
                RecoveryAmount = repaymentsAlreadyInBase,
                IsInformational = false
            });
        }

        double includedRepaymentTotal = 0;
        if (includeDebtorRepayment)
        {
            // All settled repayments (DSM + office/direct + settled bank/cheque) are represented once by Debtor Repayment.
            breakdownList.RemoveAll(c => string.Equals(c.Category, "Bank / Cheque Recovery", StringComparison.OrdinalIgnoreCase) && c.IsInformational);
            if (allSettledDebtorRepayments > 0.005)
            {
                breakdownList.Add(new CollectionCategoryDto
                {
                    Category = "Debtor Repayment",
                    DescriptionWithBreakdown = "Debtor Repayment",
                    Amount = allSettledDebtorRepayments,
                    BaseAmount = allSettledDebtorRepayments,
                    RecoveryAmount = allSettledDebtorRepayments,
                    IsInformational = false
                });
                includedRepaymentTotal = allSettledDebtorRepayments;
            }
        }
        else if (allSettledDebtorRepayments > 0.005)
        {
            // Keep Debtor Repayment separately visible without adding to Final Reconciliation Total.
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "Debtor Repayment",
                DescriptionWithBreakdown = "Debtor Repayment",
                Amount = allSettledDebtorRepayments,
                BaseAmount = 0,
                RecoveryAmount = allSettledDebtorRepayments,
                IsInformational = true
            });
        }

        if (isUnifiedMode && manualOilSaleTotal > 0.005)
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "Oil Sale",
                DescriptionWithBreakdown = "Oil Sale",
                Amount = manualOilSaleTotal,
                BaseAmount = manualOilSaleTotal,
                RecoveryAmount = 0,
                IsInformational = false
            });
        }

        if (isUnifiedMode && manualDefSaleTotal > 0.005)
        {
            breakdownList.Add(new CollectionCategoryDto
            {
                Category = "DEF Sale",
                DescriptionWithBreakdown = "DEF Sale",
                Amount = manualDefSaleTotal,
                BaseAmount = manualDefSaleTotal,
                RecoveryAmount = 0,
                IsInformational = false
            });
        }

        if (oilDefSalesTotal > 0)
        {
            double netOperationalBeforeOil = breakdownList
                .Where(c => !ReportReconciliationHelper.IsExcludedFromActualCollection(c)
                         && !ReportReconciliationHelper.IsOilOrDefCategory(c.Category))
                .Sum(c => c.Amount);

            double uncollectedOil = 0;
            double includedOil = 0;

            var distinctOilShifts = dayOilDefRows?
                .Select(r => string.IsNullOrWhiteSpace(r.ShiftType) || r.ShiftType == "—"
                    ? string.Empty
                    : _shiftCycleService.NormalizeShiftType(r.ShiftType))
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (dayEntries != null && distinctOilShifts != null && distinctOilShifts.Count > 1
                && dayEntries.Any(e => e.Shift != null && !string.IsNullOrWhiteSpace(e.Shift.ShiftType)))
            {
                foreach (var row in dayOilDefRows!)
                {
                    string sKey = string.IsNullOrWhiteSpace(row.ShiftType) || row.ShiftType == "—"
                        ? string.Empty
                        : _shiftCycleService.NormalizeShiftType(row.ShiftType);

                    if (string.IsNullOrEmpty(sKey))
                    {
                        if (netOperationalBeforeOil > dsrTotalFuelAmount + 0.01) includedOil += row.Total;
                        else uncollectedOil += row.Total;
                        continue;
                    }

                    var shiftEntries = dayEntries
                        .Where(e => e.Shift != null && string.Equals(_shiftCycleService.NormalizeShiftType(e.Shift.ShiftType), sKey, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    double shiftRepOffset = repaymentsList
                        .Where(r => !string.IsNullOrWhiteSpace(r.ShiftNumber)
                                 && string.Equals(_shiftCycleService.NormalizeShiftType(r.ShiftNumber), sKey, StringComparison.OrdinalIgnoreCase)
                                 && DebtorRepaymentAccountingHelper.IsDsmCollectedRepayment(r)
                                 && DebtorRepaymentAccountingHelper.IsDrawerOrDigitalCollectionMode(r.PaymentMode, allColTypes))
                        .Sum(r => r.Amount);
                    double shiftCollections = shiftEntries.Sum(e => CalculateEntryTotals(e).TotalCollection) - shiftRepOffset;
                    double shiftNetFuel = shiftEntries.Sum(e =>
                    {
                        var (gs, _, _) = CalculateEntryTotals(e);
                        double t = e.TestingEntries?.Sum(x => x.Amount) ?? 0;
                        return (e.NetGrossSales > 0) ? (double)e.NetGrossSales : (gs - t);
                    });

                    if (shiftCollections > shiftNetFuel + 0.01) includedOil += row.Total;
                    else uncollectedOil += row.Total;
                }
            }
            else if (netOperationalBeforeOil > dsrTotalFuelAmount + 0.01)
            {
                includedOil = oilDefSalesTotal;
            }
            else
            {
                uncollectedOil = oilDefSalesTotal;
            }

            if (uncollectedOil > 0.005)
            {
                breakdownList.Add(new CollectionCategoryDto
                {
                    Category = "Oil & DEF Sales",
                    DescriptionWithBreakdown = "Oil & DEF Sales",
                    Amount = uncollectedOil,
                    BaseAmount = uncollectedOil,
                    RecoveryAmount = 0,
                    IsInformational = false
                });
            }

            if (includedOil > 0.005)
            {
                breakdownList.Add(new CollectionCategoryDto
                {
                    Category = "Oil & DEF Sales",
                    DescriptionWithBreakdown = "Oil & DEF Sales (Included in Collections)",
                    Amount = includedOil,
                    BaseAmount = includedOil,
                    RecoveryAmount = 0,
                    IsInformational = true
                });
            }
        }

        return (dsmSettledRepayments, includedRepaymentTotal);
    }

    private static double ResolveEffectiveCash1Total(List<DsmEntry> entries, double aggregateCash1GrandTotal)
    {
        if (entries == null || entries.Count == 0) return aggregateCash1GrandTotal;
        double perEntryTotal = entries.Sum(e =>
        {
            double entryDenom = e.CashDenominations?
                .Where(c => c.CashType == "Cash1")
                .Sum(c => c.TotalAmount) ?? 0;
            return entryDenom > 0 ? entryDenom : (e.PaymentCollection?.CashDeposit ?? 0);
        });
        return Math.Max(aggregateCash1GrandTotal, perEntryTotal);
    }

    private static double ResolveEffectiveCash2Total(List<DsmEntry> entries, List<DsmSummaryRowDto> summaryRows, double aggregateCash2GrandTotal)
    {
        if (entries == null || entries.Count == 0) return aggregateCash2GrandTotal;
        var remainingRows = summaryRows != null ? new List<DsmSummaryRowDto>(summaryRows) : new List<DsmSummaryRowDto>();
        double total = 0;

        foreach (var entry in entries)
        {
            double entryDenom = entry.CashDenominations?
                .Where(c => c.CashType == "Cash2")
                .Sum(c => c.TotalAmount) ?? 0;

            DsmSummaryRowDto? matchedRow = null;
            if (!entry.ReconciledToPumpId.HasValue)
            {
                int idx = remainingRows.FindIndex(r =>
                    string.Equals((r.DsmName ?? "").Trim(), (entry.DsmName ?? "").Trim(), StringComparison.OrdinalIgnoreCase) &&
                    r.PumpId == entry.PumpId &&
                    (!r.ShiftDate.HasValue || entry.Shift == null || r.ShiftDate.Value.Date == entry.Shift.ShiftDate.Date));
                if (idx >= 0)
                {
                    matchedRow = remainingRows[idx];
                    remainingRows.RemoveAt(idx);
                }
            }

            if (entryDenom > 0)
            {
                total += entryDenom;
            }
            else if (matchedRow != null && matchedRow.CashInHand > 0)
            {
                total += matchedRow.CashInHand;
            }
        }

        if (total > 0)
        {
            return Math.Max(aggregateCash2GrandTotal, total);
        }

        return aggregateCash2GrandTotal > 0
            ? aggregateCash2GrandTotal
            : (summaryRows?.Sum(r => r.CashInHand) ?? 0);
    }

    public static List<DsmEntry> MergeConnectedPumpEntries(List<DsmEntry> entries)
    {
        if (entries == null || entries.Count == 0) return new List<DsmEntry>();

        var primaryEntries = entries.Where(e => !e.ReconciledToPumpId.HasValue).OrderBy(e => e.DsmEntryId).ToList();
        var slaveEntries = entries.Where(e => e.ReconciledToPumpId.HasValue).ToList();
        var usedSlaveIds = new HashSet<int>();
        var mergedEntries = new List<DsmEntry>();

        static bool IsOperatorCompatible(string? a, string? b) =>
            string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)
            || string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

        foreach (var primary in primaryEntries)
        {
            var primaryConnectedPumps = primary.GetEffectiveConnectedPumpIds();

            bool IsClaimedByDifferentPrimary(DsmEntry slave)
            {
                if (!slave.ReconciledToPumpId.HasValue) return false;
                int reconId = slave.ReconciledToPumpId.Value;
                if (reconId == primary.DsmEntryId || reconId == primary.PumpId) return false;

                return primaryEntries.Any(other =>
                    other.DsmEntryId != primary.DsmEntryId
                    && (other.ShiftId == slave.ShiftId || other.ShiftId == 0 || slave.ShiftId == 0)
                    && IsOperatorCompatible(slave.DsmName, other.DsmName)
                    && (other.DsmEntryId == reconId || other.PumpId == reconId));
            }

            var connectedSlaves = slaveEntries
                .Where(s => !usedSlaveIds.Contains(s.DsmEntryId)
                    && (s.ShiftId == primary.ShiftId || primary.ShiftId == 0 || s.ShiftId == 0)
                    && !IsClaimedByDifferentPrimary(s)
                    && (s.ReconciledToPumpId == primary.DsmEntryId
                        || (IsOperatorCompatible(s.DsmName, primary.DsmName)
                            && (primaryConnectedPumps.Contains(s.PumpId)
                                || (primary.ConnectedPumpId.HasValue && s.PumpId == primary.ConnectedPumpId.Value)
                                || s.ReconciledToPumpId == primary.PumpId))))
                .OrderBy(s =>
                {
                    if (s.ReconciledToPumpId == primary.DsmEntryId) return 0;
                    if (s.ReconciledToPumpId == primary.PumpId) return 1;
                    return 2;
                })
                .ThenBy(s => s.DsmEntryId)
                .ToList();

            foreach (var s in connectedSlaves)
            {
                usedSlaveIds.Add(s.DsmEntryId);
            }

            var group = new List<DsmEntry> { primary };
            group.AddRange(connectedSlaves);

            var allNozzleReadingsWithPump = new List<(int PumpId, NozzleReading Reading)>();
            foreach (var entry in group)
            {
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
            }

            var distinctNozzles = allNozzleReadingsWithPump
                .GroupBy(pair => (pair.PumpId, pair.Reading.NozzleNumber))
                .Select(g => g.First().Reading)
                .ToList();

            decimal grossSales = distinctNozzles.Count > 0 
                ? (decimal)distinctNozzles.Sum(n => n.Amount)
                : (decimal)group.Sum(e => e.GrossSales);

            // Connected pump ID:
            int? firstSlavePumpId = connectedSlaves.FirstOrDefault()?.PumpId ?? (string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson) ? null : primary.ConnectedPumpId);

            var merged = new DsmEntry
            {
                DsmEntryId = primary.DsmEntryId,
                ShiftId = primary.ShiftId,
                Shift = primary.Shift,
                DsmName = primary.DsmName,
                PumpId = primary.PumpId,
                ConnectedPumpId = firstSlavePumpId,
                ConnectedPumpIdsJson = connectedSlaves.Count > 0 ? JsonSerializer.Serialize(connectedSlaves.Select(s => s.PumpId).Distinct().ToList()) : (string.IsNullOrWhiteSpace(primary.ConnectedPumpIdsJson) ? null : primary.ConnectedPumpIdsJson),
                ReconciledToPumpId = null,
                StartTime = primary.StartTime,
                EndTime = primary.EndTime,
                GrossSales = grossSales,
                TotalInDirect = primary.TotalInDirect,
                TotalCreditors = primary.TotalCreditors,
                // Zero out TotalCollection before calling CalculateEntryTotals so calcTot computes
                // purely from child payment records and accurately detects separate repayment additions.
                TotalCollection = 0m,
                Mismatch = primary.Mismatch,
                OilSale = primary.OilSale,
                DefSale = primary.DefSale,
                CreatedAt = primary.CreatedAt,
                UpdatedAt = primary.UpdatedAt
            };

            // Child collections:
            // Nozzles: aggregated from primary + all slaves
            merged.NozzleReadings = distinctNozzles;

            // Financial collections: PRIMARY ONLY per Phase 3 rules, with graceful fallback to slave if primary has none
            merged.CashDenominations = (primary.CashDenominations != null && primary.CashDenominations.Count > 0)
                ? primary.CashDenominations
                : connectedSlaves.SelectMany(s => s.CashDenominations ?? new List<CashDenomination>()).ToList();
            merged.DebitEntries = (primary.DebitEntries ?? new List<DebitEntry>())
                .Concat(connectedSlaves.SelectMany(s => s.DebitEntries ?? new List<DebitEntry>()))
                .Where(d => !DebitEntry.IsChequeBounceCharge(d))
                .GroupBy(d => d.DebitId > 0 ? $"ID_{d.DebitId}" : (!string.IsNullOrWhiteSpace(d.SlipNumber) ? $"SLIP_{d.SlipNumber}" : Guid.NewGuid().ToString()))
                .Select(g => g.First())
                .ToList();

            merged.Expenses = (primary.Expenses ?? new List<Expense>())
                .Concat(connectedSlaves.SelectMany(s => s.Expenses ?? new List<Expense>()))
                .GroupBy(x => x.ExpenseId > 0 ? $"ID_{x.ExpenseId}" : $"{x.Description}_{x.Amount}")
                .Select(g => g.First())
                .ToList();
            merged.TestingEntries = (primary.TestingEntries ?? new List<TestingEntry>())
                .Concat(connectedSlaves.SelectMany(s => s.TestingEntries ?? new List<TestingEntry>()))
                .ToList();
            merged.PersonalDebtors = (primary.PersonalDebtors != null && primary.PersonalDebtors.Count > 0)
                ? primary.PersonalDebtors
                : connectedSlaves.SelectMany(s => s.PersonalDebtors ?? new List<DsmPersonalDebtor>()).ToList();
            merged.KhandharePetroleumEntries = (primary.KhandharePetroleumEntries != null && primary.KhandharePetroleumEntries.Count > 0)
                ? primary.KhandharePetroleumEntries
                : connectedSlaves.SelectMany(s => s.KhandharePetroleumEntries ?? new List<KhandharePetroleumEntry>()).ToList();
            merged.QrPayments = (primary.QrPayments != null && primary.QrPayments.Count > 0)
                ? primary.QrPayments
                : connectedSlaves.SelectMany(s => s.QrPayments ?? new List<DsmQrPaymentEntry>()).ToList();
            merged.PaymentCollection = primary.PaymentCollection ?? connectedSlaves.FirstOrDefault(s => s.PaymentCollection != null)?.PaymentCollection;

            var (calcGs, calcTot, calcMis) = CalculateEntryTotals(merged);
            bool addedSeparately = primary.TotalCollection > (decimal)calcTot + 0.01m;
            merged.IsRepaymentAddedSeparately = addedSeparately;
            merged.GrossSales = (decimal)calcGs;
            if (primary.TotalCollection > 0)
            {
                merged.TotalCollection = primary.TotalCollection;
                merged.Mismatch = addedSeparately
                    ? primary.Mismatch
                    : (decimal)CalculateEntryTotals(new DsmEntry
                    {
                        GrossSales = (decimal)calcGs,
                        TestingEntries = merged.TestingEntries,
                        TotalCollection = primary.TotalCollection,
                        Mismatch = primary.Mismatch,
                        IsRepaymentAddedSeparately = false
                    }).Mismatch;
            }
            else
            {
                merged.TotalCollection = (decimal)calcTot;
                merged.Mismatch = (decimal)calcMis;
            }

            mergedEntries.Add(merged);
        }

        foreach (var slave in slaveEntries.Where(e => !usedSlaveIds.Contains(e.DsmEntryId)))
        {
            mergedEntries.Add(slave);
        }

        return mergedEntries;
    }

    public static (List<OilDefSaleDisplayRow> Rows, double Total) ExtractOilDefSales(
        IEnumerable<DsmEntry>? entries,
        DateTime? targetDate = null,
        IServiceProvider? sp = null,
        bool filterToEntryShifts = false,
        string? reportShiftType = null,
        DateTime? endDate = null)
    {
        var list = new List<OilDefSaleDisplayRow>();

        // 1. Try querying DbContext for OilDefDailyLogs
        try
        {
            IServiceProvider? provider = sp;
            if (provider == null)
            {
                var appType = AppDomain.CurrentDomain.GetAssemblies()
                    .SelectMany(a => a.GetTypes())
                    .FirstOrDefault(t => t.Name == "App");
                provider = appType?.GetProperty("Services")?.GetValue(null) as IServiceProvider;
            }

            if (provider != null)
            {
                using var scope = provider.CreateScope();
                var dbCtxType = AppDomain.CurrentDomain.GetAssemblies()
                    .SelectMany(a => a.GetTypes())
                    .FirstOrDefault(t => t.Name == "FuelProDbContext");

                var dbContext = (dbCtxType != null ? scope.ServiceProvider.GetService(dbCtxType) : null) as DbContext;
                if (dbContext != null)
                {
                    var dates = new List<DateTime>();
                    if (targetDate.HasValue)
                    {
                        var start = targetDate.Value.Date;
                        var end = endDate.HasValue && endDate.Value.Date >= start ? endDate.Value.Date : start;
                        for (var dt = start; dt <= end; dt = dt.AddDays(1))
                        {
                            dates.Add(dt);
                        }
                    }
                    if (entries != null) dates.AddRange(entries.Select(e => e.Shift?.ShiftDate.Date ?? e.CreatedAt.Date).Distinct());
                    dates = dates.Distinct().ToList();

                    var reportShiftIds = Array.Empty<int>();
                    if (filterToEntryShifts)
                    {
                        if (targetDate.HasValue && !string.IsNullOrWhiteSpace(reportShiftType))
                        {
                            var cycleService = new ShiftCycleService();
                            var normalizedType = cycleService.NormalizeShiftType(reportShiftType);
                            reportShiftIds = dbContext.Set<Shift>()
                                .Where(s => s.ShiftDate.Date == targetDate.Value.Date)
                                .ToList()
                                .Where(s => string.Equals(
                                    cycleService.NormalizeShiftType(s.ShiftType),
                                    normalizedType,
                                    StringComparison.OrdinalIgnoreCase))
                                .Select(s => s.ShiftId)
                                .ToArray();
                        }
                        else
                        {
                            reportShiftIds = entries?.Select(e => e.ShiftId).Where(id => id > 0).Distinct().ToArray()
                                ?? Array.Empty<int>();
                        }
                    }

                    if (dates.Any())
                    {
                        var logsQuery = dbContext.Set<OilDefDailyLog>()
                            .Include("Product")
                            .Include("Shift")
                            .Where(l => l.SoldQuantity > 0);

                        List<OilDefDailyLog> logs;
                        if (filterToEntryShifts && reportShiftIds.Length > 0)
                        {
                            // Shift report: strictly include logs assigned to the matching shift record(s)
                            logs = logsQuery.Where(l => l.ShiftId.HasValue && reportShiftIds.Contains(l.ShiftId.Value)).ToList();
                        }
                        else
                        {
                            // Day / Date range report:
                            // Include sales whose operational shift belongs to the report date(s),
                            // or fallback to LogDate when Shift is null (preserving legacy null-shift policy without inferring historical shifts)
                            logs = logsQuery
                                .Where(l => (l.Shift != null && dates.Contains(l.Shift.ShiftDate.Date)) ||
                                            (l.Shift == null && dates.Contains(l.LogDate.Date)))
                                .ToList();

                            if (filterToEntryShifts)
                                logs = logs.Where(l => l.ShiftId.HasValue && reportShiftIds.Contains(l.ShiftId.Value)).ToList();
                        }

                        if (logs.Any())
                        {
                            foreach (var log in logs)
                            {
                                double rate = log.OverrideSaleRate ?? log.Product?.DefaultSaleRate ?? 0;
                                double total = log.SoldQuantity * rate;
                                list.Add(new OilDefSaleDisplayRow
                                {
                                    ProductName = log.Product?.ProductName ?? log.ProductType ?? "Oil/DEF",
                                    Category = log.ProductType ?? "Oil",
                                    ShiftType = log.Shift != null && !string.IsNullOrWhiteSpace(log.Shift.ShiftType) ? log.Shift.ShiftType : "—",
                                    Quantity = log.SoldQuantity,
                                    Rate = rate,
                                    Total = total
                                });
                            }
                            return (list, list.Sum(x => x.Total));
                        }
                    }
                }
            }
        }
        catch { }

        // 2. Fallback to reflection on entry string properties
        if (entries != null)
        {
            foreach (var entry in entries)
            {
                var stringProps = entry.GetType().GetProperties()
                    .Where(p => p.PropertyType == typeof(string));

                foreach (var prop in stringProps)
                {
                    var val = prop.GetValue(entry) as string;
                    if (string.IsNullOrWhiteSpace(val) || !val.Contains("oilDefSales")) continue;

                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(val);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("oilDefSales", out var salesElement) && salesElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            ProcessSalesElement(salesElement, list);
                        }
                        else if (root.TryGetProperty("MetadataJson", out var metaElem))
                        {
                            if (metaElem.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                using var metaDoc = System.Text.Json.JsonDocument.Parse(metaElem.GetString()!);
                                if (metaDoc.RootElement.TryGetProperty("oilDefSales", out var sElem))
                                {
                                    ProcessSalesElement(sElem, list);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        return (list, list.Sum(x => x.Total));
    }

    private static void ProcessSalesElement(System.Text.Json.JsonElement salesElement, List<OilDefSaleDisplayRow> list)
    {
        if (salesElement.ValueKind != System.Text.Json.JsonValueKind.Array) return;
        foreach (var sale in salesElement.EnumerateArray())
        {
            string productName = sale.TryGetProperty("productName", out var pn) ? pn.GetString() ?? "" : "";
            string category = sale.TryGetProperty("category", out var cat) ? cat.GetString() ?? "Oil" : "Oil";

            double qty = 0;
            if (sale.TryGetProperty("quantity", out var q))
            {
                if (q.ValueKind == System.Text.Json.JsonValueKind.Number) q.TryGetDouble(out qty);
                else if (q.ValueKind == System.Text.Json.JsonValueKind.String) double.TryParse(q.GetString(), out qty);
            }

            double price = 0;
            if (sale.TryGetProperty("price", out var pr))
            {
                if (pr.ValueKind == System.Text.Json.JsonValueKind.Number) pr.TryGetDouble(out price);
                else if (pr.ValueKind == System.Text.Json.JsonValueKind.String) double.TryParse(pr.GetString(), out price);
            }
            else if (sale.TryGetProperty("rate", out var r))
            {
                if (r.ValueKind == System.Text.Json.JsonValueKind.Number) r.TryGetDouble(out price);
                else if (r.ValueKind == System.Text.Json.JsonValueKind.String) double.TryParse(r.GetString(), out price);
            }

            double total = 0;
            if (sale.TryGetProperty("total", out var tot))
            {
                if (tot.ValueKind == System.Text.Json.JsonValueKind.Number) tot.TryGetDouble(out total);
                else if (tot.ValueKind == System.Text.Json.JsonValueKind.String) double.TryParse(tot.GetString(), out total);
            }
            if (total == 0 && qty > 0 && price > 0)
            {
                total = qty * price;
            }

            if (qty > 0 || total > 0 || !string.IsNullOrWhiteSpace(productName))
            {
                string shiftType = sale.TryGetProperty("shiftType", out var st) ? st.GetString() ?? "—" : (sale.TryGetProperty("shift", out var s) ? s.GetString() ?? "—" : "—");
                list.Add(new OilDefSaleDisplayRow
                {
                    ProductName = string.IsNullOrWhiteSpace(productName) ? category : productName,
                    Category = category,
                    ShiftType = string.IsNullOrWhiteSpace(shiftType) ? "—" : shiftType,
                    Quantity = qty,
                    Rate = price,
                    Total = total
                });
            }
        }
    }


    private List<FuelSaleRowDto> BuildDynamicFuelSales(List<DsmEntry> entries, double hsdRate, double msIRate, double msIIRate, double cngRate, DateTime? reportDate = null)
    {
        var result = new List<FuelSaleRowDto>();
        var stationConfig = _serviceProvider?.GetService<IStationConfigurationService>();
        List<TankDefinition> dynamicTanks = new();
        List<PumpMapping> dynamicMappings = new();
        if (stationConfig != null)
        {
            try
            {
                var tanksResult = stationConfig.GetAllTanksAsync().GetAwaiter().GetResult();
                var mappingsResult = stationConfig.GetAllPumpMappingsAsync().GetAwaiter().GetResult();
                dynamicTanks = tanksResult.Where(t => t.IsActive).ToList();
                dynamicMappings = mappingsResult.Where(m => m.IsActive).ToList();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Non-fatal: Failed to load dynamic tanks/mappings from StationConfigurationService");
            }
        }

        if (dynamicTanks.Count == 0 && PumpConfiguration.NozzleTankMap.Count > 0)
        {
            var distinctTankNames = PumpConfiguration.NozzleTankMap.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct();
            foreach (var tName in distinctTankNames)
            {
                var fType = tName.Contains("MS", StringComparison.OrdinalIgnoreCase) ? "MS-I" :
                            tName.Contains("CNG", StringComparison.OrdinalIgnoreCase) ? "CNG" : "HSD";
                dynamicTanks.Add(new TankDefinition { TankName = tName, FuelType = fType, IsActive = true });
            }
        }

        var allReadings = entries
            .SelectMany(e => (e.NozzleReadings ?? Enumerable.Empty<NozzleReading>()).Select(r => new
            {
                PumpId = e.PumpId,
                Reading = r,
                TankName = (r.FuelType != null && r.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase))
                    ? "CNG Line"
                    : PumpConfiguration.GetTankName(e.PumpId, r.NozzleNumber, e.Shift?.ShiftDate ?? reportDate),
                FuelTypeDisplayName = (r.FuelType != null && r.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase))
                    ? "CNG"
                    : PumpConfiguration.GetFuelTypeDisplayName(e.PumpId, r.NozzleNumber, e.Shift?.ShiftDate ?? reportDate)
            }))
            .ToList();

        var allocatedReadings = new HashSet<object>();

        if (dynamicTanks.Count > 0)
        {
            foreach (var tank in dynamicTanks)
            {
                var isCng = string.Equals(tank.FuelType, "CNG", StringComparison.OrdinalIgnoreCase) || 
                            tank.TankName.Contains("CNG", StringComparison.OrdinalIgnoreCase);

                // Find all (PumpId, NozzleNumber) pairs and NozzleNumbers mapped to this tank
                var tankNozzlePairs = dynamicMappings
                    .Where(m => string.Equals(m.TankName, tank.TankName, StringComparison.OrdinalIgnoreCase))
                    .Select(m => (m.PumpId, m.NozzleNumber))
                    .ToHashSet();

                var tankNozzleNumbers = dynamicMappings
                    .Where(m => string.Equals(m.TankName, tank.TankName, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.NozzleNumber)
                    .ToHashSet();

                var matchedReadings = allReadings
                    .Where(x => 
                        !allocatedReadings.Contains(x) &&
                        (
                            (tankNozzlePairs.Count > 0 && (tankNozzlePairs.Contains((x.PumpId, x.Reading.NozzleNumber)) || tankNozzleNumbers.Contains(x.Reading.NozzleNumber))) ||
                            string.Equals(x.TankName, tank.TankName, StringComparison.OrdinalIgnoreCase) ||
                            (!dynamicMappings.Any(m => m.NozzleNumber == x.Reading.NozzleNumber) &&
                                (
                                    (isCng && (string.Equals(x.Reading.FuelType, "CNG", StringComparison.OrdinalIgnoreCase) || (x.Reading.FuelType != null && x.Reading.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase)))) ||
                                    (!isCng && string.Equals(x.Reading.FuelType, tank.FuelType, StringComparison.OrdinalIgnoreCase))
                                )
                            )
                        )
                        // Make sure we never assign CNG reading to an HSD/MS tank or vice versa
                        && (!isCng ? !(x.Reading.FuelType != null && x.Reading.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase)) : true)
                    )
                    .ToList();

                foreach (var mr in matchedReadings)
                {
                    allocatedReadings.Add(mr);
                }

                var litres = matchedReadings.Sum(x => x.Reading.SaleLitres);
                var amount = matchedReadings.Sum(x => x.Reading.Amount);
                var settingsRepo = _serviceProvider?.GetService<ISettingsRepository>();
                var settings = settingsRepo != null ? settingsRepo.GetSettingsAsync().GetAwaiter().GetResult() : null;
                double defaultRate = 0;
                if (settings?.Success == true && settings.Data != null)
                {
                    defaultRate = settings.Data.GetRateFor(tank.TankName, 0);
                    if (defaultRate <= 0) defaultRate = settings.Data.GetRateFor(tank.FuelType, 0);
                }
                if (defaultRate <= 0)
                {
                    defaultRate = string.Equals(tank.FuelType, "MS-I", StringComparison.OrdinalIgnoreCase) ? msIRate :
                                  string.Equals(tank.FuelType, "MS-II", StringComparison.OrdinalIgnoreCase) ? msIIRate :
                                  isCng ? cngRate : hsdRate;
                }

                if (amount == 0 && litres > 0 && defaultRate > 0)
                {
                    amount = litres * defaultRate;
                }
                double rate = litres > 0 ? Math.Round(amount / litres, 2) : defaultRate;

                result.Add(new FuelSaleRowDto
                {
                    Description = tank.TankName,
                    FuelType = tank.FuelType,
                    Litres = litres,
                    Rate = rate,
                    Amount = amount
                });
            }

            // Also check for any unallocated readings (e.g. CNG readings if no CNG tank was added in tanks table)
            var unallocated = allReadings.Where(r => !allocatedReadings.Contains(r)).ToList();
            if (unallocated.Count > 0)
            {
                var groups = unallocated.GroupBy(r => {
                    bool isCng = r.Reading.FuelType != null && r.Reading.FuelType.Contains("CNG", StringComparison.OrdinalIgnoreCase);
                    if (isCng) return "CNG Line";
                    return !string.IsNullOrWhiteSpace(r.TankName) ? r.TankName : (!string.IsNullOrWhiteSpace(r.Reading.FuelType) ? r.Reading.FuelType : (r.FuelTypeDisplayName ?? "Other"));
                });
                foreach (var g in groups)
                {
                    var groupName = g.Key;
                    var litres = g.Sum(x => x.Reading.SaleLitres);
                    var amount = g.Sum(x => x.Reading.Amount);
                    bool isCngGroup = string.Equals(groupName, "CNG", StringComparison.OrdinalIgnoreCase) || groupName.Contains("CNG", StringComparison.OrdinalIgnoreCase);
                    double defaultRate = isCngGroup ? cngRate :
                                          string.Equals(groupName, "MS-I", StringComparison.OrdinalIgnoreCase) ? msIRate :
                                          string.Equals(groupName, "MS-II", StringComparison.OrdinalIgnoreCase) ? msIIRate : hsdRate;
                    if (amount == 0 && litres > 0 && defaultRate > 0) amount = litres * defaultRate;
                    double rate = litres > 0 ? Math.Round(amount / litres, 2) : defaultRate;

                    var displayFuelType = isCngGroup ? "CNG" : (g.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.FuelTypeDisplayName))?.FuelTypeDisplayName ?? (groupName.Contains("MS") ? "MS-I" : (groupName.Contains("SPEED") ? "SPEED" : (groupName.Contains("CNG") ? "CNG" : "HSD"))));

                    result.Add(new FuelSaleRowDto
                    {
                        Description = isCngGroup ? "CNG Line" : groupName,
                        FuelType = isCngGroup ? "CNG" : displayFuelType,
                        Litres = litres,
                        Rate = rate,
                        Amount = amount
                    });
                }
            }
        }
        else
        {
            // Standard fallback by fuel products
            (double hsdL, double hsdA) = _aggregation.GetFuelTotals(entries, "HSD", null);
            (double msIL, double msIA) = _aggregation.GetFuelTotals(entries, "MS-I", null);
            (double msIIL, double msIIA) = _aggregation.GetFuelTotals(entries, "MS-II", null);
            (double cngL, double cngA) = _aggregation.GetFuelTotals(entries, "CNG", null);

            if (hsdA == 0 && hsdL > 0) hsdA = hsdL * hsdRate;
            if (msIIA == 0 && msIIL > 0) msIIA = msIIL * msIIRate;
            if (msIA == 0 && msIL > 0) msIA = msIL * msIRate;
            if (cngA == 0 && cngL > 0) cngA = cngL * cngRate;

            if (hsdL > 0 || hsdA > 0)
                result.Add(new FuelSaleRowDto { Description = "HSD", FuelType = "HSD", Litres = hsdL, Rate = hsdL > 0 ? Math.Round(hsdA / hsdL, 2) : hsdRate, Amount = hsdA });
            if (msIL > 0 || msIA > 0)
                result.Add(new FuelSaleRowDto { Description = "MS", FuelType = "MS-I", Litres = msIL, Rate = msIL > 0 ? Math.Round(msIA / msIL, 2) : msIRate, Amount = msIA });
            if (msIIL > 0 || msIIA > 0)
                result.Add(new FuelSaleRowDto { Description = "MS-II", FuelType = "MS-II", Litres = msIIL, Rate = msIIL > 0 ? Math.Round(msIIA / msIIL, 2) : msIIRate, Amount = msIIA });
            if (cngL > 0 || cngA > 0)
                result.Add(new FuelSaleRowDto { Description = "CNG Line", FuelType = "CNG", Litres = cngL, Rate = cngL > 0 ? Math.Round(cngA / cngL, 2) : cngRate, Amount = cngA });
        }

        return result;
    }

    private static (List<FuelSaleRowDto> DsrSales, double TotalLitres, double TotalAmount) BuildDsrFuelSales(
        List<FuelSaleRowDto> meterFuelSales,
        List<TestingSummaryItem> testingItems)
    {
        var dsrList = new List<FuelSaleRowDto>();
        if (meterFuelSales == null || meterFuelSales.Count == 0)
        {
            return (dsrList, 0, 0);
        }

        var tests = testingItems != null ? new List<TestingSummaryItem>(testingItems) : new List<TestingSummaryItem>();
        var usedTests = new HashSet<TestingSummaryItem>();

        foreach (var fs in meterFuelSales)
        {
            // Match testing strictly to this tank using tank category mapping
            var matchedTests = tests.Where(t => !usedTests.Contains(t) &&
                IsTankMatch(t.TankName, fs.Description)
            ).ToList();

            foreach (var t in matchedTests)
            {
                usedTests.Add(t);
            }

            double testLitres = matchedTests.Sum(t => t.VolumeLitres);
            double testAmount = matchedTests.Sum(t => t.Amount);

            double dsrLitres = Math.Max(0, fs.Litres - testLitres);
            double dsrAmount = Math.Max(0, fs.Amount - testAmount);
            double dsrRate = dsrLitres > 0 ? Math.Round(dsrAmount / dsrLitres, 2) : fs.Rate;

            dsrList.Add(new FuelSaleRowDto
            {
                Description = fs.Description,
                FuelType = fs.FuelType,
                Litres = dsrLitres,
                Rate = dsrRate,
                Amount = dsrAmount
            });
        }

        double totalLitres = dsrList.Sum(f => f.Litres);
        double totalAmount = dsrList.Sum(f => f.Amount);
        return (dsrList, totalLitres, totalAmount);
    }

    private static bool IsTankMatch(string? testTankName, string? fuelDescription)
    {
        if (string.IsNullOrWhiteSpace(testTankName) || string.IsNullOrWhiteSpace(fuelDescription))
            return false;

        testTankName = testTankName.Trim();
        fuelDescription = fuelDescription.Trim();

        // 1. Exact match (e.g. "MS - 20KL" == "MS - 20KL", "HSD - 20KL" == "HSD - 20KL")
        if (string.Equals(testTankName, fuelDescription, StringComparison.OrdinalIgnoreCase))
            return true;

        // 2. Alphanumeric match (e.g. "MS - 20KL" vs "MS-20KL")
        if (NormalizeTankKey(testTankName) == NormalizeTankKey(fuelDescription))
            return true;

        // 3. Normalized fallback for short descriptions ("HSD", "MS", "MS-II")
        bool testHasII = testTankName.Contains("II", StringComparison.OrdinalIgnoreCase);
        bool fuelHasII = fuelDescription.Contains("II", StringComparison.OrdinalIgnoreCase);

        if (testHasII != fuelHasII)
            return false; // Prevent cross-tank matching between Tank I and Tank II

        if (testTankName.Contains("HSD", StringComparison.OrdinalIgnoreCase) && fuelDescription.Contains("HSD", StringComparison.OrdinalIgnoreCase))
            return true;

        if (testTankName.Contains("MS", StringComparison.OrdinalIgnoreCase) && fuelDescription.Contains("MS", StringComparison.OrdinalIgnoreCase))
            return true;

        if (testTankName.Contains("CNG", StringComparison.OrdinalIgnoreCase) && fuelDescription.Contains("CNG", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static string NormalizeTankKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        return new string(name.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
    }

    private string GetPersonalLedgerCategory()
    {
        var featureService = _serviceProvider?.GetService<IFeatureToggleService>();
        return featureService?.GetFeatureDisplayName("Operations_PersonalLedger", "Personal Ledger") ?? "Personal Ledger";
    }
}
