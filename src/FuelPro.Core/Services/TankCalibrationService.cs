using System;
using System.Collections.Generic;

namespace FuelPro.Core.Services;

/// <summary>
/// Converts tank dip readings (in mm) into volume (in litres) strictly using
/// verified tank strapping charts/dimensions:
/// - 10.5 KL: verified 198-point strapping table (10 mm .. 1980 mm, piecewise linear)
/// - 15.0 KL: BPCL RE. DRG. 381 (inside length 4.968 m, inside diameter 2.00 m)
/// - 20.0 KL: BPCL RE. DRG. 382 (inside length 6.718 m, inside diameter 2.00 m)
/// Unsupported capacities return false so no synthetic volumes are ever fabricated.
/// </summary>
public static class TankCalibrationService
{
    private const double RadiusMm = 1000.0; // Inside diameter 2.00 m -> R = 1000 mm
    private const double MaxDipMm = 2000.0;
    private const double Bpcl15LengthMm = 4968.0;
    private const double Bpcl20LengthMm = 6718.0;

    // Verified BPCL RE. DRG. 381 (15 KL) 5 mm initial anchor points (5..100 mm)
    private static readonly Dictionary<int, double> Bpcl15Anchors = new()
    {
        [0] = 0.00,
        [5] = 3.30,   [10] = 9.35,  [15] = 17.17, [20] = 26.41,
        [25] = 36.89, [30] = 48.45, [35] = 61.01, [40] = 74.49,
        [45] = 88.81, [50] = 103.94,[55] = 119.82,[60] = 136.43,
        [65] = 153.71,[70] = 171.65,[75] = 190.23,[80] = 209.40,
        [85] = 229.16,[90] = 249.48,[95] = 270.35,[100] = 291.75
    };

    // Verified BPCL RE. DRG. 382 (20 KL) 5 mm initial anchor points (5..100 mm)
    private static readonly Dictionary<int, double> Bpcl20Anchors = new()
    {
        [0] = 0.00,
        [5] = 4.47,   [10] = 12.64, [15] = 23.21, [20] = 35.72,
        [25] = 49.88, [30] = 65.52, [35] = 82.50, [40] = 100.73,
        [45] = 120.10,[50] = 140.56,[55] = 162.03,[60] = 184.49,
        [65] = 207.86,[70] = 232.12,[75] = 257.24,[80] = 283.17,
        [85] = 309.88,[90] = 337.36,[95] = 365.58,[100] = 394.52
    };

    // Verified 10.5 KL calibration table (Dip_mm, Volume_L), 10..1980 mm in 10 mm increments (198 points)
    private static readonly (double DipMm, double VolumeL)[] Table10_5Kl =
    {
        (0, 0),
        (10, 6), (20, 18), (30, 33), (40, 51), (50, 71),
        (60, 93), (70, 117), (80, 142), (90, 169), (100, 198),
        (110, 228), (120, 260), (130, 292), (140, 326), (150, 361),
        (160, 397), (170, 434), (180, 472), (190, 512), (200, 552),
        (210, 592), (220, 634), (230, 677), (240, 720), (250, 765),
        (260, 810), (270, 855), (280, 902), (290, 949), (300, 997),
        (310, 1045), (320, 1094), (330, 1144), (340, 1194), (350, 1245),
        (360, 1297), (370, 1349), (380, 1402), (390, 1455), (400, 1508),
        (410, 1563), (420, 1617), (430, 1673), (440, 1728), (450, 1784),
        (460, 1841), (470, 1898), (480, 1955), (490, 2013), (500, 2071),
        (510, 2130), (520, 2189), (530, 2248), (540, 2308), (550, 2368),
        (560, 2428), (570, 2489), (580, 2550), (590, 2611), (600, 2673),
        (610, 2734), (620, 2797), (630, 2859), (640, 2922), (650, 2985),
        (660, 3048), (670, 3112), (680, 3175), (690, 3239), (700, 3303),
        (710, 3368), (720, 3432), (730, 3497), (740, 3562), (750, 3627),
        (760, 3692), (770, 3758), (780, 3824), (790, 3889), (800, 3955),
        (810, 4021), (820, 4087), (830, 4154), (840, 4220), (850, 4287),
        (860, 4353), (870, 4420), (880, 4487), (890, 4554), (900, 4621),
        (910, 4688), (920, 4755), (930, 4822), (940, 4889), (950, 4956),
        (960, 5023), (970, 5091), (980, 5158), (990, 5225), (1000, 5292),
        (1010, 5360), (1020, 5427), (1030, 5494), (1040, 5561), (1050, 5629),
        (1060, 5696), (1070, 5763), (1080, 5830), (1090, 5897), (1100, 5964),
        (1110, 6031), (1120, 6097), (1130, 6164), (1140, 6231), (1150, 6297),
        (1160, 6364), (1170, 6430), (1180, 6496), (1190, 6562), (1200, 6628),
        (1210, 6694), (1220, 6759), (1230, 6825), (1240, 6890), (1250, 6955),
        (1260, 7020), (1270, 7085), (1280, 7149), (1290, 7213), (1300, 7278),
        (1310, 7341), (1320, 7405), (1330, 7469), (1340, 7532), (1350, 7595),
        (1360, 7657), (1370, 7720), (1380, 7782), (1390, 7844), (1400, 7905),
        (1410, 7967), (1420, 8028), (1430, 8088), (1440, 8148), (1450, 8208),
        (1460, 8268), (1470, 8327), (1480, 8386), (1490, 8445), (1500, 8503),
        (1510, 8560), (1520, 8618), (1530, 8675), (1540, 8731), (1550, 8787),
        (1560, 8843), (1570, 8898), (1580, 8952), (1590, 9006), (1600, 9060),
        (1610, 9113), (1620, 9165), (1630, 9217), (1640, 9269), (1650, 9320),
        (1660, 9370), (1670, 9420), (1680, 9469), (1690, 9517), (1700, 9565),
        (1710, 9612), (1720, 9658), (1730, 9704), (1740, 9748), (1750, 9792),
        (1760, 9836), (1770, 9878), (1780, 9920), (1790, 9961), (1800, 10000),
        (1810, 10039), (1820, 10077), (1830, 10114), (1840, 10150), (1850, 10185),
        (1860, 10218), (1870, 10251), (1880, 10282), (1890, 10312), (1900, 10340),
        (1910, 10367), (1920, 10392), (1930, 10416), (1940, 10438), (1950, 10457),
        (1960, 10474), (1970, 10489), (1980, 10499)
    };

