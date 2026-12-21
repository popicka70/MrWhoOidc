using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MrWhoOidc.Client.Authorization;
using MrWhoOidc.Client.Jwks;
using MrWhoOidc.Client.Options;
using MrWhoOidc.Client.Tokens;

namespace MrWhoOidc.RazorClient.Pages.Auth;

public class CallbackModel : PageModel
{
    private const string ReturnUrlCookiePrefix = "mrwho-razorclient-return-url-";
    private static readonly string[] AllowedIdTokenAlgorithms =
    [
        SecurityAlgorithms.RsaSha256,
        SecurityAlgorithms.RsaSsaPssSha256,
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.RsaSha384,
        SecurityAlgorithms.RsaSsaPssSha384,
        SecurityAlgorithms.EcdsaSha384,
        SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha512
    ];

    private readonly IMrWhoAuthorizationManager _authorizationManager;
    private readonly IMrWhoTokenClient _tokenClient;
    private readonly IMrWhoJwksCache _jwksCache;
    private readonly IOptionsMonitor<MrWhoOidcClientOptions> _clientOptions;
    private readonly ILogger<CallbackModel> _logger;

    public CallbackModel(
        IMrWhoAuthorizationManager authorizationManager,
        IMrWhoTokenClient tokenClient,
        IMrWhoJwksCache jwksCache,
        IOptionsMonitor<MrWhoOidcClientOptions> clientOptions,
        ILogger<CallbackModel> logger)
    {
        _authorizationManager = authorizationManager;
        _tokenClient = tokenClient;
        _jwksCache = jwksCache;
        _clientOptions = clientOptions;
        _logger = logger;
    }

    public string? Error { get; private set; }
    public string? ErrorDescription { get; private set; }

