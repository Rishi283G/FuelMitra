using FuelPro.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.Data.Services;

public static class DsmOilDefSalePersistence
{
    public static async Task<(OilDefDailyLog Log, bool WasAlreadyMapped)> AddOrAccumulateForSubmissionAsync(
        FuelProDbContext context,
        string? remoteSyncGuid,
        int shiftId,
        DateTime shiftDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        string? remarks = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(remoteSyncGuid))
        {
            var activeStationId = (await context.AppMeta.AsNoTracking()
                .Where(m => m.Key == "Sync.StationId")
                .Select(m => m.Value)
                .FirstOrDefaultAsync(cancellationToken))?.Trim();

            var existingMapping = await context.SyncIdMappings
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.TableName == "OilDefDailyLogs" && m.RemoteGuid == remoteSyncGuid,
                    cancellationToken);

            if (existingMapping != null
                && (string.IsNullOrEmpty(activeStationId)
                    || string.IsNullOrWhiteSpace(existingMapping.StationId)
                    || string.Equals(existingMapping.StationId.Trim(), activeStationId, StringComparison.OrdinalIgnoreCase)))
            {
                var mappedLog = await context.OilDefDailyLogs.FindAsync(new object[] { existingMapping.LocalId }, cancellationToken);
                if (mappedLog != null)
                {
                    return (mappedLog, true);
                }
            }
        }

        var log = await AddOrAccumulateAsync(context, shiftId, shiftDate, product, quantity, saleRate, remarks, cancellationToken);
        return (log, false);
    }

    public static async Task<OilDefDailyLog> AddOrAccumulateAsync(
        FuelProDbContext context,
        int shiftId,
        DateTime shiftDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        string? remarks = null,
        CancellationToken cancellationToken = default)
    {
        var log = await context.OilDefDailyLogs.FirstOrDefaultAsync(
            item => item.ProductId == product.Id
                && item.ShiftId == shiftId
                && item.LogDate.Date == shiftDate.Date,
            cancellationToken);

        if (log == null)
        {
            log = new OilDefDailyLog
            {
                LogDate = shiftDate.Date,
                ShiftId = shiftId,
                ProductId = product.Id,
                ProductType = product.Category,
                SoldQuantity = quantity,
                OverrideSaleRate = Math.Abs(saleRate - product.DefaultSaleRate) > 0.01 ? saleRate : null,
                Remarks = string.IsNullOrWhiteSpace(remarks) ? null : remarks.Trim()
            };
            context.OilDefDailyLogs.Add(log);
        }
        else
        {
            log.SoldQuantity += quantity;
            if (Math.Abs(saleRate - product.DefaultSaleRate) > 0.01)
                log.OverrideSaleRate = saleRate;
            if (!string.IsNullOrWhiteSpace(remarks))
            {
                string trimmed = remarks.Trim();
                if (string.IsNullOrWhiteSpace(log.Remarks))
                    log.Remarks = trimmed;
                else if (!log.Remarks.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                    log.Remarks = $"{log.Remarks}; {trimmed}";
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        return log;
    }
}
