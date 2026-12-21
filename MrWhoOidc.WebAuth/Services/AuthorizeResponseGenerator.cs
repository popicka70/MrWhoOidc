using Microsoft.AspNetCore.Http;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Authorization;
using MrWhoOidc.WebAuth.Infrastructure;
using MrWhoOidc.WebAuth.Infrastructure.Http;
using MrWhoOidc.WebAuth.Handlers;
using MrWhoOidc.WebAuth.Extensions;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.DataProtection;

namespace MrWhoOidc.WebAuth.Services;

/// <summary>
/// Generates OIDC-compliant HTTP responses for the authorization endpoint.
/// </summary>
public interface IAuthorizeResponseGenerator
{
    /// <summary>
    /// Creates a success response (e.g., redirect with code, JARM, or Form Post).
    /// </summary>
    /// <param name="http">The current HTTP context.</param>
    /// <param name="validation">The validated request details.</param>
    /// <param name="code">The generated authorization code.</param>
    /// <param name="redirectUri">The redirect URI to use.</param>
    /// <returns>An IResult representing the success response.</returns>
    IResult CreateSuccessResponse(HttpContext http, AuthorizeValidationResult validation, string code, string? redirectUri);

    /// <summary>
    /// Creates an implicit-flow success response: OIDC Core §3.1.3.3 — ID token (and access token for
    /// <c>id_token token</c>) returned in the redirect URI fragment, or via form_post when requested.
    /// </summary>
    /// <param name="http">The current HTTP context.</param>
    /// <param name="validation">The validated request details (fragment response_mode already defaulted).</param>
    /// <param name="idToken">The issued ID token.</param>
    /// <param name="accessToken">The access token, when response_type includes <c>token</c>.</param>
    /// <param name="expiresInSeconds">Access token lifetime in seconds, when an access token was issued.</param>
    /// <returns>An IResult representing the implicit success response.</returns>
    IResult CreateImplicitSuccessResponse(HttpContext http, AuthorizeValidationResult validation, string idToken, string? accessToken, int? expiresInSeconds);

    /// <summary>
    /// Creates an error response (e.g., redirect with error params or local error page).
    /// </summary>
    /// <param name="http">The current HTTP context.</param>
    /// <param name="validation">The validation result containing error details.</param>
    /// <param name="correlationId">The correlation ID for tracking.</param>
    /// <returns>An IResult representing the error response.</returns>
    IResult CreateErrorResponse(HttpContext http, AuthorizeValidationResult validation, string correlationId);

    /// <summary>
    /// Creates a redirect to the consent page.
    /// </summary>
    /// <param name="http">The current HTTP context.</param>
    /// <param name="validation">The validated request details.</param>
    /// <param name="consentUrl">The URL of the consent page.</param>
    /// <returns>An IResult representing the redirect to consent.</returns>
    IResult CreateConsentRedirect(HttpContext http, AuthorizeValidationResult validation, string consentUrl);
}

public sealed class AuthorizeResponseGenerator(IJarmService jarm, IDataProtectionProvider dataProtection) : IAuthorizeResponseGenerator
{
    private const string OpBrowserStateCookieName = "__Host-mrwho-opbs";
    private readonly IDataProtector _protector = dataProtection.CreateProtector("MrWhoOidc.WebAuth.Pages.Auth.Redirect");

