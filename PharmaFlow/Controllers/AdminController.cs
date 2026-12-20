using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

public sealed class AdminController : Controller
{
    private const string AdminSessionKey = "PharmaFlowAdminAuthenticated";
    private const int PageSize = 25;

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<AdminController> _logger;
    private readonly IConfiguration _configuration;

    public AdminController(
        ApplicationDbContext dbContext,
        ILogger<AdminController> logger,
        IConfiguration configuration)
    {
        _dbContext = dbContext;
        _logger = logger;
        _configuration = configuration;
    }

    [HttpGet]
    public IActionResult Login()
    {
        if (IsAdminAuthenticated())
            return RedirectToAction(nameof(Index));

        return View(new AdminLoginViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Login(AdminLoginViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        // Credentials come only from server-side secret configuration.
        // Never hard-code them in the repository or send them to the browser.
        var expectedUsername = _configuration["Admin:Username"];
        var expectedPassword = _configuration["Admin:Password"];

        if (string.IsNullOrWhiteSpace(expectedUsername) ||
            string.IsNullOrWhiteSpace(expectedPassword))
        {
            _logger.LogError("Admin login is disabled because Admin:Username or Admin:Password is not configured.");
            ModelState.AddModelError(string.Empty, "Admin sign-in is temporarily unavailable.");
            return View(model);
        }

        var username = model.Username.Trim();

        if (!FixedTimeEquals(username, expectedUsername) ||
            !FixedTimeEquals(model.Password, expectedPassword))
        {
            ModelState.AddModelError(string.Empty, "Invalid admin login details.");
            return View(model);
        }

        HttpContext.Session.SetString(AdminSessionKey, "1");
        HttpContext.Session.SetInt32("AdminAuthenticatedAt", (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Logout()
    {
        HttpContext.Session.Remove(AdminSessionKey);
        HttpContext.Session.Remove("AdminAuthenticatedAt");
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? status,
        string? plan,
        string? subscriptionStatus,
        string? search,
        int page = 1,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdminAuthenticated())
            return RedirectToAction(nameof(Login));

        var normalizedStatus = NormalizeFilter(status);
        var normalizedPlan = NormalizePlanFilter(plan);
        var normalizedSubscriptionStatus = NormalizeSubscriptionStatusFilter(subscriptionStatus);
        var normalizedSearch = NormalizeSearch(search);
        var currentPage = Math.Max(page, 1);

        var nowUtc = DateTime.UtcNow;
        var indiaTimeZone = GetIndiaTimeZone();
        var todayIndia = GetIndiaDate(nowUtc, indiaTimeZone);

        // Match the app's own trial calculation: each shop gets a 30-calendar-day
        // trial from its profile CreatedAt date in India Standard Time. As in the
        // More/Branches screens, zero days remaining means the trial has ended.
        var activeTrialStartUtc = IndiaStartOfDayUtc(todayIndia.AddDays(-29), indiaTimeZone);
        var activeTrialEndUtc = IndiaStartOfDayUtc(todayIndia.AddDays(1), indiaTimeZone);
        var expiring15TrialEndUtc = IndiaStartOfDayUtc(todayIndia.AddDays(-14), indiaTimeZone);

        var allProfiles = _dbContext.Profiles.AsNoTracking();
        var totalProfiles = await allProfiles.CountAsync(cancellationToken);
        var activeProfiles = await allProfiles.CountAsync(p => p.ActiveStatus == 1, cancellationToken);
        var inactiveProfiles = totalProfiles - activeProfiles;

        var unlimitedShops = await allProfiles.CountAsync(
            p => p.SubscriptionPlan == "unlimited" &&
                 (!p.SubscriptionEndsAt.HasValue || p.SubscriptionEndsAt >= nowUtc),
            cancellationToken);

        var freePlanProfiles = await allProfiles.CountAsync(
            p => p.SubscriptionPlan == "free",
            cancellationToken);

        var activeFreeTrialQuery = allProfiles.Where(p =>
            p.SubscriptionPlan != "unlimited" &&
            p.CreatedAt >= activeTrialStartUtc &&
            p.CreatedAt < activeTrialEndUtc);

        var activeFreeTrials = await activeFreeTrialQuery.CountAsync(cancellationToken);

        var endedFreeTrials = await allProfiles.CountAsync(
            p => p.SubscriptionPlan != "unlimited" && p.CreatedAt < activeTrialStartUtc,
            cancellationToken);
        var endedUnlimitedPlans = await allProfiles.CountAsync(
            p => p.SubscriptionPlan == "unlimited" &&
                 p.SubscriptionEndsAt.HasValue &&
                 p.SubscriptionEndsAt < nowUtc,
            cancellationToken);
        var planEndedProfiles = endedFreeTrials + endedUnlimitedPlans;

        var expiringUnlimited30 = allProfiles.CountAsync(
            p => p.SubscriptionPlan == "unlimited" &&
                 p.SubscriptionEndsAt.HasValue &&
                 p.SubscriptionEndsAt >= nowUtc &&
                 p.SubscriptionEndsAt <= nowUtc.AddDays(30),
            cancellationToken);
        var expiringWithin30Days = activeFreeTrials +
                                   await expiringUnlimited30;

        var expiringFreeTrials15 = await allProfiles.CountAsync(
            p => p.SubscriptionPlan != "unlimited" &&
                 p.CreatedAt >= activeTrialStartUtc &&
                 p.CreatedAt < expiring15TrialEndUtc,
            cancellationToken);
        var expiringUnlimited15 = await allProfiles.CountAsync(
            p => p.SubscriptionPlan == "unlimited" &&
                 p.SubscriptionEndsAt.HasValue &&
                 p.SubscriptionEndsAt >= nowUtc &&
                 p.SubscriptionEndsAt <= nowUtc.AddDays(15),
            cancellationToken);
        var expiringWithin15Days = expiringFreeTrials15 + expiringUnlimited15;

        var baseQuery = allProfiles;

        if (normalizedStatus == "active")
            baseQuery = baseQuery.Where(p => p.ActiveStatus == 1);
        else if (normalizedStatus == "inactive")
            baseQuery = baseQuery.Where(p => p.ActiveStatus != 1);

        if (normalizedPlan == "unlimited")
        {
            baseQuery = baseQuery.Where(p =>
                p.SubscriptionPlan == "unlimited" &&
                (!p.SubscriptionEndsAt.HasValue || p.SubscriptionEndsAt >= nowUtc));
        }
        else if (normalizedPlan == "free")
        {
            baseQuery = baseQuery.Where(p => p.SubscriptionPlan == "free");
        }

        switch (normalizedSubscriptionStatus)
        {
            case "active-trial":
                baseQuery = baseQuery.Where(p =>
                    p.SubscriptionPlan != "unlimited" &&
                    p.CreatedAt >= activeTrialStartUtc &&
                    p.CreatedAt < activeTrialEndUtc);
                break;

            case "ended":
                baseQuery = baseQuery.Where(p =>
                    (p.SubscriptionPlan == "unlimited" &&
                     p.SubscriptionEndsAt.HasValue &&
                     p.SubscriptionEndsAt < nowUtc) ||
                    (p.SubscriptionPlan != "unlimited" &&
                     p.CreatedAt < activeTrialStartUtc));
                break;

            case "expiring-30":
                baseQuery = baseQuery.Where(p =>
                    (p.SubscriptionPlan != "unlimited" &&
                     p.CreatedAt >= activeTrialStartUtc &&
                     p.CreatedAt < activeTrialEndUtc) ||
                    (p.SubscriptionPlan == "unlimited" &&
                     p.SubscriptionEndsAt.HasValue &&
                     p.SubscriptionEndsAt >= nowUtc &&
                     p.SubscriptionEndsAt <= nowUtc.AddDays(30)));
                break;

            case "expiring-15":
                baseQuery = baseQuery.Where(p =>
                    (p.SubscriptionPlan != "unlimited" &&
                     p.CreatedAt >= activeTrialStartUtc &&
                     p.CreatedAt < expiring15TrialEndUtc) ||
                    (p.SubscriptionPlan == "unlimited" &&
                     p.SubscriptionEndsAt.HasValue &&
                     p.SubscriptionEndsAt >= nowUtc &&
                     p.SubscriptionEndsAt <= nowUtc.AddDays(15)));
                break;

            case "unlimited":
                baseQuery = baseQuery.Where(p =>
                    p.SubscriptionPlan == "unlimited" &&
                    (!p.SubscriptionEndsAt.HasValue || p.SubscriptionEndsAt >= nowUtc));
                break;
        }

        if (!string.IsNullOrWhiteSpace(normalizedSearch))
        {
            var term = normalizedSearch.ToLowerInvariant();

            var textMatches = baseQuery.Where(p =>
                p.Username.ToLower().Contains(term) ||
                (p.Email != null && p.Email.ToLower().Contains(term)) ||
                (p.FullName != null && p.FullName.ToLower().Contains(term)) ||
                (p.PhoneNumber != null && p.PhoneNumber.ToLower().Contains(term)) ||
                (p.BusinessName != null && p.BusinessName.ToLower().Contains(term)) ||
                (p.Address != null && p.Address.ToLower().Contains(term)) ||
                p.Id.ToString().Contains(term));

            // Parse a Supabase User ID as a Guid and compare it directly rather than
            // relying on provider-specific Guid.ToString() SQL translation.
            if (Guid.TryParse(normalizedSearch, out var searchedUserId))
                textMatches = textMatches.Union(allProfiles.Where(p => p.UserId == searchedUserId));

            baseQuery = textMatches;
        }

        var filteredProfiles = await baseQuery.CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling(filteredProfiles / (double)PageSize));
        currentPage = Math.Min(currentPage, totalPages);

        var users = await baseQuery
            .OrderByDescending(p => p.CreatedAt)
            .Skip((currentPage - 1) * PageSize)
            .Take(PageSize)
            .Select(p => new AdminUserRowViewModel
            {
                ProfileId = p.Id,
                UserId = p.UserId,
                Username = p.Username,
                Name = string.IsNullOrWhiteSpace(p.FullName) ? p.Username : p.FullName!,
                Phone = p.PhoneNumber,
                LoginDate = p.LastLoginAt,
                ShopName = p.BusinessName ?? string.Empty,
                Address = p.Address,
                IsActive = p.ActiveStatus == 1,
                SubscriptionPlan = p.SubscriptionPlan,
                SubscriptionStartsAt = p.SubscriptionStartsAt,
                SubscriptionEndsAt = p.SubscriptionEndsAt,
                CreatedAt = p.CreatedAt
            })
            .ToListAsync(cancellationToken);

        foreach (var user in users)
            PopulatePlanStatus(user, nowUtc, todayIndia, indiaTimeZone);

        var recentProfiles = await _dbContext.Profiles
            .AsNoTracking()
            .OrderByDescending(p => p.CreatedAt)
            .Take(5)
            .Select(p => new AdminRecentUserViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt
            })
            .ToListAsync(cancellationToken);

        // Build the three watchlists from the same database criteria used by the
        // summary cards. Keep the nearest-expiry records at the top.
        var expiringFreeTrialRows = await activeFreeTrialQuery
            .OrderBy(p => p.CreatedAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanLabel = "Free Trial"
            })
            .ToListAsync(cancellationToken);

        var expiringUnlimitedRows = await allProfiles
            .Where(p =>
                p.SubscriptionPlan == "unlimited" &&
                p.SubscriptionEndsAt.HasValue &&
                p.SubscriptionEndsAt >= nowUtc &&
                p.SubscriptionEndsAt <= nowUtc.AddDays(30))
            .OrderBy(p => p.SubscriptionEndsAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanEndsAt = p.SubscriptionEndsAt!.Value,
                PlanLabel = "Unlimited"
            })
            .ToListAsync(cancellationToken);

        var expiringWithin30Profiles = expiringFreeTrialRows
            .Select(item => BuildFreeTrialAlert(item, todayIndia, indiaTimeZone))
            .Concat(expiringUnlimitedRows.Select(item =>
                BuildUnlimitedAlert(item, nowUtc, todayIndia, indiaTimeZone)))
            .OrderBy(item => item.PlanEndsAt)
            .Take(8)
            .ToList();

        var expiring15FreeTrialRows = await allProfiles
            .Where(p =>
                p.SubscriptionPlan != "unlimited" &&
                p.CreatedAt >= activeTrialStartUtc &&
                p.CreatedAt < expiring15TrialEndUtc)
            .OrderBy(p => p.CreatedAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanLabel = "Free Trial"
            })
            .ToListAsync(cancellationToken);

