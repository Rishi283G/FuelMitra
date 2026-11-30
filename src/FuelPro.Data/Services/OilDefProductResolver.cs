using FuelPro.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.Data.Services;

public sealed record OilDefProductResolutionResult(
    bool Success,
    ProductMaster? Product,
    bool IsAmbiguous,
    string? ErrorMessage)
{
    public static OilDefProductResolutionResult Ok(ProductMaster product) =>
        new(true, product, false, null);

    public static OilDefProductResolutionResult Ambiguous(string message) =>
        new(false, null, true, message);

    public static OilDefProductResolutionResult NotFound(string message) =>
        new(false, null, false, message);
}

/// <summary>
/// Safely resolves incoming PWA or queued Oil &amp; DEF product references against local <see cref="ProductMaster"/> records
/// without trusting unverified cross-database integer primary keys.
/// </summary>
public static class OilDefProductResolver
{
    public static string NormalizeProductName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        return string.Join(
            ' ',
            name.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();
    }

    public static async Task<IReadOnlyDictionary<string, int>> LoadProductSyncMappingsAsync(
        FuelProDbContext context,
        CancellationToken cancellationToken = default)
    {
        var activeStationId = (await context.AppMeta.AsNoTracking()
            .Where(m => m.Key == "Sync.StationId")
            .Select(m => m.Value)
            .FirstOrDefaultAsync(cancellationToken))?.Trim();

        var mappings = await context.SyncIdMappings
            .AsNoTracking()
            .Where(m => m.TableName == "ProductMasters" && !string.IsNullOrWhiteSpace(m.RemoteGuid))
            .ToListAsync(cancellationToken);

        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            if (!string.IsNullOrEmpty(activeStationId)
                && !string.IsNullOrWhiteSpace(mapping.StationId)
                && !string.Equals(mapping.StationId.Trim(), activeStationId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            dict[mapping.RemoteGuid.Trim()] = mapping.LocalId;
        }
        return dict;
    }

    public static async Task<OilDefProductResolutionResult> ResolveAsync(
        FuelProDbContext context,
        int productId,
        string? productName,
        Guid? productSyncGuid = null,
        CancellationToken cancellationToken = default)
    {
        var products = await context.ProductMasters
            .ToListAsync(cancellationToken);
        var syncMappings = await LoadProductSyncMappingsAsync(context, cancellationToken);
        return Resolve(products, productId, productName, productSyncGuid, syncMappings);
    }

    public static OilDefProductResolutionResult Resolve(
        IReadOnlyCollection<ProductMaster> products,
        int productId,
        string? productName,
        Guid? productSyncGuid = null,
        IReadOnlyDictionary<string, int>? productSyncMappings = null)
    {
        var normalizedInput = NormalizeProductName(productName);

        // 1. Prefer deterministic/sync GUID mapping if provided and verified against name (when name is present)
        if (productSyncGuid.HasValue && productSyncGuid.Value != Guid.Empty && productSyncMappings != null)
        {
            var guidKey = productSyncGuid.Value.ToString();
            if (productSyncMappings.TryGetValue(guidKey, out var mappedLocalId))
            {
                var mappedProduct = products.FirstOrDefault(p => p.Id == mappedLocalId && p.IsActive);
                if (mappedProduct != null &&
                    (string.IsNullOrEmpty(normalizedInput) ||
                     string.Equals(NormalizeProductName(mappedProduct.ProductName), normalizedInput, StringComparison.Ordinal)))
                {
                    return OilDefProductResolutionResult.Ok(mappedProduct);
                }
            }
        }

        // 2. Validate ProductId and ProductName together before trusting a local integer ID
        if (productId > 0)
        {
            var byId = products.FirstOrDefault(p => p.Id == productId);
            if (byId != null && byId.IsActive)
            {
                if (string.IsNullOrEmpty(normalizedInput) ||
                    string.Equals(NormalizeProductName(byId.ProductName), normalizedInput, StringComparison.Ordinal))
                {
                    return OilDefProductResolutionResult.Ok(byId);
                }
                // ProductId points to a different product name on this machine -> fall through to name match
            }
        }

        // 3. Normalized case-insensitive fallback on active local ProductMasters
        if (!string.IsNullOrEmpty(normalizedInput))
        {
            var activeMatches = products
                .Where(p => p.IsActive && string.Equals(NormalizeProductName(p.ProductName), normalizedInput, StringComparison.Ordinal))
                .ToList();

            if (activeMatches.Count == 1)
            {
                return OilDefProductResolutionResult.Ok(activeMatches[0]);
            }

            if (activeMatches.Count > 1)
            {
                return OilDefProductResolutionResult.Ambiguous(
                    $"Multiple active local products match '{productName!.Trim()}'. Resolve the catalog duplicate or select the exact product before approving.");
            }

            return OilDefProductResolutionResult.NotFound(
                $"Oil & DEF product '{productName!.Trim()}'{(productId > 0 ? $" (submitted ID {productId})" : string.Empty)} was not found in the active local Product Catalog.");
        }

        return OilDefProductResolutionResult.NotFound(
            productId > 0
                ? $"Oil & DEF product ID {productId} could not be resolved in the active local Product Catalog and no product name was provided."
                : "Oil & DEF sale row has neither a valid local Product ID nor a Product Name.");
    }
}
