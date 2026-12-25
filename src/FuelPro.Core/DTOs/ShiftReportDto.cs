using System;
using System.Collections.Generic;
using FuelPro.Core.Models;

namespace FuelPro.Core.DTOs;

public class ShiftReportDto
{
    public DateTime Date { get; set; }
    public string DateString { get; set; } = string.Empty;
    public string ShiftLabel { get; set; } = string.Empty; // "I", "II", "III"
    public string StationName { get; set; } = string.Empty;
    public string? ManagerName { get; set; }
    
    // Fuel Summary
    public List<FuelSaleRowDto> FuelSales { get; set; } = new();
    public double TotalFuelLitres { get; set; }
    public double TotalFuelAmount { get; set; }
    public double OtherCashTotal { get; set; }
    public double GrandTotalSaleAmount { get; set; }

    // DSR Presentation (Actual Customer Sales = Gross Meter Sales - Correctly Matched Testing)
    public List<FuelSaleRowDto> DsrFuelSales { get; set; } = new();
    public double DsrTotalFuelLitres { get; set; }
    public double DsrTotalFuelAmount { get; set; }

    // Tank Summary (AGS)
    public List<NozzleGroupDto> TankSummary { get; set; } = new();
    public List<NozzleGroupDto> NozzleGroups { get; set; } = new();

    // DSM Summary (Table A)
    public List<DsmSummaryRowDto> DsmSummaryRows { get; set; } = new();
    public DsmSummaryRowDto DsmSummaryTotals { get; set; } = new();
    public List<DsmShiftTotalDto> DsmShiftTotals { get; set; } = new();

    // Cash Summary (Table B)
    public CashAggregateDto Cash1 { get; set; } = new();
    public CashAggregateDto Cash2 { get; set; } = new();
    public CashAggregateDto Cash3 { get; set; } = new();

    // Debtor Entries (Table C)
    public List<DebitRegisterRowDto> CreditorRows { get; set; } = new();
    public double CreditorsTotal { get; set; }

    // Expenses (Table D)
    public List<ExpenseRegisterRowDto> ExpenseRows { get; set; } = new();
    public double ExpensesTotal { get; set; }

    // Debtor Repayments
    public List<CreditorRepaymentPrintDto> DebtorRepayments { get; set; } = new();
    public double DebtorRepaymentsTotal { get; set; }
    public double DebtorRecoveriesTotal { get; set; }
    public double DsmRecoveriesTotal { get; set; }
    public double DsmSettledRepaymentsTotal { get; set; }
    public double CollectionReduction { get; set; }
    public string? CollectionReductionRemark { get; set; }
    public double CashRepayments { get; set; }
    public double PhonePeRepayments { get; set; }
    public double CreditCardRepayments { get; set; }
    public double PetroCardRepayments { get; set; }
    public double PetroCardMorning { get; set; }
    public double PetroCardNight { get; set; }
    public double BankCashRepayments { get; set; }
    public List<RepaymentBreakdownDto> RepaymentBreakdown { get; set; } = new();
    public List<DsmPersonalDebtorPrintDto> PersonalDebtors { get; set; } = new();
    public List<DsmPersonalDebtorRepaymentPrintDto> PersonalDebtorRepayments { get; set; } = new();
    public List<KhandharePetroleumPrintDto> KhandhareEntries { get; set; } = new();
    public List<DsmQrPaymentPrintDto> QrPayments { get; set; } = new();

    // Oil & DEF Sales (Phase 3/4)
    public List<OilDefSaleDisplayRow> OilDefSales { get; set; } = new();
    public double OilDefSalesTotal { get; set; }
    public double ManualOilSaleTotal { get; set; }
    public double ManualDefSaleTotal { get; set; }
    public double IncludedDebtorRepaymentsTotal { get; set; }

    // Standardized Collection Breakdown (16 categories)
    public List<CollectionCategoryDto> CollectionBreakdown { get; set; } = new();
    public List<CollectionTypeMaster> CollectionTypes { get; set; } = new();

    // Final Reconciliation
    public List<TestingSummaryItem> TestingSummaryItems { get; set; } = new();
    public double ExpectedCollection { get; set; }
    public double ActualCollection { get; set; }
    public double Difference { get; set; }
    public double TotalDsmShort { get; set; }
    public bool IsBalanced { get; set; }
    public string BalancedStatus { get; set; } = string.Empty;
}

public class DayReportDto
{
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string DateString { get; set; } = string.Empty;
    public string StationName { get; set; } = string.Empty;
    public string? Shift1Manager { get; set; }
    public string? Shift2Manager { get; set; }
    public string? Shift3Manager { get; set; }
    
    // Fuel Summary
    public List<FuelSaleRowDto> FuelSales { get; set; } = new();
    public double TotalFuelLitres { get; set; }
    public double TotalFuelAmount { get; set; }
    public double OtherCashTotal { get; set; }
    public double GrandTotalSaleAmount { get; set; }

    // DSR Presentation (Actual Customer Sales = Gross Meter Sales - Correctly Matched Testing)
    public List<FuelSaleRowDto> DsrFuelSales { get; set; } = new();
    public double DsrTotalFuelLitres { get; set; }
    public double DsrTotalFuelAmount { get; set; }

    // Tank Summary (AGS)
    public List<NozzleGroupDto> TankSummary { get; set; } = new();

