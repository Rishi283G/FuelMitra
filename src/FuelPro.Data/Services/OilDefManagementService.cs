using FuelPro.Core.Models;
using FuelPro.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.Data.Services;

/// <summary>
/// Application service boundary for manual Oil &amp; DEF management operations (catalog, sales, purchases, stock takes, edits, and deletions).
/// Enforces fail-closed authorization: only Admin/Manager/Developer users may mutate records; Owner and unauthenticated callers are strictly rejected.
/// </summary>
public interface IOilDefManagementService
{
    bool CanManageOilDef { get; }

    void EnsureAuthorized(string? actionDescription = null);

    Task<OilDefDailyLog> SaveSaleAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        int? shiftId,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default);

    Task<ProductMaster> AddProductAsync(
        FuelProDbContext context,
        string productName,
        string category,
        string unit,
        double defaultSaleRate,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateProductDefaultRateAsync(
        FuelProDbContext context,
        int productId,
        double newDefaultRate,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteOrDeactivateProductAsync(
        FuelProDbContext context,
        int productId,
        bool forceSoftDelete = false,
        CancellationToken cancellationToken = default);

    Task<OilDefDailyLog> SavePurchaseAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double addedQuantity,
        double remainingStock,
        string? remarks = null,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default);

    Task<OilDefDailyLog> SaveAdjustmentAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double adjustmentQuantity,
        string? adjustmentType,
        string? remarks,
        double remainingStock,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateLogAsync(
        FuelProDbContext context,
        int logId,
        Action<OilDefDailyLog> updateAction,
        string actionDescription,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteLogAsync(
        FuelProDbContext context,
        int logId,
        CancellationToken cancellationToken = default);
}

public class OilDefManagementService : IOilDefManagementService
{
    private readonly AuthService? _authService;
    private readonly IComputerCapabilityService? _capabilityService;

    public OilDefManagementService(AuthService? authService = null, IComputerCapabilityService? capabilityService = null)
    {
        _authService = authService;
        _capabilityService = capabilityService;
    }

    public bool CanManageOilDef =>
        (_authService?.CanManageOilDef ?? false) && (_capabilityService?.CanModifyOperationalData ?? true);

    public void EnsureAuthorized(string? actionDescription = null)
    {
        OilDefAdminSalePersistence.EnsureAuthorized(_authService, actionDescription);
        var capCheck = _capabilityService?.EnsureCanModifyOperationalData(actionDescription);
        if (capCheck != null && !capCheck.Success)
        {
            throw new UnauthorizedAccessException(capCheck.Error);
        }
    }

    public async Task<OilDefDailyLog> SaveSaleAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double quantity,
        double saleRate,
        int? shiftId,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(existing == null ? "Record Oil & DEF sale" : "Edit Oil & DEF sale");
        return await OilDefAdminSalePersistence.SaveAuthorizedAsync(
            context, _authService, logDate, product, quantity, saleRate, shiftId, existing, cancellationToken);
    }

    public async Task<ProductMaster> AddProductAsync(
        FuelProDbContext context,
        string productName,
        string category,
        string unit,
        double defaultSaleRate,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized("Add Oil & DEF product");

        var product = new ProductMaster
        {
            ProductName = productName.Trim(),
            Category = string.IsNullOrWhiteSpace(category) ? "Oil" : category.Trim(),
            Unit = string.IsNullOrWhiteSpace(unit) ? "Litre" : unit.Trim(),
            DefaultSaleRate = defaultSaleRate,
            IsActive = true
        };

        context.ProductMasters.Add(product);
        await context.SaveChangesAsync(cancellationToken);
        return product;
    }

    public async Task<bool> UpdateProductDefaultRateAsync(
        FuelProDbContext context,
        int productId,
        double newDefaultRate,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized("Update Oil & DEF product default rate");

        var product = await context.ProductMasters.FindAsync(new object[] { productId }, cancellationToken);
        if (product == null) return false;

        product.DefaultSaleRate = newDefaultRate;
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DeleteOrDeactivateProductAsync(
        FuelProDbContext context,
        int productId,
        bool forceSoftDelete = false,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized("Delete Oil & DEF product");

        var product = await context.ProductMasters.FindAsync(new object[] { productId }, cancellationToken);
        if (product == null) return false;

        bool hasLogs = !forceSoftDelete && await context.OilDefDailyLogs.AnyAsync(l => l.ProductId == productId, cancellationToken);
        if (forceSoftDelete || hasLogs)
        {
            product.IsActive = false;
        }
        else
        {
            context.ProductMasters.Remove(product);
        }

        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<OilDefDailyLog> SavePurchaseAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double addedQuantity,
        double remainingStock,
        string? remarks = null,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(existing == null ? "Record Oil & DEF stock purchase" : "Edit Oil & DEF stock purchase");

        var log = existing ?? new OilDefDailyLog();
        log.LogDate = logDate;
        log.ProductId = product.Id;
        log.ProductType = product.Category;
        log.AddedQuantity = addedQuantity;
        log.RemainingStock = remainingStock;
        log.Remarks = remarks;

        if (existing == null)
        {
            context.OilDefDailyLogs.Add(log);
        }

        await context.SaveChangesAsync(cancellationToken);
        return log;
    }

    public async Task<OilDefDailyLog> SaveAdjustmentAsync(
        FuelProDbContext context,
        DateTime logDate,
        ProductMaster product,
        double adjustmentQuantity,
        string? adjustmentType,
        string? remarks,
        double remainingStock,
        OilDefDailyLog? existing = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(existing == null ? "Record Oil & DEF stock adjustment" : "Edit Oil & DEF stock adjustment");

        var log = existing ?? new OilDefDailyLog();
        log.LogDate = logDate;
        log.ProductId = product.Id;
        log.ProductType = product.Category;
        log.AdjustmentQuantity = adjustmentQuantity;
        log.AdjustmentType = adjustmentType;
        log.Remarks = remarks;
        log.RemainingStock = remainingStock;

        if (existing == null)
        {
            context.OilDefDailyLogs.Add(log);
        }

        await context.SaveChangesAsync(cancellationToken);
        return log;
    }

    public async Task<bool> UpdateLogAsync(
        FuelProDbContext context,
        int logId,
        Action<OilDefDailyLog> updateAction,
        string actionDescription,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthorized(actionDescription);

        var log = await context.OilDefDailyLogs.FindAsync(new object[] { logId }, cancellationToken);
        if (log == null) return false;

        updateAction(log);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DeleteLogAsync(
        FuelProDbContext context,
        int logId,
        CancellationToken cancellationToken = default)
    {
        return await OilDefAdminSalePersistence.DeleteAuthorizedLogAsync(context, _authService, logId, cancellationToken);
    }
}
