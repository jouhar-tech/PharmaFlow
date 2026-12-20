using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;

namespace PharmaFlow.Filters;

public sealed class SubscriptionAccessFilter : IAsyncActionFilter
{
    private static readonly HashSet<(string Controller, string Action)> BlockedGetActions =
    [
        ("Billing", "SearchCatalog"),
        ("Inventory", "SearchProducts"),
        ("Inventory", "AddItem"),
        ("InvoiceCapture", "Review"),
        ("InvoiceCapture", "BatchReview"),
        ("Customers", "Create"),
        ("Customers", "CreateReminder"),
        ("Customers", "Payment"),
        ("Profile", "Settings"),
        ("Profile", "Account"),
        ("Profile", "Feedback"),
        ("Business", "Setup"),
        ("Branches", "Add"),
        ("Staff", "Add")
    ];

    private static readonly HashSet<(string Controller, string Action)> AllowedPostActions =
    [
        ("Billing", "Generate"),
        ("Profile", "RequestSubscription"),
        ("Branches", "Switch"),
        ("Account", "Login"),
        ("Account", "Signup"),
        ("Account", "GoogleNativeSignIn"),
        ("Account", "Logout"),
        ("Account", "TouchSession")
    ];

    private readonly ApplicationDbContext _dbContext;

    public SubscriptionAccessFilter(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        var httpContext = context.HttpContext;
        if (!long.TryParse(httpContext.Session.GetString("ProfileId"), out var profileId))
        {
            await next();
            return;
        }

        var subscription = await _dbContext.Profiles
            .AsNoTracking()
            .Where(profile => profile.Id == profileId)
            .Select(profile => new
            {
                profile.CreatedAt,
                profile.SubscriptionPlan,
                profile.SubscriptionEndsAt
            })
            .SingleOrDefaultAsync(httpContext.RequestAborted);

        if (subscription is null)
        {
            await next();
            return;
        }

        var nowUtc = DateTime.UtcNow;
        var isUnlimited = string.Equals(
            subscription.SubscriptionPlan,
            "unlimited",
            StringComparison.OrdinalIgnoreCase);

        var isPlanActive = isUnlimited
            ? !subscription.SubscriptionEndsAt.HasValue ||
              NormalizeUtc(subscription.SubscriptionEndsAt.Value) >= nowUtc
            : IsFreeTrialActive(subscription.CreatedAt, nowUtc);

        if (isPlanActive)
        {
            httpContext.Session.Remove("SubscriptionAccessNoticeShown");
            await next();
            return;
        }

        httpContext.Items["SubscriptionAccessRestricted"] = true;

        var route = (
            Convert.ToString(context.RouteData.Values["controller"]) ?? string.Empty,
            Convert.ToString(context.RouteData.Values["action"]) ?? string.Empty);

        var planType = isUnlimited ? "Unlimited subscription" : "30-day free trial";
        var message = isUnlimited
            ? "Your Unlimited subscription has expired. You can still view your existing data and create bills using your current inventory. Renew your plan to restore product, customer and inventory management."
            : "Your 30-day free trial has ended. You can still view your existing data and create bills using your current inventory. Upgrade to an Unlimited plan to restore product, customer and inventory management.";

        if (context.Controller is Controller controller)
        {
            controller.ViewData["SubscriptionAccessRestricted"] = true;
            controller.ViewData["SubscriptionAccessMessage"] = message;
            controller.ViewData["SubscriptionAccessPlanType"] = planType;

            var isUpgradePage = route == ("Profile", "UnlimitedPlan");
            var noticeAlreadyShown = httpContext.Session.GetString("SubscriptionAccessNoticeShown") == "true";
            controller.ViewData["SubscriptionAccessShowPopup"] = !isUpgradePage && !noticeAlreadyShown;

        }

        if (IsAllowedReadOnlyGet(route, httpContext.Request.Method) ||
            IsAllowedWrite(route, httpContext.Request.Method))
        {
            if (HttpMethods.IsGet(httpContext.Request.Method) &&
                context.Controller is Controller &&
                route != ("Profile", "UnlimitedPlan") &&
                httpContext.Session.GetString("SubscriptionAccessNoticeShown") != "true")
            {
                httpContext.Session.SetString("SubscriptionAccessNoticeShown", "true");
            }

            await next();
            return;
        }

        var isJsonRequest =
            httpContext.Request.Headers["X-Requested-With"] == "XMLHttpRequest" ||
            httpContext.Request.Headers["Accept"].Any(value =>
                value?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);

        if (isJsonRequest)
        {
            context.Result = new ObjectResult(new
            {
                code = "subscription_expired",
                message,
                upgradeUrl = "/Profile/UnlimitedPlan"
            })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        context.Result = new RedirectToActionResult(
            "UnlimitedPlan",
            "Profile",
            new { accessExpired = true });
    }

    private static bool IsAllowedReadOnlyGet(
        (string Controller, string Action) route,
        string method) =>
        HttpMethods.IsGet(method) && !BlockedGetActions.Contains(route);

    private static bool IsAllowedWrite(
        (string Controller, string Action) route,
        string method) =>
        HttpMethods.IsPost(method) && AllowedPostActions.Contains(route);

    private static bool IsFreeTrialActive(DateTime createdAt, DateTime nowUtc)
    {
        var indiaTimeZone = GetIndiaTimeZone();
        var createdAtUtc = NormalizeUtc(createdAt);
        var createdAtIndia = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, indiaTimeZone);
        var todayIndia = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(nowUtc, indiaTimeZone));
        var trialEndDate = DateOnly.FromDateTime(createdAtIndia).AddDays(30);

        return trialEndDate.DayNumber - todayIndia.DayNumber > 0;
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    private static TimeZoneInfo GetIndiaTimeZone() =>
        TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "India Standard Time" : "Asia/Kolkata");
}
