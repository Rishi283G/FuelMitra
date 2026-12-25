using FuelPro.Core.DTOs;
using Serilog;

namespace FuelPro.Core.Services;

public class DsmCalculationService : IDsmCalculationService
{
    private readonly ILogger _logger = Log.ForContext<DsmCalculationService>();

    public DsmCalculationResult Calculate(DsmEntryDto dsm)
    {
        try
        {
            var grossSales = dsm.NozzleReadings.Sum(x => x.Amount);
            var totalTesting = dsm.TestingEntries.Sum(x => x.Amount);
            var netGrossSales = grossSales - totalTesting;

            var totalInDirect = dsm.PaymentCollection.PhonePe + dsm.PaymentCollection.CreditCard
                + dsm.PaymentCollection.CashDeposit + dsm.PaymentCollection.PhysicalCash
                + dsm.PaymentCollection.Cash3
                + dsm.PaymentCollection.PetroCard + dsm.PaymentCollection.DynamicPayments;
            var totalCreditors = dsm.DebitEntries.Sum(x => x.Amount);
            var totalExpenses = dsm.Expenses.Sum(x => x.Amount);
            var reduction = dsm.PaymentCollection.CollectionReduction;

            // Canonical Option B (Legacy): Testing is excluded from TotalCollection.
            // CollectionReduction is deducted exactly once from the canonical total collections.
            // SettledDebtorRepayments are DSM-collected debtor repayments whose funds already reside inside payment collections
            // in legacy mode, whereas in Unified DSM mode they are added directly to TotalCollection once.
            var baseCollection = totalInDirect + totalCreditors + totalExpenses - reduction;
            var manualOilDef = dsm.IncludeSettledDebtorRepaymentsInCollection
                ? (dsm.OilSale + dsm.DefSale)
                : 0m;
            var totalCollection = dsm.IncludeSettledDebtorRepaymentsInCollection
                ? baseCollection + dsm.SettledDebtorRepayments + manualOilDef
                : baseCollection;
            var salesLiability = netGrossSales + dsm.ProductSales + manualOilDef;
            var mismatch = totalCollection - (salesLiability + dsm.SettledDebtorRepayments);

            return new DsmCalculationResult
            {
                GrossSales = grossSales,
                TotalTesting = totalTesting,
                NetGrossSales = netGrossSales,
                ProductSales = dsm.ProductSales,
                OilSale = dsm.OilSale,
                DefSale = dsm.DefSale,
                SalesLiability = salesLiability,
                TotalInDirect = totalInDirect,
                TotalCreditors = totalCreditors,
                TotalExpenses = totalExpenses,
                SettledDebtorRepayments = dsm.SettledDebtorRepayments,
                CollectionReduction = reduction,
                CollectionReductionRemark = dsm.PaymentCollection.CollectionReductionRemark,
                TotalCollection = totalCollection,
                Mismatch = mismatch,
                IsBalanced = mismatch == 0m
            };
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Calculation failed for DSMEntryId: {Id}", dsm.DSMEntryId);
            return DsmCalculationResult.Empty();
        }
    }

    public static void EnsureNozzleReadingValid(decimal openingReading, decimal closingReading)
    {
        if (closingReading < openingReading)
        {
            throw new ArgumentException("Closing cannot be less than opening");
        }
    }
}
