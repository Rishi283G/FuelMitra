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
using FuelPro.Data;
using FuelPro.UI;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class ShiftAndDayTotalUiParityTests : IDisposable
{
    private static readonly object AppServicesLock = new();
    private readonly ShiftAggregationService _aggregation;

    public ShiftAndDayTotalUiParityTests()
    {
        PumpConfiguration.ResetToDefaults();
        _aggregation = new ShiftAggregationService(new ShiftCycleService());
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
    }

    [Fact]
    public async Task ShiftTotal_Ui_MatchesPrintParity_WithPineLabsAlias_OilDef_PetroCard_CashFallback_AndInfoRecovery()
    {
        var date = new DateTime(2026, 11, 22);
        var shift = new Shift { ShiftId = 901, ShiftDate = date, ShiftType = "A" };

        var collectionTypes = new List<CollectionTypeMaster>
        {
            new() { CollectionTypeId = 1, Code = "CASH_DEPOSIT", DisplayName = "Cash Deposit", Category = "Cash", IsActive = true, DisplayOrder = 1 },
            new() { CollectionTypeId = 2, Code = "PHONEPE", DisplayName = "PhonePe", Category = "Online", IsActive = true, DisplayOrder = 2 },
            new() { CollectionTypeId = 3, Code = "PINE_CARD", DisplayName = "Pine Card", Category = "Card", IsActive = true, DisplayOrder = 3 },
            new() { CollectionTypeId = 4, Code = "PETROCARD", DisplayName = "Petro Card", Category = "Card", IsActive = true, DisplayOrder = 4 },
            new() { CollectionTypeId = 5, Code = "KANDHARE", DisplayName = "Personal Ledger", Category = "Other", IsActive = true, DisplayOrder = 5 }
        };

        // Fuel Sale = 10,000 + Oil & DEF = 500 => Expected / GrandTotalSale = 10,500
        // Collections:
        //   Cash1 (denom) = 2,000
        //   Cash Deposit scalar fallback (entry 2) = 1,500 => Total Cash Deposit = 3,500
        //   Cash2 fallback = 500
        //   PhonePe = 2,000
        //   Pine Card (alias) = 1,500 (dynamic PINELABS_CARD + scalar-normalized, no double count)
        //   Petro Card (scalar 600 + distinct dynamic morning 400) = 1,000
        //   Personal Ledger = 1,000
        //   Oil & DEF Sales = 500
        //   Informational Bank Recovery = 999 (must NOT affect ActualCollection or appear in ReconciliationRows)
        //   Total ActualCollection = 3,500 + 500 + 2,000 + 1,500 + 1,000 + 1,000 + 500 = 10,000 (Short -500)
        var entry1 = new DsmEntry
        {
            DsmEntryId = 9101,
            ShiftId = 901,
            Shift = shift,
            DsmName = "DSM One",
            PumpId = 1,
            GrossSales = 6000m,
            TotalInDirect = 4000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 60, Rate = 100, Amount = 6000 }
            },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", Denom500 = 4, TotalAmount = 2000 }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = 2000,
                PhonePeDay = 2000,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PINELABS_CARD", Amount = 1000, Slot = "Day" },
                    new() { CollectionTypeCode = "PINE_CARD", Amount = 500, Slot = "Morning" }
                }
            }
        };

        var entry2 = new DsmEntry
        {
            DsmEntryId = 9102,
            ShiftId = 901,
            Shift = shift,
            DsmName = "DSM Two",
            PumpId = 2,
            GrossSales = 4000m,
            TotalInDirect = 4000m, // Direct + digital = 1500 (CashDeposit) + 1000 (PetroCard) + 1000 (Kandhare) = 3500 => Cash2 fallback = 500
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 40, Rate = 100, Amount = 4000 }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = 1500,
                PetroCardDay = 600,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PETROCARD", Amount = 600, Slot = "Day" },
                    new() { CollectionTypeCode = "PETROCARD", Amount = 400, Slot = "Morning" },
                    new() { CollectionTypeCode = "KANDHARE", Amount = 1000, Slot = "Day" }
                }
            }
        };

        var dbName = Guid.NewGuid().ToString();
        using var db = CreateInMemoryDbContext(dbName);
        db.Shifts.Add(shift);
        var oilProduct = new ProductMaster { Id = 1, ProductName = "2T Oil", Category = "Oil", Unit = "Litre", DefaultSaleRate = 250 };
        db.ProductMasters.Add(oilProduct);
        db.OilDefDailyLogs.Add(new OilDefDailyLog
        {
            Id = 1,
            ShiftId = 901,
            Shift = shift,
            LogDate = date,
            ProductType = "Oil",
            ProductId = 1,
            Product = oilProduct,
            SoldQuantity = 2,
            OverrideSaleRate = 250
        });
        await db.SaveChangesAsync();

        var repayments = new List<CreditorRepayment>
        {
            new()
            {
                CreditorRepaymentId = 1,
                RepaymentDate = date,
                ShiftNumber = "A",
                CreditorName = "Bank Party",
                PaymentMode = "Cheque",
                ChequeNo = "CHQ-101",
                Amount = 999
            }
        };

        var vm = CreateFinalCalculationViewModel(
            shifts: new List<Shift> { shift },
            entries: new List<DsmEntry> { entry1, entry2 },
            collectionTypes: collectionTypes,
            repayments: repayments,
            dbName: dbName);

        vm.SelectedDate = date;
        vm.SelectedShift = "A";
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(vm.CurrentReport);
        var report = vm.CurrentReport!;

        // Parity against print-template calculation rules
        double printExpectedSale = report.DsrTotalFuelAmount + report.OilDefSalesTotal;
        double printActual = ComputePrintStyleActualCollection(report.CollectionBreakdown);
        double printDiff = Math.Abs(printActual - printExpectedSale) < 0.005 ? 0 : printActual - printExpectedSale;

        Assert.Equal(500.0, report.OilDefSalesTotal, 2);
        Assert.Equal(10500.0, printExpectedSale, 2);
        Assert.Equal(10000.0, printActual, 2);
        Assert.Equal(-500.0, printDiff, 2);

        // UI properties match report and print rules exactly
        Assert.Equal(printExpectedSale, vm.GrandTotalSaleAmount, 2);
        Assert.Equal(printExpectedSale, vm.GrossSaleTotal, 2);
        Assert.Equal(printActual, vm.ReconciliationTotal, 2);
        Assert.Equal(printDiff, vm.Difference, 2);
        Assert.Equal(Math.Abs(printDiff) < 0.01, vm.IsBalanced);

        // Single canonical PineLabs entry (1500, never 3000)
        var pineRows = report.CollectionBreakdown
            .Where(c => ReportReconciliationHelper.IsPineLabCodeOrName(c.Category) || ReportReconciliationHelper.IsPineLabCodeOrName(c.DescriptionWithBreakdown))
            .ToList();
        Assert.Single(pineRows);
        Assert.Equal(1500.0, pineRows[0].Amount, 2);

        // Informational cheque recovery excluded from ReconciliationRows (matching print table)
        Assert.DoesNotContain(vm.ReconciliationRows, r => r.Description.Contains("Cheque", StringComparison.OrdinalIgnoreCase) && Math.Abs(r.Amount - 999) < 0.01);
        Assert.Contains(report.CollectionBreakdown, c => ReportReconciliationHelper.IsInformationalRecoveryRow(c) && Math.Abs(c.Amount - 999) < 0.01);
    }

    [Fact]
    public async Task DayTotal_Ui_MatchesPrintParity_WithPineLabsAlias_OilDef_CollectionReduction_AndInfoRecovery()
    {
        var date = new DateTime(2026, 11, 23);
        var shiftA = new Shift { ShiftId = 921, ShiftDate = date, ShiftType = "A" };
        var shiftB = new Shift { ShiftId = 922, ShiftDate = date, ShiftType = "B" };

        var collectionTypes = new List<CollectionTypeMaster>
        {
            new() { CollectionTypeId = 1, Code = "CASH_DEPOSIT", DisplayName = "Cash Deposit", Category = "Cash", IsActive = true, DisplayOrder = 1 },
            new() { CollectionTypeId = 2, Code = "PHONEPE", DisplayName = "PhonePe", Category = "Online", IsActive = true, DisplayOrder = 2 },
            new() { CollectionTypeId = 3, Code = "PINE_CARD", DisplayName = "Pine Card", Category = "Card", IsActive = true, DisplayOrder = 3 },
            new() { CollectionTypeId = 4, Code = "PETROCARD", DisplayName = "Petro Card", Category = "Card", IsActive = true, DisplayOrder = 4 },
            new() { CollectionTypeId = 5, Code = "KANDHARE", DisplayName = "Personal Ledger", Category = "Other", IsActive = true, DisplayOrder = 5 },
            new() { CollectionTypeId = 6, Code = "COLLECTION_REDUCTION", DisplayName = "Collection Reduction", Category = "Other", IsActive = true, DisplayOrder = 6 }
        };

        var entryA = new DsmEntry
        {
            DsmEntryId = 9201,
            ShiftId = 921,
            Shift = shiftA,
            DsmName = "DSM Morning",
            PumpId = 1,
            GrossSales = 7000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 70, Rate = 100, Amount = 7000 }
            },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", Denom500 = 8, TotalAmount = 4000 }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = 4000,
                PhonePeDay = 1200,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PINELABS_CARD", Amount = 1800, Slot = "Day" }
                }
            }
        };

        var entryB = new DsmEntry
        {
            DsmEntryId = 9202,
            ShiftId = 922,
            Shift = shiftB,
            DsmName = "DSM Evening",
            PumpId = 2,
            GrossSales = 3000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 2, FuelType = "MS-I", SaleLitres = 30, Rate = 100, Amount = 3000 }
            },
            PaymentCollection = new PaymentCollection
            {
                PetroCardDay = 1000,
                CollectionReduction = 500,
                CollectionReductionRemark = "Authorized Short",
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PETROCARD", Amount = 1000, Slot = "Day" },
                    new() { CollectionTypeCode = "KANDHARE", Amount = 2500, Slot = "Day" }
                }
            }
        };

        var dbName = Guid.NewGuid().ToString();
        using var db = CreateInMemoryDbContext(dbName);
        db.Shifts.AddRange(shiftA, shiftB);
        var oilProduct = new ProductMaster { Id = 2, ProductName = "DEF Pack", Category = "DEF", Unit = "Litre", DefaultSaleRate = 100 };
        db.ProductMasters.Add(oilProduct);
        db.OilDefDailyLogs.Add(new OilDefDailyLog
        {
            Id = 2,
            ShiftId = 921,
            Shift = shiftA,
            LogDate = date,
            ProductType = "DEF",
            ProductId = 2,
            Product = oilProduct,
            SoldQuantity = 6,
            OverrideSaleRate = 100
        });
        await db.SaveChangesAsync();

        var repayments = new List<CreditorRepayment>
        {
            new()
            {
                CreditorRepaymentId = 2,
                RepaymentDate = date,
                ShiftNumber = "B",
                CreditorName = "Online Fleet",
                PaymentMode = "Bank Transfer",
                CardTid = "UTR-202",
                Amount = 750
            }
        };

        var vm = CreateDayTotalViewModel(
            shifts: new List<Shift> { shiftA, shiftB },
            entries: new List<DsmEntry> { entryA, entryB },
            collectionTypes: collectionTypes,
            repayments: repayments,
            dbName: dbName);

        vm.SelectedDate = date;
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(vm.CurrentReport);
        var report = vm.CurrentReport!;

        double printExpectedSale = report.DsrTotalFuelAmount + report.OilDefSalesTotal;
        double printActual = ComputePrintStyleActualCollection(report.CollectionBreakdown);
        double printDiff = Math.Abs(printActual - printExpectedSale) < 0.005 ? 0 : printActual - printExpectedSale;

        Assert.Equal(600.0, report.OilDefSalesTotal, 2);
        Assert.Equal(10600.0, printExpectedSale, 2);
        Assert.Equal(10600.0, printActual, 2);
        Assert.Equal(0.0, printDiff, 2);

        // UI binds identically to print rules
        Assert.Equal(printExpectedSale, vm.GrossDaySaleTotal, 2);
        Assert.Equal(printActual, vm.ReconciliationTotalAmount, 2);
        Assert.Equal(printDiff, vm.Difference, 2);
        Assert.True(vm.IsBalanced);
        Assert.Equal(600.0, vm.OilDefSalesTotal, 2);
        Assert.Equal(2500.0, vm.PersonalLedgerTotal, 2);
        Assert.Equal(-500.0, vm.CollectionReductionTotal, 2);
        Assert.Equal(1800.0, vm.SplitPineLabsCard, 2);

        // DayTotal Section 2 vs Section 5 parity (collections excluding Oil&DEF/PersonalLedger/CollectionReduction + those separate sections = ReconciliationTotalAmount)
        double section5Sum = vm.TotalDigitalAndCash + vm.CreditorsTotal + vm.ExpensesTotal + vm.PersonalLedgerTotal + vm.CollectionReductionTotal + vm.OilDefSalesTotal;
        Assert.Equal(vm.ReconciliationTotalAmount, section5Sum, 2);

        // Informational Bank Transfer recovery row must be excluded from CollectionRows
        Assert.DoesNotContain(vm.CollectionRows, r => r.CollectionMode.Contains("Bank", StringComparison.OrdinalIgnoreCase) && Math.Abs(r.Amount - 750) < 0.01);
    }

    [Fact]
    public void EnsureShiftAndDayParityHelper_RecoversMissingPineLabsAndOilDef_IdempotentlyWithoutDoubleCounting()
    {
        var shiftReport = new ShiftReportDto
        {
            DsrTotalFuelAmount = 10000,
            OilDefSalesTotal = 500,
            DsmSummaryRows = new List<DsmSummaryRowDto>
            {
                new()
                {
                    DsmName = "DSM A",
                    PineLabsCard = 1200,
                    DynamicCollections = new Dictionary<string, double> { ["PINELABS_CARD"] = 1200 }
                }
            },
            CollectionBreakdown = new List<CollectionCategoryDto>
            {
                new() { Category = "Cash Deposit", Amount = 8800, BaseAmount = 8800 }
            }
        };

        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(shiftReport);
        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(shiftReport); // Idempotent second call

        Assert.Equal(10500.0, shiftReport.GrandTotalSaleAmount, 2);
        Assert.Equal(10500.0, shiftReport.ExpectedCollection, 2);
        Assert.Equal(10500.0, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);
        Assert.True(shiftReport.IsBalanced);
        Assert.Single(shiftReport.CollectionBreakdown, c => ReportReconciliationHelper.IsPineLabCodeOrName(c.Category));
        Assert.Single(shiftReport.CollectionBreakdown, c => ReportReconciliationHelper.IsOilOrDefCategory(c.Category));

        var dayReport = new DayReportDto
        {
            DsrTotalFuelAmount = 5000,
            OilDefSalesTotal = 300,
            DsmSummaryRows = new List<DsmSummaryRowDto>
            {
                new()
                {
                    DsmName = "DSM B",
                    PineLabsCard = 800,
                    DynamicCollections = new Dictionary<string, double> { ["PINE_CARD"] = 800 }
                }
            },
            CollectionBreakdown = new List<CollectionCategoryDto>
            {
                new() { Category = "PhonePe", Amount = 4200, BaseAmount = 4200 }
            }
        };

        ReportReconciliationHelper.EnsureDayReportReconciliationParity(dayReport);
        ReportReconciliationHelper.EnsureDayReportReconciliationParity(dayReport);

        Assert.Equal(5300.0, dayReport.GrandTotalSaleAmount, 2);
        Assert.Equal(5300.0, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
        Assert.True(dayReport.IsBalanced);
        Assert.Single(dayReport.CollectionBreakdown, c => ReportReconciliationHelper.IsPineLabCodeOrName(c.Category));
        Assert.Single(dayReport.CollectionBreakdown, c => ReportReconciliationHelper.IsOilOrDefCategory(c.Category));
    }

    [Theory]
    [InlineData(500.0, 0.0)]
    [InlineData(500.0, 200.0)]
    [InlineData(0.0, 500.0)]
    [InlineData(0.0, 0.0)]
    public async Task ShiftAndDayTotal_TestingAndOilDefMatrix_PreservesDsrDeductionOilInclusionAndIdempotency(
        double testingAmount,
        double oilDefAmount)
    {
        var date = new DateTime(2026, 11, 27);
        var shift = new Shift { ShiftId = 951, ShiftDate = date, ShiftType = "A" };
        const double grossFuel = 10000.0;
        double expectedDsrFuel = grossFuel - testingAmount;
        double expectedGrandAndExpected = expectedDsrFuel + oilDefAmount;

        var entry = new DsmEntry
        {
            DsmEntryId = 9501,
            ShiftId = 951,
            Shift = shift,
            DsmName = "Matrix DSM",
            PumpId = 1,
            GrossSales = (decimal)grossFuel,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 100.0, Rate = 100.0, Amount = grossFuel }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = expectedDsrFuel
            },
            TestingEntries = testingAmount > 0
                ? new List<TestingEntry>
                {
                    new() { FuelType = "MS-I", Litres = testingAmount / 100.0, Rate = 100.0, Amount = testingAmount }
                }
                : new List<TestingEntry>()
        };

        string? dbName = null;
        if (oilDefAmount > 0)
        {
            dbName = Guid.NewGuid().ToString();
            using var db = CreateInMemoryDbContext(dbName);
            db.Shifts.Add(shift);
            var product = new ProductMaster { Id = 10, ProductName = "2T Oil", Category = "Oil", Unit = "Litre", DefaultSaleRate = 100.0 };
            db.ProductMasters.Add(product);
            db.OilDefDailyLogs.Add(new OilDefDailyLog
            {
                Id = 10,
                ShiftId = 951,
                Shift = shift,
                LogDate = date,
                ProductType = "Oil",
                ProductId = 10,
                Product = product,
                SoldQuantity = oilDefAmount / 100.0,
                OverrideSaleRate = 100.0
            });
            await db.SaveChangesAsync();
        }

        // 1. Shift Total UI & DTO parity
        var fcVm = CreateFinalCalculationViewModel(new List<Shift> { shift }, new List<DsmEntry> { entry }, dbName: dbName);
        fcVm.SelectedDate = date;
        fcVm.SelectedShift = "A";
        await fcVm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(fcVm.CurrentReport);
        var shiftReport = fcVm.CurrentReport!;
        Assert.Equal(grossFuel, shiftReport.TotalFuelAmount, 2);
        Assert.Equal(expectedDsrFuel, shiftReport.DsrTotalFuelAmount, 2);
        Assert.Equal(oilDefAmount, shiftReport.OilDefSalesTotal, 2);
        Assert.Equal(expectedGrandAndExpected, shiftReport.GrandTotalSaleAmount, 2);
        Assert.Equal(expectedGrandAndExpected, shiftReport.ExpectedCollection, 2);
        Assert.Equal(expectedGrandAndExpected, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);
        Assert.True(shiftReport.IsBalanced);

        Assert.Equal(expectedGrandAndExpected, fcVm.GrandTotalSaleAmount, 2);
        Assert.Equal(expectedGrandAndExpected, fcVm.GrossSaleTotal, 2);
        Assert.Equal(expectedGrandAndExpected, fcVm.ReconciliationTotal, 2);
        Assert.Equal(0.0, fcVm.Difference, 2);
        Assert.True(fcVm.IsBalanced);

        // Repeated application must be strictly idempotent
        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(shiftReport);
        ReportReconciliationHelper.EnsureShiftReportReconciliationParity(shiftReport);
        Assert.Equal(expectedGrandAndExpected, shiftReport.GrandTotalSaleAmount, 2);
        Assert.Equal(expectedGrandAndExpected, shiftReport.ExpectedCollection, 2);
        Assert.Equal(expectedGrandAndExpected, shiftReport.ActualCollection, 2);
        Assert.Equal(0.0, shiftReport.Difference, 2);

        // 2. Day Total UI & DTO parity
        var dayVm = CreateDayTotalViewModel(new List<Shift> { shift }, new List<DsmEntry> { entry }, dbName: dbName);
        dayVm.SelectedDate = date;
        await dayVm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(dayVm.CurrentReport);
        var dayReport = dayVm.CurrentReport!;
        Assert.Equal(grossFuel, dayReport.TotalFuelAmount, 2);
        Assert.Equal(expectedDsrFuel, dayReport.DsrTotalFuelAmount, 2);
        Assert.Equal(oilDefAmount, dayReport.OilDefSalesTotal, 2);
        Assert.Equal(expectedGrandAndExpected, dayReport.GrandTotalSaleAmount, 2);
        Assert.Equal(expectedGrandAndExpected, dayReport.ExpectedCollection, 2);
        Assert.Equal(expectedGrandAndExpected, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
        Assert.True(dayReport.IsBalanced);

        Assert.Equal(expectedDsrFuel, dayVm.TotalDayFuelSaleAmount, 2);
        Assert.Equal(oilDefAmount, dayVm.OilDefSalesTotal, 2);
        Assert.Equal(expectedGrandAndExpected, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(expectedGrandAndExpected, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
        Assert.True(dayVm.IsBalanced);

        ReportReconciliationHelper.EnsureDayReportReconciliationParity(dayReport);
        ReportReconciliationHelper.EnsureDayReportReconciliationParity(dayReport);
        Assert.Equal(expectedGrandAndExpected, dayReport.GrandTotalSaleAmount, 2);
        Assert.Equal(expectedGrandAndExpected, dayReport.ExpectedCollection, 2);
        Assert.Equal(expectedGrandAndExpected, dayReport.ActualCollection, 2);
        Assert.Equal(0.0, dayReport.Difference, 2);
    }

    [Fact]
    public async Task EmptyDateOrShiftRefresh_ClearsAllStaleCollectionsAndTotalsInBothViewModels()
    {
        var populatedDate = new DateTime(2026, 11, 24);
        var emptyDate = new DateTime(2026, 11, 25);
        var shift = new Shift { ShiftId = 931, ShiftDate = populatedDate, ShiftType = "A" };

        var entry = new DsmEntry
        {
            DsmEntryId = 9301,
            ShiftId = 931,
            Shift = shift,
            DsmName = "Populated DSM",
            PumpId = 1,
            GrossSales = 2500m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 25, Rate = 100, Amount = 2500 }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = 1500,
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PINELABS_CARD", Amount = 1000, Slot = "Day" }
                }
            }
        };

        var fcVm = CreateFinalCalculationViewModel(new List<Shift> { shift }, new List<DsmEntry> { entry });
        fcVm.SelectedDate = populatedDate;
        fcVm.SelectedShift = "A";
        await fcVm.RefreshCommand.ExecuteAsync(null);

        Assert.True(fcVm.HasData);
        Assert.True(fcVm.ShiftId > 0);
        Assert.NotEmpty(fcVm.FuelSaleRows);
        Assert.NotEmpty(fcVm.ReconciliationRows);
        Assert.Equal(2500.0, fcVm.ReconciliationTotal, 2);

        // Switch to empty date and refresh
        fcVm.SelectedDate = emptyDate;
        await fcVm.RefreshCommand.ExecuteAsync(null);

        Assert.False(fcVm.HasData);
        Assert.Null(fcVm.CurrentReport);
        Assert.Equal(0, fcVm.ShiftId);
        Assert.Empty(fcVm.FuelSaleRows);
        Assert.Empty(fcVm.TestingSummaryRows);
        Assert.Empty(fcVm.RepaymentBreakdown);
        Assert.Empty(fcVm.NozzleGroups);
        Assert.Empty(fcVm.CollectionBreakdown);
        Assert.Empty(fcVm.ReconciliationRows);
        Assert.Equal(0.0, fcVm.ReconciliationTotal, 2);
        Assert.Equal(0.0, fcVm.GrossSaleTotal, 2);
        Assert.Equal(0.0, fcVm.Difference, 2);
        Assert.Equal(string.Empty, fcVm.LoadingErrorMessage);

        var dayVm = CreateDayTotalViewModel(new List<Shift> { shift }, new List<DsmEntry> { entry });
        dayVm.SelectedDate = populatedDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);

        Assert.True(dayVm.HasData);
        Assert.NotEmpty(dayVm.DsmPrintRows);
        Assert.NotEmpty(dayVm.CollectionRows);
        Assert.Equal(2500.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(1000.0, dayVm.SplitPineLabsCard, 2);

        // Switch DayTotal to empty date
        dayVm.SelectedDate = emptyDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);

        Assert.False(dayVm.HasData);
        Assert.Null(dayVm.CurrentReport);
        Assert.Empty(dayVm.DsmPrintRows);
        Assert.Empty(dayVm.CollectionRows);
        Assert.Empty(dayVm.TestingSummaryRows);
        Assert.Empty(dayVm.NozzleGroups);
        Assert.Equal(0.0, dayVm.TotalTesting, 2);
        Assert.Equal(0.0, dayVm.SplitCash, 2);
        Assert.Equal(0.0, dayVm.SplitPineLabsCard, 2);
        Assert.Equal(0.0, dayVm.ReconciliationTotalAmount, 2);
        Assert.Equal(0.0, dayVm.GrossDaySaleTotal, 2);
        Assert.Equal(0.0, dayVm.Difference, 2);
        Assert.Equal(string.Empty, dayVm.LoadingErrorMessage);
    }

    [Fact]
    public async Task FinalCalculationViewModel_RecalcReconciliation_UpdatesAllDependentUiProperties()
    {
        var date = new DateTime(2026, 11, 26);
        var shift = new Shift { ShiftId = 941, ShiftDate = date, ShiftType = "A" };
        var entry = new DsmEntry
        {
            DsmEntryId = 9401,
            ShiftId = 941,
            Shift = shift,
            DsmName = "Recalc DSM",
            PumpId = 1,
            GrossSales = 3000m,
            NozzleReadings = new List<NozzleReading>
            {
                new() { NozzleNumber = 1, FuelType = "MS-I", SaleLitres = 30, Rate = 100, Amount = 3000 }
            },
            PaymentCollection = new PaymentCollection
            {
                CashDeposit = 3000
            }
        };

        var otherCashRepo = new StubShiftOtherCashRepository();
        var repayments = new List<CreditorRepayment>
        {
            new() { CreditorRepaymentId = 10, RepaymentDate = date, ShiftNumber = "A", PaymentMode = "Cheque", CreditorName = "Info Only", Amount = 450 }
        };

        var fcVm = CreateFinalCalculationViewModel(
            new List<Shift> { shift },
            new List<DsmEntry> { entry },
            repayments: repayments,
            otherCashRepoOverride: otherCashRepo);

        fcVm.SelectedDate = date;
        fcVm.SelectedShift = "A";
        await fcVm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(0.0, fcVm.OtherCashTotal, 2);
        Assert.Equal(3000.0, fcVm.ReconciliationTotal, 2);
        Assert.Equal(3000.0, fcVm.GrandTotalSaleAmount, 2);
        Assert.Equal(0.0, fcVm.Difference, 2);

        // Add OtherCash and trigger RecalcReconciliation via IncludeOtherCashInGrossSale change
        otherCashRepo.Items.Add(new ShiftOtherCash
        {
            ShiftOtherCashId = 1,
            ShiftDate = date,
            ShiftNumber = "A",
            Description = "Water Bottle Sale",
            Amount = 250
        });

        fcVm.IncludeOtherCashInGrossSale = true;

        // Wait briefly for the void-dispatched RecalcReconciliationAsync to complete
        for (int i = 0; i < 20 && Math.Abs(fcVm.OtherCashTotal - 250.0) > 0.01; i++)
        {
            await Task.Delay(25);
        }

        Assert.NotNull(fcVm.CurrentReport);
        Assert.Equal(250.0, fcVm.OtherCashTotal, 2);
        Assert.Equal(fcVm.CurrentReport!.GrandTotalSaleAmount, fcVm.GrandTotalSaleAmount, 2);
        Assert.Equal(fcVm.CurrentReport.GrandTotalSaleAmount, fcVm.GrossSaleTotal, 2);
        Assert.Equal(fcVm.CurrentReport.ActualCollection, fcVm.ReconciliationTotal, 2);
        Assert.Equal(fcVm.CurrentReport.Difference, fcVm.Difference, 2);
        Assert.Equal(fcVm.CurrentReport.CollectionBreakdown.Count, fcVm.CollectionBreakdown.Count);
        Assert.DoesNotContain(fcVm.ReconciliationRows, r => r.Description.Contains("Cheque", StringComparison.OrdinalIgnoreCase) && Math.Abs(r.Amount - 450) < 0.01);
    }

    private static double ComputePrintStyleActualCollection(IEnumerable<CollectionCategoryDto> breakdown)
    {
        return breakdown
            .Where(c => !string.Equals(c.Category, "DSM Short", StringComparison.OrdinalIgnoreCase)
                     && !c.IsInformational
                     && !c.Category.EndsWith("Testing", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(c.Category, "Others", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(c.Category, "Other", StringComparison.OrdinalIgnoreCase))
            .Sum(c => c.Amount);
    }

    private static FuelProDbContext CreateInMemoryDbContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new FuelProDbContext(options);
    }

    private FinalCalculationViewModel CreateFinalCalculationViewModel(
        List<Shift> shifts,
        List<DsmEntry> entries,
        List<CollectionTypeMaster>? collectionTypes = null,
        List<CreditorRepayment>? repayments = null,
        string? dbName = null,
        IShiftOtherCashRepository? otherCashRepoOverride = null)
    {
        lock (AppServicesLock)
        {
            var prev = App.Services;
            try
            {
                var services = BuildBaseServices(shifts, entries, collectionTypes, repayments, dbName, otherCashRepoOverride);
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
        List<CollectionTypeMaster>? collectionTypes = null,
        List<CreditorRepayment>? repayments = null,
        string? dbName = null)
    {
        lock (AppServicesLock)
        {
            var prev = App.Services;
            try
            {
                var services = BuildBaseServices(shifts, entries, collectionTypes, repayments, dbName, null);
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
        List<CollectionTypeMaster>? collectionTypes,
        List<CreditorRepayment>? repayments,
        string? dbName,
        IShiftOtherCashRepository? otherCashRepoOverride)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IShiftCycleService>(new ShiftCycleService());
        services.AddSingleton<IShiftAggregationService>(_aggregation);
        if (!string.IsNullOrWhiteSpace(dbName))
        {
            services.AddDbContext<FuelProDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        }
        services.AddSingleton<ICollectionTypeService>(new StubCollectionTypeService(collectionTypes ?? new List<CollectionTypeMaster>()));
        services.AddSingleton<IReportService>(sp => new ReportService(_aggregation, sp));
        services.AddSingleton<IShiftRepository>(new StubShiftRepository(shifts));
        services.AddSingleton<IDsmEntryRepository>(new StubDsmEntryRepository(entries));
        services.AddSingleton<IExpenseRepository>(new StubExpenseRepository());
        services.AddSingleton<ISettingsRepository>(new StubSettingsRepository());
        services.AddSingleton<IShiftOtherCashRepository>(otherCashRepoOverride ?? new StubShiftOtherCashRepository());
        services.AddSingleton<IShiftFuelRateRepository>(new StubShiftFuelRateRepository());
        services.AddSingleton<ICreditorRepository>(new StubCreditorRepository());
        services.AddSingleton<ICreditorRepaymentRepository>(new StubCreditorRepaymentRepository(repayments ?? new List<CreditorRepayment>()));
        services.AddSingleton<IDsmPersonalDebtorRepository>(new StubDsmPersonalDebtorRepository());
        services.AddSingleton<ITidCalculationService>(new StubTidCalculationService());
        services.AddSingleton<IAgsInventoryService>(new StubAgsInventoryService());
        return services;
    }

    private sealed class StubCollectionTypeService : ICollectionTypeService
    {
        private readonly List<CollectionTypeMaster> _types;
        public StubCollectionTypeService(List<CollectionTypeMaster> types) => _types = types;
#pragma warning disable CS0067
        public event Action? CollectionTypesChanged;
#pragma warning restore CS0067
        public void NotifyCollectionTypesChanged() => CollectionTypesChanged?.Invoke();
        public Task<List<CollectionTypeMaster>> GetActiveCollectionTypesAsync() => Task.FromResult(_types.Where(t => t.IsActive).ToList());
        public Task<List<CollectionTypeMaster>> GetAllCollectionTypesAsync() => Task.FromResult(_types.ToList());
        public Task<bool> SaveCollectionTypeAsync(CollectionTypeMaster item) => Task.FromResult(true);
        public Task<bool> DeleteCollectionTypeAsync(int collectionTypeId) => Task.FromResult(true);
        public Task<bool> UpdateDisplayOrdersAsync(IEnumerable<(int Id, int Order)> orders) => Task.FromResult(true);
    }

    private sealed class StubShiftRepository : IShiftRepository
    {
        private readonly List<Shift> _shifts;
        public StubShiftRepository(List<Shift> shifts) => _shifts = shifts;
        public Task<Result<Shift>> GetOrCreateShiftAsync(DateTime date, string shiftType) => GetShiftAsync(date, shiftType);
        public Task<Result<Shift>> GetShiftAsync(DateTime date, string shiftType)
        {
            var s = _shifts.FirstOrDefault(x => x.ShiftDate.Date == date.Date && string.Equals(x.ShiftType, shiftType, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(s != null ? Result<Shift>.Ok(s) : Result<Shift>.Fail("Not found"));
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
        public StubDsmEntryRepository(List<DsmEntry> entries) => _entries = entries;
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
        public Task<Result<List<DsmEntry>>> GetEntriesForDateRangeAsync(DateTime startDate, DateTime endDate) =>
            Task.FromResult(Result<List<DsmEntry>>.Ok(_entries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= startDate.Date && e.Shift.ShiftDate.Date <= endDate.Date).ToList()));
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
        public List<ShiftOtherCash> Items { get; } = new();
        public Task<Result<List<ShiftOtherCash>>> GetByShiftAsync(DateTime date, string shiftNumber) =>
            Task.FromResult(Result<List<ShiftOtherCash>>.Ok(Items.Where(i => i.ShiftDate.Date == date.Date && string.Equals(i.ShiftNumber, shiftNumber, StringComparison.OrdinalIgnoreCase)).ToList()));
        public Task<Result<ShiftOtherCash>> AddAsync(ShiftOtherCash entry)
        {
            Items.Add(entry);
            return Task.FromResult(Result<ShiftOtherCash>.Ok(entry));
        }
        public Task<Result> DeleteAsync(int shiftOtherCashId) => Task.FromResult(Result.Ok());
        public Task<Result<List<ShiftOtherCash>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate) =>
            Task.FromResult(Result<List<ShiftOtherCash>>.Ok(Items.Where(i => i.ShiftDate.Date >= startDate.Date && i.ShiftDate.Date <= endDate.Date).ToList()));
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
        private readonly List<CreditorRepayment> _repayments;
        public StubCreditorRepaymentRepository(List<CreditorRepayment> repayments) => _repayments = repayments;
        public Task<Result<List<CreditorRepayment>>> GetByDateAsync(DateTime date) =>
            Task.FromResult(Result<List<CreditorRepayment>>.Ok(_repayments.Where(r => r.RepaymentDate.Date == date.Date).ToList()));
        public Task<Result<List<CreditorRepayment>>> GetByMonthAsync(int year, int month) =>
            Task.FromResult(Result<List<CreditorRepayment>>.Ok(_repayments.Where(r => r.RepaymentDate.Year == year && r.RepaymentDate.Month == month).ToList()));
        public Task<Result<CreditorRepayment>> AddAsync(CreditorRepayment repayment) => Task.FromResult(Result<CreditorRepayment>.Ok(repayment));
        public Task<Result> DeleteAsync(int id) => Task.FromResult(Result.Ok());
        public Task<Result<List<CreditorRepayment>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate) =>
            Task.FromResult(Result<List<CreditorRepayment>>.Ok(_repayments.Where(r => r.RepaymentDate.Date >= startDate.Date && r.RepaymentDate.Date <= endDate.Date).ToList()));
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
