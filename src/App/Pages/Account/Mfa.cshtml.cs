using FamilyMemories.Auth;
using FamilyMemories.Configuration;
using FamilyMemories.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace FamilyMemories.Pages.Account;

/// <summary>The authenticator step for admins (D-083): set it up once with a QR code, then a 6-digit code on each new device.</summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MfaModel(AdminMfaService mfa, UserManager<AppUser> users, AppOptions options) : PageModel
{
    public bool SetUp { get; private set; }
    public string? QrDataUri { get; private set; }
    public string? Key { get; private set; }
    public IReadOnlyList<string>? RecoveryCodes { get; private set; }
    public string? Error { get; private set; }
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }

    private async Task<AppUser?> LoadAsync()
    {
        if (User.Identity?.IsAuthenticated != true || !User.IsInRole(Roles.Admin)) return null;
        var user = await users.GetUserAsync(User);
        if (user is null) return null;
        SetUp = await mfa.IsSetUpAsync(user);
        if (!SetUp)
        {
            var (key, uri) = await mfa.SetupKeyAsync(user);
            Key = AdminMfaService.Spaced(key);
            QrDataUri = FamilyMemories.Pages.Admin.Users.LoginCardModel.QrPng(uri);
        }
        return user;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await LoadAsync() is null) return LocalRedirect("/");
        if (AdminMfaService.Verified(User) || !AdminMfaService.Required(options)) return LocalRedirect(SafeReturn());
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? code)
    {
        var user = await LoadAsync();
        if (user is null) return LocalRedirect("/");
        var (outcome, recovery) = await mfa.VerifyAsync(user, code, HttpContext);
        switch (outcome)
        {
            case AdminMfaService.Outcome.TooMany:
                Error = "Too many wrong codes. Please wait 15 minutes and try again.";
                return Page();
            case AdminMfaService.Outcome.Wrong:
                Error = SetUp ? "That code didn't match. Use the newest code in your authenticator app, or one of your recovery codes."
                              : "That code didn't match. Check the app shows this site, then type the 6 digits it shows now.";
                return Page();
        }
        if (recovery is { Count: > 0 })
        {
            RecoveryCodes = recovery;   // shown once
            return Page();
        }
        return LocalRedirect(SafeReturn());
    }

    public string SafeReturn() => Url.IsLocalUrl(ReturnUrl) && !ReturnUrl!.StartsWith("/account/mfa", StringComparison.OrdinalIgnoreCase) ? ReturnUrl : "/";
}
