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
    async Task<IActionResult> Sell(Guid key, int batch, int qty)
    {
        await using var ctx = Open();
        var controller = Init(new BillingController(ctx, null!, logs.CreateLogger<BillingController>()));
        return await controller.Generate(new CreateBillViewModel { CheckoutId = key,
            PaymentMethod = "Udhaar", CustomerName = "Test",
            ItemsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new { BatchId = batch, Quantity = qty } }) }, default);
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
