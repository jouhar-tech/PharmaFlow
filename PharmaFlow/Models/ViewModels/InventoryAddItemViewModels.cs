using System.ComponentModel.DataAnnotations;

namespace PharmaFlow.Models.ViewModels;

public sealed class InventoryAddItemViewModel
{
    public long? ExistingProductId { get; set; }
    public long? CatalogId { get; set; }
    public string? ExternalSource { get; set; }
    public string? ExternalId { get; set; }

    [Required(ErrorMessage = "Product Name is required.")]
    [StringLength(200, MinimumLength = 2, ErrorMessage = "Product Name must be between 2 and 200 characters.")]
    [Display(Name = "Product Name")]
    public string ProductName { get; set; } = string.Empty;

    [StringLength(100, ErrorMessage = "Batch number cannot exceed 100 characters.")]
    [Display(Name = "Batch No")]
    public string? BatchNumber { get; set; }

    [Required(ErrorMessage = "Quantity is required.")]
    [Range(typeof(decimal), "0.01", "999999999", ErrorMessage = "Quantity must be greater than 0.")]
    [Display(Name = "Quantity")]
    public decimal? Quantity { get; set; }

    [Required(ErrorMessage = "MRP is required.")]
    [Range(typeof(decimal), "0.01", "999999999", ErrorMessage = "MRP must be greater than 0.")]
    [Display(Name = "MRP")]
    public decimal? Mrp { get; set; }

    [Range(typeof(decimal), "0.01", "999999999")]
    public decimal? SellingPrice { get; set; }

    [Range(0, 999999999, ErrorMessage = "Purchase price must be zero or a valid positive amount.")]
    [Display(Name = "Purchase Price")]
    public decimal? PurchaseUnitPrice { get; set; }

    [DataType(DataType.Date)]
    [Display(Name = "Expiry")]
    public DateOnly ExpiryDate { get; set; } =
        DateOnly.FromDateTime(
            DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime).AddYears(2);
}

public sealed class InventoryProductSearchItemViewModel
{
    public long? ExistingProductId { get; init; }
    public long? CatalogId { get; init; }
    public string Source { get; init; } = string.Empty;
    public string ExternalId { get; init; } = string.Empty;
    public string ProductType { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public string? GenericName { get; init; }
    public string? BrandName { get; init; }
    public string? Manufacturer { get; init; }
    public string? DosageForm { get; init; }
    public string? Strength { get; init; }
    public string? PackSize { get; init; }
    public string? Barcode { get; init; }
}

public sealed class InventoryProductSearchViewModel
{
    public string Query { get; init; } = string.Empty;
    public IReadOnlyList<InventoryProductSearchItemViewModel> Products { get; init; } = [];
}
