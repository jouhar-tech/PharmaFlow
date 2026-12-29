using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class ReportsController : Controller
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);

    private readonly ApplicationDbContext _dbContext;

    public ReportsController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string period = "7 days",
        DateTime? startDate = null,
        DateTime? endDate = null,
        CancellationToken cancellationToken = default, bool print = false)
    {
        if (!long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
            return RedirectToAction("Login", "Account");

        if (string.Equals(HttpContext.Session.GetString("UserRole"), "Staff", StringComparison.OrdinalIgnoreCase))
            return RedirectToAction("Index", "Home");

        var allowedPeriods = new[] { "Today", "7 days", "30 days", "All time", "Custom" };
        if (!allowedPeriods.Contains(period, StringComparer.OrdinalIgnoreCase))
            period = "7 days";

        var todayIndia = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, IndiaTimeZone));
        var (rangeStartUtc, rangeEndUtc) = ResolveRange(
            period,
            todayIndia,
            startDate,
            endDate);

        var bills = _dbContext.SalesBills
            .AsNoTracking()
            .Where(b =>
                b.ProfileId == profileId &&
                b.Status == "Completed");

        if (rangeStartUtc.HasValue)
            bills = bills.Where(b => b.CreatedAt >= rangeStartUtc.Value);

        if (rangeEndUtc.HasValue)
            bills = bills.Where(b => b.CreatedAt < rangeEndUtc.Value);

        var totals = await bills.GroupBy(b => 1).Select(g => new
        {
            Count = g.Count(),
            Sales = g.Sum(b => b.TotalAmount),
            Cash = g.Sum(b => b.PaymentMethod == "Cash" ? b.TotalAmount : 0m),
            Upi = g.Sum(b => b.PaymentMethod == "UPI" ? b.TotalAmount : 0m)
        }).SingleOrDefaultAsync(cancellationToken);
        var items = bills.SelectMany(b => b.Items);
        var lineTotals = await items.GroupBy(i => 1).Select(g => new
        {
            Mrp = g.Sum(i => i.Mrp * i.Quantity),
            Profit = g.Sum(i => i.LineTotal - i.PurchaseUnitPrice * i.Quantity)
        }).SingleOrDefaultAsync(cancellationToken);
        var cashSales = totals?.Cash ?? 0m;
        var upiSales = totals?.Upi ?? 0m;
        var cashUpiTotal = cashSales + upiSales;

        var topSellers = await items
            .GroupBy(i => i.ProductName.ToLower())
            .Select(group => new TopSellerViewModel
            {
                ProductName = group.Min(i => i.ProductName)!,
                QuantitySold = group.Sum(i => i.Quantity),
                Revenue = group.Sum(i => i.LineTotal),
                Mrp = group.Sum(i => i.Mrp * i.Quantity),
                Cost = group.Sum(i => i.PurchaseUnitPrice * i.Quantity),
                Profit = group.Sum(i => i.LineTotal - (i.PurchaseUnitPrice * i.Quantity))
            })
            .OrderByDescending(x => x.Revenue)
            .ThenBy(x => x.ProductName)
            .Take(10)
            .ToListAsync(cancellationToken);

        // The dashboard only needs aggregates. Stream detail lines on explicit export.
        var salesRows = items.OrderByDescending(i => i.Bill.CreatedAt)
            .ThenBy(i => i.Bill.BillNumber).ThenBy(i => i.BillItemId)
            .Select(i => new SalesReportRowViewModel
            {
                BillNumber = i.Bill.BillNumber,
                DateTime = new DateTimeOffset(i.Bill.CreatedAt, TimeSpan.Zero),
                ProductName = i.ProductName,
                BatchNumber = i.BatchNumber,
                Quantity = i.Quantity,
                PaymentMode = i.Bill.PaymentMethod,
                TotalAmount = i.LineTotal,
                NetProfit = i.LineTotal - i.PurchaseUnitPrice * i.Quantity
            });

        return View(print ? "Print" : "Index", new ReportsViewModel
        {
            SelectedPeriod = period,
            StartDate = startDate?.Date,
            EndDate = endDate?.Date,
            TotalSalesAmount = totals?.Sales ?? 0m,
            Profit = lineTotals?.Profit ?? 0m,
            BillCount = totals?.Count ?? 0,
            TotalMrp = lineTotals?.Mrp ?? 0m,
            CashPercentage = cashUpiTotal > 0m ? decimal.Round(cashSales / cashUpiTotal * 100m, 1) : 0m,
            UpiPercentage = cashUpiTotal > 0m ? decimal.Round(upiSales / cashUpiTotal * 100m, 1) : 0m,
            TopSellers = topSellers,
            SalesRows = salesRows.AsAsyncEnumerable()
        });
    }

    private static (DateTime? StartUtc, DateTime? EndUtc) ResolveRange(
        string period,
        DateOnly todayIndia,
        DateTime? startDate,
        DateTime? endDate)
    {
        DateOnly? startDateIndia = null;
        DateOnly? endDateIndiaExclusive = null;

        switch (period.ToLowerInvariant())
        {
            case "today":
                startDateIndia = todayIndia;
                endDateIndiaExclusive = todayIndia.AddDays(1);
                break;

            case "7 days":
                startDateIndia = todayIndia.AddDays(-6);
                endDateIndiaExclusive = todayIndia.AddDays(1);
                break;

            case "30 days":
                startDateIndia = todayIndia.AddDays(-29);
                endDateIndiaExclusive = todayIndia.AddDays(1);
                break;

            case "custom":
                if (startDate.HasValue &&
                    endDate.HasValue &&
                    startDate.Value.Date <= endDate.Value.Date)
                {
                    startDateIndia = DateOnly.FromDateTime(startDate.Value.Date);
                    endDateIndiaExclusive = DateOnly.FromDateTime(endDate.Value.Date).AddDays(1);
                }
                else
                {
                    startDateIndia = todayIndia.AddDays(-6);
                    endDateIndiaExclusive = todayIndia.AddDays(1);
                }
                break;

            case "all time":
            default:
                break;
        }

        if (!startDateIndia.HasValue || !endDateIndiaExclusive.HasValue)
            return (null, null);

        return (
            ToUtc(startDateIndia.Value),
            ToUtc(endDateIndiaExclusive.Value));
    }

    private static DateTime ToUtc(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(local, IndiaTimeZone);
    }

    private static TimeZoneInfo IndiaTimeZone =>
        TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");
}
