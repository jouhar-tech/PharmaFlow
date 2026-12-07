using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models;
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

        // Low-stock listing is read-only; use a bounded PostgreSQL retry strategy
        // so transient connection failures do not render the page unusable.
        var lowStockExecutionStrategy = new NpgsqlRetryingExecutionStrategy(
            _dbContext,
            maxRetryCount: 3);

        var rows = await lowStockExecutionStrategy.ExecuteAsync(
            () => _dbContext.ProductBatches
                .AsNoTracking()
                .Where(batch =>
                    batch.Product.ProfileId == profileId &&
                    batch.Product.IsActive &&
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0)
                .OrderBy(batch => batch.Product.ProductName)
                .ThenBy(batch => batch.QuantityOnHand)
                .ThenBy(batch => batch.ExpiryDate)
                .Select(batch => new
                {
                    ProductId = batch.ProductId,
                    BatchId = batch.BatchId,
                    CatalogId = batch.Product.CatalogId,
                    ProductName = batch.Product.ProductName,
                    GenericName = batch.Product.GenericName,
                    BrandName = batch.Product.BrandName,
                    DosageForm = batch.Product.DosageForm,
                    Strength = batch.Product.Strength,
                    PackSize = batch.Product.PackSize,
                    Barcode = batch.Product.Barcode,
                    BatchNumber = batch.BatchNumber,
                    Quantity = batch.QuantityOnHand,
                    ExpiryDate = batch.ExpiryDate,
                    SellingUnitPrice = batch.SellingUnitPrice
                })
                .ToListAsync(cancellationToken));

        // Load this pharmacy's saved reorder entries so the button state survives
        // navigation away from Low Stock and back again.
        var savedReorderItems = await _dbContext.ReorderListItems
            .AsNoTracking()
            .Include(item => item.Product)
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);

        var items = rows
            .GroupBy(row => InventoryStockGrouping.CreateBatchGroupKey(
                InventoryStockGrouping.CreateProductIdentityKey(
                    row.CatalogId,
                    row.Barcode,
                    row.ProductName,
                    row.GenericName,
                    row.BrandName,
                    row.DosageForm,
                    row.Strength,
                    row.PackSize),
                row.BatchNumber,
                row.ExpiryDate,
                row.SellingUnitPrice,
                row.BatchId))
            .Select(group =>
            {
                var row = group.First();
                var quantity = group.Sum(item => item.Quantity);
                var productIds = group.Select(item => item.ProductId).ToHashSet();
                var productIdentityKey = InventoryStockGrouping.CreateProductIdentityKey(
                    row.CatalogId,
                    row.Barcode,
                    row.ProductName,
                    row.GenericName,
                    row.BrandName,
                    row.DosageForm,
                    row.Strength,
                    row.PackSize);

                var savedReorderItem = savedReorderItems.FirstOrDefault(saved =>
                    (saved.ProductId.HasValue && productIds.Contains(saved.ProductId.Value)) ||
                    InventoryStockGrouping.CreateProductIdentityKey(
                        saved.CatalogId ?? saved.Product?.CatalogId,
                        saved.Barcode ?? saved.Product?.Barcode,
                        saved.Product?.ProductName ?? saved.ProductName,
                        saved.Product?.GenericName ?? saved.GenericName,
                        saved.Product?.BrandName ?? saved.BrandName,
                        saved.Product?.DosageForm,
                        saved.Product?.Strength,
                        saved.Product?.PackSize) == productIdentityKey);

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
                    Quantity = quantity,
                    ExpiryDate = row.ExpiryDate,
                    SellingUnitPrice = row.SellingUnitPrice,
                    StockValue = group.Sum(item => item.Quantity * item.SellingUnitPrice),
                    SourceEntryCount = group.Count()
                };
            })
            .Where(item => item.Quantity < 3m)
            .OrderBy(item => item.ProductName)
            .ThenBy(item => item.Quantity)
            .ThenBy(item => item.ExpiryDate)
            .ToList();

        var reorderListCount = savedReorderItems.Count;

        return View(new LowStockViewModel
        {
            Count = items.Count,
            ReorderListCount = reorderListCount,
            Items = items
        });
    }
}
