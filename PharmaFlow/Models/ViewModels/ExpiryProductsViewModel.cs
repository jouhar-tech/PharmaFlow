namespace PharmaFlow.Models.ViewModels;

public sealed class ExpiringProductsViewModel
{
    public int PageNumber { get; init; }
    public bool HasNext { get; init; }
    public int CriticalCount { get; init; }
    public int UpcomingCount { get; init; }
    public int ExpiredCount { get; init; }
    public int AllCount { get; init; }
    public decimal AtRiskValue { get; init; }
    public IReadOnlyList<ExpiryProductItemViewModel> Products { get; init; } = Array.Empty<ExpiryProductItemViewModel>();
    public string ViewMode { get; init; } = "all";
    public string SearchTerm { get; init; } = string.Empty;
}

public sealed class ExpiryProductItemViewModel
{
    public long ProductId { get; init; }
    public long BatchId { get; init; }
    public string ProductName { get; init; } = string.Empty;
    public string BatchNumber { get; init; } = string.Empty;
    public DateOnly ExpiryDate { get; init; }
    public int DaysLeft { get; init; }
    public decimal Quantity { get; init; }
    public decimal PurchaseUnitPrice { get; init; }
    public decimal TotalValue { get; init; }
}