    public IResult CreateErrorResponse(HttpContext http, AuthorizeValidationResult validation, string correlationId)
    {
        var issuer = http.GetIssuer();

        // Error responses must use the same encoding as the authorization response (OAuth 2.0 Multiple
        // Response Type Encoding Practices §2.2 / OIDC Core §3.1.2.6). The validator defaults success
        // responses to fragment for implicit flows; mirror that for errors when the request did not pick an
        // explicit mode. response_mode=query for implicit is rejected at validation time.
        var effectiveResponseMode = validation.ResponseMode;
        if (string.IsNullOrEmpty(effectiveResponseMode) && validation.IsImplicitFlow)
        {
            effectiveResponseMode = OidcConstants.ResponseModes.Fragment;
        }

        if (!string.IsNullOrEmpty(validation.RedirectUri))
        {
            if (string.Equals(effectiveResponseMode, OidcConstants.ResponseModes.FormPost, StringComparison.Ordinal))
            {
                return FormPost(
                    http,
                    validation.RedirectUri,
                    new Dictionary<string, string?>
                    {
                        ["error"] = validation.Error,
                        ["error_description"] = $"{validation.ErrorDescription} (corr={correlationId})",
                        ["state"] = validation.State,
                        ["iss"] = issuer
                    });
            }

            if (string.Equals(effectiveResponseMode, OidcConstants.ResponseModes.QueryJwt, StringComparison.Ordinal) ||
                string.Equals(effectiveResponseMode, OidcConstants.ResponseModes.FragmentJwt, StringComparison.Ordinal) ||
                string.Equals(effectiveResponseMode, OidcConstants.ResponseModes.FormPostJwt, StringComparison.Ordinal))
            {
                var jarmJwt = jarm.CreateErrorResponseAsync(validation.ClientId!, issuer, validation.Error!, $"{validation.ErrorDescription} (corr={correlationId})", validation.State).GetAwaiter().GetResult();
                return JarmRedirect(validation.RedirectUri, effectiveResponseMode, jarmJwt, sessionState: null);
            }

            // RFC 9207: error responses carry iss too, so a mix-up attacker cannot replay them across issuers.
            var errorUrl = AppendResponseParameters(
                validation.RedirectUri,
                UsesFragment(effectiveResponseMode),
                [
                    new("error", validation.Error),
                    new("error_description", $"{validation.ErrorDescription} (corr={correlationId})"),
                    new("state", validation.State),
                    new("iss", issuer)
                ]);
            return Results.Redirect(errorUrl);
        }

        return AuthorizeLocalErrorResults.Create(http, validation.Error, validation.ErrorDescription, correlationId);
    }

    public IResult CreateSuccessResponse(HttpContext http, AuthorizeValidationResult validation, string code, string? redirectUri)
    {
        if (string.IsNullOrEmpty(redirectUri)) return Results.BadRequest("Missing redirect URI");

        var issuer = http.GetIssuer();
        var sessionState = TryCreateSessionState(http, validation.ClientId, redirectUri);

        if (string.Equals(validation.ResponseMode, OidcConstants.ResponseModes.FormPost, StringComparison.Ordinal))
        {
            return FormPost(
                http,
                validation.RedirectUri!,
                new Dictionary<string, string?>
                {
                    ["code"] = code,
                    ["iss"] = issuer,
                    ["state"] = validation.State,
                    ["session_state"] = sessionState
                });
        }

        if (string.Equals(validation.ResponseMode, OidcConstants.ResponseModes.QueryJwt, StringComparison.Ordinal) ||
            string.Equals(validation.ResponseMode, OidcConstants.ResponseModes.FragmentJwt, StringComparison.Ordinal) ||
            string.Equals(validation.ResponseMode, OidcConstants.ResponseModes.FormPostJwt, StringComparison.Ordinal))
        {
            var jarmJwt = jarm.CreateSuccessResponseAsync(validation.ClientId!, issuer, code, validation.ResponseMode!, validation.State).GetAwaiter().GetResult();
            return JarmRedirect(redirectUri, validation.ResponseMode!, jarmJwt, sessionState);
        }

        string finalUrl;
        if (UsesFragment(validation.ResponseMode))
        {
            // response_mode=fragment: every response parameter goes in the fragment, none in the query
            // (OAuth 2.0 Multiple Response Type Encoding Practices §2.1). redirectUri already carries the
            // code in its query, so rebuild from the validated redirect_uri.
            finalUrl = AppendResponseParameters(
                validation.RedirectUri ?? redirectUri,
                useFragment: true,
                [
                    new("code", code),
                    new("iss", issuer),
                    new("session_state", sessionState),
                    new("state", validation.State)
                ]);
        }
        else
        {
            var uri = new UriBuilder(redirectUri);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            query["iss"] = issuer;
            if (!string.IsNullOrWhiteSpace(sessionState))
            {
                query["session_state"] = sessionState;
            }
            if (!string.IsNullOrEmpty(validation.State))
            {
                query["state"] = validation.State;
            }
            uri.Query = query.ToString();
            finalUrl = uri.ToString();
        }

        var protectedUrl = _protector.Protect(finalUrl);
        return Results.Redirect($"/Auth/Redirect?redirectUrl={Uri.EscapeDataString(protectedUrl)}");
    }

