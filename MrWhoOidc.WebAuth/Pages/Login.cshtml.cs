using MrWhoOidc.Auth.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Security.Claims;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Services;
using Microsoft.Extensions.Logging;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.WebAuth.Infrastructure.Logging;
using MrWhoOidc.WebAuth.Services;
using MrWhoOidc.Auth.Protocols;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace MrWhoOidc.WebAuth.Pages;

public class LoginModel(
    IUserService users,
    IGlobalAuthenticationService globalAuthService,
    ILogger<LoginModel> logger,
    ITenantAccessor tenantAccessor,
    IMultiTenancyOptions multiTenancyOptions,
    ITenantSettingsService settingsService,
    ITenantBrandingService brandingService,
    ITenantCredentialTicketStore ticketStore,
    MrWhoOidc.WebAuth.Services.ILoginContinuationStore continuationStore,
    MrWhoOidc.WebAuth.Services.IReturnUrlClientContextResolver clientContextResolver,
    ILoginRateLimiter loginRateLimiter,
    IWebAuthnService webAuthnService,
    IUserImpersonationService userImpersonationService,
    IOptions<WebAuthnOptions> webAuthnOptions) : PageModel
{
    [BindProperty]
    // Accepts either traditional username or an email address.
    public string Username { get; set; } = string.Empty;

    [BindProperty]
    public string Password { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Ctx { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Email { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? TicketId { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Display { get; set; }

    public bool ShowNotYouLink => !string.IsNullOrEmpty(Email);

    /// <summary>
    /// The application that started the sign-in, so the page names it. A user who did not expect the request
    /// should see that before typing their password.
    /// </summary>
    public string? ClientName { get; set; }

    /// <summary>
    /// The application's logo_uri / policy_uri / tos_uri / client_uri (OIDC Core 15.2), shown on the login
    /// page so the user can see and inspect who they are signing in to. Only absolute http(s) URIs are ever
    /// rendered: client rows can also be created outside dynamic registration, so scheme filtering is
    /// defense-in-depth on top of the metadata validation.
    /// </summary>
    public string? ClientLogoUri { get; set; }
    public string? ClientPolicyUri { get; set; }
    public string? ClientTosUri { get; set; }
    public string? ClientUri { get; set; }

    public bool HasClientMetaLinks =>
        !string.IsNullOrEmpty(ClientPolicyUri) || !string.IsNullOrEmpty(ClientTosUri) || !string.IsNullOrEmpty(ClientUri);

    public TenantBranding? TenantBranding { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (string.IsNullOrEmpty(ReturnUrl) && !string.IsNullOrEmpty(Ctx))
        {
            ReturnUrl = await continuationStore.TryGetAsync(Ctx, HttpContext.RequestAborted);
            if (string.IsNullOrEmpty(ReturnUrl))
            {
                ModelState.AddModelError(string.Empty, "Your sign-in session expired. Please start again.");
            }
        }

        Display = NormalizeDisplay(Display ?? TryGetQueryParamFromLocalUrl(ReturnUrl, "display"));

        // The email address is personal data, so the log carries its hash instead of the value.
        logger.LogInformation("🔍 [Login Page GET] ReturnUrlLength={ReturnUrlLength}, HasCtx={HasCtx}, EmailHash={EmailHash}",
            ReturnUrl?.Length ?? 0,
            !string.IsNullOrEmpty(Ctx),
            LogTokenization.HashId(Email));

        // Pre-fill username with email if provided
        if (!string.IsNullOrEmpty(Email))
        {
            Username = Email;
        }

        // Load tenant branding for display
        try
        {
            TenantBranding = await brandingService.GetCurrentTenantBrandingAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load tenant branding, using default");
            TenantBranding = null;
        }

        await ResolveClientNameAsync();

        if (!string.IsNullOrEmpty(TicketId))
        {
            var result = await TryCompleteLoginWithTicketAsync();
            if (result is not null)
            {
                return result;
            }
        }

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

        if (string.IsNullOrEmpty(ReturnUrl) && !string.IsNullOrEmpty(Ctx))
        {
            ReturnUrl = await continuationStore.TryGetAsync(Ctx, HttpContext.RequestAborted);
            if (string.IsNullOrEmpty(ReturnUrl))
            {
                ModelState.AddModelError(string.Empty, "Your sign-in session expired. Please start again.");
            }
        }

        Display = NormalizeDisplay(Display ?? TryGetQueryParamFromLocalUrl(ReturnUrl, "display"));

        // The username is personal data, so the log carries its hash instead of the value.
        logger.LogInformation("🔐 [Login POST] UsernameHash={UsernameHash}, ReturnUrlLength={ReturnUrlLength}, HasCtx={HasCtx}, ModelStateValid={Valid}, CurrentTenant={TenantSlug}, TenantId={TenantId}",
            LogTokenization.HashId(Username),
            ReturnUrl?.Length ?? 0,
            !string.IsNullOrEmpty(Ctx),
            ModelState.IsValid,
            tenantAccessor.CurrentTenant?.Slug ?? "(null)",
            tenantAccessor.CurrentTenant?.TenantId.ToString() ?? "(null)");

        // The page names the application that started the sign-in, also when it is rendered again after a
        // failed attempt.
        await ResolveClientNameAsync();

        if (!ModelState.IsValid)
            return Page();

        // Validate username is not null
        if (string.IsNullOrWhiteSpace(Username))
        {
            ModelState.AddModelError(string.Empty, "Username is required");
            return Page();
        }

        // Check distributed IP+username rate limit before attempting authentication.
        if (await loginRateLimiter.IsLockedOutAsync(HttpContext, Username, HttpContext.RequestAborted))
        {
            logger.LogWarning("⚠️ [Login POST] Login rate limit triggered for UsernameHash={UsernameHash}", LogTokenization.HashId(Username));
            ModelState.AddModelError(string.Empty, "Too many failed attempts. Please try again later.");
            return Page();
        }

        // Use global authentication service for credential verification
        var authResult = await globalAuthService.AuthenticateAsync(Username, Password);

        logger.LogInformation("🔍 [Login POST] Global auth result: Succeeded={Succeeded}, FailureReason={FailureReason}",
            authResult.Succeeded,
            authResult.FailureReason?.ToString() ?? "(none)");

        if (!authResult.Succeeded)
        {
            // Do not reveal why sign-in failed. Locked accounts, missing memberships, and
            // unconfirmed email all present the same generic message as bad credentials so
            // the login form cannot be used to enumerate accounts.
            var errorMessage = authResult.FailureReason switch
            {
                AuthenticationFailureReason.MfaRequired =>
                    null, // MFA required is not an error - we'll handle it below
                _ => "Sign in failed. Please check your details and try again."
            };

            if (authResult.FailureReason == AuthenticationFailureReason.MfaRequired)
            {
                // Store preauth and redirect to MFA challenge
                if (authResult.Account is null)
                {
                    logger.LogError("MFA was required but authentication result did not include a UserAccount for UsernameHash={UsernameHash}", LogTokenization.HashId(Username));
                    ModelState.AddModelError(string.Empty, "Account configuration error. Please contact support.");
                    return Page();
                }

                return await HandleMfaRequiredAsync(authResult.Account);
            }

            logger.LogWarning("⚠️ [Login POST] Authentication failed: Reason={Reason}",
                authResult.FailureReason);

            await loginRateLimiter.RegisterFailedAttemptAsync(HttpContext, Username, HttpContext.RequestAborted);
            ModelState.AddModelError(string.Empty, errorMessage!);
            return Page();
        }

        // Get the user for the current tenant from the memberships
        var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
        var membership = currentTenantId.HasValue
            ? authResult.Memberships.FirstOrDefault(m => m.TenantId == currentTenantId.Value)
            : authResult.Memberships.FirstOrDefault();

        if (membership == null)
        {
            logger.LogWarning("⚠️ [Login POST] User {AccountId} has no membership for tenant {TenantId}",
                authResult.Account!.Id, currentTenantId);
            ModelState.AddModelError(string.Empty, "You do not have access to this organization.");
            return Page();
        }

        // Look up the per-tenant User record for session/claims
        var user = await FindTenantUserAsync(authResult.Account!);

        if (user is null)
        {
            logger.LogWarning("⚠️ [Login POST] No per-tenant User record for UserAccount {AccountId} in tenant {TenantId}",
                authResult.Account!.Id, currentTenantId);
            ModelState.AddModelError(string.Empty, "Account configuration error. Please contact support.");
            return Page();
        }

        if (!ActiveUserGate.IsActive(user))
        {
            logger.LogWarning("⚠️ [Login POST] Deactivated user {UserId} (UserAccount {AccountId}) attempted login to tenant {TenantId}",
                user.Id, authResult.Account!.Id, currentTenantId);
            return DeactivatedPage();
        }

        var result = await CompleteSignInAsync(user, authResult.Account!);
        if (!string.IsNullOrEmpty(Ctx))
        {
            await continuationStore.RemoveAsync(Ctx, HttpContext.RequestAborted);
        }
        return result;
    }

    private async Task<IActionResult> HandleMfaRequiredAsync(UserAccount account)
    {
        // Look up the per-tenant user to get the ID for preauth
        var user = await FindTenantUserAsync(account);

        if (user is null)
        {
            logger.LogWarning("⚠️ [Login MFA] No per-tenant User record for UserAccount {AccountId}", account.Id);
            ModelState.AddModelError(string.Empty, "Account configuration error. Please contact support.");
            return Page();
        }

        // The password was right but the second factor is still to come: a deactivated user must not even get
        // the preauth cookie.
        if (!ActiveUserGate.IsActive(user))
        {
            logger.LogWarning("⚠️ [Login MFA] Deactivated user {UserId} (UserAccount {AccountId}) attempted login", user.Id, account.Id);
            return DeactivatedPage();
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(OidcConstants.Claims.Amr, "pwd")
        };
        var identity = new ClaimsIdentity(claims, "preauth");
        await HttpContext.SignInAsync("preauth", new ClaimsPrincipal(identity));

        logger.LogInformation("🔐 [Login MFA] UserHash={UserHash} requires MFA, redirecting to TOTP page", LogTokenization.HashId(user.Username));
        var url = Url.Page("/LoginTotp", null, new { ReturnUrl, Display }, protocol: Request.Scheme);
        return Redirect(url ?? "/LoginTotp");
    }

    private PageResult DeactivatedPage()
    {
        ModelState.AddModelError(string.Empty, "This account has been deactivated. Please contact your administrator.");
        return Page();
    }

    private static string? NormalizeDisplay(string? display)
    {
        if (string.IsNullOrWhiteSpace(display)) return null;
        return string.Equals(display, "popup", StringComparison.OrdinalIgnoreCase) ? "popup" : null;
    }

    private static string? TryGetQueryParamFromLocalUrl(string? localUrl, string key)
    {
        if (string.IsNullOrWhiteSpace(localUrl)) return null;
        if (!localUrl.StartsWith('/')) return null;

        if (!Uri.TryCreate("http://local" + localUrl, UriKind.Absolute, out var uri)) return null;
        var parsed = QueryHelpers.ParseQuery(uri.Query);
        return parsed.TryGetValue(key, out var v) ? v.ToString() : null;
    }

    private async Task<IActionResult?> TryCompleteLoginWithTicketAsync()
    {
        if (string.IsNullOrEmpty(TicketId))
        {
            return null;
        }

        var ticket = ticketStore.GetTicket(TicketId);
        if (ticket is null)
        {
            logger.LogInformation("Tenant credential ticket {TicketId} missing or expired", TicketId);
            ModelState.AddModelError(string.Empty, "Your verification expired. Please enter your password again.");
            TicketId = null;
            return null;
        }

        if (!ticket.MatchesEmail(Email))
        {
            logger.LogWarning("Ticket {TicketId} email hash mismatch", TicketId);
            ModelState.AddModelError(string.Empty, "We could not confirm your email for this session. Please sign in again.");
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return null;
        }

        var tenant = tenantAccessor.CurrentTenant;
        if (tenant is null)
        {
            logger.LogWarning("Ticket {TicketId} used without active tenant context", TicketId);
            ModelState.AddModelError(string.Empty, "We could not determine your organization. Please start over.");
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return null;
        }

        var verifiedUser = ticket.VerifiedUsers.FirstOrDefault(v => v.TenantId == tenant.TenantId);
        if (verifiedUser == null)
        {
            logger.LogWarning("Ticket {TicketId} does not include tenant {TenantId}", TicketId, tenant.TenantId);
            ModelState.AddModelError(string.Empty, "Please confirm your password again to access this organization.");
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return null;
        }

        // The ticket proves a password for one account only; never sign in to a different one.
        var account = await globalAuthService.FindAccountByEmailAsync(Email!);
        if (account is null || account.Id != verifiedUser.UserId)
        {
            logger.LogWarning("Ticket {TicketId} was verified for a different account than the requested email", TicketId);
            ModelState.AddModelError(string.Empty, "We could not confirm your email for this session. Please sign in again.");
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return null;
        }

        var user = await FindTenantUserAsync(account);
        if (user is null)
        {
            logger.LogWarning("Ticket {TicketId} verified but no user found for email in tenant {TenantId}", TicketId, tenant.TenantId);
            ModelState.AddModelError(string.Empty, "Your account could not be found. Please sign in again.");
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return null;
        }

        if (!ActiveUserGate.IsActive(user))
        {
            logger.LogWarning("Ticket {TicketId} verified for deactivated user {UserId} in tenant {TenantId}", TicketId, user.Id, tenant.TenantId);
            TicketId = null;
            ticketStore.RemoveTicket(ticket.TicketId);
            return DeactivatedPage();
        }

        Username = user.Username;
        var result = await CompleteSignInAsync(user, account);
        ticketStore.RemoveTicket(ticket.TicketId);
        TempData.Remove("TenantTicketId");
        return result;
    }

    /// <summary>
    /// The current tenant's user for an authenticated account: via the User -> UserAccount link, or for legacy
    /// unlinked rows by username/email. A user linked to a different account is never a match.
    /// </summary>
    private async Task<User?> FindTenantUserAsync(UserAccount account)
    {
        var linked = await users.FindByAccountIdAsync(account.Id, HttpContext.RequestAborted);
        if (linked is not null)
        {
            return linked;
        }

        var legacy = await users.FindByUsernameAsync(account.Username)
                     ?? await users.FindByUsernameOrEmailAsync(account.Email ?? account.Username);
        return legacy is { UserAccountId: null } ? legacy : null;
    }

    private async Task<IActionResult> CompleteSignInAsync(User user, UserAccount userAccount)
    {
        var postAuthenticationReturnUrl = AuthorizeReturnUrlHelper.ConsumePromptValues(ReturnUrl, "login", "select_account");

        var effectiveWebAuthnOptions = GetEffectiveWebAuthnOptions();
        if (effectiveWebAuthnOptions.Enabled && effectiveWebAuthnOptions.RequireWebAuthnForRegisteredUsers)
        {
            var hasCredentials = await webAuthnService.HasWebAuthnCredentialsAsync(user.Id, HttpContext.RequestAborted);
            if (hasCredentials)
            {
                logger.LogInformation("WebAuthn is required for user {UserId}; redirecting password login to WebAuthn page", user.Id);
                var webAuthnUrl = Url.Page("/Auth/WebAuthn", null, new { returnUrl = postAuthenticationReturnUrl, username = user.Username }, protocol: Request.Scheme);
                return Redirect(webAuthnUrl ?? $"/Auth/WebAuthn?username={Uri.EscapeDataString(user.Username)}");
            }
        }

        // Check tenant MFA requirement
        var settings = await settingsService.GetCurrentTenantSettingsAsync();
        var mfaRequired = settings.Auth?.RequireMfa ?? false;

        // If MFA is required but user doesn't have it enabled, redirect to enrollment
        if (mfaRequired && !user.TotpEnabled)
        {
            var preauthClaims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new(ClaimTypes.Name, user.Username),
                new(OidcConstants.Claims.Amr, "pwd"),
                new("mfa_enrollment_required", "true")
            };
            var preauthIdentity = new ClaimsIdentity(preauthClaims, "preauth");
            await HttpContext.SignInAsync("preauth", new ClaimsPrincipal(preauthIdentity));
            await loginRateLimiter.ClearAsync(HttpContext, user.Username, HttpContext.RequestAborted);

            logger.LogInformation("⚠️ [Login] UserHash={UserHash} requires MFA enrollment (tenant policy). Redirecting to /Mfa", LogTokenization.HashId(user.Username));
            var enrollUrl = Url.Page("/Mfa/Index", null, new { required = true, returnUrl = postAuthenticationReturnUrl }, protocol: Request.Scheme);
            return Redirect(enrollUrl ?? "/Mfa/Index?required=true");
        }

        // If TOTP enabled, issue short-lived preauth and redirect to TOTP page
        if (user.TotpEnabled)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new(ClaimTypes.Name, user.Username),
                new(OidcConstants.Claims.Amr, "pwd")
            };
            var identity = new ClaimsIdentity(claims, "preauth");
            await HttpContext.SignInAsync("preauth", new ClaimsPrincipal(identity));
            await loginRateLimiter.ClearAsync(HttpContext, user.Username, HttpContext.RequestAborted);
            var url = Url.Page("/LoginTotp", null, new { ReturnUrl = postAuthenticationReturnUrl }, protocol: Request.Scheme);
            return Redirect(url ?? "/LoginTotp");
        }

        var authTime = DateTimeOffset.UtcNow;
        var finalClaims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(OidcConstants.Claims.AuthTime, authTime.ToUnixTimeSeconds().ToString()),
            new(OidcConstants.Claims.Amr, "pwd"),
            new(OidcConstants.Claims.Acr, OidcConstants.AcrValues.Password),
            new(OidcConstants.Claims.Idp, "local")
        };

        // Carry the global security stamp into the cookie so downstream validators
        // (Lane B2) can detect sessions issued before a credential change. The claim is
        // only added when a stamp exists; validators treat a missing claim as lenient.
        // The account is the one that just authenticated, not one re-resolved from the user's email.
        if (userAccount is { SecurityStamp: not null and not "" })
        {
            finalClaims.Add(new Claim("mrwho:sec_stamp", userAccount.SecurityStamp));
            finalClaims.Add(new Claim(UserClaimTypes.UserAccountId, userAccount.Id.ToString()));
        }

        // F1: the sign-in starts the server-side OP session; its id travels in the cookie as the `sid`.
        await OpSessionSignIn.StartAsync(
            HttpContext,
            finalClaims,
            user.Id,
            userAccount?.Id,
            authTime,
            ct: HttpContext.RequestAborted);

        var finalIdentity = new ClaimsIdentity(finalClaims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(finalIdentity);
        HttpContext.Session.Clear();

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);

        // Clear both local (IP-based) and global (account-based) lockouts on successful login
        await loginRateLimiter.ClearAsync(HttpContext, user.Username, HttpContext.RequestAborted);

        // Clear global lockout if user has an email (for global authentication)
        if (userAccount != null)
        {
            await globalAuthService.ClearFailedAttemptsAsync(userAccount.Id);
        }
        logger.LogInformation("✅ [Login] UserHash={UserHash} signed in successfully", LogTokenization.HashId(user.Username));

        if (!string.IsNullOrEmpty(postAuthenticationReturnUrl) && Url.IsLocalUrl(postAuthenticationReturnUrl))
        {
            // The query of the return URL can carry a code or a token, so only the path is logged.
            logger.LogInformation("➡️ [Login] Redirecting to ReturnUrl path {ReturnUrlPath}", ReturnUrlPath(postAuthenticationReturnUrl));
            return LocalRedirect(postAuthenticationReturnUrl);
        }

        // Build tenant-aware default redirect URL based on mode
        var currentTenant = tenantAccessor.CurrentTenant;
        string defaultUrl;

        if (multiTenancyOptions.Enabled && currentTenant != null)
        {
            defaultUrl = $"/t/{currentTenant.Slug}/";
            logger.LogInformation("➡️ [Login] Multi-tenant mode: redirecting to {DefaultUrl} (Tenant: {TenantSlug})",
                defaultUrl, currentTenant.Slug);
        }
        else
        {
            defaultUrl = "/";
            logger.LogInformation("➡️ [Login] Single-tenant mode: redirecting to {DefaultUrl}", defaultUrl);
        }

        return LocalRedirect(defaultUrl);
    }

    /// <summary>
    /// The path of a return URL without its query and fragment: the query can carry an authorization code or a
    /// token, so it must not end up in the log.
    /// </summary>
    private static string ReturnUrlPath(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl))
        {
            return "(null)";
        }

        var cut = returnUrl.IndexOfAny(['?', '#']);
        return cut < 0 ? returnUrl : returnUrl[..cut];
    }

    /// <summary>
    /// Resolves the application that started the sign-in from the return URL and names it on the page. The
    /// resolver validates the request (a request object is verified, a pushed request is looked up), so the name
    /// belongs to a client that really started the flow.
    /// </summary>
    private async Task ResolveClientNameAsync()
    {
        try
        {
            var client = await clientContextResolver.TryResolveClientAsync(HttpContext, ReturnUrl, HttpContext.RequestAborted);
            ClientName = client?.ClientName ?? client?.ClientId;
            ClientLogoUri = SafeWebUri(client?.LogoUri);
            ClientPolicyUri = SafeWebUri(client?.PolicyUri);
            ClientTosUri = SafeWebUri(client?.TosUri);
            ClientUri = SafeWebUri(client?.ClientUri);
        }
        catch (Exception ex)
        {
            // The name is a courtesy for the user; a failure must not block the sign-in.
            logger.LogWarning(ex, "Failed to resolve the client of the sign-in request");
        }
    }

    /// <summary>
    /// Only an absolute http(s) URI may be rendered as an image source or a link target. Client metadata is
    /// validated at registration time, but rows created through other paths are not, so the page re-checks.
    /// </summary>
    private static string? SafeWebUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return null;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return null;

        return parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            ? parsed.AbsoluteUri
            : null;
    }

    private WebAuthnEffectiveOptions GetEffectiveWebAuthnOptions()
    {
        var root = webAuthnOptions.Value;
        var tenantSlug = tenantAccessor.CurrentTenant?.Slug;
        WebAuthnTenantOverrides? tenantOverride = null;
        var hasOverride = !string.IsNullOrWhiteSpace(tenantSlug) &&
                          root.TenantOverrides.TryGetValue(tenantSlug!, out tenantOverride);

        var enabled = hasOverride && tenantOverride!.Enabled.HasValue
            ? tenantOverride.Enabled.Value
            : root.Enabled;
        var requireWebAuthn = hasOverride && tenantOverride!.RequireWebAuthnForRegisteredUsers.HasValue
            ? tenantOverride.RequireWebAuthnForRegisteredUsers.Value
            : root.RequireWebAuthnForRegisteredUsers;

        return new WebAuthnEffectiveOptions(enabled, requireWebAuthn);
    }

    private readonly record struct WebAuthnEffectiveOptions(bool Enabled, bool RequireWebAuthnForRegisteredUsers);

}

