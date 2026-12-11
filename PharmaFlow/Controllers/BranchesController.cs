using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class BranchesController : Controller
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<BranchesController> _logger;

    public BranchesController(
        ApplicationDbContext dbContext,
        ILogger<BranchesController> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        if (!IsOwner())
            return Forbid();

        var context = await GetOwnerAndCurrentBranchAsync(cancellationToken);
        if (context is null)
            return RedirectToAction("Login", "Account");

        var (owner, currentBranch) = context.Value;
        var branches = await _dbContext.Profiles
            .AsNoTracking()
            .Where(profile =>
                profile.UserId == owner.UserId &&
                (profile.Id == owner.Id || profile.OwnerProfileId == owner.Id))
            .OrderBy(profile => profile.Id != owner.Id)
            .ThenBy(profile => profile.CreatedAt)
            .ToListAsync(cancellationToken);

        return View(BuildViewModel(currentBranch, branches));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        CreateShopBranchViewModel model,
        CancellationToken cancellationToken)
    {
        if (!IsOwner())
            return Forbid();

        var context = await GetOwnerAndCurrentBranchAsync(cancellationToken);
        if (context is null)
            return RedirectToAction("Login", "Account");

        var (owner, currentBranch) = context.Value;
        var businessName = model.BusinessName?.Trim() ?? string.Empty;
        var phoneNumber = NormalizePhone(model.PhoneNumber);
        var address = string.IsNullOrWhiteSpace(model.Address) ? null : model.Address.Trim();

        if (!ModelState.IsValid || businessName.Length < 2 || businessName.Length > 120)
        {
            if (businessName.Length < 2 || businessName.Length > 120)
                ModelState.AddModelError(nameof(model.BusinessName), "Shop name must be between 2 and 120 characters after trimming.");
            return View("Index", await BuildViewModelAsync(owner, currentBranch, model, cancellationToken));
        }

        var duplicateName = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(profile =>
                profile.UserId == owner.UserId &&
                (profile.Id == owner.Id || profile.OwnerProfileId == owner.Id) &&
                profile.BusinessName != null &&
                profile.BusinessName.ToLower() == businessName.ToLower(),
                cancellationToken);

        if (duplicateName)
        {
            ModelState.AddModelError(
                nameof(model.BusinessName),
                "A shop with this name already exists in your account.");
            return View("Index", await BuildViewModelAsync(owner, currentBranch, model, cancellationToken));
        }

        var now = DateTime.UtcNow;
        var branch = new Profile
        {
            UserId = owner.UserId,
            OwnerProfileId = owner.Id,
            // Child shop profiles are data scopes, not login accounts. Keep their
            // internal usernames distinct; owner sign-in always resolves the root profile.
            Username = "branch-" + Guid.NewGuid().ToString("N"),
            Email = null,
            BusinessName = businessName,
            PhoneNumber = phoneNumber,
            FullName = string.IsNullOrWhiteSpace(owner.FullName) ? owner.Username : owner.FullName,
            Address = address,
            ProfilePhotoUrl = null,
            DashboardBackgroundUrl = null,
            UpiQrCodeUrl = null,
            SubscriptionPlan = "free",
            SubscriptionStartsAt = null,
            SubscriptionEndsAt = null,
            ActiveStatus = 1,
            LastLoginAt = now,
            LastLogoutAt = null,
            CreatedAt = now,
            NotificationCycleStartAt = null
        };

        try
        {
            _dbContext.Profiles.Add(branch);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to create a shop branch for owner profile {OwnerProfileId}.",
                owner.Id);
            ModelState.AddModelError(
                string.Empty,
                "The new shop could not be created. No existing shop data was changed. Please try again.");
            return View("Index", await BuildViewModelAsync(owner, currentBranch, model, cancellationToken));
        }

        // Open the new shop immediately. Its ProfileId is also the tenant boundary
        // used by inventory, bills, customers, ledgers, invoice imports and staff.
        HttpContext.Session.SetString("OwnerProfileId", owner.Id.ToString(CultureInfo.InvariantCulture));
        HttpContext.Session.SetString("ProfileId", branch.Id.ToString(CultureInfo.InvariantCulture));
        HttpContext.Session.SetString("BusinessName", branch.BusinessName ?? string.Empty);
        HttpContext.Session.SetString("Username", owner.Username);

        TempData["BranchMessage"] =
            $"Shop '{branch.BusinessName}' was created. It has its own 30-day free trial and separate subscription.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Switch(
        long branchProfileId,
        CancellationToken cancellationToken)
    {
        if (!IsOwner())
            return Forbid();

        var context = await GetOwnerAndCurrentBranchAsync(cancellationToken);
        if (context is null)
            return RedirectToAction("Login", "Account");

        var (owner, _) = context.Value;
        if (branchProfileId <= 0)
            return BadRequest();

        var target = await _dbContext.Profiles
            .SingleOrDefaultAsync(profile =>
                profile.Id == branchProfileId &&
                profile.UserId == owner.UserId &&
                (profile.Id == owner.Id || profile.OwnerProfileId == owner.Id),
                cancellationToken);

        if (target is null)
        {
            TempData["BranchError"] = "That shop was not found in your account.";
            return RedirectToAction(nameof(Index));
        }

        HttpContext.Session.SetString("OwnerProfileId", owner.Id.ToString(CultureInfo.InvariantCulture));
        HttpContext.Session.SetString("ProfileId", target.Id.ToString(CultureInfo.InvariantCulture));
        HttpContext.Session.SetString("BusinessName", target.BusinessName ?? string.Empty);
        HttpContext.Session.SetString("Username", owner.Username);

        var now = DateTime.UtcNow;
        await _dbContext.Profiles
            .Where(profile => profile.Id == target.Id && profile.ActiveStatus == 1)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(profile => profile.LastLoginAt, now)
                .SetProperty(profile => profile.NotificationCycleStartAt,
                    profile => profile.NotificationCycleStartAt ?? now),
                cancellationToken);

        TempData["BranchMessage"] = $"You are now managing '{target.BusinessName}'.";
        return RedirectToAction("Index", "Home");
    }

    private async Task<(Profile Owner, Profile CurrentBranch)?> GetOwnerAndCurrentBranchAsync(
        CancellationToken cancellationToken)
    {
        var role = HttpContext.Session.GetString("UserRole");
        var userIdText = HttpContext.Session.GetString("SupabaseUserId");
        var profileIdText = HttpContext.Session.GetString("ProfileId");

        if (!Guid.TryParse(userIdText, out var userId) ||
            !long.TryParse(profileIdText, out var currentProfileId))
            return null;

        var currentBranch = await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(profile =>
                profile.Id == currentProfileId &&
                profile.UserId == userId,
                cancellationToken);

        if (currentBranch is null)
            return null;

        var ownerProfileId = currentBranch.OwnerProfileId ?? currentBranch.Id;
        var owner = await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(profile =>
                profile.Id == ownerProfileId &&
                profile.UserId == userId &&
                profile.OwnerProfileId == null,
                cancellationToken);

        if (owner is null || owner.ActiveStatus != 1)
            return null;

        return (owner, currentBranch);
    }

    private async Task<ShopBranchesViewModel> BuildViewModelAsync(
        Profile owner,
        Profile currentBranch,
        CreateShopBranchViewModel? newBranch,
        CancellationToken cancellationToken)
    {
        var branches = await _dbContext.Profiles
            .AsNoTracking()
            .Where(profile =>
                profile.UserId == owner.UserId &&
                (profile.Id == owner.Id || profile.OwnerProfileId == owner.Id))
            .OrderBy(profile => profile.Id != owner.Id)
            .ThenBy(profile => profile.CreatedAt)
            .ToListAsync(cancellationToken);

        var model = BuildViewModel(currentBranch, branches);
        if (newBranch is not null)
            model.NewBranch = newBranch;
        return model;
    }

    private static ShopBranchesViewModel BuildViewModel(
        Profile currentBranch,
        IReadOnlyCollection<Profile> branches)
    {
        var nowUtc = DateTime.UtcNow;
        var indiaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");
        var todayIndia = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(nowUtc, indiaTimeZone));

        var items = branches.Select(profile =>
        {
            var createdAtUtc = profile.CreatedAt.Kind switch
            {
                DateTimeKind.Utc => profile.CreatedAt,
                DateTimeKind.Local => profile.CreatedAt.ToUniversalTime(),
                _ => DateTime.SpecifyKind(profile.CreatedAt, DateTimeKind.Utc)
            };
            var createdAtIndia = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, indiaTimeZone);
            var trialEndDate = DateOnly.FromDateTime(createdAtIndia).AddDays(30);
            var trialDaysRemaining = Math.Max(0, trialEndDate.DayNumber - todayIndia.DayNumber);
            var hasUnlimitedPlan = string.Equals(
                profile.SubscriptionPlan,
                "unlimited",
                StringComparison.OrdinalIgnoreCase);
            var subscriptionEndUtc = profile.SubscriptionEndsAt.HasValue
                ? NormalizeUtc(profile.SubscriptionEndsAt.Value)
                : (DateTime?)null;
            var isPremiumActive = hasUnlimitedPlan &&
                                  (!subscriptionEndUtc.HasValue || subscriptionEndUtc.Value >= nowUtc);

            return new ShopBranchItemViewModel
            {
                ProfileId = profile.Id,
                BusinessName = profile.BusinessName ?? "Shop not named",
                PhoneNumber = profile.PhoneNumber,
                Address = profile.Address,
                IsCurrent = profile.Id == currentBranch.Id,
                IsPremiumActive = isPremiumActive,
                TrialDaysRemaining = trialDaysRemaining,
                TrialEndsAt = trialEndDate.ToDateTime(TimeOnly.MinValue),
                SubscriptionEndsAt = profile.SubscriptionEndsAt
            };
        }).ToList();

        return new ShopBranchesViewModel
        {
            CurrentProfileId = currentBranch.Id,
            CurrentBusinessName = currentBranch.BusinessName ?? "Shop not named",
            Branches = items
        };
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    private bool IsOwner() =>
        string.Equals(
            HttpContext.Session.GetString("UserRole"),
            "Owner",
            StringComparison.OrdinalIgnoreCase);

    private static string? NormalizePhone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("91") && digits.Length == 12)
            return "+" + digits;
        if (digits.Length == 10)
            return "+91" + digits;
        return value.Trim();
    }
}
