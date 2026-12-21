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
        CancellationToken cancellationToken)
    {
        var data = await LoadExpiryDataAsync(cancellationToken);

        var normalizedSearch = search?.Trim() ?? string.Empty;
        var normalizedFilter = (filter ?? "all").Trim().ToLowerInvariant();

        IEnumerable<ExpiryProductItemViewModel> products = data.AtRiskProducts;

        if (normalizedFilter == "critical")
        {
            products = products.Where(item => item.DaysLeft >= 0 && item.DaysLeft <= 30);
        }
        else if (normalizedFilter == "upcoming")
        {
            products = products.Where(item => item.DaysLeft > 30 && item.DaysLeft <= 60);
        }
        else if (normalizedFilter == "expired")
        {
            products = products.Where(item => item.DaysLeft < 0);
        }

        if (!string.IsNullOrWhiteSpace(normalizedSearch))
        {
            products = products.Where(item =>
                item.ProductName.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase) ||
                item.BatchNumber.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));
        }

        return View(new ExpiringProductsViewModel
        {
            CriticalCount = data.CriticalCount,
            UpcomingCount = data.UpcomingCount,
            ExpiredCount = data.ExpiredCount,
            AllCount = data.AllCount,
            AtRiskValue = data.AtRiskValue,
            Products = products.ToList(),
            ViewMode = normalizedFilter,
            SearchTerm = normalizedSearch
        });
    }

    [HttpGet]
    public async Task<IActionResult> Critical(CancellationToken cancellationToken)
    {
        var data = await LoadExpiryDataAsync(cancellationToken);

        return View("Products", new ExpiringProductsViewModel
        {
            CriticalCount = data.CriticalCount,
            UpcomingCount = data.UpcomingCount,
            AtRiskValue = data.AtRiskValue,
            Products = data.CriticalProducts,
            ViewMode = "critical"
        });
    }

    [HttpGet]
    public async Task<IActionResult> Upcoming(CancellationToken cancellationToken)
    {
        var data = await LoadExpiryDataAsync(cancellationToken);

        return View("Products", new ExpiringProductsViewModel
        {
            CriticalCount = data.CriticalCount,
            UpcomingCount = data.UpcomingCount,
            AtRiskValue = data.AtRiskValue,
            Products = data.UpcomingProducts,
            ViewMode = "upcoming"
        });
    }

    private async Task<ExpiryData> LoadExpiryDataAsync(CancellationToken cancellationToken)
    {
        var profileIdValue = HttpContext.Session.GetString("ProfileId");
        if (!long.TryParse(profileIdValue, out var profileId))
            return new ExpiryData();

        var today = DateOnly.FromDateTime(
        DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var ninetyDaysFromToday = today.AddDays(90);

        var rows = await _dbContext.ProductBatches
            .AsNoTracking()
            .Where(batch =>
                batch.Product.ProfileId == profileId &&
                batch.Product.IsActive &&
                batch.IsActive &&
                !batch.IsQuarantined &&
                batch.QuantityOnHand > 0 &&
                batch.ExpiryDate.HasValue &&
                batch.ExpiryDate.Value <= ninetyDaysFromToday)
            .OrderBy(batch => batch.ExpiryDate)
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

        var expiryItems = rows
            .Select(row => new ExpiryProductItemViewModel
            {
                ProductId = row.ProductId,
                BatchId = row.BatchId,
                ProductName = row.ProductName,
                BatchNumber = row.BatchNumber ?? string.Empty,
                ExpiryDate = row.ExpiryDate!.Value,
                DaysLeft = row.ExpiryDate.Value.DayNumber - today.DayNumber,
                Quantity = row.Quantity,
                PurchaseUnitPrice = row.PurchaseUnitPrice,
                TotalValue = row.Quantity *
                    (row.PurchaseUnitPrice > 0m ? row.PurchaseUnitPrice : row.Mrp)
            })
            .ToList();

        var critical = expiryItems
            .Where(row => row.DaysLeft >= 0 && row.DaysLeft <= 30)
            .ToList();

        var upcoming = expiryItems
            .Where(row => row.DaysLeft > 30 && row.DaysLeft <= 60)
            .ToList();

        var expired = expiryItems
            .Where(row => row.DaysLeft < 0)
            .ToList();

        return new ExpiryData
        {
            CriticalCount = critical.Count,
            UpcomingCount = upcoming.Count,
            ExpiredCount = expired.Count,
            AllCount = expiryItems.Count,
            AtRiskValue = expiryItems
                .Where(row => row.DaysLeft >= 0 && row.DaysLeft <= 90)
                .Sum(row => row.TotalValue),
            CriticalProducts = critical,
            UpcomingProducts = upcoming,
            AtRiskProducts = expiryItems
        };
    }

    private sealed class ExpiryData
    {
        public int CriticalCount { get; init; }
        public int UpcomingCount { get; init; }
        public int ExpiredCount { get; init; }
        public int AllCount { get; init; }
        public decimal AtRiskValue { get; init; }
        public IReadOnlyList<ExpiryProductItemViewModel> CriticalProducts { get; init; } = Array.Empty<ExpiryProductItemViewModel>();
        public IReadOnlyList<ExpiryProductItemViewModel> UpcomingProducts { get; init; } = Array.Empty<ExpiryProductItemViewModel>();
        public IReadOnlyList<ExpiryProductItemViewModel> AtRiskProducts { get; init; } = Array.Empty<ExpiryProductItemViewModel>();
    }
}