    /// <summary>
    /// OIDC Core §3.1.3.3: for response_type id_token / id_token token the authorization response is encoded
    /// in the redirect URI fragment (response_mode=fragment, defaulted by the request validator; form_post may
    /// be requested). Query encoding must never carry tokens or id_tokens.
    /// </summary>
    public IResult CreateImplicitSuccessResponse(HttpContext http, AuthorizeValidationResult validation, string idToken, string? accessToken, int? expiresInSeconds)
    {
        if (string.IsNullOrEmpty(validation.RedirectUri)) return Results.BadRequest("Missing redirect URI");

        var issuer = http.GetIssuer();
        var sessionState = TryCreateSessionState(http, validation.ClientId, validation.RedirectUri);

        if (string.Equals(validation.ResponseMode, OidcConstants.ResponseModes.FormPost, StringComparison.Ordinal))
        {
            return FormPost(
                http,
                validation.RedirectUri,
                new Dictionary<string, string?>
                {
                    ["id_token"] = idToken,
                    ["access_token"] = accessToken,
                    ["token_type"] = accessToken is null ? null : "Bearer",
                    ["expires_in"] = expiresInSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["iss"] = issuer,
                    ["state"] = validation.State,
                    ["session_state"] = sessionState
                });
        }

        // fragment (default for implicit, enforced by the validator)
        var finalUrl = AppendResponseParameters(
            validation.RedirectUri,
            useFragment: true,
            new List<KeyValuePair<string, string?>>
            {
                new("access_token", accessToken),
                new("token_type", accessToken is null ? null : "Bearer"),
                new("expires_in", expiresInSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("id_token", idToken),
                new("iss", issuer),
                new("session_state", sessionState),
                new("state", validation.State)
            });

        var protectedUrl = _protector.Protect(finalUrl);
        return Results.Redirect($"/Auth/Redirect?redirectUrl={Uri.EscapeDataString(protectedUrl)}");
    }

    public IResult CreateConsentRedirect(HttpContext http, AuthorizeValidationResult validation, string consentUrl)
    {
        var returnUrl = AuthorizeReturnUrlHelper.GetStoredLocalAuthorizeReturnUrlOrCurrentRequest(http);

        // Generate a one-time consent challenge ID and store the expected client/scopes in session.
        // This prevents an attacker from POST-ing arbitrary ClientId/Scopes to the consent endpoint.
        var consentId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .Replace("+", "-").Replace("/", "_").TrimEnd('=');
        var sessionKey = $"consent:{consentId}";
        var sessionValue = System.Text.Json.JsonSerializer.Serialize(new
        {
            ClientId = validation.ClientId,
            Scopes = validation.Scopes ?? Array.Empty<string>(),
            // The validated redirect target for a "Deny", so it never comes from the ReturnUrl query.
            RedirectUri = validation.RedirectUri,
            State = validation.State,
            ResponseMode = validation.ResponseMode
        });
        http.Session.SetString(sessionKey, sessionValue);

        var scopesQuery = string.Join("&", (validation.Scopes ?? Array.Empty<string>()).Select(s => $"Scopes={Uri.EscapeDataString(s)}"));
        var finalUrl = $"{consentUrl}?ConsentId={Uri.EscapeDataString(consentId)}&ClientId={Uri.EscapeDataString(validation.ClientId!)}&ReturnUrl={Uri.EscapeDataString(returnUrl)}&{scopesQuery}";
        return Results.Redirect(finalUrl);
    }

    private static bool UsesFragment(string? responseMode)
        => string.Equals(responseMode, OidcConstants.ResponseModes.Fragment, StringComparison.Ordinal);

    private static string AppendResponseParameters(string redirectUri, bool useFragment, IReadOnlyList<KeyValuePair<string, string?>> parameters)
    {
        var uri = new UriBuilder(redirectUri);
        var target = System.Web.HttpUtility.ParseQueryString(useFragment ? uri.Fragment.TrimStart('#') : uri.Query);
        foreach (var (name, value) in parameters)
        {
            if (!string.IsNullOrEmpty(value)) target[name] = value;
        }

        if (useFragment) uri.Fragment = target.ToString();
        else uri.Query = target.ToString();
        return uri.ToString();
    }

    private IResult JarmRedirect(string redirectUri, string? responseMode, string jwt, string? sessionState)
    {
        if (string.Equals(responseMode, OidcConstants.ResponseModes.FormPostJwt, StringComparison.Ordinal))
        {
            // NOTE: this project currently renders a simplified FormPost result (and may not have a corresponding view).
            // Include session_state when present for OIDC session management compatibility.
            return Results.Extensions.RazorPage("/FormPost", new { redirectUri, response = jwt, session_state = sessionState });
        }

        if (string.Equals(responseMode, OidcConstants.ResponseModes.FragmentJwt, StringComparison.Ordinal))
        {
            var fragmentUri = new UriBuilder(redirectUri);
            var fragment = System.Web.HttpUtility.ParseQueryString(fragmentUri.Fragment.TrimStart('#'));
            fragment["response"] = jwt;
            if (!string.IsNullOrWhiteSpace(sessionState))
            {
                fragment["session_state"] = sessionState;
            }
            fragmentUri.Fragment = fragment.ToString();
            return Results.Redirect(fragmentUri.ToString());
        }

        var uri = new UriBuilder(redirectUri);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        query["response"] = jwt;
        if (!string.IsNullOrWhiteSpace(sessionState))
        {
            query["session_state"] = sessionState;
        }
        uri.Query = query.ToString();
        return Results.Redirect(uri.ToString());
    }

    private static IResult FormPost(HttpContext http, string redirectUri, IReadOnlyDictionary<string, string?> fields)
    {
        // Mark the response so SecurityHeadersMiddleware can relax form-action to https:
        // (the form posts to a registered redirect_uri which is typically cross-origin).
        http.Response.Headers["X-Form-Post-Response"] = "1";

        var sb = new StringBuilder();
        var cspNonce = http.Items.TryGetValue("csp-nonce", out var nonceValue)
            ? nonceValue as string
            : null;

        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\" /><title>Submitting response...</title></head><body>");
        sb.Append("<form method=\"post\" action=\"");
        sb.Append(System.Web.HttpUtility.HtmlAttributeEncode(redirectUri));
        sb.Append("\">");

        foreach (var field in fields)
        {
            if (string.IsNullOrEmpty(field.Value))
            {
                continue;
            }

            sb.Append("<input type=\"hidden\" name=\"");
            sb.Append(System.Web.HttpUtility.HtmlAttributeEncode(field.Key));
            sb.Append("\" value=\"");
            sb.Append(System.Web.HttpUtility.HtmlAttributeEncode(field.Value));
            sb.Append("\" />");
        }

        if (!string.IsNullOrWhiteSpace(cspNonce))
        {
            sb.Append("<script nonce=\"");
            sb.Append(System.Web.HttpUtility.HtmlAttributeEncode(cspNonce));
            sb.Append("\">document.forms[0].submit();</script>");
        }
        else
        {
            sb.Append("<script>document.forms[0].submit();</script>");
        }

        sb.Append("<noscript><p>JavaScript is required to continue.</p><button type=\"submit\">Continue</button></noscript>");
        sb.Append("</form></body></html>");
        return Results.Content(sb.ToString(), "text/html; charset=utf-8");
    }

