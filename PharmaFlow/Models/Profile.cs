using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PharmaFlow.Models;

[Table("profiles", Schema = "public")]
public sealed class Profile
{
    [Key]
    public long Id { get; set; }

    [Column("user_id")]
    public Guid UserId { get; set; }

    // NULL for the owner's primary shop; secondary shop profiles point to that
    // primary profile. All existing business tables remain scoped by Profile.Id.
    [Column("owner_profile_id")]
    public long? OwnerProfileId { get; set; }

    [Required]
    [Column("username")]
    public string Username { get; set; } = string.Empty;

    [Column("email")]
    public string? Email { get; set; }

    [Column("business_name")]
    public string? BusinessName { get; set; }

    [Column("phone_number")]
    public string? PhoneNumber { get; set; }

    [Column("full_name")]
    public string? FullName { get; set; }

    [Column("address")]
    public string? Address { get; set; }

    [Column("profile_photo_url")]
    public string? ProfilePhotoUrl { get; set; }

    [Column("dashboard_background_url")]
    public string? DashboardBackgroundUrl { get; set; }

    [Column("upi_qr_code_url")]
    public string? UpiQrCodeUrl { get; set; }

    [Column("subscription_plan")]
    public string SubscriptionPlan { get; set; } = "free";

    [Column("subscription_starts_at")]
    public DateTime? SubscriptionStartsAt { get; set; }

    [Column("subscription_ends_at")]
    public DateTime? SubscriptionEndsAt { get; set; }

    [Column("active_status")]
    public short ActiveStatus { get; set; }

    [Column("last_login_at")]
    public DateTime? LastLoginAt { get; set; }

    [Column("last_logout_at")]
    public DateTime? LastLogoutAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("notification_cycle_start_at")]
    public DateTime? NotificationCycleStartAt { get; set; }
}