    public static bool IsSupportedCapacity(double capacityKl)
    {
        return Math.Abs(capacityKl - 10.5) < 0.05
            || Math.Abs(capacityKl - 15.0) < 0.05
            || Math.Abs(capacityKl - 20.0) < 0.05;
    }

    public static bool TryConvertDipMmToLitres(double capacityKl, double dipMm, out double litres)
    {
        litres = 0.0;
        if (double.IsNaN(dipMm) || double.IsInfinity(dipMm) || dipMm < 0)
            return false;

        if (Math.Abs(capacityKl - 10.5) < 0.05)
        {
            if (dipMm > 1980.0) return false;
            litres = Math.Round(InterpolateTable(Table10_5Kl, dipMm), 2);
            return true;
        }

        if (Math.Abs(capacityKl - 15.0) < 0.05)
        {
            if (dipMm > MaxDipMm) return false;
            litres = Math.Round(ComputeHorizontalCylinderOrAnchor(dipMm, Bpcl15LengthMm, Bpcl15Anchors), 2);
            return true;
        }

        if (Math.Abs(capacityKl - 20.0) < 0.05)
        {
            if (dipMm > MaxDipMm) return false;
            litres = Math.Round(ComputeHorizontalCylinderOrAnchor(dipMm, Bpcl20LengthMm, Bpcl20Anchors), 2);
            return true;
        }

        return false;
    }

    private static double InterpolateTable((double DipMm, double VolumeL)[] table, double dipMm)
    {
        if (dipMm <= table[0].DipMm) return table[0].VolumeL;
        for (int i = 1; i < table.Length; i++)
        {
            if (dipMm <= table[i].DipMm)
            {
                var (x0, y0) = table[i - 1];
                var (x1, y1) = table[i];
                if (Math.Abs(dipMm - x1) < 1e-6) return y1;
                double t = (dipMm - x0) / (x1 - x0);
                return y0 + t * (y1 - y0);
            }
        }
        return table[^1].VolumeL;
    }

    private static double ComputeHorizontalCylinderOrAnchor(double dipMm, double lengthMm, Dictionary<int, double> anchors)
    {
        if (dipMm <= 0) return 0.0;
        double h = Math.Min(dipMm, MaxDipMm);

        // Return exact BPCL printed anchor values for exact 5 mm steps in 0..100 mm
        if (h <= 100.0 && Math.Abs(h % 5.0) < 1e-6 && anchors.TryGetValue((int)Math.Round(h), out double exact))
        {
            return exact;
        }

        // Circular segment area for horizontal cylindrical tank:
        // A(h) = R^2 * acos((R - h)/R) - (R - h) * sqrt(2*R*h - h^2)
        // Volume in litres = A(h) * L / 1,000,000
        double r = RadiusMm;
        double cosArg = Math.Clamp((r - h) / r, -1.0, 1.0);
        double term1 = r * r * Math.Acos(cosArg);
        double radicand = Math.Max(0.0, 2.0 * r * h - h * h);
        double term2 = (r - h) * Math.Sqrt(radicand);
        double areaMm2 = term1 - term2;
        return areaMm2 * lengthMm / 1_000_000.0;
    }
}
