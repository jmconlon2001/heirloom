using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FamilyMemories.Data;
using FamilyMemories.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace FamilyMemories.Tests;

/// <summary>What an authenticator app does (RFC 6238, SHA-1, 30 seconds, 6 digits), so tests can type the code.</summary>
public static class Totp
{
    public static string Code(string base32Key, DateTimeOffset at)
    {
        var key = Base32(base32Key.Replace(" ", "").ToUpperInvariant());
        var counter = BitConverter.GetBytes(at.ToUnixTimeSeconds() / 30);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(key, counter);
        var offset = hash[^1] & 0x0f;
        var value = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6");
    }

    private static byte[] Base32(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return [.. bytes];
    }
}

public sealed class AdminMfaTests(PostgresFixture postgres) : IAsyncLifetime
{
    private sealed class MfaFactory(PostgresFixture postgres) : AppFactory(postgres)
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?> { ["REQUIRE_ADMIN_MFA"] = "true" };
    }

    private readonly MfaFactory app = new(postgres);
    public ValueTask InitializeAsync() => app.InitializeAsync();
    public ValueTask DisposeAsync() => app.DisposeAsync();

    private static string KeyFrom(string html) => Regex.Match(WebUtility.HtmlDecode(html), "class=\"mfa-key\">([a-z2-7 ]+)<").Groups[1].Value;

    private async Task<(Browser Admin, string Key, List<string> Recovery)> SetUpAdminAsync()
    {
        var admin = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        var home = await admin.Http.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.StartsWith("/account/mfa?returnUrl=%2Fadmin", home.Headers.Location!.OriginalString);

        var page = await admin.Http.GetStringAsync("/account/mfa?returnUrl=%2Fadmin");
        Assert.Contains("Set up your authenticator app", page);
        Assert.Contains("src=\"data:image/png;base64,", page);   // the QR code
        var key = KeyFrom(page);
        Assert.Equal(32, key.Replace(" ", "").Length);

        var wrong = WebUtility.HtmlDecode(await (await admin.Http.PostFormAsync("/account/mfa", page, ("code", "000000"), ("ReturnUrl", "/admin"))).Content.ReadAsStringAsync());
        Assert.Contains("That code didn't match", wrong);
        var done = WebUtility.HtmlDecode(await (await admin.Http.PostFormAsync("/account/mfa", page,
            ("code", Totp.Code(key, app.Clock.GetUtcNow())), ("ReturnUrl", "/admin"))).Content.ReadAsStringAsync());
        Assert.Contains("Save your recovery codes", done);
        var recovery = Regex.Matches(done, "<li><code>([A-Z0-9]{5}-[A-Z0-9]{5})</code></li>").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(8, recovery.Count);
        return (admin, key, recovery);
    }

    [Fact]
    public async Task An_admin_must_set_up_an_authenticator_before_using_admin_pages_and_the_family_never_sees_it()
    {
        await app.CreateUserAsync("Lily Smith", "mfa-lily@example.test", [Roles.Family]);
        var lily = await Browser.SignedInAsync(app, "mfa-lily@example.test");
        Assert.Equal(HttpStatusCode.OK, (await lily.Http.GetAsync("/")).StatusCode);   // no extra step for the family

        // Before setup: no page, no API, no media, no form posts; only the authenticator step and signing out.
        var admin = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        foreach (var url in new[] { "/", "/library", "/admin/users", "/admin/backups" })
            Assert.StartsWith("/account/mfa", (await admin.Http.GetAsync(url)).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Http.GetAsync("/api/tree")).StatusCode);

        var (setUp, key, recovery) = await SetUpAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await setUp.Http.GetAsync("/admin/users")).StatusCode);   // verified on this device
        Assert.True(await app.WithDbAsync(db => db.Users.Where(u => u.Email == AppFactory.AdminEmail).Select(u => u.TwoFactorEnabled).SingleAsync()));
        Assert.True(await app.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "mfa.setup")));
    }

    [Fact]
    public async Task A_new_device_asks_for_the_current_code_and_a_recovery_code_works_once()
    {
        var (_, key, recovery) = await SetUpAdminAsync();

        // A second device: the email link, then the code.
        var phone = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        var page = await phone.Http.GetStringAsync("/account/mfa");
        Assert.Contains("Enter your authenticator code", page);
        Assert.DoesNotContain("mfa-key", page);   // the key is never shown again
        var ok = await phone.Http.PostFormAsync("/account/mfa", page, ("code", Totp.Code(key, app.Clock.GetUtcNow())), ("ReturnUrl", "/admin"));
        Assert.Equal("/admin", ok.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await phone.Http.GetAsync("/admin")).StatusCode);

        // A third: a recovery code, which then can't be used again.
        var laptop = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        page = await laptop.Http.GetStringAsync("/account/mfa");
        Assert.Equal(HttpStatusCode.Redirect, (await laptop.Http.PostFormAsync("/account/mfa", page, ("code", recovery[0].ToLowerInvariant().Replace("-", " ")))).StatusCode);
        var fourth = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        page = await fourth.Http.GetStringAsync("/account/mfa");
        Assert.Contains("didn't match", WebUtility.HtmlDecode(await (await fourth.Http.PostFormAsync("/account/mfa", page, ("code", recovery[0]))).Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Five_wrong_codes_mean_a_wait()
    {
        var (_, key, _) = await SetUpAdminAsync();
        var other = await Browser.SignedInAsync(app, AppFactory.AdminEmail);
        var page = await other.Http.GetStringAsync("/account/mfa");
        for (var i = 0; i < 5; i++) await other.Http.PostFormAsync("/account/mfa", page, ("code", "111111"));
        var blocked = WebUtility.HtmlDecode(await (await other.Http.PostFormAsync("/account/mfa", page, ("code", Totp.Code(key, app.Clock.GetUtcNow())))).Content.ReadAsStringAsync());
        Assert.Contains("Too many wrong codes", blocked);   // even the right code waits
    }

    [Fact]
    public async Task Another_admin_resets_a_lost_authenticator_and_the_person_is_signed_out_everywhere()
    {
        var (first, _, _) = await SetUpAdminAsync();
        var ann = await app.CreateUserAsync("Ann Smith", "mfa-ann@example.test", [Roles.Admin, Roles.Family]);
        var annBrowser = await Browser.SignedInAsync(app, "mfa-ann@example.test");
        var annPage = await annBrowser.Http.GetStringAsync("/account/mfa");
        var annKey = KeyFrom(annPage);
        await annBrowser.Http.PostFormAsync("/account/mfa", annPage, ("code", Totp.Code(annKey, app.Clock.GetUtcNow())));
        Assert.Equal(HttpStatusCode.OK, (await annBrowser.Http.GetAsync("/admin")).StatusCode);

        var userPage = WebUtility.HtmlDecode(await first.Http.GetStringAsync($"/admin/users/{ann.Id}"));
        Assert.Contains("Ann Smith signs in with an authenticator app", userPage);
        await first.Http.PostFormAsync($"/admin/users/{ann.Id}?handler=ResetAuthenticator", userPage);

        Assert.False(await app.WithDbAsync(db => db.Users.Where(u => u.Id == ann.Id).Select(u => u.TwoFactorEnabled).SingleAsync()));
        Assert.NotEqual(HttpStatusCode.OK, (await annBrowser.Http.GetAsync("/admin")).StatusCode);   // signed out
        var again = await Browser.SignedInAsync(app, "mfa-ann@example.test");
        var setup = await again.Http.GetStringAsync("/account/mfa");
        Assert.Contains("Set up your authenticator app", setup);
        Assert.NotEqual(annKey, KeyFrom(setup));   // a new key: the lost phone's codes no longer work
    }
}
