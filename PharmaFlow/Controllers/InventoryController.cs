using System.Diagnostics;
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
public sealed class InventoryController : Controller
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IGlobalProductCatalogService _globalProductCatalogService;
    private readonly ILogger<InventoryController> _logger;

    public InventoryController(
        ApplicationDbContext dbContext,
        IGlobalProductCatalogService globalProductCatalogService,
        ILogger<InventoryController> logger)
    {
        _dbContext = dbContext;
        _globalProductCatalogService = globalProductCatalogService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> SearchProducts(
        string? query,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return RedirectToAction("Login", "Account");

        var normalizedQuery = NormalizeNullableText(query, 100) ?? string.Empty;
        var results = normalizedQuery.Length >= 2
            ? (await _globalProductCatalogService.SearchAsync(normalizedQuery, cancellationToken)).ToList()
            : [];

        // Keep catalogue matches visible even when the medicine is already in stock.
        // The Add action will open the existing product so a new receipt updates it
        // instead of creating a duplicate product master record.
        var profileProducts = await _dbContext.Products
            .AsNoTracking()
            .Where(product => product.ProfileId == profileId)
            .Select(product => new
            {
                product.ProductId,
                product.CatalogId,
                product.Barcode,
                product.ProductName
            })
            .ToListAsync(cancellationToken);


        ViewData["Title"] = "Search Products";
        return View(new InventoryProductSearchViewModel
        {
            Query = normalizedQuery,
            Products = results
                .Select(item =>
                {
                    var nameKey = NormalizeProductKey(item.ProductName);
                    var barcode = item.Barcode?.Trim();
                    var strongMatches = profileProducts
                        .Where(product =>
                            (item.CatalogId.HasValue && product.CatalogId == item.CatalogId) ||
                            (!item.CatalogId.HasValue && !string.IsNullOrWhiteSpace(barcode) &&
                             string.Equals(product.Barcode?.Trim(), barcode, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    var matches = (strongMatches.Count > 0
                            ? strongMatches
                            : profileProducts.Where(product => NormalizeProductKey(product.ProductName) == nameKey).ToList())
                        .Select(product => product.ProductId)
                        .Distinct()
                        .ToList();

                    return new InventoryProductSearchItemViewModel
                    {
                        ExistingProductId = matches.Count == 1 ? matches[0] : null,
                        CatalogId = item.CatalogId,
                        Source = item.Source,
                        ExternalId = item.ExternalId,
                        ProductType = item.ProductType,
                        ProductName = item.ProductName,
                        GenericName = item.GenericName,
                        BrandName = item.BrandName,
                        Manufacturer = item.Manufacturer,
                        DosageForm = item.DosageForm,
                        Strength = item.Strength,
                        PackSize = item.PackSize,
                        Barcode = item.Barcode
                    };
                })
                .ToList()
        });
    }

    [HttpGet]
    public async Task<IActionResult> AddItem(
        long? productId,
        long? catalogId,
        string? source,
        string? externalId,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return RedirectToAction("Login", "Account");

        if (productId.HasValue &&
            (catalogId.HasValue ||
             !string.IsNullOrWhiteSpace(source) ||
             !string.IsNullOrWhiteSpace(externalId)))
            return BadRequest();

        if (catalogId.HasValue &&
            (string.IsNullOrWhiteSpace(source) ||
             string.IsNullOrWhiteSpace(externalId)))
            return BadRequest();

        if (!catalogId.HasValue &&
            string.IsNullOrWhiteSpace(source) != string.IsNullOrWhiteSpace(externalId))
            return BadRequest();

        var model = new InventoryAddItemViewModel
        {
            ExistingProductId = productId,
            CatalogId = catalogId,
            ExternalSource = NormalizeNullableText(source, 50),
            ExternalId = NormalizeNullableText(externalId, 160),
            ExpiryDate = GetIndiaToday().AddYears(2)
        };

        if (productId.HasValue)
        {
            var product = await _dbContext.Products
                .AsNoTracking()
                .Where(p => p.ProductId == productId.Value && p.ProfileId == profileId)
                .Select(p => new
                {
                    p.ProductId,
                    p.ProductName,
                    LatestMrp = p.Batches
                        .OrderByDescending(b => b.UpdatedAt)
                        .Select(b => (decimal?)b.SellingUnitPrice)
                        .FirstOrDefault(),
                    LatestPurchasePrice = p.Batches
                        .OrderByDescending(b => b.UpdatedAt)
                        .Select(b => (decimal?)b.PurchaseUnitPrice)
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (product is null)
                return NotFound();

            model.ProductName = product.ProductName;
            model.Mrp = product.LatestMrp is > 0m ? product.LatestMrp : null;
            model.PurchaseUnitPrice = product.LatestPurchasePrice;
        }
        else if (catalogId.HasValue ||
                 (!string.IsNullOrWhiteSpace(model.ExternalSource) &&
                  !string.IsNullOrWhiteSpace(model.ExternalId)))
        {
            var globalProduct = await _globalProductCatalogService.GetAsync(
                model.ExternalSource ?? string.Empty,
                model.ExternalId ?? string.Empty,
                model.CatalogId,
                cancellationToken);

            if (globalProduct is null)
                return NotFound();

            var profileProducts = await _dbContext.Products
                .Where(p => p.ProfileId == profileId)
                .OrderBy(p => p.ProductId)
                .ToListAsync(cancellationToken);

            var catalogMatches = globalProduct.CatalogId.HasValue
                ? profileProducts.Where(p => p.CatalogId == globalProduct.CatalogId.Value).ToList()
                : [];
            var barcodeMatches = !string.IsNullOrWhiteSpace(globalProduct.Barcode)
                ? profileProducts.Where(p => string.Equals(
                    p.Barcode?.Trim(), globalProduct.Barcode.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
            var nameMatches = profileProducts
                .Where(p => NormalizeProductKey(p.ProductName) == NormalizeProductKey(globalProduct.ProductName))
                .ToList();

            var candidateMatches = catalogMatches.Count > 0
                ? catalogMatches
                : barcodeMatches.Count > 0
                    ? barcodeMatches
                    : nameMatches;

            if (candidateMatches.Count > 1)
                return Conflict("Multiple inventory products match this catalogue item. Open the intended product from Stocks and add stock there.");

            if (candidateMatches.Count == 1)
            {
                var existingProduct = candidateMatches[0];
                var latestBatch = await _dbContext.ProductBatches
                    .AsNoTracking()
                    .Where(b => b.ProductId == existingProduct.ProductId)
                    .OrderByDescending(b => b.UpdatedAt)
                    .Select(b => new
                    {
                        b.SellingUnitPrice,
                        b.PurchaseUnitPrice
                    })
                    .FirstOrDefaultAsync(cancellationToken);

                model.ExistingProductId = existingProduct.ProductId;
                model.CatalogId = null;
                model.ExternalSource = null;
                model.ExternalId = null;
                model.ProductName = existingProduct.ProductName;
                model.Mrp = latestBatch?.SellingUnitPrice is > 0m ? latestBatch.SellingUnitPrice : null;
                model.PurchaseUnitPrice = latestBatch?.PurchaseUnitPrice;
            }
            else
            {
                model.CatalogId = globalProduct.CatalogId;
                model.ExternalSource = globalProduct.Source;
                model.ExternalId = globalProduct.ExternalId;
                model.ProductName = globalProduct.ProductName;
            }
        }

        ViewData["Title"] = "Add Item";
        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddItem(
        InventoryAddItemViewModel model,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        if (model.ExistingProductId.HasValue &&
            (model.CatalogId.HasValue ||
             !string.IsNullOrWhiteSpace(model.ExternalSource) ||
             !string.IsNullOrWhiteSpace(model.ExternalId)))
            return BadRequest();

        var hasGlobalSelection =
            model.CatalogId.HasValue ||
            !string.IsNullOrWhiteSpace(model.ExternalSource) ||
            !string.IsNullOrWhiteSpace(model.ExternalId);

        if (hasGlobalSelection &&
            (!string.IsNullOrWhiteSpace(model.ExternalSource) !=
             !string.IsNullOrWhiteSpace(model.ExternalId)))
            return BadRequest();

        GlobalProductSearchResult? globalProduct = null;
        if (hasGlobalSelection)
        {
            if (string.IsNullOrWhiteSpace(model.ExternalSource) ||
                string.IsNullOrWhiteSpace(model.ExternalId))
                return BadRequest();

            globalProduct = await _globalProductCatalogService.GetAsync(
                model.ExternalSource,
                model.ExternalId,
                model.CatalogId,
                cancellationToken);

            if (globalProduct is null)
                return NotFound();

            model.ProductName = globalProduct.ProductName;
        }
        else
        {
            model.ProductName = NormalizeText(model.ProductName, 200) ?? string.Empty;
        }

        if (model.ExpiryDate == default)
            model.ExpiryDate = GetIndiaToday().AddYears(2);

        if (model.ExpiryDate < GetIndiaToday())
            ModelState.AddModelError(nameof(model.ExpiryDate), "Expiry cannot be earlier than today.");

        if (model.Quantity is null || model.Quantity <= 0m || model.Quantity > 999_999_999m)
            ModelState.AddModelError(nameof(model.Quantity), "Enter a quantity greater than 0.");

        if (model.Mrp is null || model.Mrp <= 0m || model.Mrp > 999_999_999m)
            ModelState.AddModelError(nameof(model.Mrp), "Enter a selling price greater than 0.");

        if (model.PurchaseUnitPrice is < 0m or > 999_999_999m)
            ModelState.AddModelError(nameof(model.PurchaseUnitPrice), "Enter a valid purchase price.");

        model.BatchNumber = NormalizeNullableText(model.BatchNumber, 100);

        if (!ModelState.IsValid)
            return View(model);

        var quantityValue = model.Quantity!.Value;
        var sellingPriceValue = model.Mrp!.Value;

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var now = DateTime.UtcNow;
            var productNameKey = NormalizeProductKey(model.ProductName);
            var profileProducts = await _dbContext.Products
                .Where(p => p.ProfileId == profileId)
                .OrderBy(p => p.ProductId)
                .ToListAsync(cancellationToken);
            var nameMatches = profileProducts
                .Where(p => NormalizeProductKey(p.ProductName) == productNameKey)
                .ToList();

            List<ProductBatch> batchMatches = [];
            if (!string.IsNullOrWhiteSpace(model.BatchNumber))
            {
                var normalizedBatch = model.BatchNumber.Trim().ToUpperInvariant();
                batchMatches = await _dbContext.ProductBatches
                    .Include(batch => batch.Product)
                    .Where(batch =>
                        batch.Product.ProfileId == profileId &&
                        batch.BatchNumber != null &&
                        batch.BatchNumber.Trim().ToUpper() == normalizedBatch)
                    .OrderBy(batch => batch.BatchId)
                    .ToListAsync(cancellationToken);
            }

            var batchProductIds = batchMatches
                .Select(batch => batch.ProductId)
                .Distinct()
                .ToList();

            if (batchProductIds.Count > 1 &&
                !(nameMatches.Count == 1 && batchProductIds.Contains(nameMatches[0].ProductId)))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                ModelState.AddModelError(nameof(model.BatchNumber),
                    "This batch number belongs to multiple products. Enter the matching product name to identify the correct stock item.");
                return View(model);
            }

            Product? explicitProduct = null;
            if (model.ExistingProductId.HasValue)
            {
                explicitProduct = await _dbContext.Products
                    .FirstOrDefaultAsync(p =>
                        p.ProductId == model.ExistingProductId.Value &&
                        p.ProfileId == profileId,
                        cancellationToken);

                if (explicitProduct is null)
                    return NotFound();
            }

            Product? catalogueProduct = null;
            if (globalProduct?.CatalogId is long catalogId)
            {
                var matches = profileProducts
                    .Where(p => p.CatalogId == catalogId)
                    .ToList();
                if (matches.Count > 1)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    ModelState.AddModelError(string.Empty, "Multiple products are linked to this catalogue item. Select the existing product from Stocks.");
                    return View(model);
                }
                catalogueProduct = matches.SingleOrDefault();
            }

            Product? barcodeProduct = null;
            if (globalProduct is not null && !string.IsNullOrWhiteSpace(globalProduct.Barcode))
            {
                var barcode = globalProduct.Barcode.Trim();
                var found = profileProducts.Where(p => string.Equals(
                    p.Barcode?.Trim(), barcode, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count > 1)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    ModelState.AddModelError(string.Empty, "Multiple products use this barcode. Select the intended product from Stocks.");
                    return View(model);
                }
                barcodeProduct = found.SingleOrDefault();
            }

            var batchProductCandidates = nameMatches.Count == 1 &&
                                         batchProductIds.Contains(nameMatches[0].ProductId)
                ? batchMatches.Where(batch => batch.ProductId == nameMatches[0].ProductId).ToList()
                : batchMatches;
            var batchProduct = batchProductCandidates
                .OrderByDescending(batch => batch.UpdatedAt)
                .FirstOrDefault()?.Product;
            Product? nameProduct = null;
            if (nameMatches.Count == 1)
                nameProduct = nameMatches[0];
            else if (nameMatches.Count > 1 && batchProduct is not null &&
                     nameMatches.Any(product => product.ProductId == batchProduct.ProductId))
                nameProduct = batchProduct;
            else if (nameMatches.Count > 1)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                ModelState.AddModelError(nameof(model.ProductName),
                    "Multiple inventory products have this name. Open the correct product from Stocks and add stock there.");
                return View(model);
            }

            var identityCandidates = new[]
                { explicitProduct, catalogueProduct, barcodeProduct, nameProduct, batchProduct }
                .Where(product => product is not null)
                .Cast<Product>()
                .GroupBy(product => product.ProductId)
                .Select(group => group.First())
                .ToList();

            if (identityCandidates.Count > 1)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                ModelState.AddModelError(string.Empty,
                    "The product name, catalogue identity or batch number point to different inventory products. Verify the product and batch details before saving.");
                return View(model);
            }

            var product = identityCandidates.SingleOrDefault();
            if (product is null)
            {
                product = new Product
                {
                    ProfileId = profileId,
                    CatalogId = globalProduct?.CatalogId,
                    ProductName = globalProduct?.ProductName ?? model.ProductName,
                    GenericName = globalProduct?.GenericName,
                    BrandName = globalProduct?.BrandName,
                    DosageForm = globalProduct?.DosageForm,
                    Strength = globalProduct?.Strength,
                    PackSize = globalProduct?.PackSize,
                    Barcode = globalProduct?.Barcode,
                    Manufacturer = globalProduct?.Manufacturer,
                    HsnCode = globalProduct?.HsnCode,
                    GstRate = globalProduct?.GstRate,
                    IsPrescriptionRequired = globalProduct?.IsPrescriptionRequired ?? false,
                    IsActive = true,
                    ReorderLevel = 0m,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _dbContext.Products.Add(product);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            else
            {
                product.IsActive = true;
                product.UpdatedAt = now;

                // Keep pharmacy-entered data intact; fill only missing catalogue metadata.
                if (globalProduct is not null)
                {
                    product.CatalogId ??= globalProduct.CatalogId;
                    product.GenericName ??= globalProduct.GenericName;
                    product.BrandName ??= globalProduct.BrandName;
                    product.DosageForm ??= globalProduct.DosageForm;
                    product.Strength ??= globalProduct.Strength;
                    product.PackSize ??= globalProduct.PackSize;
                    product.Barcode ??= globalProduct.Barcode;
                    product.Manufacturer ??= globalProduct.Manufacturer;
                    product.HsnCode ??= globalProduct.HsnCode;
                    product.GstRate ??= globalProduct.GstRate;
                }
            }

            var existingBatch = batchMatches
                .Where(batch => batch.ProductId == product.ProductId)
                .OrderByDescending(batch => batch.UpdatedAt)
                .FirstOrDefault();
            if (existingBatch is not null && existingBatch.IsQuarantined)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                ModelState.AddModelError(nameof(model.BatchNumber),
                    "This batch is quarantined and cannot receive new stock.");
                return View(model);
            }

            // A new receipt for this medicine means its previous on-hand stock is no
            // longer available. Keep the old batch records for traceability, but mark
            // their quantity as zero. The incoming receipt below becomes current stock.
            var previousStockBatches = await _dbContext.ProductBatches
                .Where(batch =>
                    batch.ProductId == product.ProductId &&
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0)
                .ToListAsync(cancellationToken);

            foreach (var previousBatch in previousStockBatches)
            {
                previousBatch.QuantityOnHand = 0m;
                previousBatch.UpdatedAt = now;
            }

            var batchNumber = model.BatchNumber ??
                $"MANUAL-{now:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..26];

            if (existingBatch is null)
            {
                existingBatch = new ProductBatch
                {
                    ProductId = product.ProductId,
                    BatchNumber = batchNumber,
                    ExpiryDate = model.ExpiryDate,
                    QuantityOnHand = decimal.Round(quantityValue, 2, MidpointRounding.AwayFromZero),
                    PurchaseUnitPrice = decimal.Round(model.PurchaseUnitPrice ?? 0m, 2, MidpointRounding.AwayFromZero),
                    SellingUnitPrice = decimal.Round(sellingPriceValue, 2, MidpointRounding.AwayFromZero),
                    IsQuarantined = false,
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _dbContext.ProductBatches.Add(existingBatch);
            }
            else
            {
                // Batch number is the batch identity. If its expiry or prices changed,
                // replace those details along with the incoming physical quantity.
                existingBatch.BatchNumber = batchNumber;
                existingBatch.ExpiryDate = model.ExpiryDate;
                existingBatch.QuantityOnHand = decimal.Round(quantityValue, 2, MidpointRounding.AwayFromZero);
                if (model.PurchaseUnitPrice.HasValue)
                    existingBatch.PurchaseUnitPrice = decimal.Round(model.PurchaseUnitPrice.Value, 2, MidpointRounding.AwayFromZero);
                existingBatch.SellingUnitPrice = decimal.Round(sellingPriceValue, 2, MidpointRounding.AwayFromZero);
                existingBatch.IsActive = true;
                existingBatch.UpdatedAt = now;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            TempData["InventoryMessage"] = "Stock updated. Previous on-hand stock for this product was marked as sold out and the new stock details were saved.";
            return RedirectToAction(nameof(Index));
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogError(ex, "Failed to add inventory item for profile {ProfileId}.", profileId);
            ModelState.AddModelError(
                string.Empty,
                "The item could not be added. No inventory changes were saved.");
            return View(model);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Details(
        long productId,
        long? batchId,
        string? returnTo,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return RedirectToAction("Login", "Account");

        if (productId <= 0)
            return NotFound();

        // Inventory and Low Stock already provide the exact batch that was clicked.
        // Resolve from ProductBatches first so the edit screen follows the same
        // data path as Expiring Products.
        if (batchId.HasValue && batchId.Value > 0)
        {
            var clickedBatch = await _dbContext.ProductBatches
                .AsNoTracking()
                .Where(b =>
                    b.BatchId == batchId.Value &&
                    b.ProductId == productId &&
                    b.Product.ProfileId == profileId)
                .Select(b => new
                {
                    Product = b.Product,
                    BatchId = b.BatchId
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (clickedBatch is null)
                return NotFound();

            var batches = await _dbContext.ProductBatches
                .AsNoTracking()
                .Where(b => b.ProductId == productId)
                .OrderByDescending(b => b.IsActive)
                .ThenBy(b => b.ExpiryDate)
                .Select(b => new InventoryBatchDetailsViewModel
                {
                    BatchId = b.BatchId,
                    BatchNumber = b.BatchNumber,
                    ManufacturingDate = b.ManufacturingDate,
                    ExpiryDate = b.ExpiryDate,
                    QuantityOnHand = b.QuantityOnHand,
                    PurchaseUnitPrice = b.PurchaseUnitPrice,
                    SellingUnitPrice = b.SellingUnitPrice,
                    SupplierId = b.SupplierId,
                    Location = b.Location,
                    IsQuarantined = b.IsQuarantined,
                    IsActive = b.IsActive
                })
                .ToListAsync(cancellationToken);

            var selectedBatch = batches.FirstOrDefault(b => b.BatchId == clickedBatch.BatchId);

            if (selectedBatch is null)
                return NotFound();

            var product = clickedBatch.Product;
            var distributorName = await GetBatchDistributorNameAsync(
                profileId,
                selectedBatch.BatchId,
                cancellationToken);

            var model = new InventoryProductDetailsViewModel
            {
                ProductId = product.ProductId,
                ProductName = product.ProductName,
                GenericName = product.GenericName,
                BrandName = product.BrandName,
                DosageForm = product.DosageForm,
                Strength = product.Strength,
                PackSize = product.PackSize,
                Barcode = product.Barcode,
                Manufacturer = product.Manufacturer,
                DistributorName = distributorName,
                HsnCode = product.HsnCode,
                GstRate = product.GstRate,
                ReorderLevel = product.ReorderLevel,
                IsPrescriptionRequired = product.IsPrescriptionRequired,
                IsActive = product.IsActive,
                IsBatchContext = true,
                ReturnTo = NormalizeReturnTo(returnTo),
                SelectedBatch = selectedBatch,
                Batches = batches
            };

            ViewData["Title"] = "Product Details";
            return View(model);
        }

        var productOnly = await _dbContext.Products
            .AsNoTracking()
            .Where(p =>
                p.ProductId == productId &&
                p.ProfileId == profileId)
            .SingleOrDefaultAsync(cancellationToken);

        if (productOnly is null)
            return NotFound();

        var productBatches = await _dbContext.ProductBatches
            .AsNoTracking()
            .Where(b => b.ProductId == productId)
            .OrderByDescending(b => b.IsActive)
            .ThenBy(b => b.ExpiryDate)
            .Select(b => new InventoryBatchDetailsViewModel
            {
                BatchId = b.BatchId,
                BatchNumber = b.BatchNumber,
                ManufacturingDate = b.ManufacturingDate,
                ExpiryDate = b.ExpiryDate,
                QuantityOnHand = b.QuantityOnHand,
                PurchaseUnitPrice = b.PurchaseUnitPrice,
                SellingUnitPrice = b.SellingUnitPrice,
                SupplierId = b.SupplierId,
                Location = b.Location,
                IsQuarantined = b.IsQuarantined,
                IsActive = b.IsActive
            })
            .ToListAsync(cancellationToken);

        var fallbackBatch = productBatches.FirstOrDefault(b => b.IsActive && !b.IsQuarantined)
            ?? productBatches.FirstOrDefault(b => b.IsActive)
            ?? productBatches.FirstOrDefault();
        var fallbackDistributorName = fallbackBatch is null
            ? null
            : await GetBatchDistributorNameAsync(
                profileId,
                fallbackBatch.BatchId,
                cancellationToken);

        var fallbackModel = new InventoryProductDetailsViewModel
        {
            ProductId = productOnly.ProductId,
            ProductName = productOnly.ProductName,
            GenericName = productOnly.GenericName,
            BrandName = productOnly.BrandName,
            DosageForm = productOnly.DosageForm,
            Strength = productOnly.Strength,
            PackSize = productOnly.PackSize,
            Barcode = productOnly.Barcode,
            Manufacturer = productOnly.Manufacturer,
            DistributorName = fallbackDistributorName,
            HsnCode = productOnly.HsnCode,
            GstRate = productOnly.GstRate,
            ReorderLevel = productOnly.ReorderLevel,
            IsPrescriptionRequired = productOnly.IsPrescriptionRequired,
            IsActive = productOnly.IsActive,
            IsBatchContext = false,
            ReturnTo = NormalizeReturnTo(returnTo),
            SelectedBatch = fallbackBatch,
            Batches = productBatches
        };

        ViewData["Title"] = "Product Details";
        return View(fallbackModel);
    }
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateDetails(
        long productId,
        long batchId,
        string? productName,
        string? batchNumber,
        decimal quantityOnHand,
        decimal purchaseUnitPrice,
        decimal sellingUnitPrice,
        DateOnly? expiryDate,
        string? manufacturer,
        decimal? gstRate,
        string? barcode,
        string? returnTo,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        if (productId <= 0 || batchId <= 0)
            return NotFound();

        var product = await _dbContext.Products
            .FirstOrDefaultAsync(
                p => p.ProductId == productId &&
                     p.ProfileId == profileId &&
                     p.IsActive,
                cancellationToken);

        if (product is null)
            return NotFound();

        var batch = await _dbContext.ProductBatches
            .FirstOrDefaultAsync(
                b => b.BatchId == batchId &&
                     b.ProductId == productId &&
                     b.Product.IsActive &&
                     b.Product.ProfileId == profileId,
                cancellationToken);

        if (batch is null)
            return NotFound();

        var normalizedName = NormalizeText(productName, 200);
        var normalizedBatch = NormalizeNullableText(batchNumber, 100);
        var normalizedManufacturer = NormalizeNullableText(manufacturer, 200);
        var normalizedBarcode = NormalizeNullableText(barcode, 100);

        if (normalizedName is null)
            ModelState.AddModelError(nameof(productName), "Product name is required.");

        if (expiryDate.HasValue && expiryDate.Value < GetIndiaToday())
            ModelState.AddModelError(nameof(expiryDate), "Expiry date cannot be earlier than today.");

        if (batch.ManufacturingDate.HasValue && expiryDate.HasValue &&
            batch.ManufacturingDate.Value > expiryDate.Value)
            ModelState.AddModelError(nameof(expiryDate), "Expiry date cannot be earlier than the manufacturing date.");

        if (gstRate is < 0m or > 100m)
            ModelState.AddModelError(nameof(gstRate), "GST rate must be between 0 and 100.");

        if (quantityOnHand < 0m || quantityOnHand > 999_999_999m)
            ModelState.AddModelError(nameof(quantityOnHand), "Quantity is invalid.");

        if (purchaseUnitPrice < 0m || purchaseUnitPrice > 999_999_999m ||
            sellingUnitPrice < 0m || sellingUnitPrice > 999_999_999m)
            ModelState.AddModelError(nameof(purchaseUnitPrice), "Price is invalid.");

        if (!ModelState.IsValid)
        {
            TempData["InventoryDetailsError"] = "Please correct the highlighted details.";
            return RedirectToAction(nameof(Details), new { productId, batchId, returnTo = NormalizeReturnTo(returnTo) });
        }

        var duplicateBatch = normalizedBatch is null
            ? await _dbContext.ProductBatches
                .AsNoTracking()
                .AnyAsync(
                    other => other.ProductId == productId &&
                             other.BatchId != batchId &&
                             other.BatchNumber == null &&
                             other.ExpiryDate == expiryDate,
                    cancellationToken)
            : await _dbContext.ProductBatches
                .AsNoTracking()
                .AnyAsync(
                    other => other.ProductId == productId &&
                             other.BatchId != batchId &&
                             other.BatchNumber != null &&
                             other.BatchNumber.ToLower() == normalizedBatch.ToLower(),
                    cancellationToken);

        if (duplicateBatch)
        {
            TempData["InventoryDetailsError"] =
                "Another stock record already uses this batch identity. Open that batch instead of creating a duplicate.";
            return RedirectToAction(nameof(Details), new { productId, batchId, returnTo = NormalizeReturnTo(returnTo) });
        }

        product.ProductName = normalizedName!;
        product.Manufacturer = normalizedManufacturer;
        product.GstRate = gstRate;
        product.Barcode = normalizedBarcode;
        product.UpdatedAt = DateTime.UtcNow;

        batch.BatchNumber = normalizedBatch;
        batch.QuantityOnHand = decimal.Round(quantityOnHand, 2, MidpointRounding.AwayFromZero);
        batch.PurchaseUnitPrice = decimal.Round(purchaseUnitPrice, 2, MidpointRounding.AwayFromZero);
        batch.SellingUnitPrice = decimal.Round(sellingUnitPrice, 2, MidpointRounding.AwayFromZero);
        batch.ExpiryDate = expiryDate;
        batch.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        TempData["InventoryDetailsSuccess"] = "Product details updated successfully.";
        return RedirectToAction(
            nameof(Details),
            new { productId, batchId, returnTo = NormalizeReturnTo(returnTo) });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateProduct(
        long productId,
        string? productName,
        string? genericName,
        string? brandName,
        string? dosageForm,
        string? strength,
        string? packSize,
        string? barcode,
        string? manufacturer,
        string? hsnCode,
        decimal? gstRate,
        decimal reorderLevel,
        bool isPrescriptionRequired,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        var product = await _dbContext.Products
            .FirstOrDefaultAsync(
                p => p.ProductId == productId &&
                     p.ProfileId == profileId &&
                     p.IsActive,
                cancellationToken);

        if (product is null)
            return NotFound();

        var normalizedName = NormalizeText(productName, 200);
        if (normalizedName is null)
            return BadRequest(new { message = "Product name is required." });

        if (gstRate is < 0m or > 100m)
            return BadRequest(new { message = "GST rate must be between 0 and 100." });

        if (reorderLevel < 0m || reorderLevel > 999_999m)
            return BadRequest(new { message = "Reorder level is invalid." });

        product.ProductName = normalizedName;
        product.GenericName = NormalizeNullableText(genericName, 200);
        product.BrandName = NormalizeNullableText(brandName, 200);
        product.DosageForm = NormalizeNullableText(dosageForm, 100);
        product.Strength = NormalizeNullableText(strength, 100);
        product.PackSize = NormalizeNullableText(packSize, 100);
        product.Barcode = NormalizeNullableText(barcode, 100);
        product.Manufacturer = NormalizeNullableText(manufacturer, 200);
        product.HsnCode = NormalizeNullableText(hsnCode, 20);
        product.GstRate = gstRate;
        product.ReorderLevel = decimal.Round(reorderLevel, 2, MidpointRounding.AwayFromZero);
        product.IsPrescriptionRequired = isPrescriptionRequired;
        product.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        TempData["InventoryDetailsSuccess"] = "Product details updated successfully.";
        return RedirectToAction(nameof(Details), new { productId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBatch(
        long productId,
        long batchId,
        string? batchNumber,
        DateOnly? expiryDate,
        DateOnly? manufacturingDate,
        decimal quantityOnHand,
        decimal purchaseUnitPrice,
        decimal sellingUnitPrice,
        long? supplierId,
        string? location,
        bool isQuarantined,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        var batch = await _dbContext.ProductBatches
            .FirstOrDefaultAsync(
                b => b.BatchId == batchId &&
                     b.ProductId == productId &&
                     b.Product.ProfileId == profileId &&
                     b.Product.IsActive,
                cancellationToken);

        if (batch is null)
            return NotFound();

        var normalizedBatch = NormalizeNullableText(batchNumber, 100);

        if (expiryDate.HasValue && expiryDate.Value < GetIndiaToday())
            return BadRequest(new { message = "Expiry date cannot be earlier than today." });

        if (manufacturingDate.HasValue && expiryDate.HasValue &&
            manufacturingDate.Value > expiryDate.Value)
            return BadRequest(new { message = "Manufacturing date cannot be later than expiry date." });

        if (quantityOnHand < 0m || quantityOnHand > 999_999_999m)
            return BadRequest(new { message = "Quantity is invalid." });

        if (purchaseUnitPrice < 0m || purchaseUnitPrice > 999_999_999m ||
            sellingUnitPrice < 0m || sellingUnitPrice > 999_999_999m)
            return BadRequest(new { message = "Price is invalid." });

        var duplicateBatch = normalizedBatch is null
            ? await _dbContext.ProductBatches
                .AsNoTracking()
                .AnyAsync(
                    b => b.ProductId == productId &&
                         b.BatchId != batchId &&
                         b.BatchNumber == null &&
                         b.ExpiryDate == expiryDate,
                    cancellationToken)
            : await _dbContext.ProductBatches
                .AsNoTracking()
                .AnyAsync(
                    b => b.ProductId == productId &&
                         b.BatchId != batchId &&
                         b.BatchNumber != null &&
                         b.BatchNumber.ToLower() == normalizedBatch.ToLower(),
                    cancellationToken);

        if (duplicateBatch)
            return BadRequest(new { message = "Another batch with this batch number already exists for this product." });

        batch.BatchNumber = normalizedBatch;
        batch.ExpiryDate = expiryDate;
        batch.ManufacturingDate = manufacturingDate;
        batch.QuantityOnHand = decimal.Round(quantityOnHand, 2, MidpointRounding.AwayFromZero);
        batch.PurchaseUnitPrice = decimal.Round(purchaseUnitPrice, 2, MidpointRounding.AwayFromZero);
        batch.SellingUnitPrice = decimal.Round(sellingUnitPrice, 2, MidpointRounding.AwayFromZero);
        batch.SupplierId = supplierId;
        batch.Location = NormalizeNullableText(location, 120);
        batch.IsQuarantined = isQuarantined;
        batch.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        TempData["InventoryDetailsSuccess"] = "Batch details updated successfully.";
        return RedirectToAction(nameof(Details), new { productId, batchId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveProduct(
        long productId,
        long? batchId,
        string? returnTo,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        var product = await _dbContext.Products
            .FirstOrDefaultAsync(
                p => p.ProductId == productId &&
                     p.ProfileId == profileId &&
                     p.IsActive,
                cancellationToken);

        if (product is null)
            return NotFound();

        var now = DateTime.UtcNow;

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (batchId.HasValue)
            {
                var batch = await _dbContext.ProductBatches
                    .FirstOrDefaultAsync(
                        b => b.BatchId == batchId.Value &&
                             b.ProductId == productId &&
                             b.Product.ProfileId == profileId &&
                             b.IsActive,
                        cancellationToken);

                if (batch is null)
                    return NotFound();

                // Removing stock from an inventory/expiry/low-stock card is batch-specific.
                // Clear the quantity as well as IsActive so the returned stock cannot
                // accidentally reappear if the batch is reactivated later.
                batch.QuantityOnHand = 0m;
                batch.IsActive = false;
                batch.UpdatedAt = now;

                await _dbContext.SaveChangesAsync(cancellationToken);

                var hasUsableStock = await _dbContext.ProductBatches
                    .AsNoTracking()
                    .AnyAsync(
                        b => b.ProductId == productId &&
                             b.IsActive &&
                             !b.IsQuarantined &&
                             b.QuantityOnHand > 0,
                        cancellationToken);

                if (!hasUsableStock)
                {
                    product.IsActive = false;
                    product.UpdatedAt = now;
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);

                TempData["InventoryMessage"] = "Batch removed from stock successfully.";
                return RedirectToInventorySource(returnTo);
            }

            // No batch was supplied: keep the existing product-level removal behaviour.
            product.IsActive = false;
            product.UpdatedAt = now;

            await _dbContext.ProductBatches
                .Where(b => b.ProductId == productId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(b => b.IsActive, false)
                    .SetProperty(b => b.QuantityOnHand, 0m)
                    .SetProperty(b => b.UpdatedAt, now),
                    cancellationToken);

            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            TempData["InventoryMessage"] = "Product removed from stock successfully.";
            return RedirectToInventorySource(returnTo);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogError(ex, "Failed to remove stock for product {ProductId}, batch {BatchId}, profile {ProfileId}.", productId, batchId, profileId);
            TempData["InventoryDetailsError"] = "The stock could not be removed. No inventory changes were saved.";
            return RedirectToAction(nameof(Details), new { productId, batchId, returnTo = NormalizeReturnTo(returnTo) });
        }
    }

    private async Task<string?> GetBatchDistributorNameAsync(
        long profileId,
        long batchId,
        CancellationToken cancellationToken)
    {
        return await _dbContext.InvoiceImportItems
            .AsNoTracking()
            .Where(item =>
                item.SavedBatchId == batchId &&
                item.ValidationStatus == "saved" &&
                item.Import.ProfileId == profileId &&
                item.Import.Status == "saved" &&
                item.Import.DistributorName != null &&
                item.Import.DistributorName != "")
            .OrderByDescending(item => item.Import.UpdatedAt)
            .ThenByDescending(item => item.UpdatedAt)
            .Select(item => item.Import.DistributorName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static string NormalizeReturnTo(string? returnTo) =>
        returnTo?.Trim().ToLowerInvariant() switch
        {
            "expiry" => "expiry",
            "low-stock" => "low-stock",
            "inventory" => "inventory",
            _ => string.Empty
        };

    private IActionResult RedirectToInventorySource(string? returnTo) =>
        NormalizeReturnTo(returnTo) switch
        {
            "expiry" => RedirectToAction("Index", "ExpiryProducts"),
            "low-stock" => RedirectToAction("Index", "LowStock"),
            "inventory" => RedirectToAction("Index", "Inventory"),
            _ => RedirectToAction(nameof(Index))
        };

    private static string? NormalizeText(string? value, int maxLength) =>
        NormalizeNullableText(value, maxLength);

    private static string NormalizeProductKey(string? value) =>
        System.Text.RegularExpressions.Regex.Replace(
            (value ?? string.Empty).Trim().ToUpperInvariant(),
            @"\s+",
            " ");

    private static string? NormalizeNullableText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = string.Join(
            " ",
            value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength].Trim();
    }

    private static DateOnly GetIndiaToday() =>
        DateOnly.FromDateTime(
            DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);

    private bool TryGetProfileId(out long profileId) =>
        long.TryParse(HttpContext.Session.GetString("ProfileId"), out profileId);

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var totalStopwatch = Stopwatch.StartNew();

        if (!long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
            return RedirectToAction("Login", "Account");

        var today = GetIndiaToday();

        // Inventory listing is read-only; use a bounded PostgreSQL retry strategy
        // so transient connection failures do not render the page unusable.
        var inventoryExecutionStrategy = new NpgsqlRetryingExecutionStrategy(
            _dbContext,
            maxRetryCount: 3);

        var batchQueryStopwatch = Stopwatch.StartNew();
        var rows = await inventoryExecutionStrategy.ExecuteAsync(
            () => _dbContext.ProductBatches
                .AsNoTracking()
                .Where(batch =>
                    batch.Product.ProfileId == profileId &&
                    batch.Product.IsActive &&
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0)
                .OrderBy(batch => batch.Product.ProductName)
                .ThenBy(batch => batch.ExpiryDate)
                .Select(batch => new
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
                    ReorderLevel = batch.Product.ReorderLevel,
                    ExpiryDate = batch.ExpiryDate,
                    SellingUnitPrice = batch.SellingUnitPrice
                })
                .ToListAsync(cancellationToken));
        batchQueryStopwatch.Stop();

        var reorderQueryStopwatch = Stopwatch.StartNew();
        var savedReorderItems = await _dbContext.ReorderListItems
            .AsNoTracking()
            .Include(item => item.Product)
            .Where(item => item.ProfileId == profileId)
            .ToListAsync(cancellationToken);
        reorderQueryStopwatch.Stop();

        var mappingStopwatch = Stopwatch.StartNew();
        var items = rows.Select(row =>
        {
            var daysLeft = row.ExpiryDate.HasValue
                ? row.ExpiryDate.Value.DayNumber - today.DayNumber
                : (int?)null;
            var isLowStock = row.Quantity < 3;
            var isExpiring = daysLeft is >= 0 and <= 90;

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

            return new InventoryItemViewModel
            {
                ProductId = row.ProductId,
                BatchId = row.BatchId,
                ReorderListItemId = savedReorderItem?.ReorderListItemId,
                ProductName = row.ProductName,
                GenericName = row.GenericName,
                BrandName = row.BrandName,
                Barcode = row.Barcode,
                BatchNumber = row.BatchNumber,
                Quantity = row.Quantity,
                ReorderLevel = row.ReorderLevel,
                ExpiryDate = row.ExpiryDate,
                DaysLeft = daysLeft,
                SellingUnitPrice = row.SellingUnitPrice,
                StockValue = row.Quantity * row.SellingUnitPrice,
                IsLowStock = isLowStock,
                IsExpiring = isExpiring
            };
        }).ToList();

        mappingStopwatch.Stop();
        totalStopwatch.Stop();

        Response.Headers.Append(
            "Server-Timing",
            $"inventory_batches;dur={batchQueryStopwatch.Elapsed.TotalMilliseconds:0.0}, " +
            $"inventory_reorder;dur={reorderQueryStopwatch.Elapsed.TotalMilliseconds:0.0}, " +
            $"inventory_mapping;dur={mappingStopwatch.Elapsed.TotalMilliseconds:0.0}, " +
            $"inventory_total;dur={totalStopwatch.Elapsed.TotalMilliseconds:0.0}");

        _logger.LogInformation(
            "Inventory page timing for profile {ProfileId}: batches {BatchCount} in {BatchQueryMs} ms; " +
            "reorder rows {ReorderCount} in {ReorderQueryMs} ms; mapping {MappingMs} ms; total {TotalMs} ms.",
            profileId,
            rows.Count,
            batchQueryStopwatch.Elapsed.TotalMilliseconds,
            savedReorderItems.Count,
            reorderQueryStopwatch.Elapsed.TotalMilliseconds,
            mappingStopwatch.Elapsed.TotalMilliseconds,
            totalStopwatch.Elapsed.TotalMilliseconds);

        return View(new InventoryViewModel
        {
            AllCount = items.Count,
            LowStockCount = items.Count(item => item.IsLowStock),
            ExpiringCount = items.Count(item => item.IsExpiring),
            TotalInventoryValue = items.Sum(item => item.StockValue),
            ReorderListCount = savedReorderItems.Count,
            Items = items
        });
    }
}
