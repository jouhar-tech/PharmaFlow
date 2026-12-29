using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class ExpiryProductsController : Controller
{
    private readonly ApplicationDbContext _dbContext;

    public ExpiryProductsController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? search,
        string? filter,
        CancellationToken cancellationToken, [FromQuery(Name = "pg")] int page = 1)
    {
        if (page < 1 || page > int.MaxValue / 50) return BadRequest();
        var mode = filter?.Trim().ToLowerInvariant();
        if (mode is not ("critical" or "upcoming" or "expired")) mode = "all";
        var term = search?.Trim().ToLowerInvariant() ?? "";
        var profileIdValue = HttpContext.Session.GetString("ProfileId");
        if (!long.TryParse(profileIdValue, out var profileId))
            return Unauthorized();

        var today = DateOnly.FromDateTime(
        DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var ninetyDaysFromToday = today.AddDays(90);

        var stock = _dbContext.ProductBatches
            .AsNoTracking()
            .Where(batch =>
                batch.Product.ProfileId == profileId &&
                batch.Product.IsActive &&
                batch.IsActive &&
                !batch.IsQuarantined &&
                batch.QuantityOnHand > 0 &&
                batch.ExpiryDate <= ninetyDaysFromToday);
        var criticalEnd = today.AddDays(30);
        var upcomingEnd = today.AddDays(60);
        var totals = await stock.GroupBy(b => 1).Select(g => new
        {
            All = g.Count(),
            Critical = g.Count(b => b.ExpiryDate >= today && b.ExpiryDate <= criticalEnd),
            Upcoming = g.Count(b => b.ExpiryDate > criticalEnd && b.ExpiryDate <= upcomingEnd),
            Expired = g.Count(b => b.ExpiryDate < today),
            Value = g.Sum(b => b.ExpiryDate < today ? 0m : b.QuantityOnHand *
                (b.PurchaseUnitPrice > 0m ? b.PurchaseUnitPrice : b.SellingUnitPrice))
        }).SingleOrDefaultAsync(cancellationToken);

        var matches = mode switch
        {
            "critical" => stock.Where(b => b.ExpiryDate >= today && b.ExpiryDate <= criticalEnd),
            "upcoming" => stock.Where(b => b.ExpiryDate > criticalEnd && b.ExpiryDate <= upcomingEnd),
            "expired" => stock.Where(b => b.ExpiryDate < today),
            _ => stock
        };
        if (term.Length > 0)
            matches = matches.Where(b => b.Product.ProductName.ToLower().Contains(term)
                || b.BatchNumber.ToLower().Contains(term));

        var rows = await matches.OrderBy(b => b.ExpiryDate).ThenBy(b => b.BatchId)
            .Skip((page - 1) * 50).Take(51)
            .Select(batch => new
            {
                ProductId = batch.ProductId,
                BatchId = batch.BatchId,
                ProductName = batch.Product.ProductName,
                BatchNumber = batch.BatchNumber,
                ExpiryDate = batch.ExpiryDate,
                Quantity = batch.QuantityOnHand,
                PurchaseUnitPrice = batch.PurchaseUnitPrice,
                Mrp = batch.SellingUnitPrice
            })
            .ToListAsync(cancellationToken);

        var expiryItems = rows.Take(50)
            .Select(row => new ExpiryProductItemViewModel
            {
                ProductId = row.ProductId,
                BatchId = row.BatchId,
                ProductName = row.ProductName,
                BatchNumber = row.BatchNumber,
                ExpiryDate = row.ExpiryDate,
                DaysLeft = row.ExpiryDate.DayNumber - today.DayNumber,
                Quantity = row.Quantity,
                PurchaseUnitPrice = row.PurchaseUnitPrice,
                TotalValue = row.Quantity *
                    (row.PurchaseUnitPrice > 0m ? row.PurchaseUnitPrice : row.Mrp)
            })
            .ToList();

        return View("Index", new ExpiringProductsViewModel
        {
            CriticalCount = totals?.Critical ?? 0,
            UpcomingCount = totals?.Upcoming ?? 0,
            ExpiredCount = totals?.Expired ?? 0,
            AllCount = totals?.All ?? 0,
            AtRiskValue = totals?.Value ?? 0m,
            Products = expiryItems,
            ViewMode = mode,
            SearchTerm = search?.Trim() ?? "",
            PageNumber = page,
            HasNext = rows.Count > 50
        });
    }

    [HttpGet]
    public IActionResult Critical() => RedirectToAction(nameof(Index), new { filter = "critical" });

    [HttpGet]
    public IActionResult Upcoming() => RedirectToAction(nameof(Index), new { filter = "upcoming" });
}
