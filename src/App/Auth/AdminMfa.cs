using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FamilyMemories.Configuration;
using FamilyMemories.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FamilyMemories.Auth;

/// <summary>
/// Family admins must use an authenticator app (D-083). Admins can see every story and change everything, so a stolen
/// email account alone must not be enough. After the email link, an admin scans a QR code once (any TOTP app), then types
/// a 6-digit code on each new device. The device then carries an "fm:mfa" claim for its usual 180 days.
/// </summary>
public sealed class AdminMfaService(UserManager<AppUser> users, SignInManager<AppUser> signIn, AppDbContext db, AppOptions options, TimeProvider clock)
{
    public const string MfaClaim = "fm:mfa";
    public const int RecoveryCodeCount = 8;
    private static readonly ConcurrentDictionary<Guid, (int Failures, DateTime Since)> Attempts = new();

    public static bool Required(AppOptions o) => o.RequireAdminMfa && !o.DemoMode;
    public static bool Verified(ClaimsPrincipal user) => user.HasClaim(MfaClaim, "1");

    public Task<bool> IsSetUpAsync(AppUser user) => users.GetTwoFactorEnabledAsync(user);

    /// <summary>The key to show while setting up (made once, kept until setup finishes or an admin resets it).</summary>
    public async Task<(string Key, string Uri)> SetupKeyAsync(AppUser user)
    {
        var key = await users.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            await users.ResetAuthenticatorKeyAsync(user);
            key = (await users.GetAuthenticatorKeyAsync(user))!;
        }
        var issuer = UrlEncoder.Default.Encode(options.AppName);
        var account = UrlEncoder.Default.Encode(user.Email ?? user.DisplayName);
        return (key, $"otpauth://totp/{issuer}:{account}?secret={key}&issuer={issuer}&digits=6");
    }

    /// <summary>"ABCD EFGH …" for typing the key in by hand.</summary>
    public static string Spaced(string key) => string.Join(' ', key.Chunk(4).Select(c => new string(c))).ToLowerInvariant();

    public enum Outcome { Ok, Wrong, TooMany }

    /// <summary>Checks a 6-digit code (or, once set up, a recovery code). Five wrong tries in 15 minutes means a wait.</summary>
    public async Task<(Outcome Outcome, IReadOnlyList<string>? RecoveryCodes)> VerifyAsync(AppUser user, string? input, HttpContext http)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (Attempts.TryGetValue(user.Id, out var a) && a.Failures >= 5 && now - a.Since < TimeSpan.FromMinutes(15)) return (Outcome.TooMany, null);
        var code = (input ?? "").Replace(" ", "").Replace("-", "").Trim();
        var setUp = await users.GetTwoFactorEnabledAsync(user);
        var ok = code.Length == 6 && code.All(char.IsDigit)
            && await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, code);
        // A recovery code ("ABCDE-12345"), typed with or without the dash or spaces; each works once.
        if (!ok && setUp && code.Length == 10)
            ok = (await users.RedeemTwoFactorRecoveryCodeAsync(user, code.ToUpperInvariant().Insert(5, "-"))).Succeeded;
        if (!ok)
        {
            Attempts.AddOrUpdate(user.Id, (1, now), (_, old) => now - old.Since > TimeSpan.FromMinutes(15) ? (1, now) : (old.Failures + 1, old.Since));
            db.AuditLog.Add(new AuditEntry { At = now, ActorId = user.Id, ActorName = user.DisplayName, Action = "mfa.failed", Summary = "A wrong authenticator code was entered" });
            await db.SaveChangesAsync();
            return (Outcome.Wrong, null);
        }
        Attempts.TryRemove(user.Id, out _);

        IReadOnlyList<string>? recovery = null;
        if (!setUp)
        {
            await users.SetTwoFactorEnabledAsync(user, true);
            recovery = [.. await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount) ?? []];
            db.AuditLog.Add(new AuditEntry { At = now, ActorId = user.Id, ActorName = user.DisplayName, Action = "mfa.setup", Summary = "Set up an authenticator app" });
        }
        else db.AuditLog.Add(new AuditEntry { At = now, ActorId = user.Id, ActorName = user.DisplayName, Action = "mfa.verified", Summary = "Signed in with an authenticator code" });
        await db.SaveChangesAsync();

        // Same device, now with the second factor: keep the device claim, add the MFA one.
        var claims = new List<Claim> { new(MfaClaim, "1") };
        if (http.User.FindFirst(DeviceService.DeviceClaim) is { } device) claims.Add(new Claim(device.Type, device.Value));
        await signIn.SignInWithClaimsAsync(await users.FindByIdAsync(user.Id.ToString()) ?? user,
            new AuthenticationProperties { IsPersistent = true, AllowRefresh = true }, claims);
        return (Outcome.Ok, recovery);
    }

    /// <summary>For a lost phone: another admin clears the authenticator and signs the person out everywhere.</summary>
    public async Task ResetAsync(AppUser user, Guid byAdminId, string byAdminName)
    {
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.ResetAuthenticatorKeyAsync(user);
        await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0);
        var now = clock.GetUtcNow().UtcDateTime;
        await db.UserDevices.Where(d => d.UserId == user.Id && d.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now));
        db.AuditLog.Add(new AuditEntry { At = now, ActorId = byAdminId, ActorName = byAdminName, Action = "mfa.reset", Summary = $"Reset {user.DisplayName}'s authenticator and signed them out everywhere", TargetType = "user", TargetId = user.Id.ToString() });
        await db.SaveChangesAsync();
    }
}

/// <summary>Until an admin has passed the authenticator step on this device, the only places they can go are that step and signing out.</summary>
public static class AdminMfaGate
{
    private static readonly string[] Open = ["/account/mfa", "/account/logout", "/account/signed-out", "/css", "/js", "/fonts", "/lib", "/img",
        "/favicon", "/healthz", "/readyz", "/display", "/error"];

    public static IApplicationBuilder UseAdminMfa(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        var options = http.RequestServices.GetRequiredService<AppOptions>();
        var user = http.User;
        if (AdminMfaService.Required(options) && user.Identity?.IsAuthenticated == true && user.IsInRole(Roles.Admin)
            && !AdminMfaService.Verified(user) && !Open.Any(p => http.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
        {
            if (http.Request.Path.StartsWithSegments("/api") || http.Request.Path.StartsWithSegments("/media") || !HttpMethods.IsGet(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var back = http.Request.Path + http.Request.QueryString;
            http.Response.Redirect("/account/mfa?returnUrl=" + Uri.EscapeDataString(back));
            return;
        }
        await next();
    });
}
