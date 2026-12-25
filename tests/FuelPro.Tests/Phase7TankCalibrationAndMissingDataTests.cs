using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FuelPro.Tests;

public class Phase7TankCalibrationAndMissingDataTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase7TankCalibrationAndMissingDataTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PyroSync_Phase7_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro.db");
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Theory]
    [InlineData(10.5, true)]
    [InlineData(10.53, true)]
    [InlineData(15.0, true)]
    [InlineData(15.04, true)]
    [InlineData(20.0, true)]
    [InlineData(19.97, true)]
    [InlineData(12.0, false)]
    [InlineData(30.0, false)]
    [InlineData(0.0, false)]
    public void IsSupportedCapacity_RecognizesOnlyVerifiedTankTypes(double capacityKl, bool expectedSupported)
    {
        Assert.Equal(expectedSupported, TankCalibrationService.IsSupportedCapacity(capacityKl));
    }

    [Theory]
    [InlineData(10.5, 0.0, 0.0)]
    [InlineData(10.5, 10.0, 6.0)]
    [InlineData(10.5, 15.0, 12.0)]      // Linear interpolation between (10,6) and (20,18)
    [InlineData(10.5, 100.0, 198.0)]
    [InlineData(10.5, 105.0, 213.0)]    // Linear interpolation between (100,198) and (110,228)
    [InlineData(10.5, 1000.0, 5292.0)]
    [InlineData(10.5, 1800.0, 10000.0)]
    [InlineData(10.5, 1980.0, 10499.0)]
    public void Calibration10_5Kl_MatchesStrappingTableAndPiecewiseInterpolation(double capacityKl, double dipMm, double expectedLitres)
    {
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(capacityKl, dipMm, out var litres));
        Assert.Equal(expectedLitres, litres, 2);
    }

    [Theory]
    [InlineData(15.0, 0.0, 0.0)]
    [InlineData(15.0, 5.0, 3.30)]        // BPCL DRG 381 exact 5mm anchor
    [InlineData(15.0, 50.0, 103.94)]     // BPCL DRG 381 exact 5mm anchor
    [InlineData(15.0, 100.0, 291.75)]    // BPCL DRG 381 exact 5mm anchor
    [InlineData(15.0, 1000.0, 7803.72)]  // Exact half cylinder: pi * 1000^2 * 4968 / 2 / 1e6
    [InlineData(15.0, 2000.0, 15607.43)] // Exact full cylinder: pi * 1000^2 * 4968 / 1e6
    public void Calibration15Kl_MatchesBpclDrg381AnchorsAndCircularSegmentFormula(double capacityKl, double dipMm, double expectedLitres)
    {
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(capacityKl, dipMm, out var litres));
        Assert.Equal(expectedLitres, litres, 2);
    }

    [Theory]
    [InlineData(20.0, 0.0, 0.0)]
    [InlineData(20.0, 5.0, 4.47)]        // BPCL DRG 382 exact 5mm anchor
    [InlineData(20.0, 50.0, 140.56)]     // BPCL DRG 382 exact 5mm anchor
    [InlineData(20.0, 100.0, 394.52)]    // BPCL DRG 382 exact 5mm anchor
    [InlineData(20.0, 1000.0, 10552.61)] // Exact half cylinder: pi * 1000^2 * 6718 / 2 / 1e6
    [InlineData(20.0, 2000.0, 21105.22)] // Exact full cylinder: pi * 1000^2 * 6718 / 1e6
    public void Calibration20Kl_MatchesBpclDrg382AnchorsAndCircularSegmentFormula(double capacityKl, double dipMm, double expectedLitres)
    {
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(capacityKl, dipMm, out var litres));
        Assert.Equal(expectedLitres, litres, 2);
    }

    [Fact]
    public void Calibration_RejectsInvalidOrOutOfRangeDips_AndUnsupportedCapacities_WithoutLinearApproximation()
    {
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(10.5, -1.0, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(10.5, 1980.01, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(15.0, 2000.01, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(20.0, 2000.01, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(15.0, double.NaN, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(20.0, double.PositiveInfinity, out _));
        Assert.False(TankCalibrationService.TryConvertDipMmToLitres(12.0, 500.0, out _));

        // Prove calibration is strictly nonlinear vs simple linear capacity approximation:
        // Linear 1000/1980 of 10.5KL = ~5303 L vs actual 5292 L; at 500mm linear ~2652 L vs actual 2071 L.
        Assert.True(TankCalibrationService.TryConvertDipMmToLitres(10.5, 500.0, out var actual500));
        Assert.Equal(2071.0, actual500, 2);
    }

    [Fact]
    public async Task OuterExpenses_RemainStrictlyLocalOnly_NeverEmitSyncChangeLogsOrTombstones()
    {
        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;

        await using var db = new FuelProDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var oe = new OuterExpense
        {
            Description = "Private owner ledger item",
            Amount = 4250.0,
            ExpenseDate = new DateTime(2026, 12, 24)
        };
        db.OuterExpenses.Add(oe);
        await db.SaveChangesAsync();

        oe.Amount = 4500.0;
        await db.SaveChangesAsync();

        db.OuterExpenses.Remove(oe);
        await db.SaveChangesAsync();

        Assert.Empty(await db.SyncChangeLogs.Where(l => l.TableName == "OuterExpenses").ToListAsync());
        Assert.Empty(await db.SyncTombstones.Where(t => t.TableName == "OuterExpenses").ToListAsync());
        Assert.DoesNotContain("OuterExpenses", SyncEngine.SyncedTables);
    }

    [Fact]
    public void FuelProfitMargins_And_DsmQrPayments_RemainExcludedFromSyncEngineSyncedTables()
    {
        Assert.DoesNotContain("FuelProfitMargins", SyncEngine.SyncedTables);
        Assert.DoesNotContain("DsmQrPayments", SyncEngine.SyncedTables);
        Assert.DoesNotContain("OuterExpenses", SyncEngine.SyncedTables);
    }
}
