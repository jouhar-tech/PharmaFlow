using System.Globalization;

namespace PharmaFlow.Services;

public static class BillDiscount
{
    public static bool TryRead(string? text, out decimal? amount)
    {
        amount = null;
        if (string.IsNullOrEmpty(text)) return true;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            || value > 999_999_999_999.99m || value != decimal.Round(value, 2)) return false;
        amount = value;
        return true;
    }

    // Increases share the remaining room below each batch MRP.
    public static decimal[] Adjust(decimal[] prices, decimal[] limits, decimal payable)
    {
        if (prices.Length != limits.Length || prices.Any(p => p < 0 || p != decimal.Round(p, 2)))
            throw new ArgumentException("Invalid line prices.");
        var room = limits.Zip(prices, (limit, price) => limit - price).ToArray();
        if (room.Any(r => r < 0)) throw new ArgumentException("Line exceeds MRP.");
        var subtotal = prices.Sum();
        if (payable <= subtotal) return Allocate(prices, payable);
        var extra = Allocate(room, payable - subtotal);
        return prices.Zip(extra, (price, increase) => price + increase).ToArray();
    }

    // Round cumulative shares so the last line absorbs only the remaining paise.
    public static decimal[] Allocate(decimal[] prices, decimal payable)
    {
        var total = prices.Sum();
        if (prices.Any(p => p < 0 || p != decimal.Round(p, 2)) ||
            payable < 0 || payable > total || payable != decimal.Round(payable, 2))
            throw new ArgumentOutOfRangeException(nameof(payable));
        if (payable == total) return prices.ToArray();
        var result = new decimal[prices.Length];
        decimal running = 0, allocated = 0;
        for (var i = 0; i < prices.Length; i++)
        {
            running += prices[i];
            var target = decimal.Round(running * payable / total, 2, MidpointRounding.AwayFromZero);
            result[i] = target - allocated;
            allocated = target;
        }
        return result;
    }
}
