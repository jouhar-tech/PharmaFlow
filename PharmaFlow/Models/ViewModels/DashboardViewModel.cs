namespace PharmaFlow.Models.ViewModels
{
    public sealed class DashboardViewModel
    {
        public string? ProfileFullName { get; init; }

        public string? ProfilePhotoUrl { get; init; }

        public string? DashboardBackgroundUrl { get; init; }

        public int ProductsExpiringSoonCount { get; init; }

        public int LowStockCount { get; init; }

        public decimal ExpiryAtRiskValue { get; init; }

        public int SlowMovingStockCount { get; init; }

        public decimal SlowMovingStockValue { get; init; }

        public decimal TodaySalesAmount { get; init; }

        public decimal CustomerOutstandingAmount { get; init; }

        public int CustomersWithOutstanding { get; init; }

        public decimal CustomerPayableAmount { get; init; }

        public int CustomersOwedByYou { get; init; }

        public int RemindersDueCount { get; init; }

        public long? DueReminderCustomerId { get; init; }

        public int DueReminderCustomerCount { get; init; }

        public int PendingSupplierInvoiceCount { get; init; }

        public long? LatestPendingSupplierInvoiceId { get; init; }

        public string? LatestPendingSupplierInvoiceName { get; init; }

        public decimal EstimatedMoneySaved { get; init; }

        public decimal ExpiryLossPrevented { get; init; }

        public decimal CashRecovered { get; init; }

        public decimal InventoryLossReduced { get; init; }

        public bool HasPharmaFlowValue =>
            EstimatedMoneySaved > 0m ||
            ExpiryLossPrevented > 0m ||
            CashRecovered > 0m ||
            InventoryLossReduced > 0m;
    }
}
