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

    // Round cumulative shares so the last line absorbs only the remaining paise.
    public static decimal[] Allocate(decimal[] prices, decimal payable)
    {
        var total = prices.Sum();
        if (prices.Any(p => p < 0 || p != decimal.Round(p, 2)) ||
            payable < 0 || payable > 999_999_999_999.99m || prices.Length == 0 && payable != 0 || payable != decimal.Round(payable, 2))
            throw new ArgumentOutOfRangeException(nameof(payable));
        if (payable == total) return prices.ToArray();
        // With no relative prices, split a positive override equally.
        var equal = total == 0;
        if (equal) total = prices.Length;
        var result = new decimal[prices.Length];
        decimal running = 0, allocated = 0;
        for (var i = 0; i < prices.Length; i++)
        {
            running += equal ? 1m : prices[i];
            var target = decimal.Round(running * payable / total, 2, MidpointRounding.AwayFromZero);
            result[i] = target - allocated;
            allocated = target;
        }
        return result;
    }
}
