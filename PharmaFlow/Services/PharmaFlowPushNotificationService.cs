using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Models;
using WebPush;
using WebPush.Model;

namespace PharmaFlow.Services;

public interface IPharmaFlowPushNotificationService
{
    Task<bool> SendDailyStockNotificationAsync(long profileId, DateOnly localDate, CancellationToken cancellationToken);
    Task<bool> Send30DaySavingsNotificationAsync(long profileId, DateTime cycleStartUtc, DateTime cycleEndUtc, int cycleNumber, CancellationToken cancellationToken);
    Task<bool> SendTestNotificationAsync(long profileId, CancellationToken cancellationToken);
}

public sealed class PharmaFlowPushNotificationService : IPharmaFlowPushNotificationService
{
    private const string DailyNotificationType = "daily-stock";
    private const string MonthlyNotificationType = "monthly-savings";

    private readonly ApplicationDbContext _db;
    private readonly WebPushClient _webPushClient;
    private readonly IFirebaseCloudMessagingService _firebaseMessaging;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PharmaFlowPushNotificationService> _logger;

    public PharmaFlowPushNotificationService(
        ApplicationDbContext db,
        WebPushClient webPushClient,
        IFirebaseCloudMessagingService firebaseMessaging,
        IConfiguration configuration,
        ILogger<PharmaFlowPushNotificationService> logger)
    {
        _db = db;
        _webPushClient = webPushClient;
        _firebaseMessaging = firebaseMessaging;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<bool> SendDailyStockNotificationAsync(
        long profileId,
        DateOnly localDate,
        CancellationToken cancellationToken)
    {
        var periodKey = localDate.ToString("yyyy-MM-dd");
        var attemptToken = await TryClaimDispatchAsync(
            profileId,
            DailyNotificationType,
            periodKey,
            cancellationToken);

        if (!attemptToken.HasValue)
            return false;

        var dispatchCompleted = false;

        try
        {
            // Claim first so already-sent profiles do not repeatedly load stock
            // aggregates during the five-minute retry checks.
            if (!await HasActiveSubscriptionAsync(profileId, cancellationToken))
                return false;

            var stats = await GetStockStatsAsync(profileId, localDate, cancellationToken);

            var body =
                $"Expiring: {stats.ExpiringCount} products • " +
                $"At-risk value: ₹{stats.ExpiringValue.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("en-IN"))} • " +
                $"Low stock: {stats.LowStockCount} products";

            var delivered = await SendToProfileAsync(
                profileId,
                "PharmaHex Daily Stock Check",
                body,
                "/Home/Index",
                cancellationToken);

            if (delivered)
            {
                await CompleteDispatchAsync(
                    profileId,
                    DailyNotificationType,
                    periodKey,
                    attemptToken.Value,
                    cancellationToken);

                dispatchCompleted = true;
            }

            return delivered;
        }
        finally
        {
            if (!dispatchCompleted)
            {
                await ReleaseDispatchSafelyAsync(
                    profileId,
                    DailyNotificationType,
                    periodKey,
                    attemptToken.Value);
            }
        }
    }

    public async Task<bool> Send30DaySavingsNotificationAsync(
        long profileId,
        DateTime cycleStartUtc,
        DateTime cycleEndUtc,
        int cycleNumber,
        CancellationToken cancellationToken)
    {
        if (!await HasActiveSubscriptionAsync(profileId, cancellationToken))
            return false;

        var savings = await _db.PharmaFlowSavingsEvents
            .AsNoTracking()
            .Where(e =>
                e.ProfileId == profileId &&
                e.OccurredAt >= cycleStartUtc &&
                e.OccurredAt < cycleEndUtc)
            .SumAsync(e => (decimal?)e.Amount, cancellationToken) ?? 0m;

        var periodKey = $"30day-{cycleNumber}";
        var attemptToken = await TryClaimDispatchAsync(
            profileId,
            MonthlyNotificationType,
            periodKey,
            cancellationToken);

        if (!attemptToken.HasValue)
            return false;

        var dispatchCompleted = false;

        try
        {
            // Report the live stock value being monitored, not a claim that this
            // amount has already been saved. The same batch can match several
            // categories, so the combined total is calculated from a unique batch set.
            var stockWatch = await GetMonthlyStockWatchStatsAsync(profileId, cancellationToken);
            var culture = System.Globalization.CultureInfo.GetCultureInfo("en-IN");
            var body =
                $"Inventory value under watch: ₹{stockWatch.TotalValue.ToString("N2", culture)}. " +
                $"Expiring: ₹{stockWatch.ExpiringValue.ToString("N2", culture)} • " +
                $"Low stock: ₹{stockWatch.LowStockValue.ToString("N2", culture)} • " +
                $"Slow moving: ₹{stockWatch.SlowMovingValue.ToString("N2", culture)}. " +
                "Each batch is counted once in the total.";

            var delivered = await SendToProfileAsync(
                profileId,
                "PharmaHex Monthly Stock Watch",
                body,
                "/Home/Index",
                cancellationToken);

            if (delivered)
            {
                await CompleteDispatchAsync(
                    profileId,
                    MonthlyNotificationType,
                    periodKey,
                    attemptToken.Value,
                    cancellationToken);

                dispatchCompleted = true;
            }

            return delivered;
        }
        finally
        {
            if (!dispatchCompleted)
            {
                await ReleaseDispatchSafelyAsync(
                    profileId,
                    MonthlyNotificationType,
                    periodKey,
                    attemptToken.Value);
            }
        }
    }

    public async Task<bool> SendTestNotificationAsync(
        long profileId,
        CancellationToken cancellationToken)
    {
        return await SendToProfileAsync(
            profileId,
            "PharmaHex Notifications Enabled",
            "Your PharmaHex notifications are working. Daily stock alerts will arrive at 8:30 AM.",
            "/Home/Index",
            cancellationToken);
    }

    private async Task<(int ExpiringCount, decimal ExpiringValue, int LowStockCount)> GetStockStatsAsync(
        long profileId,
        DateOnly localDate,
        CancellationToken cancellationToken)
    {
        var expiryCutoff = localDate.AddDays(90);

        var stats = await _db.ProductBatches
            .AsNoTracking()
            .Where(b =>
                b.Product.ProfileId == profileId &&
                b.Product.IsActive &&
                b.IsActive &&
                !b.IsQuarantined &&
                b.QuantityOnHand > 0)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                ExpiringCount = g.Sum(b =>
                    b.ExpiryDate >= localDate && b.ExpiryDate <= expiryCutoff ? 1 : 0),
                ExpiringValue = g.Sum(b =>
                    b.ExpiryDate >= localDate && b.ExpiryDate <= expiryCutoff
                        ? b.QuantityOnHand * b.PurchaseUnitPrice
                        : 0m),
                LowStockCount = g.Sum(b =>
                    b.QuantityOnHand < 3m ? 1 : 0)
            })
            .SingleOrDefaultAsync(cancellationToken);

