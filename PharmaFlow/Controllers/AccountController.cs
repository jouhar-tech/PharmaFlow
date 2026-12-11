using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PharmaFlow.Data;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;
using PharmaFlow.Services;

namespace PharmaFlow.Controllers;

public class AccountController : Controller
{
    private readonly ISupabaseAuthService _authService;
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<AccountController> _logger;

    public AccountController(
        ISupabaseAuthService authService,
        ApplicationDbContext dbContext,
        ILogger<AccountController> logger)
    {
        _authService = authService;
        _dbContext = dbContext;
        _logger = logger;
    }

    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Login()
    {
        // Median and browser launches commonly open the site's root URL, which
        // maps to Account/Login. Reuse the existing server-side session instead
        // of showing the login form again when the user is already signed in.
        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var userId = HttpContext.Session.GetString("SupabaseUserId");
        var profileId = HttpContext.Session.GetString("ProfileId");

        if (!string.IsNullOrWhiteSpace(accessToken) &&
            !string.IsNullOrWhiteSpace(userId) &&
            Guid.TryParse(userId, out _) &&
            long.TryParse(profileId, out _))
        {
            return RedirectAfterAuthentication(
                HttpContext.Session.GetString("BusinessName"));
        }

        ViewBag.GoogleNativeState = CreateGoogleNativeState();
        return View(new LoginViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.GoogleNativeState = CreateGoogleNativeState();
            return View(model);
        }

        var identifier = model.Username.Trim();
        var normalizedPhone = NormalizePhone(identifier);

        var staff = await _dbContext.Staff
            .AsNoTracking()
            .SingleOrDefaultAsync(s =>
                s.IsActive &&
                ((normalizedPhone != null && s.PhoneNumber == normalizedPhone) ||
                 (identifier.Contains("@", StringComparison.Ordinal) &&
                  s.Email != null && s.Email.ToLower() == identifier.ToLowerInvariant())),
                cancellationToken);

        if (staff is not null)
        {
            var staffLoginIdentifier = !string.IsNullOrWhiteSpace(staff.Email)
                ? staff.Email
                : staff.PhoneNumber!;
            var staffLoginEmail = _authService.GetStaffLoginEmail(staffLoginIdentifier);
            var staffResult = await _authService.LoginAsync(staffLoginEmail, model.Password, cancellationToken);

            if (!staffResult.Success ||
                string.IsNullOrWhiteSpace(staffResult.UserId) ||
                !Guid.TryParse(staffResult.UserId, out var staffUserId) ||
                staffUserId != staff.AuthUserId)
            {
                ModelState.AddModelError(string.Empty, "Invalid login details.");
                ViewBag.GoogleNativeState = CreateGoogleNativeState();
                return View(model);
            }

            var profile = await _dbContext.Profiles
                .AsNoTracking()
                .SingleOrDefaultAsync(p => p.Id == staff.ProfileId, cancellationToken);

            if (profile is null)
            {
                ModelState.AddModelError(string.Empty, "This pharmacy account is no longer available.");
                ViewBag.GoogleNativeState = CreateGoogleNativeState();
                return View(model);
            }

            SetStaffAuthenticatedSession(staffResult, staff, profile);
            await MarkStaffActiveAsync(staff.StaffId, cancellationToken);
            var staffLoginAt = DateTime.UtcNow;
            await _dbContext.Profiles
                .Where(p => p.Id == profile.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ActiveStatus, (short)1)
                    .SetProperty(p => p.LastLoginAt, staffLoginAt),
                    cancellationToken);
            return RedirectToAction("Index", "Home");
        }

        var normalizedUsername = identifier.ToLowerInvariant();

