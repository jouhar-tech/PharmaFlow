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

        var productIds = outOfStockProducts
            .Select(product => product.ProductId)
            .ToArray();

        var queuedProductIds = await dbContext.ReorderListItems
            .AsNoTracking()
            .Where(item =>
                item.ProfileId == profileId &&
                item.ProductId.HasValue &&
                productIds.Contains(item.ProductId.Value))
            .Select(item => item.ProductId!.Value)
            .ToListAsync(cancellationToken);

        var queuedSet = queuedProductIds.ToHashSet();
        var newItems = outOfStockProducts
            .Where(product => !queuedSet.Contains(product.ProductId))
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
            // queuing the same product at the same time. Retry only entries that
            // another request did not already create.
            foreach (var item in newItems)
                dbContext.Entry(item).State = EntityState.Detached;

            var queuedAfterConflict = await dbContext.ReorderListItems
                .AsNoTracking()
                .Where(item =>
                    item.ProfileId == profileId &&
                    item.ProductId.HasValue &&
                    productIds.Contains(item.ProductId.Value))
                .Select(item => item.ProductId!.Value)
                .ToListAsync(cancellationToken);

            var queuedAfterConflictSet = queuedAfterConflict.ToHashSet();
            var retryItems = outOfStockProducts
                .Where(product => !queuedAfterConflictSet.Contains(product.ProductId))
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

            if (retryItems.Count == 0)
                return 0;

            dbContext.ReorderListItems.AddRange(retryItems);
            await dbContext.SaveChangesAsync(cancellationToken);
            return retryItems.Count;
        }
    }
}
