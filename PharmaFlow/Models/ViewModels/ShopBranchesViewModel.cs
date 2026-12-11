using System.ComponentModel.DataAnnotations;

namespace PharmaFlow.Models.ViewModels;

public sealed class CreateShopBranchViewModel
{
    [Required(ErrorMessage = "Shop name is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Shop name must be between 2 and 120 characters.")]
    [Display(Name = "Shop name")]
    public string BusinessName { get; set; } = string.Empty;

    [StringLength(20, ErrorMessage = "Contact number cannot exceed 20 characters.")]
    [Display(Name = "Shop contact number")]
    public string? PhoneNumber { get; set; }

    [StringLength(500, ErrorMessage = "Address cannot exceed 500 characters.")]
    [Display(Name = "Shop address")]
    public string? Address { get; set; }
}

public sealed class ShopBranchItemViewModel
{
    public long ProfileId { get; set; }
    public string BusinessName { get; set; } = string.Empty;
    public string? PhoneNumber { get; set; }
    public string? Address { get; set; }
    public bool IsCurrent { get; set; }
    public bool IsPremiumActive { get; set; }
    public int TrialDaysRemaining { get; set; }
    public DateTime TrialEndsAt { get; set; }
    public DateTime? SubscriptionEndsAt { get; set; }
}

public sealed class ShopBranchesViewModel
{
    public long CurrentProfileId { get; set; }
    public string CurrentBusinessName { get; set; } = string.Empty;
    public List<ShopBranchItemViewModel> Branches { get; set; } = [];
    public CreateShopBranchViewModel NewBranch { get; set; } = new();
}