    private static string? TryCreateSessionState(HttpContext http, string? clientId, string redirectUri)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)) return null;

        var origin = uri.GetLeftPart(UriPartial.Authority);
        var opbs = EnsureOpBrowserStateCookie(http);
        var salt = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));

        return SessionStateCalculator.Compute(clientId, origin, opbs, salt);
    }

    /// <summary>
    /// The browser state cookie of the OIDC Session Management (the "opaque browser session"). It carries the id
    /// of the OP session (F1), so the check_session iframe can tell a live session from an ended one. A browser
    /// that has no session yet (the store is off, or a legacy cookie) keeps the random value it had.
    /// </summary>
    private static string EnsureOpBrowserStateCookie(HttpContext http)
    {
        var existing = http.Request.Cookies.TryGetValue(OpBrowserStateCookieName, out var current)
            ? current
            : null;

        // The session id of the cookie is the session id of the OP session. It is written whenever it changed,
        // so a sign-out (or a new sign-in) makes the relying parties see "changed".
        var sessionId = OpSessionSignIn.CurrentSessionId(http.User);
        var value = sessionId?.ToString("N")
            ?? (!string.IsNullOrWhiteSpace(existing) ? existing : Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)));

        if (!string.Equals(existing, value, StringComparison.Ordinal))
        {
            http.Response.Cookies.Append(
                OpBrowserStateCookieName,
                value,
                new CookieOptions
                {
                    Path = "/",
                    HttpOnly = true, // CheckSessionHandler relays to CheckSessionStateHandler server-side; JS never reads this cookie
                    Secure = true,
                    SameSite = SameSiteMode.None,
                    IsEssential = true
                });
        }

        return value;
    }
}