    public async Task<IActionResult> OnGetAsync(string state, string? code = null, string? error = null, string? error_description = null, string? response = null, string? returnUrl = null)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            Error = "invalid_state";
            ErrorDescription = "Missing state parameter.";
            return Page();
        }

        returnUrl = ResolveReturnUrl(state, returnUrl);

        var validation = await _authorizationManager.ValidateCallbackAsync(state, code, error, response, HttpContext.RequestAborted).ConfigureAwait(false);
        if (validation.IsError)
        {
            Error = validation.Error ?? error;
            ErrorDescription = validation.ErrorDescription ?? error_description;
            if (!string.IsNullOrEmpty(validation.ErrorUri)
                && Uri.TryCreate(validation.ErrorUri, UriKind.Absolute, out var safeErrorUri)
                && (safeErrorUri.Scheme == Uri.UriSchemeHttps || safeErrorUri.Scheme == Uri.UriSchemeHttp))
            {
                ViewData["ErrorUri"] = safeErrorUri.ToString();
            }
            if (validation.IsJarmResponse && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Received JARM error response: {Jwt}", validation.ResponseJwt);
            }
            return Page();
        }

        if (validation.IsJarmResponse && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Validated JARM success response: {Jwt}", validation.ResponseJwt);
        }

        if (string.IsNullOrEmpty(validation.Code))
        {
            Error = "invalid_grant";
            ErrorDescription = "Authorization code missing from callback.";
            return Page();
        }

        var callbackUrl = Url.Page("/Auth/Callback", pageHandler: null, values: null, protocol: Request.Scheme, host: Request.Host.ToString());
        if (string.IsNullOrEmpty(callbackUrl))
        {
            Error = "callback_error";
            ErrorDescription = "Unable to resolve callback URL.";
            return Page();
        }

        var tokenResult = await _tokenClient.ExchangeCodeAsync(validation.Code, new Uri(callbackUrl, UriKind.Absolute), validation.CodeVerifier, HttpContext.RequestAborted).ConfigureAwait(false);
        if (tokenResult.IsError)
        {
            Error = tokenResult.Error;
            ErrorDescription = tokenResult.ErrorDescription;
            _logger.LogWarning("Token exchange failed: {Error} {Description}", tokenResult.Error, tokenResult.ErrorDescription);
            return Page();
        }

        if (string.IsNullOrEmpty(tokenResult.IdToken))
        {
            Error = "invalid_token";
            ErrorDescription = "The token response did not include an ID token.";
            return Page();
        }

        if (string.IsNullOrEmpty(validation.Nonce))
        {
            Error = "invalid_nonce";
            ErrorDescription = "Missing expected nonce for ID token validation.";
            return Page();
        }

        var options = _clientOptions.CurrentValue;
        var jwks = await _jwksCache.GetAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        var validationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = options.Issuer,
            ValidateAudience = true,
            ValidAudience = options.ClientId,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = jwks.Keys,
            ValidAlgorithms = AllowedIdTokenAlgorithms,
            ClockSkew = TimeSpan.FromSeconds(30)
        };

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var tokenValidation = await handler.ValidateTokenAsync(tokenResult.IdToken, validationParameters).ConfigureAwait(false);
        if (!tokenValidation.IsValid)
        {
            _logger.LogWarning(tokenValidation.Exception, "ID token validation failed.");
            Error = "invalid_id_token";
            ErrorDescription = "The ID token failed signature or claim validation.";
            return Page();
        }

        var claims = tokenValidation.ClaimsIdentity?.Claims.ToList() ?? [];
        var nonceClaim = claims.FirstOrDefault(c => string.Equals(c.Type, "nonce", StringComparison.Ordinal))?.Value;
        if (!string.Equals(nonceClaim, validation.Nonce, StringComparison.Ordinal))
        {
            Error = "invalid_nonce";
            ErrorDescription = "The nonce in the ID token did not match the request.";
            return Page();
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        var tokens = new List<AuthenticationToken>();
        if (!string.IsNullOrEmpty(tokenResult.AccessToken))
        {
            tokens.Add(new AuthenticationToken { Name = "access_token", Value = tokenResult.AccessToken });
        }
        if (!string.IsNullOrEmpty(tokenResult.RefreshToken))
        {
            tokens.Add(new AuthenticationToken { Name = "refresh_token", Value = tokenResult.RefreshToken });
        }
        if (!string.IsNullOrEmpty(tokenResult.IdToken))
        {
            tokens.Add(new AuthenticationToken { Name = "id_token", Value = tokenResult.IdToken });
        }
        if (!string.IsNullOrEmpty(tokenResult.TokenType))
        {
            tokens.Add(new AuthenticationToken { Name = "token_type", Value = tokenResult.TokenType });
        }
        if (tokenResult.ExpiresIn is long expiresIn)
        {
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToString("O", CultureInfo.InvariantCulture);
            tokens.Add(new AuthenticationToken { Name = "expires_at", Value = expiresAt });
        }
        if (!string.IsNullOrEmpty(tokenResult.Scope))
        {
            tokens.Add(new AuthenticationToken { Name = "scope", Value = tokenResult.Scope });
        }

        var authProperties = new AuthenticationProperties
        {
            RedirectUri = returnUrl,
            // The cookie holds the access and the refresh token: it ends with the browser session instead of
            // staying on disk for weeks.
            IsPersistent = false
        };
        authProperties.StoreTokens(tokens);

        var displayName = principal.Identity?.Name ?? principal.FindFirstValue("name") ?? principal.FindFirstValue("sub") ?? "user";
        authProperties.Items["display_name"] = displayName;

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, authProperties).ConfigureAwait(false);

        _logger.LogInformation("Successfully signed in {DisplayName}", displayName);
        return Redirect(returnUrl);
    }

    private string ResolveReturnUrl(string state, string? returnUrl)
    {
        var normalized = NormalizeReturnUrl(returnUrl);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        var cookieName = ReturnUrlCookiePrefix + state;
        if (Request.Cookies.TryGetValue(cookieName, out var cookieReturnUrl))
        {
            Response.Cookies.Delete(cookieName);
            normalized = NormalizeReturnUrl(cookieReturnUrl);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return Url.Content("~/");
    }

    private string? NormalizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return null;
        }

        if (returnUrl.StartsWith("//", StringComparison.Ordinal)
            || returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            || returnUrl.Contains('\\'))
        {
            return null;
        }

        if (returnUrl.StartsWith("~/", StringComparison.Ordinal))
        {
            return Url.Content(returnUrl);
        }

        if (Uri.TryCreate(returnUrl, UriKind.Relative, out _))
        {
            return returnUrl.StartsWith("/", StringComparison.Ordinal) ? returnUrl : "/" + returnUrl.TrimStart('/');
        }

        return null;
    }
}
