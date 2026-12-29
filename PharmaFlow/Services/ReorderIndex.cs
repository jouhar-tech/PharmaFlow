using PharmaFlow.Models;

namespace PharmaFlow.Services;

// Inventory IDs take priority. Only catalog-only rows can match via snapshots.
public sealed class ReorderIndex
{
    private readonly Dictionary<long, ReorderListItem> products = new();
    private readonly Dictionary<long, ReorderListItem> catalogs = new();
    private readonly Dictionary<string, ReorderListItem> codes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReorderListItem> names = new(StringComparer.OrdinalIgnoreCase);

    public ReorderIndex(IEnumerable<ReorderListItem> rows)
    {
        foreach (var row in rows)
        {
            if (row.ProductId is long id)
            {
                products.TryAdd(id, row);
                continue;
            }
            if (row.CatalogId is long catalog) catalogs.TryAdd(catalog, row);
            if (!string.IsNullOrWhiteSpace(row.Barcode)) codes.TryAdd(row.Barcode.Trim(), row);
            if (!string.IsNullOrWhiteSpace(row.ProductName)) names.TryAdd(row.ProductName.Trim(), row);
        }
    }

    public ReorderListItem? Find(long product, long? catalog, string? barcode, string name) =>
        products.GetValueOrDefault(product) ??
        (catalog.HasValue ? catalogs.GetValueOrDefault(catalog.Value) : null) ??
        codes.GetValueOrDefault(barcode?.Trim() ?? "") ?? names.GetValueOrDefault(name.Trim());
}