        // A login identity belongs to the primary profile only. Secondary shop
        // profiles share the same Supabase user_id but are not separate logins.
        var ownerProfile = await _dbContext.Profiles
            .AsNoTracking()
            .SingleOrDefaultAsync(p =>
                p.OwnerProfileId == null &&
                (p.Username.ToLower() == normalizedUsername ||
                 (!string.IsNullOrWhiteSpace(p.Email) && p.Email == identifier.ToLowerInvariant()) ||
                 (!string.IsNullOrWhiteSpace(p.PhoneNumber) && normalizedPhone != null && p.PhoneNumber == normalizedPhone)),
                cancellationToken);

        SupabaseAuthResult? result = null;

        if (ownerProfile is not null && !string.IsNullOrWhiteSpace(ownerProfile.Email))
            result = await _authService.LoginAsync(ownerProfile.Email, model.Password, cancellationToken);

        // If a user has confirmed an email change in Supabase, the profile row
        // may still contain the previous email until their next successful login.
        // Authenticate with the entered email and resolve the owner by Auth user ID.
        if ((result is null || !result.Success) &&
            identifier.Contains("@", StringComparison.Ordinal) &&
            !string.Equals(identifier, ownerProfile?.Email, StringComparison.OrdinalIgnoreCase))
        {
            var emailLoginResult = await _authService.LoginAsync(identifier, model.Password, cancellationToken);
            if (emailLoginResult.Success &&
                Guid.TryParse(emailLoginResult.UserId, out var emailLoginUserId))
            {
                var profileByAuthId = await _dbContext.Profiles
                    .AsNoTracking()
                    .SingleOrDefaultAsync(
                        p => p.UserId == emailLoginUserId && p.OwnerProfileId == null,
                        cancellationToken);

                if (profileByAuthId is not null)
                {
                    ownerProfile = profileByAuthId;
                    result = emailLoginResult;
                }
            }
        }

        if (ownerProfile is null ||
            result is null ||
            !result.Success ||
            string.IsNullOrWhiteSpace(result.UserId) ||
            !Guid.TryParse(result.UserId, out var authenticatedUserId) ||
            authenticatedUserId != ownerProfile.UserId)
        {
            ModelState.AddModelError(string.Empty, "Invalid username, email, phone or password.");
            ViewBag.GoogleNativeState = CreateGoogleNativeState();
                return View(model);
        }

