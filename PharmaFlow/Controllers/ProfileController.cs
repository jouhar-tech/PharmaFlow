using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Globalization;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class ProfileController : Controller
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<ProfileController> _logger;
    private readonly IHttpClientFactory _httpClientFactory;

    public ProfileController(
        ApplicationDbContext dbContext,
        ILogger<ProfileController> logger,
        IHttpClientFactory httpClientFactory)
    {
        _dbContext = dbContext;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        ViewBag.BranchCount = await _dbContext.Profiles
            .AsNoTracking()
            .CountAsync(item =>
                item.UserId == owner.UserId &&
                (item.Id == owner.Id || item.OwnerProfileId == owner.Id),
                cancellationToken);

        var staff = IsStaff()
            ? await GetCurrentStaffAsync(profile.Id, cancellationToken)
            : null;
        if (IsStaff() && staff is null)
            return RedirectToAction("Login", "Account");

        var model = new ProfileViewModel
        {
            // Shop details are branch-specific. Owners share account identity
            // across shops; staff see their own staff-account details.
            BusinessName = profile.BusinessName ?? string.Empty,
            Username = staff is null ? owner.Username : staff.FullName,
            PhoneNumber = staff is null ? owner.PhoneNumber : staff.PhoneNumber,
            Email = staff is null ? owner.Email ?? string.Empty : staff.Email ?? string.Empty,
            ProfilePhotoUrl = staff is null ? owner.ProfilePhotoUrl : staff.ProfilePhotoUrl
        };

        PopulateSubscriptionCard(model, profile);
        return View(model);
    }

    [HttpGet]
    public async Task<IActionResult> Settings(CancellationToken cancellationToken)
    {
        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        var staff = IsStaff()
            ? await GetCurrentStaffAsync(profile.Id, cancellationToken)
            : null;
        if (IsStaff() && staff is null)
            return RedirectToAction("Login", "Account");

        return View(new ProfileViewModel
        {
            BusinessName = profile.BusinessName ?? string.Empty,
            Username = staff is null ? owner.Username : staff.FullName,
            PhoneNumber = staff is null ? owner.PhoneNumber : staff.PhoneNumber,
            Email = staff is null ? owner.Email ?? string.Empty : staff.Email ?? string.Empty,
            UpiQrCodeUrl = profile.UpiQrCodeUrl
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> UploadUpiQrCode(
        IFormFile? upiQrCodePhoto,
        CancellationToken cancellationToken)
    {
        if (IsStaff())
            return Forbid();

        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        if (upiQrCodePhoto is null || upiQrCodePhoto.Length == 0)
        {
            TempData["UpiQrError"] = "Choose your shop's UPI QR image before uploading.";
            return RedirectToAction(nameof(Settings));
        }

        if (upiQrCodePhoto.Length > 5 * 1024 * 1024)
        {
            TempData["UpiQrError"] = "The UPI QR image must be 5 MB or smaller.";
            return RedirectToAction(nameof(Settings));
        }

        var extension = Path.GetExtension(upiQrCodePhoto.FileName).ToLowerInvariant();
        var allowedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png",
            [".webp"] = "image/webp"
        };

        if (!allowedTypes.TryGetValue(extension, out var expectedContentType) ||
            !string.Equals(upiQrCodePhoto.ContentType, expectedContentType, StringComparison.OrdinalIgnoreCase) ||
            !HasValidImageSignature(upiQrCodePhoto, expectedContentType))
        {
            TempData["UpiQrError"] = "Upload a valid JPG, PNG or WebP QR image.";
            return RedirectToAction(nameof(Settings));
        }

        var previousQrUrl = profile.UpiQrCodeUrl;
        var uploadedQrUrl = await UploadUpiQrCodeAsync(
            upiQrCodePhoto,
            profile.UserId,
            extension,
            cancellationToken);

        if (uploadedQrUrl is null)
        {
            TempData["UpiQrError"] = "The UPI QR image could not be uploaded. Check your connection and try again.";
            return RedirectToAction(nameof(Settings));
        }

        profile.UpiQrCodeUrl = uploadedQrUrl;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            profile.UpiQrCodeUrl = previousQrUrl;
            _logger.LogError(ex, "Failed to save UPI QR image URL for profile {ProfileId}.", profile.Id);
            await DeleteUpiQrCodeObjectAsync(uploadedQrUrl, profile.UserId, CancellationToken.None);
            TempData["UpiQrError"] = "The QR image uploaded, but its settings could not be saved. Please retry.";
            return RedirectToAction(nameof(Settings));
        }

        if (!string.IsNullOrWhiteSpace(previousQrUrl))
            await DeleteUpiQrCodeObjectAsync(previousQrUrl, profile.UserId, CancellationToken.None);

        TempData["UpiQrMessage"] = "Shop UPI QR code saved successfully. It will appear on bills paid using UPI.";
        return RedirectToAction(nameof(Settings));
    }

    [HttpGet]
    public async Task<IActionResult> Account(CancellationToken cancellationToken)
    {
        if (IsStaff())
            return RedirectToAction(nameof(Index));

        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        return View(new ProfileViewModel
        {
            BusinessName = profile.BusinessName ?? string.Empty,
            Username = owner.Username,
            FullName = owner.FullName,
            PhoneNumber = owner.PhoneNumber,
            Email = owner.Email ?? string.Empty,
            Address = profile.Address,
            ProfilePhotoUrl = owner.ProfilePhotoUrl
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> Account(ProfileViewModel model, CancellationToken cancellationToken)
    {
        if (IsStaff())
            return RedirectToAction(nameof(Index));

        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        var currentPhotoUrl = owner.ProfilePhotoUrl;
        var requestedEmail = model.Email?.Trim() ?? string.Empty;
        model.Email = requestedEmail;
        model.ProfilePhotoUrl = currentPhotoUrl;

        if (!ModelState.IsValid)
            return View(model);

        if (!string.Equals(requestedEmail, owner.Email, StringComparison.OrdinalIgnoreCase))
        {
            var emailTaken = await _dbContext.Profiles
                .AsNoTracking()
                .AnyAsync(
                    p => p.OwnerProfileId == null &&
                         p.Id != owner.Id &&
                         p.Email != null &&
                         p.Email.ToLower() == requestedEmail.ToLower(),
                    cancellationToken);

            if (emailTaken)
            {
                ModelState.AddModelError(nameof(model.Email), "This email is already associated with another PharmaHex account.");
                return View(model);
            }
        }

        var username = model.Username.Trim();
        var usernameTaken = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(p =>
                p.OwnerProfileId == null &&
                p.Id != owner.Id &&
                p.Username.ToLower() == username.ToLower(),
                cancellationToken);

        if (usernameTaken)
        {
            ModelState.AddModelError(nameof(model.Username), "This username is already taken.");
            return View(model);
        }

        string? uploadedPhotoUrl = null;
        if (model.ProfilePhoto is not null)
        {
            if (model.ProfilePhoto.Length == 0 || model.ProfilePhoto.Length > 5 * 1024 * 1024)
            {
                ModelState.AddModelError(nameof(model.ProfilePhoto), "Choose a profile photo up to 5 MB.");
                return View(model);
            }

            var extension = Path.GetExtension(model.ProfilePhoto.FileName).ToLowerInvariant();
            var allowedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [".jpg"] = "image/jpeg",
                [".jpeg"] = "image/jpeg",
                [".png"] = "image/png",
                [".webp"] = "image/webp"
            };

            if (!allowedTypes.TryGetValue(extension, out var expectedContentType) ||
                !string.Equals(model.ProfilePhoto.ContentType, expectedContentType, StringComparison.OrdinalIgnoreCase))
            {
                ModelState.AddModelError(nameof(model.ProfilePhoto), "Only JPG, PNG or WebP profile photos are allowed.");
                return View(model);
            }

            uploadedPhotoUrl = await UploadProfilePhotoAsync(model.ProfilePhoto, owner.Id, cancellationToken);
            if (uploadedPhotoUrl is null)
            {
                ModelState.AddModelError(nameof(model.ProfilePhoto), "The profile photo could not be uploaded. Please try again.");
                return View(model);
            }
        }

        // Business name/address are branch-specific. Contact identity and profile
        // photo are shared at the owner-account level.
        profile.BusinessName = model.BusinessName.Trim();
        profile.Address = string.IsNullOrWhiteSpace(model.Address) ? null : model.Address.Trim();
        owner.Username = username;
        owner.FullName = string.IsNullOrWhiteSpace(model.FullName) ? null : model.FullName.Trim();
        owner.PhoneNumber = string.IsNullOrWhiteSpace(model.PhoneNumber) ? null : model.PhoneNumber.Trim();
        owner.ProfilePhotoUrl = uploadedPhotoUrl ?? currentPhotoUrl;

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to update owner {OwnerProfileId} and shop {ShopProfileId}.",
                owner.Id,
                profile.Id);
            ModelState.AddModelError(string.Empty, "Your profile could not be saved. Please try again.");
            model.Email = requestedEmail;
            model.ProfilePhotoUrl = currentPhotoUrl;
            return View(model);
        }

        if (!string.Equals(requestedEmail, owner.Email, StringComparison.OrdinalIgnoreCase))
        {
            var emailChangeRequested = await RequestEmailChangeAsync(requestedEmail, cancellationToken);
            if (!emailChangeRequested)
            {
                ModelState.AddModelError(nameof(model.Email), "Shop details were saved, but the email change could not be started. Please try again.");
                model.ProfilePhotoUrl = owner.ProfilePhotoUrl;
                TempData["ProfileMessage"] = "Your shop details were saved.";
                return View(model);
            }

            TempData["ProfileMessage"] =
                $"Shop details saved. Email change requested for {requestedEmail}. Confirm the verification link; after the email changes, sign in with the new email once to sync your account.";
        }
        else
        {
            TempData["ProfileMessage"] = "Shop and account details updated successfully.";
        }

        HttpContext.Session.SetString("BusinessName", profile.BusinessName ?? string.Empty);
        HttpContext.Session.SetString("Username", owner.Username);

        return RedirectToAction(nameof(Account));
    }
    [HttpGet]
    public async Task<IActionResult> BusinessSummary(CancellationToken cancellationToken)
    {
        if (string.Equals(HttpContext.Session.GetString("UserRole"), "Staff", StringComparison.OrdinalIgnoreCase))
            return RedirectToAction(nameof(Index));

        if (!long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
            return RedirectToAction("Login", "Account");

        var indiaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");
        var todayIndia = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, indiaTimeZone));
        var monthStartUtc = TimeZoneInfo.ConvertTimeToUtc(
            new DateTime(todayIndia.Year, todayIndia.Month, 1, 0, 0, 0, DateTimeKind.Unspecified),
            indiaTimeZone);
        var tomorrowUtc = TimeZoneInfo.ConvertTimeToUtc(
            todayIndia.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified),
            indiaTimeZone);

        var monthBills = _dbContext.SalesBills
            .AsNoTracking()
            .Where(bill =>
                bill.ProfileId == profileId &&
                bill.Status == "Completed" &&
                bill.CreatedAt >= monthStartUtc &&
                bill.CreatedAt < tomorrowUtc);

        var monthSales = await monthBills
            .SumAsync(bill => bill.TotalAmount, cancellationToken);

        var monthBillIds = await monthBills
            .Select(bill => bill.BillId)
            .ToListAsync(cancellationToken);

        var monthItems = await _dbContext.SalesBillItems
            .AsNoTracking()
            .Where(item => monthBillIds.Contains(item.BillId))
            .Select(item => new
            {
                item.LineTotal,
                item.Quantity,
                item.PurchaseUnitPrice
            })
            .ToListAsync(cancellationToken);

        var todaySales = await _dbContext.SalesBills
            .AsNoTracking()
            .Where(bill =>
                bill.ProfileId == profileId &&
                bill.Status == "Completed" &&
                bill.CreatedAt >= tomorrowUtc.Subtract(TimeSpan.FromDays(1)) &&
                bill.CreatedAt < tomorrowUtc)
            .SumAsync(bill => bill.TotalAmount, cancellationToken);

        var stockValue = await _dbContext.ProductBatches
            .AsNoTracking()
            .Where(batch =>
                batch.Product.ProfileId == profileId &&
                batch.Product.IsActive &&
                batch.IsActive &&
                !batch.IsQuarantined &&
                batch.QuantityOnHand > 0)
            .SumAsync(batch => batch.QuantityOnHand * batch.SellingUnitPrice, cancellationToken);

        var customerBalances = await _dbContext.CustomerLedgerEntries
            .AsNoTracking()
            .Where(entry => entry.ProfileId == profileId)
            .GroupBy(entry => entry.CustomerId)
            .Select(group => group.Sum(entry => entry.BalanceChange))
            .ToListAsync(cancellationToken);

        return View(new BusinessSummaryViewModel
        {
            TodaySales = todaySales,
            MonthSales = monthSales,
            MonthProfit = monthItems.Sum(item => item.LineTotal - item.PurchaseUnitPrice * item.Quantity),
            StockValue = stockValue,
            CustomerOutstanding = customerBalances.Where(balance => balance > 0m).Sum(),
            CustomersWithOutstanding = customerBalances.Count(balance => balance > 0m)
        });
    }

    [HttpGet]
    public async Task<IActionResult> UnlimitedPlan(CancellationToken cancellationToken)
    {
        var shop = await GetCurrentProfileAsync(cancellationToken);
        if (shop is null)
            return RedirectToAction("Login", "Account");

        ViewBag.ActiveShopName = shop.BusinessName ?? "Your shop";
        ViewBag.ActiveShopProfileId = shop.Id;
        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestSubscription(
        string? plan,
        CancellationToken cancellationToken)
    {
        if (IsStaff())
            return Forbid();

        var shop = await GetCurrentProfileAsync(cancellationToken);
        if (shop is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(shop, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        // Prices and duration are resolved server-side; the browser submits only a plan key.
        (string Name, string Price, string Duration, string Bonus)? selectedPlan =
            (plan ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "monthly" => ("Monthly", "₹299", "1 month", "No extra days"),
                "six-month" => ("6 Month", "₹1,699", "6 months", "10 additional days"),
                "annual" => ("Annual", "₹3,299", "12 months", "1 additional month"),
                _ => null
            };

        if (selectedPlan is null)
        {
            TempData["SubscriptionRequestError"] = "Please select one of the available subscription plans.";
            return RedirectToAction(nameof(UnlimitedPlan));
        }

        var planDetails = selectedPlan.Value;
        var customerName = !string.IsNullOrWhiteSpace(owner.FullName)
            ? owner.FullName.Trim()
            : owner.Username;
        var shopName = string.IsNullOrWhiteSpace(shop.BusinessName)
            ? "Not provided"
            : shop.BusinessName.Trim();
        var ownerPhone = string.IsNullOrWhiteSpace(owner.PhoneNumber)
            ? "Not provided"
            : owner.PhoneNumber.Trim();
        var ownerEmail = string.IsNullOrWhiteSpace(owner.Email)
            ? "Not provided"
            : owner.Email.Trim();
        var shopPhone = string.IsNullOrWhiteSpace(shop.PhoneNumber)
            ? "Not provided"
            : shop.PhoneNumber.Trim();
        var shopAddress = string.IsNullOrWhiteSpace(shop.Address)
            ? "Not provided"
            : shop.Address.Trim();
        var currentPlan = string.IsNullOrWhiteSpace(shop.SubscriptionPlan)
            ? "free"
            : shop.SubscriptionPlan.Trim();
        var currentPlanEnd = shop.SubscriptionEndsAt?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)
            ?? "Not set";

        var indiaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");
        var requestedAt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, indiaTimeZone)
            .ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture);

        var message = string.Join("\n",
        [
            "*PHARMAHEX — SHOP SUBSCRIPTION ENQUIRY*",
            string.Empty,
            "*Shop requesting subscription*",
            $"Shop / Branch name: {shopName}",
            $"Shop Profile ID: {shop.Id}",
            $"Shop contact number: {shopPhone}",
            $"Shop address: {shopAddress}",
            $"Current shop plan: {currentPlan}",
            $"Current shop plan end date: {currentPlanEnd}",
            string.Empty,
            "*Owner account details*",
            $"Owner name: {customerName}",
            $"Owner Profile ID: {owner.Id}",
            $"Registered phone: {ownerPhone}",
            $"Email: {ownerEmail}",
            string.Empty,
            "*Selected subscription plan*",
            $"Plan: {planDetails.Name}",
            $"Price: {planDetails.Price}",
            $"Base validity: {planDetails.Duration}",
            $"Extra access: {planDetails.Bonus}",
            $"Request time: {requestedAt} IST",
            string.Empty,
            "Please activate the selected subscription for the shop identified above. This request is for this shop only; other shops under the same owner have separate subscriptions.",
            string.Empty,
            "Note: This is a subscription request only. No payment has been made through the app."
        ]);

        const string whatsappBusinessNumber = "919611678864";
        var whatsappUrl = $"https://wa.me/{whatsappBusinessNumber}?text={Uri.EscapeDataString(message)}";
        return Redirect(whatsappUrl);
    }
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(ProfileViewModel model, CancellationToken cancellationToken)
    {
        if (IsStaff())
            return RedirectToAction(nameof(Index));

        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        if (!ModelState.IsValid)
            return View(model);

        var username = model.Username.Trim();
        var usernameTaken = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(p =>
                p.OwnerProfileId == null &&
                p.Id != owner.Id &&
                p.Username.ToLower() == username.ToLower(),
                cancellationToken);

        if (usernameTaken)
        {
            ModelState.AddModelError(nameof(model.Username), "This username is already taken.");
            return View(model);
        }

        profile.BusinessName = model.BusinessName.Trim();
        owner.Username = username;
        owner.PhoneNumber = string.IsNullOrWhiteSpace(model.PhoneNumber)
            ? null
            : model.PhoneNumber.Trim();

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update owner {OwnerProfileId} and shop {ShopProfileId}.", owner.Id, profile.Id);
            ModelState.AddModelError(
                string.Empty,
                "Your profile could not be saved. No changes were applied.");
            return View(model);
        }

        HttpContext.Session.SetString("BusinessName", profile.BusinessName ?? string.Empty);
        HttpContext.Session.SetString("Username", owner.Username);

        TempData["ProfileMessage"] = "Profile updated successfully.";
        return RedirectToAction(nameof(Index));
    }
    [HttpGet]
    public IActionResult Feedback() => View(new FeedbackViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Feedback(FeedbackViewModel model, CancellationToken cancellationToken)
    {
        var allowedTags = new[]
        {
            "Usability",
            "App Design",
            "Performance",
            "Customer Support",
            "Features"
        };

        model.SelectedTags = model.SelectedTags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag.Trim())
            .Where(tag => allowedTags.Contains(tag, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (!ModelState.IsValid)
            return View(model);

        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var feedback = new Feedback
        {
            ProfileId = profile.Id,
            Rating = model.Rating,
            Message = model.Message.Trim(),
            Tags = model.SelectedTags.Count == 0 ? null : string.Join(", ", model.SelectedTags),
            CreatedAt = DateTime.UtcNow
        };

        _dbContext.Set<Feedback>().Add(feedback);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save feedback for profile {ProfileId}.", profile.Id);
            ModelState.AddModelError(
                string.Empty,
                "Your feedback could not be submitted. Please try again.");
            return View(model);
        }

        TempData["FeedbackMessage"] = "Thank you. Your feedback has been submitted.";
        return RedirectToAction(nameof(Feedback));
    }

    private static void PopulateSubscriptionCard(ProfileViewModel model, Profile profile)
    {
        var nowUtc = DateTime.UtcNow;
        var indiaTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");

        var createdAtUtc = profile.CreatedAt.Kind switch
        {
            DateTimeKind.Utc => profile.CreatedAt,
            DateTimeKind.Local => profile.CreatedAt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(profile.CreatedAt, DateTimeKind.Utc)
        };
        var createdAtIndia = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, indiaTimeZone);
        var todayIndia = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(nowUtc, indiaTimeZone));

        // Every shop profile receives its own 30-calendar-day trial from that shop's
        // CreatedAt. Paid-plan dates remain stored on the individual shop profile.
        var trialEndDate = DateOnly.FromDateTime(createdAtIndia).AddDays(30);
        var trialDaysRemaining = Math.Max(0, trialEndDate.DayNumber - todayIndia.DayNumber);

        var hasUnlimitedPlan = string.Equals(
            profile.SubscriptionPlan,
            "unlimited",
            StringComparison.OrdinalIgnoreCase);
        var endsAtUtc = profile.SubscriptionEndsAt.HasValue
            ? NormalizeUtc(profile.SubscriptionEndsAt.Value)
            : (DateTime?)null;

        // Match the existing Admin subscription-status rule: an Unlimited plan is
        // active until its end date; a null end date means no expiry.
        var isPremiumActive = hasUnlimitedPlan &&
                              (!endsAtUtc.HasValue || endsAtUtc.Value >= nowUtc);
        var isPremiumExpired = hasUnlimitedPlan &&
                               endsAtUtc.HasValue &&
                               endsAtUtc.Value < nowUtc;
        var isTrialActive = !hasUnlimitedPlan && trialDaysRemaining > 0;

        model.IsPremiumPlanActive = isPremiumActive;
        model.IsPremiumPlanExpired = isPremiumExpired;
        model.IsTrialActive = isTrialActive;
        model.TrialHasEnded = !hasUnlimitedPlan && trialDaysRemaining == 0;
        model.TrialDaysRemaining = trialDaysRemaining;
        model.TrialProgressPercent = Math.Clamp(
            (int)Math.Round(trialDaysRemaining / 30d * 100d, MidpointRounding.AwayFromZero),
            0,
            100);
        model.TrialEndsAt = DateTime.SpecifyKind(
            trialEndDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);

        if (endsAtUtc.HasValue)
        {
            var premiumEndIndia = TimeZoneInfo.ConvertTimeFromUtc(endsAtUtc.Value, indiaTimeZone);
            model.PremiumEndsAt = DateTime.SpecifyKind(
                premiumEndIndia.Date,
                DateTimeKind.Unspecified);
        }
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    private static bool HasValidImageSignature(IFormFile file, string contentType)
    {
        using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = stream.Read(header, 0, header.Length);

        return contentType switch
        {
            "image/jpeg" => read >= 3 &&
                            header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
            "image/png" => read >= 8 &&
                           header.AsSpan(0, 8).SequenceEqual(new byte[]
                           {
                               0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A
                           }),
            "image/webp" => read >= 12 &&
                            header[0] == (byte)'R' && header[1] == (byte)'I' &&
                            header[2] == (byte)'F' && header[3] == (byte)'F' &&
                            header[8] == (byte)'W' && header[9] == (byte)'E' &&
                            header[10] == (byte)'B' && header[11] == (byte)'P',
            _ => false
        };
    }

    private async Task<string?> UploadUpiQrCodeAsync(
        IFormFile file,
        Guid userId,
        string extension,
        CancellationToken cancellationToken)
    {
        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = configuration["Supabase:Url"]?.TrimEnd('/');
        var anonKey = configuration["Supabase:AnonKey"];

        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(baseUrl) ||
            string.IsNullOrWhiteSpace(anonKey))
            return null;

        var objectPath = $"{userId:D}/upi-qr/{Guid.NewGuid():N}{extension}";
        var escapedPath = string.Join("/", objectPath.Split('/').Select(Uri.EscapeDataString));
        var client = _httpClientFactory.CreateClient();

        using var stream = file.OpenReadStream();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl}/storage/v1/object/pharmacy-upi-qr/{escapedPath}");
        request.Headers.Add("apikey", anonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("x-upsert", "false");
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Shop UPI QR upload failed with status {StatusCode} for profile user {UserId}.",
                    response.StatusCode,
                    userId);
                return null;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Shop UPI QR upload request failed for profile user {UserId}.", userId);
            return null;
        }

        return $"{baseUrl}/storage/v1/object/public/pharmacy-upi-qr/{escapedPath}";
    }

    private async Task DeleteUpiQrCodeObjectAsync(
        string? publicUrl,
        Guid userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(publicUrl))
            return;

        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = configuration["Supabase:Url"]?.TrimEnd('/');
        var anonKey = configuration["Supabase:AnonKey"];
        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(anonKey) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var configuredUri) ||
            !Uri.TryCreate(publicUrl, UriKind.Absolute, out var publicUri) ||
            !string.Equals(configuredUri.Authority, publicUri.Authority, StringComparison.OrdinalIgnoreCase))
            return;

        const string publicObjectPrefix = "/storage/v1/object/public/pharmacy-upi-qr/";
        var prefixIndex = publicUri.AbsolutePath.IndexOf(publicObjectPrefix, StringComparison.Ordinal);
        if (prefixIndex < 0)
            return;

        var encodedObjectPath = publicUri.AbsolutePath[(prefixIndex + publicObjectPrefix.Length)..];
        var pathSegments = encodedObjectPath.Split('/');
        if (pathSegments.Length != 3 ||
            !string.Equals(Uri.UnescapeDataString(pathSegments[0]), userId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Uri.UnescapeDataString(pathSegments[1]), "upi-qr", StringComparison.Ordinal))
            return;

        var objectPath = string.Join("/", pathSegments.Select(Uri.UnescapeDataString));
        var client = _httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{baseUrl}/storage/v1/object/pharmacy-upi-qr");
        request.Headers.Add("apikey", anonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new { prefixes = new[] { objectPath } });

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode &&
                response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogWarning(
                    "Old shop UPI QR cleanup failed with status {StatusCode} for profile user {UserId}.",
                    response.StatusCode,
                    userId);
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Old shop UPI QR cleanup request failed for profile user {UserId}.", userId);
        }
    }

    private async Task<string?> UploadProfilePhotoAsync(
        IFormFile file,
        long profileId,
        CancellationToken cancellationToken)
    {
        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = configuration["Supabase:Url"]?.TrimEnd('/');
        var anonKey = configuration["Supabase:AnonKey"];

        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(baseUrl) ||
            string.IsNullOrWhiteSpace(anonKey))
            return null;

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var objectPath = $"profile/{profileId}/{Guid.NewGuid():N}{extension}";
        var client = _httpClientFactory.CreateClient();

        using var stream = file.OpenReadStream();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl}/storage/v1/object/staff-photos/{objectPath}");
        request.Headers.Add("apikey", anonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("x-upsert", "false");
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Profile photo upload failed with status {StatusCode}.", response.StatusCode);
            return null;
        }

        return $"{baseUrl}/storage/v1/object/public/staff-photos/{objectPath}";
    }

    private async Task<bool> RequestEmailChangeAsync(string email, CancellationToken cancellationToken)
    {
        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = configuration["Supabase:Url"]?.TrimEnd('/');
        var anonKey = configuration["Supabase:AnonKey"];

        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(baseUrl) ||
            string.IsNullOrWhiteSpace(anonKey))
            return false;

        var client = _httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/auth/v1/user");
        request.Headers.Add("apikey", anonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new { email });

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return true;

            _logger.LogWarning("Supabase email-change request failed with status {StatusCode}.", response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Supabase email-change request could not be completed.");
            return false;
        }
    }

    private bool IsStaff() =>
        string.Equals(
            HttpContext.Session.GetString("UserRole"),
            "Staff",
            StringComparison.OrdinalIgnoreCase);

    private async Task<Models.Profile?> GetCurrentProfileAsync(CancellationToken cancellationToken)
    {
        var profileId = HttpContext.Session.GetString("ProfileId");
        if (!long.TryParse(profileId, out var id))
            return null;

        return await _dbContext.Profiles
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
    }

    private async Task<Models.Profile?> GetOwnerProfileAsync(
        Models.Profile activeShop,
        CancellationToken cancellationToken)
    {
        var ownerProfileId = activeShop.OwnerProfileId ?? activeShop.Id;
        return await _dbContext.Profiles
            .SingleOrDefaultAsync(owner =>
                owner.Id == ownerProfileId &&
                owner.UserId == activeShop.UserId &&
                owner.OwnerProfileId == null,
                cancellationToken);
    }

    private async Task<Models.Staff?> GetCurrentStaffAsync(
        long profileId,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(HttpContext.Session.GetString("StaffId"), out var staffId))
            return null;

        return await _dbContext.Staff
            .AsNoTracking()
            .SingleOrDefaultAsync(staff =>
                staff.StaffId == staffId &&
                staff.ProfileId == profileId &&
                staff.IsActive,
                cancellationToken);
    }
}
