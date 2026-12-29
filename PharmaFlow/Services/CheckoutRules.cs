using PharmaFlow.Models;

namespace PharmaFlow.Services;

public static class CheckoutRules
{
    // Do not substitute a different physical batch or price behind the cashier's back.
    public static ProductBatch? FirstSkippedBatch(IEnumerable<ProductBatch> available,
        IReadOnlyDictionary<long, decimal> requested)
    {
        foreach (var group in available.GroupBy(b => b.ProductId))
        {
            ProductBatch? remaining = null;
            foreach (var batch in group.OrderBy(b => b.ExpiryDate)
                         .ThenBy(b => b.BatchNumber, StringComparer.Ordinal).ThenBy(b => b.BatchId))
            {
                var sold = requested.GetValueOrDefault(batch.BatchId);
                if (sold > 0 && remaining != null) return remaining;
                if (sold < batch.QuantityOnHand) remaining ??= batch;
            }
        }
        return null;
    }
}