        // Sync a newly confirmed Supabase email to the local profile after the
        // user signs in with it. Never write an unverified requested email here.
        if (!string.IsNullOrWhiteSpace(result.Email) &&
            !string.Equals(ownerProfile.Email, result.Email, StringComparison.OrdinalIgnoreCase))
        {
            var trackedProfile = await _dbContext.Profiles
                .SingleOrDefaultAsync(p => p.Id == ownerProfile.Id, cancellationToken);

            if (trackedProfile is not null)
            {
                trackedProfile.Email = result.Email.Trim().ToLowerInvariant();
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    ownerProfile = trackedProfile;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not sync the confirmed Supabase email for profile {ProfileId}.", ownerProfile.Id);
                }
            }
        }

        SetAuthenticatedSession(result, ownerProfile.Id, ownerProfile.BusinessName, ownerProfile.Username);
        await MarkProfileActiveAsync(ownerProfile.Id, cancellationToken);
        return RedirectAfterAuthentication(ownerProfile.BusinessName);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TouchSession(CancellationToken cancellationToken)
    {
        var role = HttpContext.Session.GetString("UserRole");
        var profileIdText = HttpContext.Session.GetString("ProfileId");
        var accessToken = HttpContext.Session.GetString("SupabaseAccessToken");
        var userIdText = HttpContext.Session.GetString("SupabaseUserId");

        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(userIdText) ||
            !Guid.TryParse(userIdText, out var authenticatedSessionUserId) ||
            !long.TryParse(profileIdText, out var profileId))
        {
            return Unauthorized();
        }

        var now = DateTime.UtcNow;

        if (string.Equals(role, "Staff", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(HttpContext.Session.GetString("StaffId"), out var staffId))
            {
                HttpContext.Session.Clear();
                return Unauthorized();
            }

            var staff = await _dbContext.Staff
                .AsNoTracking()
                .Where(s =>
                    s.StaffId == staffId &&
                    s.ProfileId == profileId &&
                    s.IsActive &&
                    s.AuthUserId == authenticatedSessionUserId)
                .Select(s => new { s.StaffId, s.LastLoginAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (staff is null)
            {
                HttpContext.Session.Clear();
                return Unauthorized();
            }

            return NoContent();
        }

        // Keep this endpoint cheap: one indexed profile lookup/update only when
        // the client decides a new app-open/resume event needs to be recorded.
        var profile = await _dbContext.Profiles
            .AsNoTracking()
            .Where(p => p.Id == profileId)
            .Select(p => new { p.Id, p.ActiveStatus, p.LastLoginAt })
            .SingleOrDefaultAsync(cancellationToken);

        if (profile is null || profile.ActiveStatus != 1)
        {
            HttpContext.Session.Clear();
            return Unauthorized();
        }

        var cutoff = now.AddDays(-60);

        if (profile.LastLoginAt.HasValue && profile.LastLoginAt.Value <= cutoff)
        {
            await _dbContext.Profiles
                .Where(p => p.Id == profileId && p.ActiveStatus == 1)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ActiveStatus, (short)0)
                    .SetProperty(p => p.LastLogoutAt, now), cancellationToken);

            HttpContext.Session.Clear();
            return Unauthorized();
        }

        await _dbContext.Profiles
            .Where(p => p.Id == profileId && p.ActiveStatus == 1)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.LastLoginAt, now), cancellationToken);

        return NoContent();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        try
        {
            if (long.TryParse(HttpContext.Session.GetString("StaffId"), out var staffId))
                await MarkStaffInactiveAsync(staffId, cancellationToken);
            else if (long.TryParse(HttpContext.Session.GetString("ProfileId"), out var profileId))
                await MarkProfileInactiveAsync(profileId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update profile active status during logout.");
        }
        finally
        {
            HttpContext.Session.Clear();
        }

        TempData["AuthMessage"] = "You have been logged out successfully.";
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult Signup() => View(new SignupViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Signup(SignupViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return View(model);

        var username = model.Username.Trim();
        var normalizedUsername = username.ToLowerInvariant();
        var normalizedEmail = model.Email.Trim().ToLowerInvariant();

        var usernameExists = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(
                p => p.OwnerProfileId == null &&
                     p.Username.ToLower() == normalizedUsername,
                cancellationToken);

        if (usernameExists)
        {
            ModelState.AddModelError(nameof(model.Username), "This username is already taken.");
            return View(model);
        }

        var emailExists = await _dbContext.Profiles
            .AsNoTracking()
            .AnyAsync(
                p => p.OwnerProfileId == null &&
                     p.Email != null &&
                     p.Email.ToLower() == normalizedEmail,
                cancellationToken);

        if (emailExists)
        {
            ModelState.AddModelError(nameof(model.Email), "This email is already associated with a PharmaFlow account.");
            return View(model);
        }

        var result = await _authService.SignUpAsync(
            normalizedEmail, model.Password, username, model.PhoneNumber, cancellationToken);

        if (!result.Success)
        {
            ModelState.AddModelError(string.Empty, result.Error ?? "Unable to create account.");
            return View(model);
        }

        // Supabase's auth.users trigger creates the profile row, but the current
        // trigger only copies full_name and phone_number. Persist username and
        // email here as well so the owner can immediately log in with either.
        if (!Guid.TryParse(result.UserId, out var authUserId))
        {
            _logger.LogError(
                "Supabase signup succeeded but did not return a valid user ID for {Email}.",
                normalizedEmail);
            ModelState.AddModelError(
                string.Empty,
                "Your account was created, but its profile could not be initialized. Please contact support before trying again.");
            return View(model);
        }

        var profile = await _dbContext.Profiles
            .SingleOrDefaultAsync(
                p => p.UserId == authUserId && p.OwnerProfileId == null,
                cancellationToken);

        if (profile is null)
        {
            profile = new Profile
            {
                UserId = authUserId,
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Profiles.Add(profile);
        }

        profile.Username = username;
        profile.Email = normalizedEmail;
        profile.FullName = username;
        profile.PhoneNumber = NormalizePhone(model.PhoneNumber);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Supabase signup succeeded, but PharmaFlow profile details could not be saved for user {UserId}.",
                authUserId);
            ModelState.AddModelError(
                string.Empty,
                "Your account was created, but your profile details could not be saved. Please contact support before trying again. Do not create another account with the same email.");
            return View(model);
        }

        if (!string.IsNullOrWhiteSpace(result.AccessToken))
            HttpContext.Session.SetString("SupabaseAccessToken", result.AccessToken);

        TempData["AuthMessage"] = "Account created successfully. Please check your email if verification is required.";
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public async Task<IActionResult> GoogleNativeCallback(
        string? idToken,
        string? type,
        string? state,
        string? error,
        CancellationToken cancellationToken)
    {
        var expectedState = HttpContext.Session.GetString("GoogleNativeState");
        HttpContext.Session.Remove("GoogleNativeState");

        if (string.IsNullOrWhiteSpace(expectedState) ||
            string.IsNullOrWhiteSpace(state) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedState),
                Encoding.UTF8.GetBytes(state)))
        {
            TempData["AuthError"] = "Google sign-in could not be verified. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        if (!string.IsNullOrWhiteSpace(error) ||
            !string.Equals(type, "google", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(idToken))
        {
            TempData["AuthError"] = "Google sign-in was cancelled or could not be completed.";
            return RedirectToAction(nameof(Login));
        }

        return await CompleteGoogleNativeSignInAsync(idToken, cancellationToken);
    }

    private async Task<IActionResult> CompleteGoogleNativeSignInAsync(
        string idToken,
        CancellationToken cancellationToken)
    {
        // Supabase verifies Google's ID-token signature, issuer, audience and expiry.
        var result = await _authService.SignInWithGoogleIdTokenAsync(idToken, cancellationToken);
        if (!result.Success ||
            string.IsNullOrWhiteSpace(result.UserId) ||
            !Guid.TryParse(result.UserId, out var userId))
        {
            _logger.LogWarning("Median native Google sign-in was rejected by Supabase: {Error}", result.Error);
            TempData["AuthError"] = result.Error ?? "Google sign-in failed. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        var profile = await _dbContext.Profiles.SingleOrDefaultAsync(
            p => p.UserId == userId && p.OwnerProfileId == null,
            cancellationToken);

        if (profile is null)
        {
            if (string.IsNullOrWhiteSpace(result.Email))
            {
                TempData["AuthError"] = "Google account email could not be retrieved.";
                return RedirectToAction(nameof(Login));
            }

            profile = new Profile
            {
                UserId = userId,
                Username = await CreateUniqueUsernameAsync(result.Email, cancellationToken),
                Email = result.Email,
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Profiles.Add(profile);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        else if (string.IsNullOrWhiteSpace(profile.Email) && !string.IsNullOrWhiteSpace(result.Email))
        {
            profile.Email = result.Email;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        SetAuthenticatedSession(result, profile.Id, profile.BusinessName, profile.Username);
        await MarkProfileActiveAsync(profile.Id, cancellationToken);

        SetGooglePhoneSetupRequirement(profile);

        return RedirectAfterAuthentication(profile.BusinessName);
    }

    private string CreateGoogleNativeState()
    {
        var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        HttpContext.Session.SetString("GoogleNativeState", state);
        return state;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GoogleNativeSignIn(
        string? idToken,
        string? type,
        string? error,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            _logger.LogWarning("Median native Google sign-in returned an error: {Error}", error);
            TempData["AuthError"] = "Google sign-in could not be completed. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        if (!string.Equals(type, "google", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(idToken))
        {
            _logger.LogWarning("Median native Google sign-in returned an incomplete response.");
            TempData["AuthError"] = "Google did not return a valid sign-in token. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        return await CompleteGoogleNativeSignInAsync(idToken, cancellationToken);
    }

    public IActionResult GoogleLogin()
    {
        var redirectUri = Url.Action(nameof(GoogleCallback), "Account", null, Request.Scheme)!;
        var codeVerifier = SupabaseAuthService.CreateCodeVerifier();
        var codeChallenge = SupabaseAuthService.CreateCodeChallenge(codeVerifier);

        HttpContext.Session.SetString("GoogleCodeVerifier", codeVerifier);
        return Redirect(_authService.GetGoogleLoginUrl(redirectUri, codeChallenge));
    }

    [HttpGet]
    public async Task<IActionResult> GoogleCallback(string? code, string? error, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code))
        {
            TempData["AuthError"] = "Google sign-in could not be completed.";
            return RedirectToAction(nameof(Login));
        }

        var codeVerifier = HttpContext.Session.GetString("GoogleCodeVerifier");
        HttpContext.Session.Remove("GoogleCodeVerifier");

        if (string.IsNullOrWhiteSpace(codeVerifier))
        {
            TempData["AuthError"] = "Google sign-in session expired. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        var result = await _authService.ExchangeGoogleCodeAsync(code, codeVerifier, cancellationToken);
        if (!result.Success || string.IsNullOrWhiteSpace(result.UserId) || !Guid.TryParse(result.UserId, out var userId))
        {
            TempData["AuthError"] = result.Error ?? "Google sign-in failed. Please try again.";
            return RedirectToAction(nameof(Login));
        }

        var profile = await _dbContext.Profiles.SingleOrDefaultAsync(
            p => p.UserId == userId && p.OwnerProfileId == null,
            cancellationToken);

        if (profile is null)
        {
            if (string.IsNullOrWhiteSpace(result.Email))
            {
                TempData["AuthError"] = "Google account email could not be retrieved.";
                return RedirectToAction(nameof(Login));
            }

            profile = new Profile
            {
                UserId = userId,
                Username = await CreateUniqueUsernameAsync(result.Email, cancellationToken),
                Email = result.Email,
                CreatedAt = DateTime.UtcNow
            };
            _dbContext.Profiles.Add(profile);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        else if (string.IsNullOrWhiteSpace(profile.Email) && !string.IsNullOrWhiteSpace(result.Email))
        {
            profile.Email = result.Email;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        SetAuthenticatedSession(result, profile.Id, profile.BusinessName, profile.Username);
        await MarkProfileActiveAsync(profile.Id, cancellationToken);

        SetGooglePhoneSetupRequirement(profile);

        return RedirectAfterAuthentication(profile.BusinessName);
    }

    private void SetStaffAuthenticatedSession(SupabaseAuthResult result, Staff staff, Profile profile)
    {
        HttpContext.Session.SetString("SupabaseAccessToken", result.AccessToken!);
        HttpContext.Session.SetString("SupabaseUserId", result.UserId!);
        HttpContext.Session.SetString("ProfileId", profile.Id.ToString());
        HttpContext.Session.SetString("OwnerProfileId", (profile.OwnerProfileId ?? profile.Id).ToString());
        HttpContext.Session.SetString("StaffId", staff.StaffId.ToString());
        HttpContext.Session.SetString("UserRole", "Staff");
        HttpContext.Session.SetString("Username", staff.FullName);

        if (!string.IsNullOrWhiteSpace(profile.BusinessName))
            HttpContext.Session.SetString("BusinessName", profile.BusinessName);
        else
            HttpContext.Session.Remove("BusinessName");
    }

    private async Task MarkStaffActiveAsync(long staffId, CancellationToken cancellationToken)
    {
        await _dbContext.Staff
            .Where(s => s.StaffId == staffId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.LastLoginAt, DateTime.UtcNow), cancellationToken);
    }

    private async Task MarkStaffInactiveAsync(long staffId, CancellationToken cancellationToken)
    {
        await _dbContext.Staff
            .Where(s => s.StaffId == staffId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.LastLogoutAt, DateTime.UtcNow), cancellationToken);
    }

    private static string? NormalizePhone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("91") && digits.Length == 12) return "+" + digits;
        if (digits.Length == 10) return "+91" + digits;
        return value.Trim();
    }

    private void SetAuthenticatedSession(SupabaseAuthResult result, long profileId, string? businessName, string username)
    {
        HttpContext.Session.SetString("SupabaseAccessToken", result.AccessToken!);
        HttpContext.Session.SetString("SupabaseUserId", result.UserId!);
        HttpContext.Session.SetString("ProfileId", profileId.ToString());
        HttpContext.Session.SetString("OwnerProfileId", profileId.ToString());
        HttpContext.Session.SetString("Username", username);
        HttpContext.Session.SetString("UserRole", "Owner");
        HttpContext.Session.Remove("StaffId");
        HttpContext.Session.Remove("GoogleProfileSetupRequired");

        if (!string.IsNullOrWhiteSpace(businessName))
            HttpContext.Session.SetString("BusinessName", businessName);
        else
            HttpContext.Session.Remove("BusinessName");
    }

    private async Task MarkProfileActiveAsync(long profileId, CancellationToken cancellationToken)
    {
        try
        {
            var now = DateTime.UtcNow;

            // Keep LastLoginAt as the most recent real app activity.
            // NotificationCycleStartAt is initialized only once so the 30-day
            // savings cycle does not move forward every time the user opens the app.
            var existingCycleStart = await _dbContext.Profiles
                .AsNoTracking()
                .Where(p => p.Id == profileId)
                .Select(p => p.NotificationCycleStartAt)
                .SingleOrDefaultAsync(cancellationToken);

            var cycleStart = existingCycleStart ?? now;

            await _dbContext.Profiles
                .Where(p => p.Id == profileId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ActiveStatus, (short)1)
                    .SetProperty(p => p.LastLoginAt, now)
                    .SetProperty(p => p.NotificationCycleStartAt, cycleStart), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update profile activity during login for profile {ProfileId}.", profileId);
        }
    }

    private async Task MarkProfileInactiveAsync(long profileId, CancellationToken cancellationToken)
    {
        await _dbContext.Profiles
            .Where(p => p.Id == profileId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.ActiveStatus, (short)0)
                .SetProperty(p => p.LastLogoutAt, DateTime.UtcNow), cancellationToken);
    }

    private void SetGooglePhoneSetupRequirement(Profile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.PhoneNumber))
            HttpContext.Session.SetString("GoogleProfileSetupRequired", "true");
        else
            HttpContext.Session.Remove("GoogleProfileSetupRequired");
    }

    private IActionResult RedirectAfterAuthentication(string? businessName)
    {
        if (HttpContext.Session.GetString("GoogleProfileSetupRequired") == "true" ||
            string.IsNullOrWhiteSpace(businessName))
        {
            return RedirectToAction("Setup", "Business");
        }

        return RedirectToAction("Index", "Home");
    }

    private async Task<string> CreateUniqueUsernameAsync(string email, CancellationToken cancellationToken)
    {
        var localPart = email.Split('@')[0];
        var baseUsername = new string(localPart.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(baseUsername)) baseUsername = "user";

        var username = baseUsername;
        var suffix = 1;
        while (await _dbContext.Profiles.AnyAsync(
                   p => p.OwnerProfileId == null &&
                        p.Username.ToLower() == username.ToLower(),
                   cancellationToken))
            username = $"{baseUsername}{suffix++}";

        return username;
    }
}
