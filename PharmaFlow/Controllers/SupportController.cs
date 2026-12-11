using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class SupportController : Controller
{
    private const string WhatsAppNumber = "919611678864";
    private const string SupportEmail = "mahammadjouhar@gmail.com";

    private readonly ApplicationDbContext _dbContext;

    public SupportController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> WhatsApp(CancellationToken cancellationToken)
    {
        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        var message = BuildSupportMessage(profile, owner);
        var url = $"https://wa.me/{WhatsAppNumber}?text={Uri.EscapeDataString(message)}";

        return Redirect(url);
    }

    [HttpGet]
    public async Task<IActionResult> Email(CancellationToken cancellationToken)
    {
        var profile = await GetCurrentProfileAsync(cancellationToken);
        if (profile is null)
            return RedirectToAction("Login", "Account");

        var owner = await GetOwnerProfileAsync(profile, cancellationToken);
        if (owner is null)
            return RedirectToAction("Login", "Account");

        var ticketLabel = $"PF-{profile.Id:D6}";
        var subject = $"PharmaHex Support - {profile.BusinessName} - {ticketLabel}";
        var body = BuildSupportMessage(profile, owner);

        var url = $"mailto:{SupportEmail}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}";
        return Redirect(url);
    }

    private async Task<Models.Profile?> GetCurrentProfileAsync(CancellationToken cancellationToken)
    {
        var profileId = HttpContext.Session.GetString("ProfileId");
        if (!long.TryParse(profileId, out var id))
            return null;

        return await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
    }

    private async Task<Models.Profile?> GetOwnerProfileAsync(
        Models.Profile activeShop,
        CancellationToken cancellationToken)
    {
        var ownerProfileId = activeShop.OwnerProfileId ?? activeShop.Id;
        return await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(owner =>
                owner.Id == ownerProfileId &&
                owner.UserId == activeShop.UserId &&
                owner.OwnerProfileId == null,
                cancellationToken);
    }

    private static string BuildSupportMessage(
        Models.Profile shop,
        Models.Profile owner)
    {
        var name = !string.IsNullOrWhiteSpace(owner.FullName)
            ? owner.FullName.Trim()
            : owner.Username;

        var shopName = string.IsNullOrWhiteSpace(shop.BusinessName)
            ? "Not provided"
            : shop.BusinessName.Trim();

        var plan = string.Equals(shop.SubscriptionPlan, "unlimited", StringComparison.OrdinalIgnoreCase)
            && (!shop.SubscriptionEndsAt.HasValue || shop.SubscriptionEndsAt.Value > DateTime.UtcNow)
            ? "Unlimited User"
            : "Free / Trial User";

        var ownerPhone = string.IsNullOrWhiteSpace(owner.PhoneNumber)
            ? "Not provided"
            : owner.PhoneNumber.Trim();

        var shopPhone = string.IsNullOrWhiteSpace(shop.PhoneNumber)
            ? "Not provided"
            : shop.PhoneNumber.Trim();

        var lines = new List<string>
        {
            "Hi PharmaHex Customer Support,",
            string.Empty,
            "I need assistance with PharmaHex.",
            string.Empty,
            $"Shop Profile ID: {shop.Id}",
            $"Shop Name: {shopName}",
            $"Shop Contact: {shopPhone}",
            $"Owner Profile ID: {owner.Id}",
            $"Owner Name: {name}",
            $"Owner Registered Phone: {ownerPhone}"
        };

        if (!string.IsNullOrWhiteSpace(shop.Address))
            lines.Add($"Shop Address: {shop.Address.Trim()}");

        lines.Add($"Shop Subscription: {plan}");
        lines.Add(string.Empty);
        lines.Add("Issue / Request:");

        return string.Join(Environment.NewLine, lines);
    }
}
