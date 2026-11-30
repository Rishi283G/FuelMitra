using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class ShiftAndDayTotalCalculationTests : IDisposable
{
    private static readonly object AppServicesLock = new();
    private readonly ShiftAggregationService _aggregation;
    private readonly ReportService _reportService;

    public ShiftAndDayTotalCalculationTests()
    {
        PumpConfiguration.ResetToDefaults();
        _aggregation = new ShiftAggregationService(new ShiftCycleService());
        _reportService = new ReportService(_aggregation);
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
    }

    [Fact]
    public void Scenario1_MixedCash1DenominationsAndScalarCashDeposit_PreservesPerEntryTotalsInShiftAndDayTotal()
    {
        var date = new DateTime(2026, 11, 20);

        // Entry 1 has Cash1 physical denominations = ₹2,000
        var entry1SameShift = new DsmEntry
        {
            DsmEntryId = 101,
            ShiftId = 1,
            Shift = new Shift { ShiftId = 1, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM One",
            PumpId = 1,
            GrossSales = 2000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 20, Rate = 100, Amount = 2000 }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = 2000 },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", Denom500 = 4, TotalAmount = 2000 }
            }
        };

        // Entry 2 has NO Cash1 denominations, only scalar PaymentCollection.CashDeposit = ₹3,000
        var entry2SameShift = new DsmEntry
        {
            DsmEntryId = 102,
            ShiftId = 1,
            Shift = new Shift { ShiftId = 1, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM Two",
            PumpId = 2,
            GrossSales = 3000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 30, Rate = 100, Amount = 3000 }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = 3000 },
            CashDenominations = new List<CashDenomination>()
        };

        // Act: Shift Report
        var shiftReport = _reportService.CalculateShiftReport(
            date, "A",
            new List<DsmEntry> { entry1SameShift, entry2SameShift },
            new List<Expense>(), new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, new BusinessDayTidSheet(), new BusinessDayTidSheet(), "Mitali Service Station");

        Assert.Equal(5000.0, shiftReport.Cash1.GrandTotal, 2);
        Assert.Equal(5000.0, shiftReport.DsmSummaryTotals.CashDeposit, 2);
        Assert.Equal(5000.0, shiftReport.CollectionBreakdown.First(c => c.Category == "Cash Deposit").Amount, 2);
        Assert.Equal(5000.0, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);

        // Act: Day Report (across Shift A and Shift B)
        var entry3ShiftB = new DsmEntry
        {
            DsmEntryId = 103,
            ShiftId = 2,
            Shift = new Shift { ShiftId = 2, ShiftDate = date, ShiftType = "B" },
            DsmName = "DSM Three",
            PumpId = 3,
            GrossSales = 4000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 5, FuelType = "MS-I", SaleLitres = 40, Rate = 100, Amount = 4000 }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = 4000 },
            CashDenominations = new List<CashDenomination>()
        };

        var dayReport = _reportService.CalculateDayReport(
            date, date,
            new List<DsmEntry> { entry1SameShift, entry2SameShift, entry3ShiftB },
            new List<Expense>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, "Mitali Service Station");

        Assert.Equal(9000.0, dayReport.Cash1.GrandTotal, 2);
        Assert.Equal(9000.0, dayReport.DsmSummaryTotals.CashDeposit, 2);
        Assert.Equal(9000.0, dayReport.CollectionBreakdown.First(c => c.Category == "Cash Deposit").Amount, 2);
        Assert.Equal(9000.0, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
    }

    [Fact]
    public void Scenario2_MixedCash2DenominationsAndScalarTotalInDirect_PreservesPerEntryCashInHandInShiftAndDayTotal()
    {
        var date = new DateTime(2026, 11, 20);

        // Entry 1 has Cash2 physical denominations = ₹1,000
        var entry1 = new DsmEntry
        {
            DsmEntryId = 201,
            ShiftId = 10,
            Shift = new Shift { ShiftId = 10, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM Alpha",
            PumpId = 1,
            GrossSales = 1000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 10, Rate = 100, Amount = 1000 }
            },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash2", Denom500 = 2, TotalAmount = 1000 }
            }
        };

        // Entry 2 has NO Cash2 denominations, but TotalInDirect = ₹4,500 with CashDeposit = ₹3,000 (=> Cash2 fallback = ₹1,500)
        var entry2 = new DsmEntry
        {
            DsmEntryId = 202,
            ShiftId = 10,
            Shift = new Shift { ShiftId = 10, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM Beta",
            PumpId = 2,
            GrossSales = 4500m,
            TotalInDirect = 4500m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 45, Rate = 100, Amount = 4500 }
            },
            PaymentCollection = new PaymentCollection { CashDeposit = 3000 },
            CashDenominations = new List<CashDenomination>()
        };

        // Shift Total
        var shiftReport = _reportService.CalculateShiftReport(
            date, "A",
            new List<DsmEntry> { entry1, entry2 },
            new List<Expense>(), new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, new BusinessDayTidSheet(), new BusinessDayTidSheet(), "Mitali Service Station");

        Assert.Equal(2500.0, shiftReport.Cash2.GrandTotal, 2); // 1000 + 1500
        Assert.Equal(2500.0, shiftReport.DsmSummaryTotals.CashInHand, 2);
        Assert.Equal(2500.0, shiftReport.CollectionBreakdown.First(c => c.Category == "Cash In Hand").Amount, 2);
        Assert.Equal(3000.0, shiftReport.Cash1.GrandTotal, 2);
        Assert.Equal(5500.0, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);

        // Day Total
        var dayReport = _reportService.CalculateDayReport(
            date, date,
            new List<DsmEntry> { entry1, entry2 },
            new List<Expense>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, "Mitali Service Station");

        Assert.Equal(2500.0, dayReport.Cash2.GrandTotal, 2);
        Assert.Equal(2500.0, dayReport.CollectionBreakdown.First(c => c.Category == "Cash In Hand").Amount, 2);
        Assert.Equal(5500.0, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
    }

    [Fact]
    public void Scenario3_PetroCardScalarAndItemizedCombination_DoesNotDropItemsOrDoubleCountDuplicates()
    {
        var date = new DateTime(2026, 11, 20);

        // Entry 1 (Shift A): Scalar PetroCardMorning = ₹500
        var entry1 = new DsmEntry
        {
            DsmEntryId = 301,
            ShiftId = 20,
            Shift = new Shift { ShiftId = 20, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM Scalar",
            PumpId = 1,
            GrossSales = 500m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 5, Rate = 100, Amount = 500 }
            },
            PaymentCollection = new PaymentCollection { PetroCardMorning = 500 }
        };

        // Entry 2 (Shift A): Itemized PETROCARD = ₹800
        var entry2 = new DsmEntry
        {
            DsmEntryId = 302,
            ShiftId = 20,
            Shift = new Shift { ShiftId = 20, ShiftDate = date, ShiftType = "A" },
            DsmName = "DSM Itemized",
            PumpId = 2,
            GrossSales = 800m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 8, Rate = 100, Amount = 800 }
            },
            PaymentCollection = new PaymentCollection
            {
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PETROCARD", Amount = 800, Slot = "Morning" }
                }
            }
        };

        // Entry 3 (Shift B): Duplicate representation (scalar 300 + same-slot itemized 300) + General slot itemized 200
        var entry3ShiftB = new DsmEntry
        {
            DsmEntryId = 303,
            ShiftId = 21,
            Shift = new Shift { ShiftId = 21, ShiftDate = date, ShiftType = "B" },
            DsmName = "DSM ShiftB",
            PumpId = 3,
            GrossSales = 500m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 5, FuelType = "MS-I", SaleLitres = 5, Rate = 100, Amount = 500 }
            },
            PaymentCollection = new PaymentCollection
            {
                PetroCardDay = 300,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PETROCARD", Amount = 300, Slot = "Day" },
                    new() { CollectionTypeCode = "PETROCARD", Amount = 200, Slot = "Morning" }
                }
            }
        };

        var shiftAReport = _reportService.CalculateShiftReport(
            date, "A",
            new List<DsmEntry> { entry1, entry2 },
            new List<Expense>(), new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, new BusinessDayTidSheet(), new BusinessDayTidSheet(), "Mitali Service Station");

        Assert.Equal(1300.0, shiftAReport.CollectionBreakdown.First(c => c.Category.Contains("Petro", StringComparison.OrdinalIgnoreCase)).Amount, 2);
        Assert.Equal(1300.0, shiftAReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftAReport.Difference, 2);

        // Pure duplicate representation on a single entry stays deduplicated (300, not 600)
        var dupEntry = new DsmEntry
        {
            DsmEntryId = 304,
            ShiftId = 22,
            Shift = new Shift { ShiftId = 22, ShiftDate = date, ShiftType = "C" },
            DsmName = "DSM Dup",
            PumpId = 4,
            GrossSales = 300m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 6, FuelType = "MS-I", SaleLitres = 3, Rate = 100, Amount = 300 }
            },
            PaymentCollection = new PaymentCollection
            {
                PetroCardNight = 300,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PETROCARD", Amount = 300, Slot = "Night" }
                }
            }
        };

        var shiftCReport = _reportService.CalculateShiftReport(
            date, "C",
            new List<DsmEntry> { dupEntry },
            new List<Expense>(), new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, new BusinessDayTidSheet(), new BusinessDayTidSheet(), "Mitali Service Station");
        Assert.Equal(300.0, shiftCReport.CollectionBreakdown.First(c => c.Category.Contains("Petro", StringComparison.OrdinalIgnoreCase)).Amount, 2);

        // Day Report combines Shift A (500 scalar + 800 itemized) + Shift B (300 day + 200 morning item = 500) = 1800
        var dayReport = _reportService.CalculateDayReport(
            date, date,
            new List<DsmEntry> { entry1, entry2, entry3ShiftB },
            new List<Expense>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, "Mitali Service Station");

        Assert.Equal(1800.0, dayReport.CollectionBreakdown.First(c => c.Category.Contains("Petro", StringComparison.OrdinalIgnoreCase)).Amount, 2);
        Assert.Equal(1800.0, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
    }

    [Fact]
    public void Scenario4_PineLabsAliases_NormalizedIntoSingleCanonicalCategoryWithoutDoubleCounting()
    {
        var date = new DateTime(2026, 11, 20);
        var entries = new List<DsmEntry>
        {
            new()
            {
                DsmEntryId = 401,
                DsmName = "DSM Pine",
                PumpId = 1,
                Shift = new Shift { ShiftId = 30, ShiftDate = date, ShiftType = "B" },
                NozzleReadings = new List<NozzleReading>
                {
                    new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 25, Rate = 100, Amount = 2500 }
                },
                PaymentCollection = new PaymentCollection
                {
                    Items = new List<PaymentCollectionItem>
                    {
                        new() { CollectionTypeCode = "PINELABS", Amount = 2000, Slot = "Day" },
                        new() { CollectionTypeCode = "PINELAB_CARD", Amount = 500, Slot = "Day" }
                    }
                }
            }
        };

        var rows = _aggregation.BuildDsmSummaryRows(entries);
        Assert.Single(rows);
        var row = rows[0];
        Assert.Equal(2500.0, row.PineLabsCard, 2);
        Assert.Single(row.DynamicCollections);
        Assert.True(row.DynamicCollections.ContainsKey("PINELABS_CARD"));
        Assert.Equal(2500.0, row.DynamicCollectionsTotal, 2);
        Assert.Equal(2500.0, row.TotalCollection, 2);
        Assert.Equal(0.0, row.Difference, 2);

        var shiftTotals = _aggregation.BuildDsmShiftTotals(rows);
        Assert.Single(shiftTotals);
        Assert.Equal(2500.0, shiftTotals[0].PineLabsCard, 2);
        Assert.Equal(2500.0, shiftTotals[0].DynamicCollectionsTotal, 2);
        Assert.Equal(2500.0, shiftTotals[0].TotalCollection, 2);
        Assert.Equal(0.0, shiftTotals[0].Mismatch, 2);

        var shiftReport = _reportService.CalculateShiftReport(
            date, "B", entries, new List<Expense>(), new List<ShiftOtherCash>(), new List<CreditorRepayment>(),
            90, 100, 100, 85, new BusinessDayTidSheet(), new BusinessDayTidSheet(), "Mitali Service Station");
        Assert.Equal(2500.0, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);
    }

    [Fact]
    public async Task Scenario5_DayTotalSection2AndSection5_OilDefExcludedFromDigitalAndPersonalLedgerReconcilesTotalCollectionA()
    {
        var date = new DateTime(2026, 11, 20);
        var shift = new Shift { ShiftId = 50, ShiftDate = date, ShiftType = "A" };
        var entry = new DsmEntry
        {
            DsmEntryId = 501,
            ShiftId = 50,
            Shift = shift,
            DsmName = "DSM Recon",
            PumpId = 1,
            GrossSales = 6600m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 166, SaleLitres = 66, Rate = 100, Amount = 6600 }
            },
            PaymentCollection = new PaymentCollection
            {
                PhonePeMorning = 2000,
                CashDeposit = 1000,
                CollectionReduction = 200,
                CollectionReductionRemark = "Rounding"
            },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", TotalAmount = 1000 },
                new() { CashType = "Cash2", TotalAmount = 2000 }
            },
            DebitEntries = new List<DebitEntry> { new() { DebtorName = "Debtor X", Amount = 1000 } },
            Expenses = new List<Expense> { new() { Description = "Tea", Amount = 500 } },
            KhandharePetroleumEntries = new List<KhandharePetroleumEntry> { new() { Name = "Ledger Item", Amount = 300 } },
            ConnectedPumpIdsJson = "{\"oilDefSales\": [{\"productName\": \"Servo 4T\", \"quantity\": 2, \"price\": 400, \"total\": 800}]}"
        };

        var vm = CreateDayTotalViewModel(
            shifts: new List<Shift> { shift },
            entries: new List<DsmEntry> { entry });

        vm.StartDate = date;
        vm.EndDate = date;
        await vm.LoadDayDataCommand.ExecuteAsync(null);

        // Section 2 must contain Cash (3000) + PhonePe (2000) = 5000 ONLY (no Oil & DEF Sales, no Collection Reduction)
        Assert.DoesNotContain(vm.CollectionRows, r => r.CollectionMode.Contains("Oil", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.CollectionRows, r => r.CollectionMode.Contains("Collection Reduction", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3000.0, vm.TotalCash, 2);
        Assert.Equal(2000.0, vm.TotalDigital, 2);
        Assert.Equal(5000.0, vm.TotalDigitalAndCash, 2);

        // Section 5 components must reconcile cleanly to Total Collection (A)
        Assert.Equal(1000.0, vm.CreditorsTotal, 2);
        Assert.Equal(500.0, vm.ExpensesTotal, 2);
        Assert.Equal(800.0, vm.OilDefSalesTotal, 2);
        Assert.True(vm.HasOilDefSales);
        Assert.Equal(300.0, vm.PersonalLedgerTotal, 2);
        Assert.True(vm.HasPersonalLedger);
        Assert.Equal(-200.0, vm.CollectionReductionTotal, 2);
        Assert.True(vm.HasCollectionReduction);

        double section5ComponentSum =
            vm.TotalDigitalAndCash +
            vm.CreditorsTotal +
            vm.ExpensesTotal +
            vm.OilDefSalesTotal +
            vm.PersonalLedgerTotal +
            vm.CollectionReductionTotal;

        Assert.Equal(7400.0, vm.ReconciliationTotalAmount, 2);
        Assert.Equal(vm.ReconciliationTotalAmount, section5ComponentSum, 2);
        Assert.Equal(0.0, vm.Difference, 2);
    }

    [Fact]
    public async Task Scenario6_MutuallyExclusiveMsIAndMsIIClassification_InFinalCalculationAndDayTotalViewModels()
    {
        var date = new DateTime(2026, 11, 20);
        var shift = new Shift { ShiftId = 60, ShiftDate = date, ShiftType = "A" };
        var entry = new DsmEntry
        {
            DsmEntryId = 601,
            ShiftId = 60,
            Shift = shift,
            DsmName = "DSM Fuel",
            PumpId = 3,
            GrossSales = 15500m,
            NozzleReadings = new List<NozzleReading>
            {
                // Use explicit MS-I and MS-II fuel types/descriptions (without "SPEED") to exercise filter exclusivity
                new() { NozzleNumber = 5, FuelType = "MS-I", OpeningReading = 100, ClosingReading = 200, SaleLitres = 100, Rate = 100, Amount = 10000 },
                new() { NozzleNumber = 7, FuelType = "MS-II", OpeningReading = 50, ClosingReading = 100, SaleLitres = 50, Rate = 110, Amount = 5500 }
            },
            PaymentCollection = new PaymentCollection { PhonePeMorning = 15500 }
        };

        // Clear NozzleTankMap so BuildDynamicFuelSales produces FuelType="MS-II", Description="MS-II" (no "20KL II"/"SPEED")
        PumpConfiguration.NozzleTankMap.Clear();
        try
        {
            var shiftVm = CreateFinalCalculationViewModel(
                shifts: new List<Shift> { shift },
                entries: new List<DsmEntry> { entry });
            shiftVm.SelectedDate = date;
            shiftVm.SelectedShift = "A";
            await shiftVm.RefreshCommand.ExecuteAsync(null);

            Assert.Equal(100.0, shiftVm.MsILitres, 2);
            Assert.Equal(50.0, shiftVm.MsIILitres, 2);
            Assert.Equal(150.0, shiftVm.MsTotalLitres, 2);
            Assert.Equal(15500.0, shiftVm.MsTotalAmount, 2);

            var dayVm = CreateDayTotalViewModel(
                shifts: new List<Shift> { shift },
                entries: new List<DsmEntry> { entry });
            dayVm.StartDate = date;
            dayVm.EndDate = date;
            await dayVm.LoadDayDataCommand.ExecuteAsync(null);

            Assert.Equal(100.0, dayVm.TotalMsILitres, 2);
            Assert.Equal(50.0, dayVm.TotalMsIILitres, 2);
            Assert.Equal(150.0, dayVm.TotalMsLitres, 2);
        }
        finally
        {
            PumpConfiguration.ResetToDefaults();
        }
    }

    [Fact]
    public void Scenario7_ConnectedPumpClaimParity_SameOperatorDoesNotStealExplicitlyReconciledSlave()
    {
        var date = new DateTime(2026, 11, 20);
        var shift = new Shift { ShiftId = 70, ShiftDate = date, ShiftType = "B" };

        // Primary 1 on Pump 5 has legacy stale ConnectedPumpId = 2, same operator name
        var primary1 = new DsmEntry
        {
            DsmEntryId = 701,
            ShiftId = 70,
            Shift = shift,
            PumpId = 5,
            ConnectedPumpId = 2,
            ReconciledToPumpId = null,
            DsmName = "Rani",
            GrossSales = 1000m,
            TotalCollection = 1000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 9, FuelType = "MS-I", SaleLitres = 10, Rate = 100, Amount = 1000 }
            }
        };

        // Primary 2 on Pump 1 is the true owner of Pump 2
        var primary2 = new DsmEntry
        {
            DsmEntryId = 702,
            ShiftId = 70,
            Shift = shift,
            PumpId = 1,
            ConnectedPumpId = 2,
            ReconciledToPumpId = null,
            DsmName = "Rani",
            GrossSales = 3000m,
            TotalCollection = 5000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 30, Rate = 100, Amount = 3000 }
            }
        };

        // Slave on Pump 2 explicitly reconciled to Pump 1 (primary2)
        var slavePump2 = new DsmEntry
        {
            DsmEntryId = 703,
            ShiftId = 70,
            Shift = shift,
            PumpId = 2,
            ReconciledToPumpId = 1,
            DsmName = "Rani",
            GrossSales = 2000m,
            TotalCollection = 0m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 20, Rate = 100, Amount = 2000 }
            }
        };

        var input = new List<DsmEntry> { primary1, primary2, slavePump2 };

        var merged = ReportService.MergeConnectedPumpEntries(input);
        var summaryRows = _aggregation.BuildDsmSummaryRows(input);

        var mergedP5 = merged.First(e => e.PumpId == 5);
        var mergedP1 = merged.First(e => e.PumpId == 1);
        var rowP5 = summaryRows.First(r => r.PumpId == 5);
        var rowP1 = summaryRows.First(r => r.PumpId == 1);

        Assert.Null(mergedP5.ConnectedPumpId);
        Assert.Equal(1000m, mergedP5.GrossSales);
        Assert.Equal(2, mergedP1.ConnectedPumpId);
        Assert.Equal(5000m, mergedP1.GrossSales);

        Assert.Equal("5", rowP5.PumpNoDisplay);
        Assert.Equal(1000.0, rowP5.GrossSales, 2);
        Assert.Equal("1 & 2", rowP1.PumpNoDisplay);
        Assert.Equal(5000.0, rowP1.GrossSales, 2);
    }

    [Fact]
    public async Task Scenario8_AsyncLoadSequenceCancellation_PreventsStaleOverwriteInFinalCalculationAndDayTotal()
    {
        var date1 = new DateTime(2026, 11, 19);
        var date2 = new DateTime(2026, 11, 20);

        var shift1 = new Shift { ShiftId = 81, ShiftDate = date1, ShiftType = "A" };
        var shift2 = new Shift { ShiftId = 82, ShiftDate = date2, ShiftType = "A" };

        var entry1 = new DsmEntry
        {
            DsmEntryId = 801,
            ShiftId = 81,
            Shift = shift1,
            DsmName = "Stale DSM",
            PumpId = 1,
            GrossSales = 1111m,
            NozzleReadings = new List<NozzleReading> { new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 11.11, Rate = 100, Amount = 1111 } },
            PaymentCollection = new PaymentCollection { PhonePeMorning = 1111 }
        };
        var entry2 = new DsmEntry
        {
            DsmEntryId = 802,
            ShiftId = 82,
            Shift = shift2,
            DsmName = "Fresh DSM",
            PumpId = 1,
            GrossSales = 9999m,
            NozzleReadings = new List<NozzleReading> { new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 99.99, Rate = 100, Amount = 9999 } },
            PaymentCollection = new PaymentCollection { PhonePeMorning = 9999 }
        };

        var shiftGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shiftRepo = new StubShiftRepository(
            new List<Shift> { shift1, shift2 },
            delayPredicate: d => d.Date == date1,
            delayGate: shiftGate.Task);

        var fcVm2 = CreateFinalCalculationViewModel(
            shifts: new List<Shift> { shift1, shift2 },
            entries: new List<DsmEntry> { entry1, entry2 },
            shiftRepoOverride: shiftRepo);

        fcVm2.SelectedDate = date1; // fires load 1 (gated on date1)
        await Task.Delay(30);
        fcVm2.SelectedDate = date2; // fires load 2 (resolves immediately)
        await Task.Delay(100);

        Assert.Equal(9999.0, fcVm2.GrossSaleTotal, 2);
        Assert.Equal(9999.0, fcVm2.ReconciliationTotal, 2);

        // Release stale load 1 after load 2 finished
        shiftGate.SetResult(true);
        await Task.Delay(100);

        // Fresh load 2 totals must remain intact and never be overwritten by load 1
        Assert.Equal(9999.0, fcVm2.GrossSaleTotal, 2);
        Assert.Equal(9999.0, fcVm2.ReconciliationTotal, 2);
        Assert.False(fcVm2.IsLoading);
        Assert.True(fcVm2.HasData);

        // DayTotalViewModel async sequence guard
        var dayGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedDsmRepo = new StubDsmEntryRepository(
            new List<DsmEntry> { entry1, entry2 },
            rangeDelayPredicate: (start, _) => start.Date == date1,
            rangeDelayGate: dayGate.Task);

        var dayVm = CreateDayTotalViewModel(
            shifts: new List<Shift> { shift1, shift2 },
            entries: new List<DsmEntry> { entry1, entry2 },
            dsmRepoOverride: delayedDsmRepo);

        dayVm.SelectedDate = date1; // gated load 1
        await Task.Delay(30);
        dayVm.SelectedDate = date2; // immediate load 2
        await Task.Delay(100);

        Assert.Equal(9999.0, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(9999.0, dayVm.ReconciliationTotalAmount, 2);

        dayGate.SetResult(true);
        await Task.Delay(100);

        Assert.Equal(9999.0, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(9999.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.False(dayVm.IsLoading);
        Assert.True(dayVm.HasData);
    }

    private FinalCalculationViewModel CreateFinalCalculationViewModel(
        List<Shift> shifts,
        List<DsmEntry> entries,
        IShiftRepository? shiftRepoOverride = null,
        IDsmEntryRepository? dsmRepoOverride = null)
    {
        lock (AppServicesLock)
        {
            var prev = App.Services;
            try
            {
                var services = BuildBaseServices(shifts, entries, shiftRepoOverride, dsmRepoOverride);
                var sp = services.BuildServiceProvider();
                typeof(App).GetProperty("Services")?.SetValue(null, sp);
                return new FinalCalculationViewModel();
            }
            finally
            {
                typeof(App).GetProperty("Services")?.SetValue(null, prev);
            }
        }
    }

    private DayTotalViewModel CreateDayTotalViewModel(
        List<Shift> shifts,
        List<DsmEntry> entries,
        IShiftRepository? shiftRepoOverride = null,
        IDsmEntryRepository? dsmRepoOverride = null)
    {
        lock (AppServicesLock)
        {
            var prev = App.Services;
            try
            {
                var services = BuildBaseServices(shifts, entries, shiftRepoOverride, dsmRepoOverride);
                var sp = services.BuildServiceProvider();
                typeof(App).GetProperty("Services")?.SetValue(null, sp);
                return new DayTotalViewModel();
            }
            finally
            {
                typeof(App).GetProperty("Services")?.SetValue(null, prev);
            }
        }
    }

    private ServiceCollection BuildBaseServices(
        List<Shift> shifts,
        List<DsmEntry> entries,
        IShiftRepository? shiftRepoOverride,
        IDsmEntryRepository? dsmRepoOverride)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IShiftCycleService>(new ShiftCycleService());
        services.AddSingleton<IShiftAggregationService>(_aggregation);
        services.AddSingleton<IReportService>(sp => new ReportService(_aggregation, sp));
        services.AddSingleton<IShiftRepository>(shiftRepoOverride ?? new StubShiftRepository(shifts));
        services.AddSingleton<IDsmEntryRepository>(dsmRepoOverride ?? new StubDsmEntryRepository(entries));
        services.AddSingleton<IExpenseRepository>(new StubExpenseRepository());
        services.AddSingleton<ISettingsRepository>(new StubSettingsRepository());
        services.AddSingleton<IShiftOtherCashRepository>(new StubShiftOtherCashRepository());
        services.AddSingleton<IShiftFuelRateRepository>(new StubShiftFuelRateRepository());
        services.AddSingleton<ICreditorRepository>(new StubCreditorRepository());
        services.AddSingleton<ICreditorRepaymentRepository>(new StubCreditorRepaymentRepository());
        services.AddSingleton<IDsmPersonalDebtorRepository>(new StubDsmPersonalDebtorRepository());
        services.AddSingleton<ITidCalculationService>(new StubTidCalculationService());
        services.AddSingleton<IAgsInventoryService>(new StubAgsInventoryService());
        return services;
    }

    private sealed class StubShiftRepository : IShiftRepository
    {
        private readonly List<Shift> _shifts;
        private readonly Func<DateTime, bool>? _delayPredicate;
        private readonly Task? _delayGate;

        public StubShiftRepository(List<Shift> shifts, Func<DateTime, bool>? delayPredicate = null, Task? delayGate = null)
        {
            _shifts = shifts;
            _delayPredicate = delayPredicate;
            _delayGate = delayGate;
        }

        public Task<Result<Shift>> GetOrCreateShiftAsync(DateTime date, string shiftType) => GetShiftAsync(date, shiftType);

        public async Task<Result<Shift>> GetShiftAsync(DateTime date, string shiftType)
        {
            if (_delayPredicate != null && _delayGate != null && _delayPredicate(date))
            {
                await _delayGate;
            }
            var s = _shifts.FirstOrDefault(x => x.ShiftDate.Date == date.Date && string.Equals(x.ShiftType, shiftType, StringComparison.OrdinalIgnoreCase));
            return s != null ? Result<Shift>.Ok(s) : Result<Shift>.Fail("Not found");
        }

        public Task<Result<Shift>> GetShiftByIdAsync(int shiftId) =>
            Task.FromResult(_shifts.FirstOrDefault(x => x.ShiftId == shiftId) is { } s ? Result<Shift>.Ok(s) : Result<Shift>.Fail("Not found"));

        public Task<Result<List<Shift>>> GetShiftsForDateAsync(DateTime date) =>
            Task.FromResult(Result<List<Shift>>.Ok(_shifts.Where(x => x.ShiftDate.Date == date.Date).ToList()));

        public Task<Result> LockShiftAsync(int shiftId) => Task.FromResult(Result.Ok());
        public Task<Result<bool>> IsShiftLockedAsync(int shiftId) => Task.FromResult(Result<bool>.Ok(false));

        public Task<Result<List<Shift>>> GetShiftsByDateRangeAsync(DateTime startDate, DateTime endDate) =>
            Task.FromResult(Result<List<Shift>>.Ok(_shifts.Where(x => x.ShiftDate.Date >= startDate.Date && x.ShiftDate.Date <= endDate.Date).ToList()));

        public Task<Result> UpdateShiftAsync(Shift shift) => Task.FromResult(Result.Ok());
    }

    private sealed class StubDsmEntryRepository : IDsmEntryRepository
    {
        private readonly List<DsmEntry> _entries;
        private readonly Func<DateTime, DateTime, bool>? _rangeDelayPredicate;
        private readonly Task? _rangeDelayGate;

        public StubDsmEntryRepository(List<DsmEntry> entries, Func<DateTime, DateTime, bool>? rangeDelayPredicate = null, Task? rangeDelayGate = null)
        {
            _entries = entries;
            _rangeDelayPredicate = rangeDelayPredicate;
            _rangeDelayGate = rangeDelayGate;
        }

        public Task<Result<DsmEntry>> GetByIdAsync(int id) =>
            Task.FromResult(_entries.FirstOrDefault(e => e.DsmEntryId == id) is { } e ? Result<DsmEntry>.Ok(e) : Result<DsmEntry>.Fail("Not found"));

        public Task<Result<DsmEntry>> GetFullEntryAsync(int id) => GetByIdAsync(id);

        public Task<Result<List<DsmEntry>>> GetEntriesForShiftAsync(int shiftId) =>
            Task.FromResult(Result<List<DsmEntry>>.Ok(_entries.Where(e => e.ShiftId == shiftId).ToList()));

        public Task<Result<DsmEntry>> SaveEntryAsync(DsmEntry entry) => Task.FromResult(Result<DsmEntry>.Ok(entry));
        public Task<Result> DeleteEntryAsync(int id) => Task.FromResult(Result.Ok());
        public Task<Result<bool>> IsDuplicateAsync(int shiftId, int pumpId, string dsmName, int? excludeId = null) => Task.FromResult(Result<bool>.Ok(false));
        public Task<Result<List<string>>> GetDistinctDsmNamesAsync() => Task.FromResult(Result<List<string>>.Ok(new List<string>()));
        public Task<Result<List<DsmEntry>>> GetEntriesForDsmAndMonthAsync(string dsmName, int year, int month) => Task.FromResult(Result<List<DsmEntry>>.Ok(new List<DsmEntry>()));
        public Task<Result<List<DsmEntry>>> GetEntriesForMonthAsync(int year, int month) => Task.FromResult(Result<List<DsmEntry>>.Ok(new List<DsmEntry>()));

        public async Task<Result<List<DsmEntry>>> GetEntriesForDateRangeAsync(DateTime startDate, DateTime endDate)
        {
            if (_rangeDelayPredicate != null && _rangeDelayGate != null && _rangeDelayPredicate(startDate, endDate))
            {
                await _rangeDelayGate;
            }
            var list = _entries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= startDate.Date && e.Shift.ShiftDate.Date <= endDate.Date).ToList();
            return Result<List<DsmEntry>>.Ok(list);
        }
    }

    private sealed class StubExpenseRepository : IExpenseRepository
    {
        public Task<Result<List<Expense>>> GetByDsmEntryIdAsync(int dsmEntryId) => Task.FromResult(Result<List<Expense>>.Ok(new List<Expense>()));
        public Task<Result<List<Expense>>> GetByShiftIdAsync(int shiftId) => Task.FromResult(Result<List<Expense>>.Ok(new List<Expense>()));
        public Task<Result> SaveExpensesAsync(int dsmEntryId, List<Expense> expenses) => Task.FromResult(Result.Ok());
        public Task<Result<Expense>> AddShiftExpenseAsync(int shiftId, string description, double amount) => Task.FromResult(Result<Expense>.Ok(new Expense()));
        public Task<Result> DeleteExpenseAsync(int expenseId) => Task.FromResult(Result.Ok());
        public Task<Result<List<Expense>>> GetExpensesByShiftIdsAsync(List<int> shiftIds) => Task.FromResult(Result<List<Expense>>.Ok(new List<Expense>()));
    }

    private sealed class StubSettingsRepository : ISettingsRepository
    {
        public Task<Result<Setting>> GetSettingsAsync() => Task.FromResult(Result<Setting>.Ok(new Setting
        {
            PumpStationName = "Mitali Service Station",
            HsdRate = 90,
            MsIRate = 100,
            MsIIRate = 110,
            CngRate = 85
        }));
        public Task<Result> SaveSettingsAsync(Setting settings) => Task.FromResult(Result.Ok());
    }

    private sealed class StubShiftOtherCashRepository : IShiftOtherCashRepository
    {
        public Task<Result<List<ShiftOtherCash>>> GetByShiftAsync(DateTime date, string shiftNumber) => Task.FromResult(Result<List<ShiftOtherCash>>.Ok(new List<ShiftOtherCash>()));
        public Task<Result<ShiftOtherCash>> AddAsync(ShiftOtherCash entry) => Task.FromResult(Result<ShiftOtherCash>.Ok(entry));
        public Task<Result> DeleteAsync(int shiftOtherCashId) => Task.FromResult(Result.Ok());
        public Task<Result<List<ShiftOtherCash>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate) => Task.FromResult(Result<List<ShiftOtherCash>>.Ok(new List<ShiftOtherCash>()));
    }

    private sealed class StubShiftFuelRateRepository : IShiftFuelRateRepository
    {
        public Task<Result<List<ShiftFuelRate>>> GetByShiftAsync(DateTime date, string shiftNumber) => Task.FromResult(Result<List<ShiftFuelRate>>.Ok(new List<ShiftFuelRate>()));
        public Task<Result> SaveRateAsync(ShiftFuelRate rate) => Task.FromResult(Result.Ok());
    }

    private sealed class StubCreditorRepository : ICreditorRepository
    {
        public Task<Result<List<Creditor>>> GetAllAsync() => Task.FromResult(Result<List<Creditor>>.Ok(new List<Creditor>()));
        public Task<Result<List<Creditor>>> GetAllActiveAsync() => Task.FromResult(Result<List<Creditor>>.Ok(new List<Creditor>()));
        public Task<Result<List<Creditor>>> GetAllActiveWithVehiclesAsync() => Task.FromResult(Result<List<Creditor>>.Ok(new List<Creditor>()));
        public Task<Result<Creditor>> AddAsync(Creditor creditor) => Task.FromResult(Result<Creditor>.Ok(creditor));
        public Task<Result> UpdateAsync(Creditor creditor) => Task.FromResult(Result.Ok());
        public Task<Result> SoftDeleteAsync(int creditorId) => Task.FromResult(Result.Ok());
    }

    private sealed class StubCreditorRepaymentRepository : ICreditorRepaymentRepository
    {
        public Task<Result<List<CreditorRepayment>>> GetByDateAsync(DateTime date) => Task.FromResult(Result<List<CreditorRepayment>>.Ok(new List<CreditorRepayment>()));
        public Task<Result<List<CreditorRepayment>>> GetByMonthAsync(int year, int month) => Task.FromResult(Result<List<CreditorRepayment>>.Ok(new List<CreditorRepayment>()));
        public Task<Result<CreditorRepayment>> AddAsync(CreditorRepayment repayment) => Task.FromResult(Result<CreditorRepayment>.Ok(repayment));
        public Task<Result> DeleteAsync(int id) => Task.FromResult(Result.Ok());
        public Task<Result<List<CreditorRepayment>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate) => Task.FromResult(Result<List<CreditorRepayment>>.Ok(new List<CreditorRepayment>()));
    }

    private sealed class StubDsmPersonalDebtorRepository : IDsmPersonalDebtorRepository
    {
        public Task<Result<List<DsmPersonalDebtor>>> GetByDsmEntryIdAsync(int dsmEntryId) => Task.FromResult(Result<List<DsmPersonalDebtor>>.Ok(new List<DsmPersonalDebtor>()));
        public Task<Result> SavePersonalDebtorsAsync(int dsmEntryId, List<DsmPersonalDebtor> personalDebtors) => Task.FromResult(Result.Ok());
        public Task<Result<List<DsmPersonalDebtorRepayment>>> GetRepaymentsByDateAsync(DateTime date) => Task.FromResult(Result<List<DsmPersonalDebtorRepayment>>.Ok(new List<DsmPersonalDebtorRepayment>()));
        public Task<Result<List<DsmPersonalDebtorRepayment>>> GetRepaymentsByDateRangeAsync(DateTime startDate, DateTime endDate) => Task.FromResult(Result<List<DsmPersonalDebtorRepayment>>.Ok(new List<DsmPersonalDebtorRepayment>()));
    }

    private sealed class StubTidCalculationService : ITidCalculationService
    {
        public Task<BusinessDayTidSheet> GetTidSheetAsync(DateTime date) => Task.FromResult(new BusinessDayTidSheet { Date = date });
        public Task<Dictionary<DateTime, BusinessDayTidSheet>> GetTidSheetsForRangeAsync(DateTime startDate, DateTime endDate) =>
            Task.FromResult(new Dictionary<DateTime, BusinessDayTidSheet>());
    }

    private sealed class StubAgsInventoryService : IAgsInventoryService
    {
        public Task<List<NozzleGroupDto>> BuildNozzleGroupsAsync(DateTime date, string shiftType, List<DsmEntry>? loadedEntries = null) =>
            Task.FromResult(new List<NozzleGroupDto>());
        public Task<List<NozzleGroupDto>> BuildNozzleGroupsForDateRangeAsync(DateTime startDate, DateTime endDate, List<DsmEntry>? loadedEntries = null) =>
            Task.FromResult(new List<NozzleGroupDto>());
        public Task<Result<AgsShiftImport>> SaveAndPersistInventoryAsync(DateTime date, string shiftType, List<NozzleGroupDto> groups) =>
            Task.FromResult(Result<AgsShiftImport>.Ok(new AgsShiftImport()));
        public Task<Result> PropagateInventoryCalculationsAsync(DateTime startDate, string startShiftType) =>
            Task.FromResult(Result.Ok());
        public (DateTime Date, string Shift) GetPreviousShift(DateTime date, string shift) => (date.AddDays(-1), shift);
    }
}
