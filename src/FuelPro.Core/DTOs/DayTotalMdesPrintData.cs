using System;
using System.Collections.Generic;

namespace FuelPro.Core.DTOs;

public class DayTotalMdesPrintData
{
    public string StationName { get; set; } = string.Empty;
    public string StationAddress { get; set; } = string.Empty;
    public string StationSubtitle { get; set; } = string.Empty;
    public string StationContact { get; set; } = string.Empty;
    public string DateString { get; set; } = string.Empty;
    public string PrintedAt { get; set; } = string.Empty;
    public string Shift1Manager { get; set; } = string.Empty;
    public string Shift2Manager { get; set; } = string.Empty;
    public string Shift3Manager { get; set; } = string.Empty;

    public List<MdesFuelRateBadgeDto> ProductRates { get; set; } = new();
    public List<MdesNozzleRowDto> NozzleRows { get; set; } = new();
    public List<MdesFinancialRowDto> FinancialRows { get; set; } = new();
    public double TotalCollection { get; set; }
    public double ExpectedCollection { get; set; }
    public double Difference { get; set; }
    public List<MdesCreditorDescriptionRowDto> CreditorDescriptions { get; set; } = new();
    public double CreditorsDescriptionTotal { get; set; }
    public List<MdesProductStockRowDto> ProductStockRows { get; set; } = new();

    public double TotalDaySaleLitres { get; set; }
    public double TotalNightSaleLitres { get; set; }
    public double GrandTotalSaleLitres { get; set; }
    public double GrandTotalFuelAmount { get; set; }
}

public class MdesFuelRateBadgeDto
{
    public string Product { get; set; } = string.Empty;
    public double Rate { get; set; }
}

public class MdesNozzleRowDto
{
    public int SrNo { get; set; }
    public string MpdLabel { get; set; } = string.Empty;
    public bool IsFirstInMpd { get; set; }
    public int MpdRowSpan { get; set; } = 1;
    public int PumpId { get; set; }
    public int NozzleNumber { get; set; }
    public string Product { get; set; } = string.Empty;

    public double DayClosing { get; set; }
    public double DayOpening { get; set; }
    public double DayTesting { get; set; }
    public double DaySale { get; set; }

    public double NightClosing { get; set; }
    public double NightOpening { get; set; }
    public double NightTesting { get; set; }
    public double NightSale { get; set; }

    public double TotalSaleAccToMeter { get; set; }
}

public class MdesFinancialRowDto
{
    public string Description { get; set; } = string.Empty;
    public double Amount { get; set; }
    public bool IsSubtotal { get; set; }
    public bool IsDifference { get; set; }
}

public class MdesCreditorDescriptionRowDto
{
    public string Dsm { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double Amount { get; set; }
}

public class MdesProductStockRowDto
{
    public string Product { get; set; } = string.Empty;
    public double MorningMeterStock { get; set; }
    public double? MorningDipMm { get; set; }
    public double? MorningDipStock { get; set; }
    public double? MorningVariation { get; set; }
    public double TodayReceipt { get; set; }
    public double DaySaleMeter { get; set; }
    public double NightMeterStock { get; set; }
    public double? NightDipMm { get; set; }
    public double? NightDipStock { get; set; }
    public double? NightVariation { get; set; }
    public double NightSaleMeter { get; set; }
    public double NextMorningMeterStock { get; set; }
    public double TotalSaleMeter { get; set; }
    public double Rate { get; set; }
    public double TotalAmount { get; set; }
}
