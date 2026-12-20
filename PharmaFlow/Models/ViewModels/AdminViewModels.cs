using System.ComponentModel.DataAnnotations;

namespace PharmaFlow.Models.ViewModels;

public sealed class AdminLoginViewModel
{
    [Required, StringLength(100)]
    public string Username { get; set; } = string.Empty;

    [Required, StringLength(200)]
    public string Password { get; set; } = string.Empty;
}

public sealed class AdminDashboardViewModel
{
    public string StatusFilter { get; init; } = "all";
    public string PlanFilter { get; init; } = "all";
    public string SubscriptionStatusFilter { get; init; } = "all";
    public string Search { get; init; } = string.Empty;
    public int CurrentPage { get; init; } = 1;
    public int PageSize { get; init; } = 25;
    public int TotalPages { get; init; }
    public int FilteredProfiles { get; init; }

    // Counts are shop profiles, not unique Supabase login identities.
    public int TotalProfiles { get; init; }
    public int ActiveProfiles { get; init; }
    public int InactiveProfiles { get; init; }
    public int UnlimitedShops { get; init; }
    public int FreePlanProfiles { get; init; }
    public int ActiveFreeTrials { get; init; }
    public int PlanEndedProfiles { get; init; }
    public int ExpiringWithin30Days { get; init; }
    public int ExpiringWithin15Days { get; init; }

    public IReadOnlyList<AdminUserRowViewModel> Users { get; init; } = [];
    public IReadOnlyList<AdminRecentUserViewModel> RecentProfiles { get; init; } = [];
    public IReadOnlyList<AdminSubscriptionAlertViewModel> ExpiringWithin30Profiles { get; init; } = [];
    public IReadOnlyList<AdminSubscriptionAlertViewModel> ExpiringWithin15Profiles { get; init; } = [];
    public IReadOnlyList<AdminSubscriptionAlertViewModel> EndedProfiles { get; init; } = [];
}

public sealed class AdminUserRowViewModel
{
    public long ProfileId { get; init; }
    public Guid UserId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Phone { get; init; }
    public DateTime? LoginDate { get; init; }
    public string ShopName { get; init; } = string.Empty;
    public string? Address { get; init; }
    public bool IsActive { get; init; }
    public string SubscriptionPlan { get; init; } = "free";
    public bool IsUnlimited { get; set; }
    public bool IsTrialActive { get; set; }
    public bool IsPlanEnded { get; set; }
    public string PlanStatusLabel { get; set; } = string.Empty;
    public string PlanStatusClass { get; set; } = "muted";
    public DateTime? PlanEndsAt { get; set; }
    public int TrialDaysRemaining { get; set; }
    public DateTime? SubscriptionStartsAt { get; init; }
    public DateTime? SubscriptionEndsAt { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class AdminRecentUserViewModel
{
    public long ProfileId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string ShopName { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
}

public sealed class AdminSubscriptionAlertViewModel
{
    public long ProfileId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string ShopName { get; init; } = string.Empty;
    public string PlanLabel { get; set; } = string.Empty;
    public string TimingLabel { get; set; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime PlanEndsAt { get; set; }
    public int DaysRemaining { get; set; }
}

public sealed class AdminUserEditViewModel
{
    public long ProfileId { get; init; }
    public Guid UserId { get; init; }

    [Required, StringLength(50)]
    public string Username { get; set; } = string.Empty;

    [StringLength(120)]
    public string? Name { get; set; }

    [EmailAddress, StringLength(160)]
    public string? Email { get; set; }

    [Phone, StringLength(20)]
    public string? Phone { get; set; }

    [StringLength(120)]
    public string? ShopName { get; set; }

    [StringLength(500)]
    public string? Address { get; set; }

    public bool IsActive { get; set; }

    [Required]
    public string SubscriptionPlan { get; set; } = "free";

    public DateTime? SubscriptionStartsAt { get; set; }
    public DateTime? SubscriptionEndsAt { get; set; }

    public string CurrentPlanStatus { get; set; } = string.Empty;
    public bool IsCurrentPlanEnded { get; set; }
    public bool IsCurrentTrialActive { get; set; }
    public int TrialDaysRemaining { get; set; }
    public DateTime? TrialEndsAt { get; set; }
    public DateTime? EffectivePlanEndsAt { get; set; }

    public DateTime? LastLoginAt { get; init; }
    public DateTime? LastLogoutAt { get; init; }
    public DateTime CreatedAt { get; init; }
}
