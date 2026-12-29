using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class SlowMovingController : Controller
{
    private readonly ApplicationDbContext _dbContext;

    public SlowMovingController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        if (!long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
            return RedirectToAction("Login", "Account");

        var indiaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");

        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, indiaTimeZone));

        var oneMonthCutoffDate = today.AddMonths(-1);
        var twoMonthCutoffDate = today.AddMonths(-2);
        var fourMonthCutoffDate = today.AddMonths(-4);
        var oneYearCutoffDate = today.AddYears(-1);

        // A product is slow-moving only after one month without activity. A completed
        // sale and a stock/batch update both count as activity. This is important for
        // pharmacies that do not create a bill for every walk-in customer.
        var rows = await _dbContext.Products
            .AsNoTracking()
            .Where(product =>
                product.ProfileId == profileId &&
                product.IsActive &&
                product.Batches.Any(batch =>
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.ExpiryDate >= today &&
                    batch.QuantityOnHand > 0))
            .Select(product => new
            {
                product.ProductId,
                product.ProductName,
                product.GenericName,
                product.BrandName,
                product.Barcode,
                AddedToInventoryAt = product.CreatedAt,
                // Only an active, non-quarantined batch with positive stock
                // represents renewed inventory activity. Empty or historical
                // batches must not hide the remaining product from this list.
                LatestBatchActivityAt = product.Batches
                    .Where(batch =>
                        batch.IsActive &&
                        !batch.IsQuarantined &&
                        batch.ExpiryDate >= today &&
                        batch.QuantityOnHand > 0m)
                    .Select(batch => (DateTime?)batch.UpdatedAt)
                    .Max(),
                Quantity = product.Batches
                    .Where(batch =>
                        batch.IsActive &&
                        !batch.IsQuarantined &&
                        batch.ExpiryDate >= today &&
                        batch.QuantityOnHand > 0)
                    .Sum(batch => (decimal?)batch.QuantityOnHand) ?? 0m,
                BatchCount = product.Batches.Count(batch =>
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.ExpiryDate >= today &&
                    batch.QuantityOnHand > 0),
                StockValue = product.Batches
                    .Where(batch =>
                        batch.IsActive &&
                        !batch.IsQuarantined &&
                        batch.ExpiryDate >= today &&
                        batch.QuantityOnHand > 0)
                    .Sum(batch => (decimal?)(batch.QuantityOnHand * batch.PurchaseUnitPrice)) ?? 0m,
                LastSoldAt = _dbContext.SalesBillItems
                    .Where(item =>
                        item.ProductId == product.ProductId &&
                        item.Bill.ProfileId == profileId &&
                        item.Bill.Status == "Completed")
                    .Select(item => (DateTime?)item.Bill.CreatedAt)
                    .Max()
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(row =>
        {
            var latestActivityUtc = row.AddedToInventoryAt;

            if (row.LatestBatchActivityAt.HasValue &&
                row.LatestBatchActivityAt.Value > latestActivityUtc)
            {
                latestActivityUtc = row.LatestBatchActivityAt.Value;
            }

            if (row.LastSoldAt.HasValue && row.LastSoldAt.Value > latestActivityUtc)
                latestActivityUtc = row.LastSoldAt.Value;

            var addedDate = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(row.AddedToInventoryAt, DateTimeKind.Utc),
                    indiaTimeZone));
            var lastActivityIndia = TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(latestActivityUtc, DateTimeKind.Utc),
                indiaTimeZone);
            var lastActivityDate = DateOnly.FromDateTime(lastActivityIndia);

            return new SlowMovingProductItemViewModel
            {
                ProductId = row.ProductId,
                ProductName = row.ProductName,
                GenericName = row.GenericName,
                BrandName = row.BrandName,
                Barcode = row.Barcode,
                Quantity = row.Quantity,
                BatchCount = row.BatchCount,
                StockValue = row.StockValue,
                AddedToInventoryDate = addedDate,
                DaysInInventory = Math.Max(0, today.DayNumber - addedDate.DayNumber),
                LastActivityDate = lastActivityDate,
                DaysSinceActivity = Math.Max(0, today.DayNumber - lastActivityDate.DayNumber)
            };
        })
        .Where(item => item.LastActivityDate <= oneMonthCutoffDate)
        .OrderBy(item => item.LastActivityDate)
        .ThenBy(item => item.ProductName)
        .ToList();

        return View(new SlowMovingViewModel
        {
            Today = today,
            OneMonthCutoffDate = oneMonthCutoffDate,
            TwoMonthCutoffDate = twoMonthCutoffDate,
            FourMonthCutoffDate = fourMonthCutoffDate,
            OneYearCutoffDate = oneYearCutoffDate,
            AllCount = items.Count,
            TwoMonthCount = items.Count(item =>
                item.LastActivityDate > twoMonthCutoffDate &&
                item.LastActivityDate <= oneMonthCutoffDate),
            FourMonthCount = items.Count(item =>
                item.LastActivityDate > fourMonthCutoffDate &&
                item.LastActivityDate <= twoMonthCutoffDate),
            OneYearCount = items.Count(item =>
                item.LastActivityDate > oneYearCutoffDate &&
                item.LastActivityDate <= fourMonthCutoffDate),
            TotalStuckAmount = items.Sum(item => item.StockValue),
            Items = items
        });
    }
}
