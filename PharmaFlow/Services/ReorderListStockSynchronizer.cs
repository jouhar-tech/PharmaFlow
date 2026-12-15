using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Models;

namespace PharmaFlow.Services;

public static class ReorderListStockSynchronizer
{
    /// <summary>
    /// Automatically queues active inventory products that have no usable stock.
    /// The saved quantity baseline is zero, so ReorderController removes the entry
    /// automatically as soon as usable stock is received again.
    /// </summary>
    public static async Task<int> EnsureOutOfStockProductsAreQueuedAsync(
        ApplicationDbContext dbContext,
        long profileId,
        CancellationToken cancellationToken)
    {
        var outOfStockProducts = await dbContext.Products
            .AsNoTracking()
            .Where(product =>
                product.ProfileId == profileId &&
                product.IsActive &&
                !product.Batches.Any(batch =>
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0m))
            .Select(product => new
            {
                product.ProductId,
                product.CatalogId,
                product.ProductName,
                product.GenericName,
                product.BrandName,
                product.Barcode
            })
            .ToListAsync(cancellationToken);

        if (outOfStockProducts.Count == 0)
            return 0;

        var existingEntries = await dbContext.ReorderListItems
            .AsNoTracking()
            .Where(item => item.ProfileId == profileId)
            .Select(item => new
            {
                item.ProductId,
                item.CatalogId,
                item.ProductName,
                item.Barcode
            })
            .ToListAsync(cancellationToken);

        static bool MatchesCatalogEntry(
            string productName,
            long? catalogId,
            string? barcode,
            long? savedCatalogId,
            string? savedProductName,
            string? savedBarcode) =>
            (catalogId.HasValue && savedCatalogId == catalogId) ||
            (!string.IsNullOrWhiteSpace(barcode) &&
                !string.IsNullOrWhiteSpace(savedBarcode) &&
                string.Equals(barcode.Trim(), savedBarcode.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(savedProductName) &&
                string.Equals(productName.Trim(), savedProductName.Trim(), StringComparison.OrdinalIgnoreCase));

        var newItems = outOfStockProducts
            .Where(product => !existingEntries.Any(saved =>
                saved.ProductId == product.ProductId ||
                (!saved.ProductId.HasValue && MatchesCatalogEntry(
                    product.ProductName,
                    product.CatalogId,
                    product.Barcode,
                    saved.CatalogId,
                    saved.ProductName,
                    saved.Barcode))))
            .Select(product => new ReorderListItem
            {
                ProfileId = profileId,
                ProductId = product.ProductId,
                CatalogId = product.CatalogId,
                ProductName = product.ProductName,
                GenericName = product.GenericName,
                BrandName = product.BrandName,
                Barcode = product.Barcode,
                QuantityWhenAdded = 0m,
                CreatedAt = DateTime.UtcNow
            })
            .ToList();

        if (newItems.Count == 0)
            return 0;

        dbContext.ReorderListItems.AddRange(newItems);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return newItems.Count;
        }
        catch (DbUpdateException)
        {
            // The profile/product unique index protects against two requests
            // queuing the same product at the same time.
            foreach (var item in newItems)
                dbContext.Entry(item).State = EntityState.Detached;

            var queuedProductIds = await dbContext.ReorderListItems
                .AsNoTracking()
                .Where(item => item.ProfileId == profileId && item.ProductId.HasValue)
                .Select(item => item.ProductId!.Value)
                .ToListAsync(cancellationToken);

            var queuedSet = queuedProductIds.ToHashSet();
            var remaining = newItems
                .Where(item => !queuedSet.Contains(item.ProductId!.Value))
                .ToList();

            if (remaining.Count == 0)
                return 0;

            dbContext.ReorderListItems.AddRange(remaining);
            await dbContext.SaveChangesAsync(cancellationToken);
            return remaining.Count;
        }
    }
}
