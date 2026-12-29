// dotnet run --project tests/Integrity against a disposable local PostgreSQL server.
// Set PGPORT, PGUSER and PGPASSWORD as needed. Requires CREATEDB.
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Npgsql;
using PharmaFlow.Controllers;
using PharmaFlow.Services;
using PharmaFlow.Data;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;

using var logs = LoggerFactory.Create(b => b.AddConsole());
var name = "pharma_test_" + Guid.NewGuid().ToString("N");
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("PGPORT") ?? "5432"),
    Username = Environment.GetEnvironmentVariable("PGUSER") ?? "postgres",
    Database = "postgres", Pooling = false
};
await using var admin = new NpgsqlConnection(connection.ConnectionString);
await admin.OpenAsync();
await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
connection.Database = name;
ApplicationDbContext Open() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
    .UseNpgsql(connection.ConnectionString).Options);
static void Check(bool passed, string label)
{
    if (!passed) throw new Exception(label);
    Console.WriteLine($"PASS {label}");
}
static T Init<T>(T controller) where T : Controller
{
    var context = new DefaultHttpContext { Session = new Session() };
    context.Session.SetString("ProfileId", "1");
    controller.ControllerContext = new ControllerContext { HttpContext = context };
    controller.TempData = new TempDataDictionary(context, new EmptyData());
    return controller;
}
try
{
    await using var db = Open();
    await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE product_batches DROP COLUMN mrp; ALTER TABLE sales_bills DROP COLUMN checkout_id, DROP COLUMN checkout_hash;");
    var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "checkout_integrity.sql"));
    await db.Database.ExecuteSqlRawAsync(sql);
    await db.Database.ExecuteSqlRawAsync(sql);
    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
    db.Profiles.Add(new Profile { Id = 1, UserId = Guid.NewGuid(), Username = "test" });
    await db.SaveChangesAsync();
    db.Products.AddRange(new Product { ProductId = 20, ProfileId = 1, ProductName = "Sample", IsActive = true },
        new Product { ProductId = 21, ProfileId = 1, ProductName = "Old", IsActive = true });
    await db.SaveChangesAsync();
    foreach (var (id, days) in new[] { (10, 0), (11, 31), (12, -1) })
        db.ProductBatches.Add(new ProductBatch { ProductId = id == 12 ? 21 : 20, BatchId = id,
            BatchNumber = "B" + id, IsActive = true, QuantityOnHand = 2, Mrp = 12,
            SellingUnitPrice = 10, PurchaseUnitPrice = 7, ExpiryDate = today.AddDays(days) });
    db.InvoiceImports.Add(new InvoiceImport { ImportId = 5, ProfileId = 1, Status = "draft" });
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    async Task<IActionResult> Sell(Guid key, int batch, int qty, string? amount = null, decimal? price = null)
    {
        await using var ctx = Open();
        var controller = Init(new BillingController(ctx, null!, logs.CreateLogger<BillingController>()));
        return await controller.Generate(new CreateBillViewModel { CheckoutId = key, FinalAmount = amount,
            PaymentMethod = "Udhaar", CustomerName = "Test",
            ItemsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new { BatchId = batch, Quantity = qty, UnitPrice = price } }) }, default);
    }
    await Sell(Guid.NewGuid(), 11, 1);
    await Sell(Guid.NewGuid(), 12, 1);
    Check(!await db.SalesBills.AnyAsync(), "skip earlier or sell expired blocked");
    var key = Guid.NewGuid();
    var results = await Task.WhenAll(Sell(key, 10, 1), Sell(key, 10, 1));
    Console.WriteLine(string.Join(", ", results.Select(r => r.GetType().Name)));
    Check(results.Count(r => r is ViewResult) == 1 && results.Count(r => r is RedirectToActionResult) == 1,
        "simultaneous checkout returns one receipt and one redirect");
    Check(await Sell(key, 10, 2) is ConflictObjectResult, "changed payload rejected");
    Check(await db.SalesBills.CountAsync() == 1 && await db.CustomerLedgerEntries.CountAsync() == 1
        && (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.BatchId == 10)).QuantityOnHand == 1,
        "one bill, ledger entry and deduction");
    var reports = (ReportsViewModel)((ViewResult)await Init(new ReportsController(db)).Index("All time", print: true)).Model!;
    Check(reports.TotalMrp == 12 && reports.TotalSalesAmount == 10 && reports.Profit == 3
        && reports.TopSellers.Single().QuantitySold == 1 && (await reports.SalesRows.ToListAsync()).Count == 1,
        "report totals, price split and export");
    var expiry = (ExpiringProductsViewModel)((ViewResult)await Init(new ExpiryProductsController(db))
        .Index("b11", "upcoming", default)).Model!;
    Check(expiry.CriticalCount == 1 && expiry.UpcomingCount == 1 && expiry.ExpiredCount == 1
        && expiry.Products.Single().BatchId == 11 && expiry.AtRiskValue == 21, "expiry search and risk totals");
    var low = (LowStockViewModel)((ViewResult)await Init(new LowStockController(db)).Index(default)).Model!;
    Check(low.Items.Single(i => i.ProductId == 21) is { IsOutOfStock: true, IsInReorderList: true },
        "expired-only product automatically queued");
    Check(BillDiscount.Allocate([1m, 1m, 1m], 1m).SequenceEqual([.33m, .34m, .33m]),
        "proportional discount preserves paise");
    Check(BillDiscount.Allocate([5m, 2m], 0).Sum() == 0, "full discount");
    Check(!BillDiscount.TryRead("-1", out _) && !BillDiscount.TryRead("1.234", out _) &&
        !BillDiscount.TryRead("abc", out _), "invalid prices rejected");
    Check(BillDiscount.Allocate([20m, 10m], 45m).SequenceEqual([30m, 15m]),
        "increased total spread proportionally");
    Check(BillDiscount.Allocate([0m, 0m], 9.99m).SequenceEqual([5m, 4.99m]),
        "zero subtotal split preserves paise");
    await Sell(Guid.NewGuid(), 10, 1, null, -1m);
    await Sell(Guid.NewGuid(), 10, 1, null, 20.001m);
    Check(await db.SalesBills.CountAsync() == 1, "invalid unit prices rejected");
    await db.Products.Where(p => p.ProductId == 20).ExecuteUpdateAsync(u => u.SetProperty(p => p.GstRate, 12m));
    var discounted = Guid.NewGuid();
    Check(await Sell(discounted, 10, 1, "8.75") is ViewResult &&
        await Sell(discounted, 10, 1, "8.75") is RedirectToActionResult &&
        await Sell(discounted, 10, 1, "8.50") is ConflictObjectResult, "discount replay and conflict");
    var sale = await db.SalesBills.Include(b => b.Items).SingleAsync(b => b.CheckoutId == discounted);
    Check(sale.Subtotal == 10 && sale.TotalAmount == 8.75m && sale.Items.Single().LineTotal == 8.75m &&
        sale.GstAmount == .94m && sale.TaxableAmount == 7.81m &&
        await db.CustomerLedgerEntries.SumAsync(x => x.BalanceChange) == 18.75m, "discounted tax and Udhaar");
    var daily = (ReportsViewModel)((ViewResult)await Init(new ReportsController(db)).Index("Today")).Model!;
    Check(daily.TotalSalesAmount == 18.75m && daily.Profit == 4.75m && daily.TotalMrp == 24m,
        "daily sales and profit use net prices while MRP stays unchanged");
    await db.ProductBatches.Where(b => b.BatchId == 11).ExecuteUpdateAsync(u => u
        .SetProperty(b => b.Mrp, 20m).SetProperty(b => b.SellingUnitPrice, 20m));
    var adjusted = Guid.NewGuid();
    Check(await Sell(adjusted, 11, 1, null, 30m) is ViewResult &&
        await Sell(adjusted, 11, 1, null, 31m) is ConflictObjectResult, "unit edits included in checkout identity");
    var updated = await db.SalesBills.Include(b => b.Items).SingleAsync(b => b.CheckoutId == adjusted);
    Check(updated.Subtotal == 30 && updated.TotalAmount == 30 && updated.Items.Single().UnitPrice == 30 &&
        updated.Items.Single().Mrp == 20 && updated.Items.Single().LineTotal == 30 &&
        (await db.ProductBatches.AsNoTracking().SingleAsync(b => b.BatchId == 11)).SellingUnitPrice == 20,
        "20 to 30 unit edit keeps original MRP and stock price");
    var increased = Guid.NewGuid();
    Check(await Sell(increased, 11, 1, "35.25") is ViewResult &&
        (await db.SalesBills.Include(b => b.Items).SingleAsync(b => b.CheckoutId == increased)).Items.Single().LineTotal == 35.25m &&
        await db.CustomerLedgerEntries.SumAsync(x => x.BalanceChange) == 84m,
        "above-MRP total and ledger");
    async Task<IActionResult> Save()
    {
        await using var ctx = Open();
        return await Init(new InvoiceCaptureController(ctx, logs.CreateLogger<InvoiceCaptureController>(), null!, null!))
            .Save(new InvoiceReviewViewModel { ImportId = 5, InvoiceNumber = "T1", DistributorName = "Test",
                InvoiceDate = today, Items = [new() { ProductName = "Sample", BatchNumber = "B10",
                Quantity = 7, ExpiryDate = today.AddDays(90), Mrp = 15, PurchaseUnitPrice = 8 }] }, default);
    }
    var saves = await Task.WhenAll(Save(), Save());
    Check(saves.All(r => r is RedirectToActionResult) && await db.InvoiceImportItems.CountAsync() == 1,
        "concurrent invoice confirmation");
    var stock = await db.ProductBatches.AsNoTracking().Where(b => b.ProductId == 20).ToListAsync();
    Check(stock.Sum(b => b.QuantityOnHand) == 7 && stock.Single(b => b.BatchId == 10).ExpiryDate == today.AddDays(90),
        "new receipt replaces prior quantity and expiry");
}
finally
{
    await new NpgsqlCommand($"DROP DATABASE {name}", admin).ExecuteNonQueryAsync();
}

sealed class EmptyData : ITempDataProvider
{
    public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
    public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
}

sealed class Session : ISession
{
    readonly Dictionary<string, byte[]> values = new();
    public bool IsAvailable => true;
    public string Id => "test";
    public IEnumerable<string> Keys => values.Keys;
    public void Clear() => values.Clear();
    public Task CommitAsync(CancellationToken token = default) => Task.CompletedTask;
    public Task LoadAsync(CancellationToken token = default) => Task.CompletedTask;
    public void Remove(string key) => values.Remove(key);
    public void Set(string key, byte[] value) => values[key] = value;
    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? value)
        => values.TryGetValue(key, out value);
}
