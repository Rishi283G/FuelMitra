using FuelPro.Core.Models;
using FuelPro.Core.Services;

namespace FuelPro.Data.Services;

public static class OilDefAdminSalePersistence
{
    public static void EnsureAuthorized(AuthService? authService, string? actionDescription = null)
    {
        if (authService == null || !authService.CanManageOilDef)
        {
            var reason = authService?.CurrentUser == null
                ? "Authentication is required to manage Oil & DEF records."
                : "Oil & DEF management is restricted to Admin/Manager users; Owner access is read-only.";
            var message = string.IsNullOrWhiteSpace(actionDescription)
                ? reason
                : $"{actionDescription}: {messageOrDefault(reason)}";
            throw new UnauthorizedAccessException(message);
        }

        static string messageOrDefault(string s) => s;
    }

    public static async Task<OilDefDailyLog> SaveAuthorizedAsync(
        FuelProDbContext context,
        AuthService? authService,
        DateTime logDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        int? shiftId,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(authService, existing == null ? "Record Oil & DEF sale" : "Edit Oil & DEF sale");
        return await SaveAsync(context, logDate, product, quantity, saleRate, shiftId, existing, cancellationToken);
    }

    public static async Task<bool> DeleteAuthorizedLogAsync(
        FuelProDbContext context,
        AuthService? authService,
        int logId,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(authService, "Delete Oil & DEF log entry");
        var existing = await context.OilDefDailyLogs.FindAsync(new object[] { logId }, cancellationToken);
        if (existing == null) return false;
        context.OilDefDailyLogs.Remove(existing);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public static async Task<OilDefDailyLog> SaveAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        int? shiftId,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default)
    {
        var log = existing ?? new OilDefDailyLog();
        log.LogDate = logDate;
        log.ProductId = product.Id;
        log.ProductType = product.Category;
        log.SoldQuantity = quantity;
        log.OverrideSaleRate = Math.Abs(saleRate - product.DefaultSaleRate) > 0.01 ? saleRate : null;
        log.ShiftId = shiftId;
        log.AddedQuantity = 0;
        log.AdjustmentQuantity = 0;

        if (existing == null)
            context.OilDefDailyLogs.Add(log);

        await context.SaveChangesAsync(cancellationToken);
        return log;
    }
}
