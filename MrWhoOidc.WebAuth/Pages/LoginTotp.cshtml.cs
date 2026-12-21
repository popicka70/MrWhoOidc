using MrWhoOidc.Auth.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.WebAuth.Services;

namespace MrWhoOidc.WebAuth.Pages;

[AllowAnonymous]
public class LoginTotpModel(
    AuthDbContext db,
    IMfaCodeVerifier mfaCodes,
    IUserAccountService userAccountService,
    IGlobalAuthenticationService globalAuthenticationService,
    ILoginRateLimiter loginRateLimiter,
    IUserImpersonationService userImpersonationService,
    ILogger<LoginTotpModel> logger) : PageModel
{
    [BindProperty]
    // A 6-digit TOTP code or a recovery code (XXXX-XXXX-XXXX-XXXX).
    [Required, StringLength(32, MinimumLength = 6)]
    public string Code { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Display { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var preauth = await HttpContext.AuthenticateAsync("preauth");
        if (!preauth.Succeeded)
            return RedirectToPage("/Login", new { ReturnUrl, Display });
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (User.Identity?.IsAuthenticated == true
            && await userImpersonationService.GetInfoAsync(HttpContext) is not null)
        {
            TempData["Error"] = "End impersonation before signing in as another user.";
            return RedirectToPage("/PlatformAdmin/UserImpersonation/Index");
        }

        var assistanceService = HttpContext.RequestServices?.GetService<IUserAssistanceService>();
        if (User.Identity?.IsAuthenticated == true
            && assistanceService is not null
            && await assistanceService.GetInfoAsync(HttpContext) is not null)
        {
            TempData["Error"] = "End assistance before signing in as another user.";
            return RedirectToPage("/Account/Assistance/Index");
        }

        var preauth = await HttpContext.AuthenticateAsync("preauth");
        if (!preauth.Succeeded)
            return RedirectToPage("/Login", new { ReturnUrl, Display });

        var sub = preauth.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(sub, out var userId))
            return RedirectToPage("/Login", new { ReturnUrl, Display });

        // Get the per-tenant user to look up the linked UserAccount
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null)
            return RedirectToPage("/Login", new { ReturnUrl, Display });

        // The user may have been deactivated after the password step issued the preauth cookie.
        if (!ActiveUserGate.IsActive(user))
        {
            logger.LogWarning("MFA rejected: user {UserId} is deactivated", user.Id);
            await HttpContext.SignOutAsync("preauth");
            return RedirectToPage("/Login", new { ReturnUrl, Display });
        }

        // Get MFA settings from UserAccount (global)
        var account = await userAccountService.FindForUserAsync(user);
        if (account is null)
            return RedirectToPage("/Login", new { ReturnUrl, Display });

        var (mfaEnabled, totpSecret) = await userAccountService.GetMfaStatusAsync(account.Id);
        if (!mfaEnabled || string.IsNullOrEmpty(totpSecret))
            return RedirectToPage("/Login", new { ReturnUrl, Display });

        // Rate-limit the second factor. Without this, an attacker who already has a valid password
        // (and thus a preauth cookie) could brute-force the 6-digit TOTP, and the sliding preauth
        // cookie would keep their session alive across attempts.
        // The account lockout counts too: the IP+username limiter alone resets per IP, so a distributed guesser
        // was never locked out of the second factor.
        if (await loginRateLimiter.IsLockedOutAsync(HttpContext, user.Username, HttpContext.RequestAborted)
            || await globalAuthenticationService.IsLockedOutAsync(account.Id, HttpContext.RequestAborted))
        {
            logger.LogWarning("MFA rate limit triggered for user {User}", user.Username);
            ModelState.AddModelError(string.Empty, "Too many failed attempts. Please try again later.");
            return Page();
        }

        // Verifying also consumes the code's time step, so a code seen by a shoulder-surfer or phishing proxy
        // cannot be replayed while it is still within its 30-second window. A recovery code is the alternative
        // when the authenticator is unavailable; it is single-use and its failures count like a wrong TOTP code.
        var code = Code?.Trim() ?? string.Empty;
        var isTotpShaped = code.Length == 6 && code.All(char.IsAsciiDigit);
        var verified = isTotpShaped
            ? await mfaCodes.VerifyTotpAsync(account.Id, code, HttpContext.RequestAborted)
            : await mfaCodes.ConsumeRecoveryCodeAsync(account.Id, code, HttpContext.RequestAborted);
        if (verified && !isTotpShaped)
        {
            logger.LogWarning("User {User} completed MFA with a recovery code", user.Username);
        }

        if (!verified)
        {
            await loginRateLimiter.RegisterFailedAttemptAsync(HttpContext, user.Username, HttpContext.RequestAborted);
            await globalAuthenticationService.RecordFailedAttemptAsync(account.Id, HttpContext.RequestAborted);
            ModelState.AddModelError(string.Empty, "Invalid code");
            return Page();
        }

        await loginRateLimiter.ClearAsync(HttpContext, user.Username, HttpContext.RequestAborted);
        await globalAuthenticationService.ClearFailedAttemptsAsync(account.Id);

        var preauthAmrValues = preauth.Principal?.FindAll(OidcConstants.Claims.Amr)
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();

        await HttpContext.SignOutAsync("preauth");

        var authTime = DateTimeOffset.UtcNow;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(OidcConstants.Claims.AuthTime, authTime.ToUnixTimeSeconds().ToString()),
            new(OidcConstants.Claims.Acr, OidcConstants.AcrValues.Mfa),
            new(OidcConstants.Claims.Idp, "local")
        };

        // Attach the SecurityStamp so the cookie validator (SecurityStampCookieValidator)
        // invalidates this session if the credential/identity changes. The stamp lives on the
        // global UserAccount (not the per-tenant User); `account` is resolved from
        // userAccountService.FindForUserAsync above. Lenient: omit the claim when no stamp is set.
        if (!string.IsNullOrEmpty(account?.SecurityStamp))
        {
            claims.Add(new("mrwho:sec_stamp", account.SecurityStamp));
            claims.Add(new(UserClaimTypes.UserAccountId, account.Id.ToString()));
        }

        foreach (var amr in preauthAmrValues)
        {
            claims.Add(new(OidcConstants.Claims.Amr, amr));
        }
        claims.Add(new(OidcConstants.Claims.Amr, "mfa"));

        // F1: the sign-in starts the server-side OP session; its id travels in the cookie as the `sid`.
        await OpSessionSignIn.StartAsync(
            HttpContext,
            claims,
            user.Id,
            account?.Id,
            authTime,
            ct: HttpContext.RequestAborted);

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        HttpContext.Session.Clear();
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

        logger.LogInformation("User {User} finished MFA (validated against global UserAccount)", user.Username);

        var postAuthenticationReturnUrl = AuthorizeReturnUrlHelper.ConsumePromptValues(ReturnUrl, "login", "select_account");

        if (!string.IsNullOrEmpty(postAuthenticationReturnUrl) && Url.IsLocalUrl(postAuthenticationReturnUrl))
        {
            return LocalRedirect(postAuthenticationReturnUrl);
        }

        return RedirectToPage("/Index");
    }
}