        var expiring15UnlimitedRows = await allProfiles
            .Where(p =>
                p.SubscriptionPlan == "unlimited" &&
                p.SubscriptionEndsAt.HasValue &&
                p.SubscriptionEndsAt >= nowUtc &&
                p.SubscriptionEndsAt <= nowUtc.AddDays(15))
            .OrderBy(p => p.SubscriptionEndsAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanEndsAt = p.SubscriptionEndsAt!.Value,
                PlanLabel = "Unlimited"
            })
            .ToListAsync(cancellationToken);

        var expiringWithin15Profiles = expiring15FreeTrialRows
            .Select(item => BuildFreeTrialAlert(item, todayIndia, indiaTimeZone))
            .Concat(expiring15UnlimitedRows.Select(item =>
                BuildUnlimitedAlert(item, nowUtc, todayIndia, indiaTimeZone)))
            .OrderBy(item => item.PlanEndsAt)
            .Take(8)
            .ToList();

        var endedFreeTrialRows = await allProfiles
            .Where(p =>
                p.SubscriptionPlan != "unlimited" &&
                p.CreatedAt < activeTrialStartUtc)
            .OrderByDescending(p => p.CreatedAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanLabel = "Free Trial"
            })
            .ToListAsync(cancellationToken);

        var endedUnlimitedRows = await allProfiles
            .Where(p =>
                p.SubscriptionPlan == "unlimited" &&
                p.SubscriptionEndsAt.HasValue &&
                p.SubscriptionEndsAt < nowUtc)
            .OrderByDescending(p => p.SubscriptionEndsAt)
            .Take(8)
            .Select(p => new AdminSubscriptionAlertViewModel
            {
                ProfileId = p.Id,
                Username = p.Username,
                ShopName = p.BusinessName ?? "Shop not set",
                CreatedAt = p.CreatedAt,
                PlanEndsAt = p.SubscriptionEndsAt!.Value,
                PlanLabel = "Unlimited"
            })
            .ToListAsync(cancellationToken);

        var endedProfiles = endedFreeTrialRows
            .Select(item => BuildEndedFreeTrialAlert(item, todayIndia, indiaTimeZone))
            .Concat(endedUnlimitedRows.Select(item =>
                BuildEndedUnlimitedAlert(item, todayIndia, indiaTimeZone)))
            .OrderByDescending(item => item.PlanEndsAt)
            .Take(8)
            .ToList();

        ViewData["Title"] = "Admin Dashboard";

        return View(new AdminDashboardViewModel
        {
            StatusFilter = normalizedStatus,
            PlanFilter = normalizedPlan,
            SubscriptionStatusFilter = normalizedSubscriptionStatus,
            Search = normalizedSearch,
            CurrentPage = currentPage,
            PageSize = PageSize,
            TotalPages = totalPages,
            FilteredProfiles = filteredProfiles,
            TotalProfiles = totalProfiles,
            ActiveProfiles = activeProfiles,
            InactiveProfiles = inactiveProfiles,
            UnlimitedShops = unlimitedShops,
            FreePlanProfiles = freePlanProfiles,
            ActiveFreeTrials = activeFreeTrials,
            PlanEndedProfiles = planEndedProfiles,
            ExpiringWithin30Days = expiringWithin30Days,
            ExpiringWithin15Days = expiringWithin15Days,
            Users = users,
            RecentProfiles = recentProfiles,
            ExpiringWithin30Profiles = expiringWithin30Profiles,
            ExpiringWithin15Profiles = expiringWithin15Profiles,
            EndedProfiles = endedProfiles
        });
    }

    [HttpGet]
    public async Task<IActionResult> Unlimited(CancellationToken cancellationToken)
    {
        if (!IsAdminAuthenticated())
            return RedirectToAction(nameof(Login));

        var now = DateTime.UtcNow;

        var users = await _dbContext.Profiles
            .AsNoTracking()
            .Where(p =>
                p.SubscriptionPlan == "unlimited" &&
                (!p.SubscriptionEndsAt.HasValue || p.SubscriptionEndsAt >= now))
            .OrderBy(p => p.SubscriptionEndsAt.HasValue)
            .ThenBy(p => p.SubscriptionEndsAt)
            .ThenBy(p => p.Username)
            .Select(p => new AdminUserRowViewModel
            {
                ProfileId = p.Id,
                UserId = p.UserId,
                Username = p.Username,
                Name = string.IsNullOrWhiteSpace(p.FullName) ? p.Username : p.FullName!,
                Phone = p.PhoneNumber,
                LoginDate = p.LastLoginAt,
                ShopName = p.BusinessName ?? string.Empty,
                Address = p.Address,
                IsActive = p.ActiveStatus == 1,
                IsUnlimited = true,
                SubscriptionStartsAt = p.SubscriptionStartsAt,
                SubscriptionEndsAt = p.SubscriptionEndsAt,
                CreatedAt = p.CreatedAt
            })
            .ToListAsync(cancellationToken);

        ViewData["Title"] = "Unlimited Plan Users";
        return View(users);
    }

    [HttpGet]
    public async Task<IActionResult> Edit(long id, CancellationToken cancellationToken)
    {
        if (!IsAdminAuthenticated())
            return RedirectToAction(nameof(Login));

        if (id <= 0)
            return NotFound();

        var profile = await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (profile is null)
            return NotFound();

        var model = new AdminUserEditViewModel
        {
            ProfileId = profile.Id,
            UserId = profile.UserId,
            Username = profile.Username,
            Name = profile.FullName,
            Email = profile.Email,
            Phone = profile.PhoneNumber,
            ShopName = profile.BusinessName,
            Address = profile.Address,
            IsActive = profile.ActiveStatus == 1,
            SubscriptionPlan = NormalizeSubscriptionPlan(profile.SubscriptionPlan),
            SubscriptionStartsAt = profile.SubscriptionStartsAt,
            SubscriptionEndsAt = profile.SubscriptionEndsAt,
            LastLoginAt = profile.LastLoginAt,
            LastLogoutAt = profile.LastLogoutAt,
            CreatedAt = profile.CreatedAt
        };

        PopulateEditPlanStatus(
            model,
            model.SubscriptionPlan,
            model.SubscriptionEndsAt,
            profile.CreatedAt,
            DateTime.UtcNow,
            GetIndiaTimeZone());

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(
        long id,
        AdminUserEditViewModel model,
        CancellationToken cancellationToken)
    {
        if (!IsAdminAuthenticated())
            return RedirectToAction(nameof(Login));

        if (id <= 0 || id != model.ProfileId)
            return BadRequest();

        var profile = await _dbContext.Profiles
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (profile is null)
            return NotFound();

        model.Username = NormalizeText(model.Username, 50) ?? string.Empty;
        model.Name = NormalizeText(model.Name, 120);
        model.Phone = NormalizeText(model.Phone, 20);
        model.ShopName = NormalizeText(model.ShopName, 120);
        model.Address = NormalizeText(model.Address, 500);
        model.SubscriptionPlan = NormalizeSubscriptionPlan(model.SubscriptionPlan);

        // HTML input[type=date] binds DateTime with Kind=Unspecified. PostgreSQL
        // TIMESTAMPTZ columns require UTC DateTime values with Npgsql. Normalize the
        // selected calendar days explicitly before persisting the subscription.
        model.SubscriptionStartsAt = NormalizeSubscriptionStartDate(model.SubscriptionStartsAt);
        model.SubscriptionEndsAt = NormalizeSubscriptionEndDate(model.SubscriptionEndsAt);

        if (string.IsNullOrWhiteSpace(model.Username))
            ModelState.AddModelError(nameof(model.Username), "Username is required.");

        var normalizedUsername = model.Username.ToLowerInvariant();
        var usernameExists = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(
                p => p.Id != id && p.Username.ToLower() == normalizedUsername,
                cancellationToken);

        if (usernameExists)
            ModelState.AddModelError(nameof(model.Username), "That username is already in use.");

        if (model.SubscriptionPlan == "unlimited")
        {
            if (model.SubscriptionStartsAt.HasValue &&
                model.SubscriptionEndsAt.HasValue &&
                model.SubscriptionStartsAt.Value > model.SubscriptionEndsAt.Value)
            {
                ModelState.AddModelError(
                    nameof(model.SubscriptionEndsAt),
                    "Subscription end date cannot be before the start date.");
            }
        }
        else
        {
            model.SubscriptionStartsAt = null;
            model.SubscriptionEndsAt = null;
        }

        PopulateEditPlanStatus(
            model,
            model.SubscriptionPlan,
            model.SubscriptionEndsAt,
            profile.CreatedAt,
            DateTime.UtcNow,
            GetIndiaTimeZone());

        if (!ModelState.IsValid)
            return View(model);

        profile.Username = model.Username;
        profile.FullName = model.Name;
        profile.PhoneNumber = model.Phone;
        profile.BusinessName = model.ShopName;
        profile.Address = model.Address;
        profile.ActiveStatus = model.IsActive ? (short)1 : (short)0;

        if (model.SubscriptionPlan == "unlimited")
        {
            profile.SubscriptionPlan = "unlimited";
            profile.SubscriptionStartsAt = model.SubscriptionStartsAt ?? DateTime.UtcNow;
            profile.SubscriptionEndsAt = model.SubscriptionEndsAt;
        }
        else
        {
            profile.SubscriptionPlan = "free";
            profile.SubscriptionStartsAt = null;
            profile.SubscriptionEndsAt = null;
        }

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to update admin user profile {ProfileId}. Root database error: {RootError}",
                id,
                ex.GetBaseException().Message);
            ModelState.AddModelError(
                string.Empty,
                "User details could not be saved. Please try again.");
            PopulateEditPlanStatus(
                model,
                model.SubscriptionPlan,
                model.SubscriptionEndsAt,
                profile.CreatedAt,
                DateTime.UtcNow,
                GetIndiaTimeZone());
            return View(model);
        }

        TempData["AdminMessage"] = "User details updated successfully.";
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveUnlimited(
        long id,
        CancellationToken cancellationToken)
    {
        if (!IsAdminAuthenticated())
            return RedirectToAction(nameof(Login));

        if (id <= 0)
            return NotFound();

        var profile = await _dbContext.Profiles
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (profile is null)
            return NotFound();

        profile.SubscriptionPlan = "free";
        profile.SubscriptionStartsAt = null;
        profile.SubscriptionEndsAt = null;

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove unlimited plan for profile {ProfileId}.", id);
            TempData["AdminMessage"] = "The Unlimited Plan could not be removed. Please try again.";
            return RedirectToAction(nameof(Unlimited));
        }

        TempData["AdminMessage"] = "Unlimited Plan removed. User moved to Free Plan.";
        return RedirectToAction(nameof(Unlimited));
    }

    private static TimeZoneInfo GetIndiaTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    private static DateOnly GetIndiaDate(DateTime utcNow, TimeZoneInfo indiaTimeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(NormalizeUtc(utcNow), indiaTimeZone));

    private static DateTime IndiaStartOfDayUtc(DateOnly date, TimeZoneInfo indiaTimeZone)
    {
        var indiaMidnight = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(indiaMidnight, indiaTimeZone);
    }

    private static DateOnly GetTrialEndDate(DateTime createdAt, TimeZoneInfo indiaTimeZone)
    {
        var createdAtUtc = NormalizeUtc(createdAt);
        var createdAtIndia = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, indiaTimeZone);
        return DateOnly.FromDateTime(createdAtIndia).AddDays(30);
    }

    private static void PopulatePlanStatus(
        AdminUserRowViewModel user,
        DateTime nowUtc,
        DateOnly todayIndia,
        TimeZoneInfo indiaTimeZone)
    {
        var isUnlimitedPlan = string.Equals(
            user.SubscriptionPlan,
            "unlimited",
            StringComparison.OrdinalIgnoreCase);

        if (isUnlimitedPlan)
        {
            var endsAtUtc = user.SubscriptionEndsAt.HasValue
                ? NormalizeUtc(user.SubscriptionEndsAt.Value)
                : (DateTime?)null;

            user.IsUnlimited = !endsAtUtc.HasValue || endsAtUtc.Value >= nowUtc;
            user.IsPlanEnded = endsAtUtc.HasValue && endsAtUtc.Value < nowUtc;
            user.IsTrialActive = false;
            user.TrialDaysRemaining = 0;

            if (!endsAtUtc.HasValue)
            {
                user.PlanStatusLabel = "Unlimited · No expiry";
                user.PlanStatusClass = "unlimited";
                user.PlanEndsAt = null;
            }
            else
            {
                var indiaEndDate = TimeZoneInfo.ConvertTimeFromUtc(endsAtUtc.Value, indiaTimeZone).Date;
                user.PlanEndsAt = DateTime.SpecifyKind(indiaEndDate, DateTimeKind.Unspecified);
                user.PlanStatusLabel = user.IsPlanEnded ? "Unlimited expired" : "Unlimited active";
                user.PlanStatusClass = user.IsPlanEnded ? "danger" : "unlimited";
            }

            return;
        }

        var trialEndDate = GetTrialEndDate(user.CreatedAt, indiaTimeZone);
        var trialDaysRemaining = Math.Max(0, trialEndDate.DayNumber - todayIndia.DayNumber);

        user.IsTrialActive = trialDaysRemaining > 0;
        user.IsPlanEnded = !user.IsTrialActive;
        user.IsUnlimited = false;
        user.TrialDaysRemaining = trialDaysRemaining;
        user.PlanEndsAt = DateTime.SpecifyKind(
            trialEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        user.PlanStatusLabel = user.IsTrialActive
            ? $"Free trial · {trialDaysRemaining} days left"
            : "Trial ended";
        user.PlanStatusClass = user.IsTrialActive ? "trial" : "danger";
    }

    private static AdminSubscriptionAlertViewModel BuildFreeTrialAlert(
        AdminSubscriptionAlertViewModel item,
        DateOnly todayIndia,
        TimeZoneInfo indiaTimeZone)
    {
        var trialEndDate = GetTrialEndDate(item.CreatedAt, indiaTimeZone);
        item.PlanEndsAt = DateTime.SpecifyKind(
            trialEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        item.DaysRemaining = Math.Max(0, trialEndDate.DayNumber - todayIndia.DayNumber);
        item.TimingLabel = item.DaysRemaining == 1
            ? "1 day left"
            : $"{item.DaysRemaining} days left";
        return item;
    }

    private static AdminSubscriptionAlertViewModel BuildUnlimitedAlert(
        AdminSubscriptionAlertViewModel item,
        DateTime nowUtc,
        DateOnly todayIndia,
        TimeZoneInfo indiaTimeZone)
    {
        var endsAtUtc = NormalizeUtc(item.PlanEndsAt);
        var indiaEndDate = TimeZoneInfo.ConvertTimeFromUtc(endsAtUtc, indiaTimeZone).Date;
        item.PlanEndsAt = DateTime.SpecifyKind(indiaEndDate, DateTimeKind.Unspecified);
        item.DaysRemaining = Math.Max(0, (int)Math.Ceiling((endsAtUtc - nowUtc).TotalDays));
        item.TimingLabel = item.DaysRemaining <= 1
            ? "Expires within 1 day"
            : $"Expires in {item.DaysRemaining} days";
        return item;
    }

    private static AdminSubscriptionAlertViewModel BuildEndedFreeTrialAlert(
        AdminSubscriptionAlertViewModel item,
        DateOnly todayIndia,
        TimeZoneInfo indiaTimeZone)
    {
        var trialEndDate = GetTrialEndDate(item.CreatedAt, indiaTimeZone);
        item.PlanEndsAt = DateTime.SpecifyKind(
            trialEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        item.DaysRemaining = Math.Max(0, todayIndia.DayNumber - trialEndDate.DayNumber);
        item.TimingLabel = $"Trial ended {trialEndDate:dd MMM yyyy}";
        return item;
    }

    private static AdminSubscriptionAlertViewModel BuildEndedUnlimitedAlert(
        AdminSubscriptionAlertViewModel item,
        DateOnly todayIndia,
        TimeZoneInfo indiaTimeZone)
    {
        var endsAtUtc = NormalizeUtc(item.PlanEndsAt);
        var indiaEndDate = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(endsAtUtc, indiaTimeZone));
        item.PlanEndsAt = DateTime.SpecifyKind(
            indiaEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        item.DaysRemaining = Math.Max(0, todayIndia.DayNumber - indiaEndDate.DayNumber);
        item.TimingLabel = $"Plan ended {indiaEndDate:dd MMM yyyy}";
        return item;
    }

    private static void PopulateEditPlanStatus(
        AdminUserEditViewModel model,
        string? plan,
        DateTime? subscriptionEndsAt,
        DateTime createdAt,
        DateTime nowUtc,
        TimeZoneInfo indiaTimeZone)
    {
        var isUnlimitedPlan = string.Equals(
            plan?.Trim(),
            "unlimited",
            StringComparison.OrdinalIgnoreCase);

        if (isUnlimitedPlan)
        {
            model.TrialEndsAt = null;
            model.TrialDaysRemaining = 0;

            if (!subscriptionEndsAt.HasValue)
            {
                model.CurrentPlanStatus = "Unlimited plan · No expiry";
                model.IsCurrentPlanEnded = false;
                model.IsCurrentTrialActive = false;
                model.EffectivePlanEndsAt = null;
                return;
            }

            var endsAtUtc = NormalizeUtc(subscriptionEndsAt.Value);
            var indiaEndDate = TimeZoneInfo.ConvertTimeFromUtc(endsAtUtc, indiaTimeZone).Date;
            model.EffectivePlanEndsAt = DateTime.SpecifyKind(indiaEndDate, DateTimeKind.Unspecified);
            model.IsCurrentPlanEnded = endsAtUtc < nowUtc;
            model.IsCurrentTrialActive = false;
            model.CurrentPlanStatus = model.IsCurrentPlanEnded
                ? "Unlimited plan expired"
                : "Unlimited plan active";
            return;
        }

        var todayIndia = GetIndiaDate(nowUtc, indiaTimeZone);
        var trialEndDate = GetTrialEndDate(createdAt, indiaTimeZone);
        model.TrialDaysRemaining = Math.Max(0, trialEndDate.DayNumber - todayIndia.DayNumber);
        model.TrialEndsAt = DateTime.SpecifyKind(
            trialEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        model.EffectivePlanEndsAt = model.TrialEndsAt;
        model.IsCurrentTrialActive = model.TrialDaysRemaining > 0;
        model.IsCurrentPlanEnded = !model.IsCurrentTrialActive;
        model.CurrentPlanStatus = model.IsCurrentTrialActive
            ? $"Free trial active · {model.TrialDaysRemaining} days remaining"
            : "Free trial ended";
    }

    private static DateTime? NormalizeSubscriptionStartDate(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        // Preserve the date chosen in the admin form; store start-of-day in UTC.
        return DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc);
    }

    private static DateTime? NormalizeSubscriptionEndDate(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        // The selected end date is inclusive, so access remains active until
        // the end of that calendar day instead of expiring at 00:00.
        var selectedEndDate = value.Value.Date;
        if (selectedEndDate == DateTime.MaxValue.Date)
            return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

        var startOfNextDay = DateTime.SpecifyKind(selectedEndDate.AddDays(1), DateTimeKind.Utc);
        // PostgreSQL TIMESTAMPTZ has microsecond precision; subtract one
        // microsecond to avoid rounding into the following day.
        return startOfNextDay.AddTicks(-10);
    }

    private bool IsAdminAuthenticated() =>
        HttpContext.Session.GetString(AdminSessionKey) == "1";

    private static string NormalizeFilter(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "active" => "active",
            "inactive" => "inactive",
            _ => "all"
        };

    private static string NormalizePlanFilter(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "unlimited" => "unlimited",
            "free" => "free",
            _ => "all"
        };

    private static string NormalizeSubscriptionPlan(string? value) =>
        string.Equals(value?.Trim(), "unlimited", StringComparison.OrdinalIgnoreCase)
            ? "unlimited"
            : "free";

    private static string NormalizeSubscriptionStatusFilter(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "active-trial" => "active-trial",
            "ended" => "ended",
            "expiring-30" => "expiring-30",
            "expiring-15" => "expiring-15",
            "unlimited" => "unlimited",
            _ => "all"
        };

    private static string NormalizeSearch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return value.Trim().Length <= 100
            ? value.Trim()
            : value.Trim()[..100];
    }

    private static string? NormalizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = string.Join(
            " ",
            value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength].Trim();
    }

    private static bool FixedTimeEquals(string? left, string right)
    {
        if (left is null)
            return false;

        var leftBytes = System.Text.Encoding.UTF8.GetBytes(left);
        var rightBytes = System.Text.Encoding.UTF8.GetBytes(right);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