    // DSM Summary (All shifts of the day)
    public List<DsmSummaryRowDto> DsmSummaryRows { get; set; } = new();
    public DsmSummaryRowDto DsmSummaryTotals { get; set; } = new();
    public List<DsmShiftTotalDto> DsmShiftTotals { get; set; } = new();

    // Cash Summary
    public CashAggregateDto Cash1 { get; set; } = new();
    public CashAggregateDto Cash2 { get; set; } = new();
    public CashAggregateDto Cash3 { get; set; } = new();

    // Debtors (Table C)
    public List<DebitRegisterRowDto> CreditorRows { get; set; } = new();
    public double CreditorsTotal { get; set; }

    // Expenses (Table D)
    public List<ExpenseRegisterRowDto> ExpenseRows { get; set; } = new();
    public double ExpensesTotal { get; set; }

    // Debtor Repayments
    public List<CreditorRepaymentPrintDto> DebtorRepayments { get; set; } = new();
    public double DebtorRepaymentsTotal { get; set; }
    public double DebtorRecoveriesTotal { get; set; }
    public double DsmRecoveriesTotal { get; set; }
    public double DsmSettledRepaymentsTotal { get; set; }
    public double CollectionReduction { get; set; }
    public string? CollectionReductionRemark { get; set; }
    public double CashRepayments { get; set; }
    public double PhonePeRepayments { get; set; }
    public double CreditCardRepayments { get; set; }
    public double PetroCardRepayments { get; set; }
    public double PetroCardMorning { get; set; }
    public double PetroCardNight { get; set; }
    public double BankCashRepayments { get; set; }
    public List<RepaymentBreakdownDto> RepaymentBreakdown { get; set; } = new();
    public List<DsmPersonalDebtorPrintDto> PersonalDebtors { get; set; } = new();
    public List<DsmPersonalDebtorRepaymentPrintDto> PersonalDebtorRepayments { get; set; } = new();
    public List<KhandharePetroleumPrintDto> KhandhareEntries { get; set; } = new();
    public List<DsmQrPaymentPrintDto> QrPayments { get; set; } = new();

    // Oil & DEF Sales (Phase 3/4)
    public List<OilDefSaleDisplayRow> OilDefSales { get; set; } = new();
    public double OilDefSalesTotal { get; set; }
    public double ManualOilSaleTotal { get; set; }
    public double ManualDefSaleTotal { get; set; }
    public double IncludedDebtorRepaymentsTotal { get; set; }

    // Standardized Collection Breakdown (16 categories)
    public List<CollectionCategoryDto> CollectionBreakdown { get; set; } = new();
    public List<CollectionTypeMaster> CollectionTypes { get; set; } = new();

    // Final Reconciliation
    public List<TestingSummaryItem> TestingSummaryItems { get; set; } = new();
    public double ExpectedCollection { get; set; }
    public double ActualCollection { get; set; }
    public double Difference { get; set; }
    public double TotalDsmShort { get; set; }
    public bool IsBalanced { get; set; }
    public string BalancedStatus { get; set; } = string.Empty;
}

public class CollectionCategoryDto
{
    public string Category { get; set; } = string.Empty;
    public double Amount { get; set; }
    public double BaseAmount { get; set; }
    public double RecoveryAmount { get; set; }
    public double Volume { get; set; }
    public bool IsInformational { get; set; }

    private string? _description;
    public string DescriptionWithBreakdown
    {
        get => !string.IsNullOrWhiteSpace(_description)
            ? _description
            : (Volume > 0 ? $"{Category} ({Volume:N2} Ltr)" : Category);
        set => _description = value;
    }
}

public class RepaymentBreakdownDto
{
    public string PaymentMethod { get; set; } = string.Empty;
    public double Amount { get; set; }
    public bool IsReconcilable { get; set; }
}

public class FuelSaleRowDto : System.ComponentModel.INotifyPropertyChanged
{
    private string _description = string.Empty;
    private string _fuelType = string.Empty;
    private double _litres;
    private double _rate;
    private double _amount;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public string Description
    {
        get => _description;
        set { if (_description != value) { _description = value; OnPropertyChanged(nameof(Description)); } }
    }

    public string FuelType
    {
        get => _fuelType;
        set { if (_fuelType != value) { _fuelType = value; OnPropertyChanged(nameof(FuelType)); } }
    }

    public double Litres
    {
        get => _litres;
        set { if (Math.Abs(_litres - value) > 0.0001) { _litres = value; OnPropertyChanged(nameof(Litres)); } }
    }

    public double Rate
    {
        get => _rate;
        set { if (Math.Abs(_rate - value) > 0.0001) { _rate = value; OnPropertyChanged(nameof(Rate)); } }
    }

    public double Amount
    {
        get => _amount;
        set { if (Math.Abs(_amount - value) > 0.0001) { _amount = value; OnPropertyChanged(nameof(Amount)); } }
    }

    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}

public class OilDefSaleDisplayRow
{
    public string ProductName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string ShiftType { get; set; } = string.Empty;
    public double Quantity { get; set; }
    public double Rate { get; set; }
    public double Total { get; set; }
}

public class DsmQrPaymentPrintDto
{
    public string DsmName { get; set; } = string.Empty;
    public string TargetDsmName { get; set; } = string.Empty;
    public double Amount { get; set; }
    public string Tid { get; set; } = string.Empty;
    public string Batch { get; set; } = string.Empty;
    public string Slot { get; set; } = string.Empty;
}
