using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;

namespace PharmaFlow.Filters;

public static class SubscriptionAccessContext
{
    public const string IsExpiredKey = "PharmaFlow.SubscriptionExpired";
    public const string StatusMessageKey = "PharmaFlow.SubscriptionStatusMessage";
    public const string PlanNameKey = "PharmaFlow.SubscriptionPlanName";

    public static bool IsExpired(HttpContext httpContext) =>
        httpContext.Items.TryGetValue(IsExpiredKey, out var value) &&
        value is true;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SessionAuthorizeAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        var httpContext = context.HttpContext;
        var session = httpContext.Session;
        var accessToken = session.GetString("SupabaseAccessToken");
        var userId = session.GetString("SupabaseUserId");
        var profileIdText = session.GetString("ProfileId");

        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(userId) ||
            !Guid.TryParse(userId, out _) ||
            !long.TryParse(profileIdText, out var profileId))
        {
            context.Result = new RedirectToActionResult("Login", "Account", null);
            return;
        }

        var dbContext = httpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
        var profile = await dbContext.Profiles
            .AsNoTracking()
            .Where(item => item.Id == profileId)
            .Select(item => new
            {
                item.SubscriptionPlan,
                item.SubscriptionEndsAt,
                item.CreatedAt
            })
            .SingleOrDefaultAsync(httpContext.RequestAborted);

        if (profile is null)
        {
            session.Clear();
            context.Result = new RedirectToActionResult("Login", "Account", null);
            return;
        }

        var nowUtc = DateTime.UtcNow;
        var indiaTimeZone = GetIndiaTimeZone();
        var isUnlimitedPlan = string.Equals(
            profile.SubscriptionPlan,
            "unlimited",
            StringComparison.OrdinalIgnoreCase);

        var isExpired = false;
        DateTime? effectiveEndDateIndia = null;
        string planName;

        if (isUnlimitedPlan)
        {
            planName = "Unlimited Plan";

            if (profile.SubscriptionEndsAt.HasValue)
            {
                var subscriptionEndUtc = NormalizeUtc(profile.SubscriptionEndsAt.Value);
                isExpired = subscriptionEndUtc < nowUtc;
                effectiveEndDateIndia = TimeZoneInfo
                    .ConvertTimeFromUtc(subscriptionEndUtc, indiaTimeZone)
                    .Date;
            }
        }
        else
        {
            planName = "Free Trial";

            // Keep the app's established 30-calendar-day trial calculation:
            // CreatedAt's India calendar date + 30 days. The trial is ended when
            // the remaining-day calculation reaches zero.
            var createdAtUtc = NormalizeUtc(profile.CreatedAt);
            var createdAtIndia = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, indiaTimeZone);
            var trialEndDateIndia = DateOnly.FromDateTime(createdAtIndia).AddDays(30);
            var todayIndia = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(nowUtc, indiaTimeZone));
            var daysRemaining = Math.Max(0, trialEndDateIndia.DayNumber - todayIndia.DayNumber);

            isExpired = daysRemaining == 0;
            effectiveEndDateIndia = trialEndDateIndia.ToDateTime(TimeOnly.MinValue);
        }

        if (!isExpired)
        {
            await next();
            return;
        }

        httpContext.Items[SubscriptionAccessContext.IsExpiredKey] = true;
        httpContext.Items[SubscriptionAccessContext.PlanNameKey] = planName;

        var endDateLabel = effectiveEndDateIndia?.ToString("dd MMM yyyy")
            ?? "the scheduled end date";
        var statusMessage = isUnlimitedPlan
            ? $"Your Unlimited Plan ended on {endDateLabel}."
            : $"Your free trial ended on {endDateLabel}.";

        httpContext.Items[SubscriptionAccessContext.StatusMessageKey] =
            $"{statusMessage} Your existing records remain available to view. You can continue creating bills using stock already in your inventory. Upgrade to restore the other features.";

        var controller = context.RouteData.Values["controller"]?.ToString() ?? string.Empty;
        var action = context.RouteData.Values["action"]?.ToString() ?? string.Empty;
        var method = httpContext.Request.Method;

        if (IsAllowedExpiredRequest(controller, action, method))
        {
            await next();
            return;
        }

        var isJsonRequest =
            httpContext.Request.Headers.XRequestedWith == "XMLHttpRequest" ||
            httpContext.Request.Headers.Accept.Any(value =>
                value?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);

        if (isJsonRequest)
        {
            context.Result = new JsonResult(new
            {
                message = "Your subscription has ended. Existing information is available in read-only mode. Only bill creation using existing stock is available until you upgrade."
            })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        // Do not show forms that can no longer be submitted. Send users to the
        // subscription page, where they can review the available plans.
        context.Result = new RedirectToActionResult("UnlimitedPlan", "Profile", null);
    }

    private static bool IsAllowedExpiredRequest(
        string controller,
        string action,
        string method)
    {
        if (HttpMethods.IsGet(method))
        {
            // These endpoints query the external/global medicine catalogue. Local
            // stock search in Billing/Search is intentionally left available so
            // existing products can still be billed.
            if (IsRoute(controller, action, "Billing", "SearchCatalog") ||
                IsRoute(controller, action, "Inventory", "SearchProducts") ||
                IsRoute(controller, action, "Customers", "SearchProducts"))
                return false;

            // Do not open entry forms for operations which are disabled.
            if (IsRoute(controller, action, "Inventory", "AddItem") ||
                IsRoute(controller, action, "Customers", "Create") ||
                IsRoute(controller, action, "Customers", "Payment") ||
                IsRoute(controller, action, "Customers", "CreateReminder") ||
                IsRoute(controller, action, "Branches", "Add") ||
                IsRoute(controller, action, "Staff", "Add") ||
                IsRoute(controller, action, "Business", "Setup") ||
                IsRoute(controller, action, "Profile", "Feedback"))
                return false;

            // Other GET actions remain available to display existing business
            // data. This includes Bills/Details, Inventory/Details, Customer
            // Details, reports and invoice history/review screens.
            return true;
        }

        if (!HttpMethods.IsPost(method))
            return false;

        // The sole business-data write allowed after expiry is generating a bill.
        // Generate() separately prevents implicit customer creation or modification.
        if (IsRoute(controller, action, "Billing", "Generate"))
            return true;

        // These are account/navigation actions, not pharmacy data-entry features.
        // A shop can switch to another branch with its own separate subscription
        // and can request a plan renewal through the existing WhatsApp flow.
        return IsRoute(controller, action, "Branches", "Switch") ||
               IsRoute(controller, action, "Profile", "RequestSubscription");
    }

    private static bool IsRoute(
        string actualController,
        string actualAction,
        string expectedController,
        string expectedAction) =>
        string.Equals(actualController, expectedController, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(actualAction, expectedAction, StringComparison.OrdinalIgnoreCase);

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
}