        var outOfStockProductCount = await _db.Products
            .AsNoTracking()
            .CountAsync(product =>
                product.ProfileId == profileId &&
                product.IsActive &&
                !product.Batches.Any(batch =>
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0m),
                cancellationToken);

        return stats is null
            ? (0, 0m, outOfStockProductCount)
            : (stats.ExpiringCount, stats.ExpiringValue, stats.LowStockCount + outOfStockProductCount);
    }

    private async Task<(decimal TotalValue, decimal ExpiringValue, decimal LowStockValue, decimal SlowMovingValue)> GetMonthlyStockWatchStatsAsync(
        long profileId,
        CancellationToken cancellationToken)
    {
        var indiaTimeZone = NotificationTimeZone.GetIndiaStandardTimeZone();
        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, indiaTimeZone));
        var expiryCutoff = today.AddDays(90);
        var slowMovingCutoffDate = today.AddMonths(-1);
        var slowMovingCutoffUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(
                slowMovingCutoffDate.ToDateTime(TimeOnly.MinValue),
                DateTimeKind.Unspecified),
            indiaTimeZone);

        // Keep the same one-month inactivity definition as the dashboard and
        // Slow Moving Products page. A product is moving when it was added,
        // restocked/batch-updated, or sold on a completed bill within the window.
        var slowMovingProductIds = await _db.Products
            .AsNoTracking()
            .Where(product =>
                product.ProfileId == profileId &&
                product.IsActive &&
                product.CreatedAt <= slowMovingCutoffUtc &&
                product.Batches.Any(batch =>
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0m))
            .Where(product =>
                !product.Batches.Any(batch => batch.UpdatedAt > slowMovingCutoffUtc) &&
                !_db.SalesBillItems.Any(item =>
                    item.ProductId == product.ProductId &&
                    item.Bill.ProfileId == profileId &&
                    item.Bill.Status == "Completed" &&
                    item.Bill.CreatedAt > slowMovingCutoffUtc))
            .Select(product => product.ProductId)
            .ToListAsync(cancellationToken);

        var usableBatches = _db.ProductBatches
            .AsNoTracking()
            .Where(batch =>
                batch.Product.ProfileId == profileId &&
                batch.Product.IsActive &&
                batch.IsActive &&
                !batch.IsQuarantined &&
                batch.QuantityOnHand > 0m);

        // Cost basis follows the dashboard's expiry-risk calculation. Fall back
        // to selling price only when a batch has no positive purchase price.
        var expiringValue = await usableBatches
            .Where(batch => batch.ExpiryDate >= today && batch.ExpiryDate <= expiryCutoff)
            .SumAsync(batch => (decimal?)(
                batch.QuantityOnHand *
                (batch.PurchaseUnitPrice > 0m
                    ? batch.PurchaseUnitPrice
                    : batch.SellingUnitPrice)),
                cancellationToken) ?? 0m;

        var lowStockValue = await usableBatches
            .Where(batch => batch.QuantityOnHand < 3m)
            .SumAsync(batch => (decimal?)(
                batch.QuantityOnHand *
                (batch.PurchaseUnitPrice > 0m
                    ? batch.PurchaseUnitPrice
                    : batch.SellingUnitPrice)),
                cancellationToken) ?? 0m;

        var slowMovingValue = slowMovingProductIds.Count == 0
            ? 0m
            : await usableBatches
                .Where(batch => slowMovingProductIds.Contains(batch.ProductId))
                .SumAsync(batch => (decimal?)(
                    batch.QuantityOnHand *
                    (batch.PurchaseUnitPrice > 0m
                        ? batch.PurchaseUnitPrice
                        : batch.SellingUnitPrice)),
                    cancellationToken) ?? 0m;

        // One row per product batch is summed once even if it is low-stock,
        // expiring and slow-moving at the same time.
        var totalValue = await usableBatches
            .Where(batch =>
                (batch.ExpiryDate >= today && batch.ExpiryDate <= expiryCutoff) ||
                batch.QuantityOnHand < 3m ||
                slowMovingProductIds.Contains(batch.ProductId))
            .SumAsync(batch => (decimal?)(
                batch.QuantityOnHand *
                (batch.PurchaseUnitPrice > 0m
                    ? batch.PurchaseUnitPrice
                    : batch.SellingUnitPrice)),
                cancellationToken) ?? 0m;

        return (totalValue, expiringValue, lowStockValue, slowMovingValue);
    }

    private async Task<bool> HasActiveSubscriptionAsync(
        long profileId,
        CancellationToken cancellationToken)
    {
        var hasBrowserSubscription = await _db.PushDeviceSubscriptions
            .AsNoTracking()
            .AnyAsync(
                s => s.ProfileId == profileId && s.IsActive,
                cancellationToken);

        if (hasBrowserSubscription)
            return true;

        return await _db.FcmDeviceTokens
            .AsNoTracking()
            .AnyAsync(
                device => device.ProfileId == profileId &&
                          device.IsActive &&
                          device.PermissionGranted,
                cancellationToken);
    }

    private async Task<Guid?> TryClaimDispatchAsync(
        long profileId,
        string notificationType,
        string periodKey,
        CancellationToken cancellationToken)
    {
        var attemptToken = Guid.NewGuid();

        var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO public.notification_dispatch_log AS existing
                (profile_id, notification_type, period_key, sent_at, status, attempted_at, attempt_token)
            VALUES
                ({profileId}, {notificationType}, {periodKey}, NOW(), 'processing', NOW(), {attemptToken})
            ON CONFLICT (profile_id, notification_type, period_key)
            DO UPDATE
            SET sent_at = NOW(),
                status = 'processing',
                attempted_at = NOW(),
                attempt_token = EXCLUDED.attempt_token
            WHERE existing.status <> 'sent'
              AND (
                    existing.attempted_at IS NULL
                    OR existing.attempted_at < NOW() - INTERVAL '5 minutes'
              );
            """,
            cancellationToken);

        return affected > 0 ? attemptToken : null;
    }

    private async Task CompleteDispatchAsync(
        long profileId,
        string notificationType,
        string periodKey,
        Guid attemptToken,
        CancellationToken cancellationToken)
    {
        var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public.notification_dispatch_log
            SET status = 'sent',
                sent_at = NOW(),
                attempted_at = NOW(),
                attempt_token = NULL
            WHERE profile_id = {profileId}
              AND notification_type = {notificationType}
              AND period_key = {periodKey}
              AND attempt_token = {attemptToken}
              AND status = 'processing';
            """,
            cancellationToken);

        if (affected == 0)
        {
            _logger.LogWarning(
                "Notification delivery succeeded but its dispatch record could not be marked sent for profile {ProfileId}, type {NotificationType}, period {PeriodKey}.",
                profileId,
                notificationType,
                periodKey);
        }
    }

    private async Task ReleaseDispatchAsync(
        long profileId,
        string notificationType,
        string periodKey,
        Guid attemptToken,
        CancellationToken cancellationToken)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM public.notification_dispatch_log
            WHERE profile_id = {profileId}
              AND notification_type = {notificationType}
              AND period_key = {periodKey}
              AND attempt_token = {attemptToken}
              AND status = 'processing';
            """,
            cancellationToken);
    }

    private async Task ReleaseDispatchSafelyAsync(
        long profileId,
        string notificationType,
        string periodKey,
        Guid attemptToken)
    {
        try
        {
            await ReleaseDispatchAsync(
                profileId,
                notificationType,
                periodKey,
                attemptToken,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // If the database is unavailable during shutdown, the five-minute
            // processing lease allows a later scheduler pass to retry this day.
            _logger.LogWarning(
                ex,
                "Could not release failed notification dispatch for profile {ProfileId}, type {NotificationType}, period {PeriodKey}.",
                profileId,
                notificationType,
                periodKey);
        }
    }

    private async Task<bool> SendToProfileAsync(
        long profileId,
        string title,
        string body,
        string url,
        CancellationToken cancellationToken)
    {
        // Keep browser Web Push and native FCM as independent delivery channels.
        // A profile may have one, the other, or both.
        var browserDelivered = await SendToBrowserSubscriptionsAsync(
            profileId,
            title,
            body,
            url,
            cancellationToken);

        var nativeDelivered = await _firebaseMessaging.SendToProfileAsync(
            profileId,
            title,
            body,
            url,
            cancellationToken);

        return browserDelivered || nativeDelivered;
    }

    private async Task<bool> SendToBrowserSubscriptionsAsync(
        long profileId,
        string title,
        string body,
        string url,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _db.PushDeviceSubscriptions
            .Where(s => s.ProfileId == profileId && s.IsActive)
            .ToListAsync(cancellationToken);

        if (subscriptions.Count == 0)
            return false;

        var subject = _configuration["WebPush:Subject"];
        var publicKey = _configuration["WebPush:PublicKey"];
        var privateKey = _configuration["WebPush:PrivateKey"];

        if (string.IsNullOrWhiteSpace(subject) ||
            string.IsNullOrWhiteSpace(publicKey) ||
            string.IsNullOrWhiteSpace(privateKey))
        {
            _logger.LogWarning(
                "Browser Web Push delivery skipped for profile {ProfileId}: VAPID configuration is missing.",
                profileId);
            return false;
        }

        var vapid = new VapidDetails(subject, publicKey, privateKey);
        var options = new WebPushOptions
        {
            VapidDetails = vapid,
            ContentEncoding = ContentEncoding.Aes128gcm,
            Urgency = Urgency.Normal
        };

        var payload = JsonSerializer.Serialize(new
        {
            title,
            body,
            url
        });

        var delivered = false;
        foreach (var item in subscriptions)
        {
            try
            {
                var subscription = new PushSubscription(
                    item.Endpoint,
                    item.P256dh,
                    item.Auth);

                await _webPushClient.SendNotificationAsync(
                    subscription,
                    payload,
                    options,
                    cancellationToken);

                item.LastSuccessAt = DateTime.UtcNow;
                item.UpdatedAt = DateTime.UtcNow;
                delivered = true;
            }
            catch (WebPushException ex) when (
                ex.StatusCode == HttpStatusCode.Gone ||
                ex.StatusCode == HttpStatusCode.NotFound)
            {
                item.IsActive = false;
                item.LastFailureAt = DateTime.UtcNow;
                item.UpdatedAt = DateTime.UtcNow;
                _logger.LogInformation(
                    "Removed expired browser push subscription {SubscriptionId} for profile {ProfileId}.",
                    item.SubscriptionId,
                    profileId);
            }
            catch (Exception ex)
            {
                item.LastFailureAt = DateTime.UtcNow;
                item.UpdatedAt = DateTime.UtcNow;
                _logger.LogWarning(
                    ex,
                    "Browser push delivery failed for subscription {SubscriptionId}, profile {ProfileId}.",
                    item.SubscriptionId,
                    profileId);
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        return delivered;
    }
}

internal static class NotificationTimeZone
{
    public static TimeZoneInfo GetIndiaStandardTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
        }
    }
}
