using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models.ViewModels;
using PharmaFlow.Services;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class LowStockController : Controller
{
    private readonly ApplicationDbContext _dbContext;

    public LowStockController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        if (!long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
            return RedirectToAction("Login", "Account");

        // Low-stock listing is read-only apart from synchronizing mandatory
        // out-of-stock products into this pharmacy's Reorder List.
        var lowStockExecutionStrategy = new NpgsqlRetryingExecutionStrategy(
            _dbContext,
            maxRetryCount: 3);

        var lowStockRows = await lowStockExecutionStrategy.ExecuteAsync(
            () => _dbContext.ProductBatches
                .AsNoTracking()
                .Where(batch =>
                    batch.Product.ProfileId == profileId &&
                    batch.Product.IsActive &&
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0m &&
                    batch.QuantityOnHand < 3m)
                .OrderBy(batch => batch.Product.ProductName)
                .ThenBy(batch => batch.QuantityOnHand)
                .ThenBy(batch => batch.ExpiryDate)
                .Select(batch => new LowStockQueryRow
                {
                    ProductId = batch.ProductId,
                    BatchId = batch.BatchId,
                    CatalogId = batch.Product.CatalogId,
                    ProductName = batch.Product.ProductName,
                    GenericName = batch.Product.GenericName,
                    BrandName = batch.Product.BrandName,
                    Barcode = batch.Product.Barcode,
                    BatchNumber = batch.BatchNumber,
                    Quantity = batch.QuantityOnHand,
                    ExpiryDate = batch.ExpiryDate,
                    SellingUnitPrice = batch.SellingUnitPrice,
                    IsOutOfStock = false
                })
                .ToListAsync(cancellationToken));

        // A product with no usable quantity is out of stock, even if its latest
        // batch record remains active with quantity zero after a sale or restock.
        // Use one representative batch for editing; product details still opens
        // correctly when a product has no batch record.
        var outOfStockRows = await lowStockExecutionStrategy.ExecuteAsync(
            () => _dbContext.Products
                .AsNoTracking()
                .Where(product =>
                    product.ProfileId == profileId &&
                    product.IsActive &&
                    !product.Batches.Any(batch =>
                        batch.IsActive &&
                        !batch.IsQuarantined &&
                        batch.QuantityOnHand > 0m))
                .Select(product => new LowStockQueryRow
                {
                    ProductId = product.ProductId,
                    BatchId = product.Batches
                        .OrderByDescending(batch => batch.IsActive)
                        .ThenByDescending(batch => batch.UpdatedAt)
                        .Select(batch => (long?)batch.BatchId)
                        .FirstOrDefault(),
                    CatalogId = product.CatalogId,
                    ProductName = product.ProductName,
                    GenericName = product.GenericName,
                    BrandName = product.BrandName,
                    Barcode = product.Barcode,
                    BatchNumber = product.Batches
                        .OrderByDescending(batch => batch.IsActive)
                        .ThenByDescending(batch => batch.UpdatedAt)
                        .Select(batch => batch.BatchNumber)
                        .FirstOrDefault() ?? string.Empty,
                    Quantity = 0m,
                    ExpiryDate = product.Batches
                        .OrderByDescending(batch => batch.IsActive)
                        .ThenByDescending(batch => batch.UpdatedAt)
                        .Select(batch => (DateOnly?)batch.ExpiryDate)
                        .FirstOrDefault(),
                    SellingUnitPrice = product.Batches
                        .OrderByDescending(batch => batch.IsActive)
                        .ThenByDescending(batch => batch.UpdatedAt)
                        .Select(batch => (decimal?)batch.SellingUnitPrice)
                        .FirstOrDefault() ?? 0m,
                    IsOutOfStock = true
                })
                .ToListAsync(cancellationToken));

        // Out-of-stock products should always be present in Reorder List. The
        // helper stores a zero baseline so a later restock clears them automatically.
        await ReorderListStockSynchronizer.EnsureOutOfStockProductsAreQueuedAsync(
            _dbContext,
            profileId,
            cancellationToken);

        // Load saved reorder entries after auto-queueing so the Low Stock buttons
        // accurately show Remove for out-of-stock products already in that list.
        var savedReorderItems = await _dbContext.ReorderListItems
            .AsNoTracking()
            .Include(item => item.Product)
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);

        var rows = lowStockRows
            .Concat(outOfStockRows)
            .OrderBy(row => row.IsOutOfStock ? 0 : 1)
            .ThenBy(row => row.ProductName)
            .ThenBy(row => row.Quantity)
            .ToList();

        var items = rows.Select(row =>
        {
            var savedReorderItem = savedReorderItems.FirstOrDefault(saved =>
                saved.ProductId == row.ProductId ||
                (!saved.ProductId.HasValue &&
                    ((row.CatalogId.HasValue &&
                        (saved.CatalogId == row.CatalogId ||
                         saved.Product != null && saved.Product.CatalogId == row.CatalogId)) ||
                     (!string.IsNullOrWhiteSpace(row.Barcode) &&
                        ((saved.Barcode != null &&
                          string.Equals(saved.Barcode.Trim(), row.Barcode.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                         (saved.Product?.Barcode != null &&
                          string.Equals(saved.Product.Barcode.Trim(), row.Barcode.Trim(), StringComparison.OrdinalIgnoreCase)))) ||
                     string.Equals(
                         (saved.Product?.ProductName ?? saved.ProductName ?? string.Empty).Trim(),
                         row.ProductName.Trim(),
                         StringComparison.OrdinalIgnoreCase))));

            return new LowStockItemViewModel
            {
                ProductId = row.ProductId,
                BatchId = row.BatchId,
                CatalogId = row.CatalogId,
                ReorderListItemId = savedReorderItem?.ReorderListItemId,
                ProductName = row.ProductName,
                GenericName = row.GenericName,
                BrandName = row.BrandName,
                Barcode = row.Barcode,
                BatchNumber = row.BatchNumber,
                Quantity = row.Quantity,
                ExpiryDate = row.ExpiryDate,
                SellingUnitPrice = row.SellingUnitPrice,
                StockValue = row.Quantity * row.SellingUnitPrice,
                IsOutOfStock = row.IsOutOfStock
            };
        }).ToList();

        var reorderListCount = savedReorderItems.Count;

        return View(new LowStockViewModel
        {
            Count = items.Count,
            ReorderListCount = reorderListCount,
            Items = items
        });
    }

    private sealed class LowStockQueryRow
    {
        public long ProductId { get; init; }
        public long? BatchId { get; init; }
        public long? CatalogId { get; init; }
        public string ProductName { get; init; } = string.Empty;
        public string? GenericName { get; init; }
        public string? BrandName { get; init; }
        public string? Barcode { get; init; }
        public string BatchNumber { get; init; } = string.Empty;
        public decimal Quantity { get; init; }
        public DateOnly? ExpiryDate { get; init; }
        public decimal SellingUnitPrice { get; init; }
        public bool IsOutOfStock { get; init; }
    }
}
