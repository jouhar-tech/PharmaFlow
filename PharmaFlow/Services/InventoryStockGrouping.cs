using System.Globalization;
using System.Text;

namespace PharmaFlow.Services;

/// <summary>
/// Provides conservative identity keys for visually grouping duplicate inventory
/// entries without changing the underlying Product or ProductBatch records.
/// </summary>
public static class InventoryStockGrouping
{
    public static string CreateProductIdentityKey(
        long? catalogId,
        string? barcode,
        string? productName,
        string? genericName,
        string? brandName,
        string? dosageForm,
        string? strength,
        string? packSize)
    {
        var normalizedProductName = Normalize(productName);
        if (normalizedProductName.Length > 0)
        {
            // ProductName is the shared identity across manual and catalog-created
            // records. A catalog ID or barcode may exist on only one duplicate row,
            // so those fields must not split an otherwise identical medicine name.
            return $"name:{Part(normalizedProductName)}";
        }

        var normalizedBarcode = Normalize(barcode);
        if (normalizedBarcode.Length > 0)
            return $"barcode:{Part(normalizedBarcode)}";

        if (catalogId.HasValue)
            return $"catalog:{catalogId.Value.ToString(CultureInfo.InvariantCulture)}";

        // Last-resort identity for legacy rows without a product name.
        return "unnamed:" +
               Part(Normalize(genericName)) +
               Part(Normalize(brandName)) +
               Part(Normalize(dosageForm)) +
               Part(Normalize(strength)) +
               Part(Normalize(packSize));
    }

    public static string CreateBatchGroupKey(
        string productIdentityKey,
        string? batchNumber,
        DateOnly expiryDate,
        decimal sellingUnitPrice,
        long batchId)
    {
        var normalizedBatch = Normalize(batchNumber);

        // An empty batch number is not a reliable identity. Keep such rows separate
        // rather than combining unrelated stock entries with missing batch details.
        if (normalizedBatch.Length == 0)
            normalizedBatch = $"missing-batch:{batchId.ToString(CultureInfo.InvariantCulture)}";

        return productIdentityKey +
               "|batch:" + Part(normalizedBatch) +
               "|expiry:" + expiryDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) +
               "|selling:" + decimal.Round(sellingUnitPrice, 2, MidpointRounding.AwayFromZero)
                   .ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var normalized = value.Normalize(NormalizationForm.FormKC);
        return string.Join(
            " ",
            normalized.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();
    }

    private static string Part(string value) =>
        value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value + ";";
}
