using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Utils;

namespace MrWhoOidc.Auth.Services.Authorization;

public sealed class AuthorizeRequestValidator(
    AuthDbContext db,
    IClientStore clients,
    ILogger<AuthorizeRequestValidator> logger,
    IOptions<AuthOptions>? authOptions = null) : IAuthorizeRequestValidator
{
    private readonly AuthOptions _options = authOptions?.Value ?? new AuthOptions();

    public async Task<AuthorizeValidationResult> ValidateAsync(AuthorizeRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.client_id))
            return Error(OAuthConstants.ErrorCodes.InvalidRequest, "Missing client_id");

        var client = await clients.FindByClientIdAsync(request.client_id, ct).ConfigureAwait(false);
        if (client is null)
            return Error(OAuthConstants.ErrorCodes.UnauthorizedClient, "Unknown client_id");

        if (string.IsNullOrWhiteSpace(request.redirect_uri))
            return Error(OAuthConstants.ErrorCodes.InvalidRequest, "Missing redirect_uri");

        if (!UrlComparison.IsValidAbsolute(request.redirect_uri))
            return Error(OAuthConstants.ErrorCodes.InvalidRequest, "redirect_uri must be absolute");

        // Normalized value for comparison (query + fragment removed, path normalized)
        var requestedRedirectNormalized = UrlComparison.NormalizeForAllowList(request.redirect_uri);

        // Enforce the per-client login redirect allow-list — fail closed. A client with no
        // configured redirect URIs must NOT be allowed to use an arbitrary redirect_uri: that would
        // turn the IdP into an open redirector and let an attacker have authorization codes (and
        // error responses carrying state) delivered to a URL they control.
        string[] allowedRedirectUris;
        try
        {
            allowedRedirectUris = string.IsNullOrWhiteSpace(client.AllowedLoginRedirectUrisJson)
                ? Array.Empty<string>()
                : JsonSerializer.Deserialize<string[]>(client.AllowedLoginRedirectUrisJson) ?? Array.Empty<string>();
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex,
                "Failed to parse AllowedLoginRedirectUrisJson for client {ClientId}",
                client.ClientId);
            return Error(OAuthConstants.ErrorCodes.InvalidRequest, "redirect_uri allow-list is invalid for this client");
        }

        if (allowedRedirectUris.Length == 0 || !UrlComparison.IsAllowed(request.redirect_uri, allowedRedirectUris))
        {
            return Error(OAuthConstants.ErrorCodes.InvalidRequest, "redirect_uri is not allowed for this client");
        }

        AuthorizeValidationResult ClientError(string code, string description) => new(
            IsValid: false,
            Error: code,
            ErrorDescription: description,
            ClientId: client.ClientId,
            RedirectUri: request.redirect_uri,
            ResponseType: request.response_type,
            Scopes: null,
            ResponseMode: request.response_mode,
            State: request.state
        );

        if (string.IsNullOrWhiteSpace(request.response_type))
            return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "Missing response_type");

        // OAuth 2.0 Multiple Response Type Encoding Practices §2 / OIDC Core §3.1.2.1: response_type is a
        // space-delimited list whose order is not significant. Normalize to the canonical order for storage
        // and comparison ("id_token token" and "token id_token" are the same type).
        static string NormalizeResponseType(string raw) => string.Join(' ', raw
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Order(StringComparer.Ordinal));

        var responseType = NormalizeResponseType(request.response_type);
        var responseTypes = responseType.Split(' ');
        var isImplicit = responseTypes.Contains(OAuthConstants.ResponseTypes.IdToken, StringComparer.Ordinal)
            || responseTypes.Contains(OAuthConstants.ResponseTypes.Token, StringComparer.Ordinal);

        // Supported: authorization code (OAuth 2.0) and the OIDC implicit/hybrid-combination response types
        // without the code part: id_token, id_token token. Hybrid (code id_token*, code token, code id_token
        // token) and pure OAuth implicit (token) are not supported by this OP.
        var supportedResponseTypes = new[]
        {
            OAuthConstants.ResponseTypes.Code,
            OAuthConstants.ResponseTypes.IdToken,
            $"{OAuthConstants.ResponseTypes.IdToken} {OAuthConstants.ResponseTypes.Token}"
        };
        if (!supportedResponseTypes.Contains(responseType, StringComparer.Ordinal))
        {
            return ClientError(OAuthConstants.ErrorCodes.UnsupportedResponseType,
                $"Unsupported response_type '{request.response_type}'. Supported: {string.Join(", ", supportedResponseTypes)}");
        }

        // The client must have the requested response type registered (dynamic registration always sets
        // ResponseTypesJson). Legacy/admin clients without the field are not restricted.
        if (isImplicit && !string.IsNullOrWhiteSpace(client.ResponseTypesJson))
        {
            string[] registered;
            try
            {
                registered = JsonSerializer.Deserialize<string[]>(client.ResponseTypesJson) ?? Array.Empty<string>();
            }
            catch (JsonException)
            {
                registered = Array.Empty<string>();
            }

            var registeredNormalized = registered
                .Where(rt => !string.IsNullOrWhiteSpace(rt))
                .Select(NormalizeResponseType)
                .ToArray();
            if (registeredNormalized.Length > 0 && !registeredNormalized.Contains(responseType, StringComparer.Ordinal))
            {
                return ClientError(OAuthConstants.ErrorCodes.UnauthorizedClient,
                    "response_type is not registered for this client");
            }
        }

        // OIDC Core §3.1.2.1: nonce is REQUIRED for response types that return an ID token in the
        // authorization response (implicit flow).
        if (isImplicit && string.IsNullOrWhiteSpace(request.nonce))
            return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "nonce is required for implicit response types");

        // Implicit flow cannot redeem an authorization code, so PKCE parameters are meaningless; ignore them.
        if (!isImplicit)
        {
            // Require PKCE (S256) when the client opts in, OR whenever the client is public. Public
            // clients cannot authenticate at the token endpoint, so without PKCE an intercepted
            // authorization code can be redeemed by an attacker (auth-code interception).
            var isPublicClient = await ClientAuthenticationClassifier.IsPublicClientAsync(client, clients, ct).ConfigureAwait(false);
            if (client.RequirePkce || isPublicClient)
            {
                if (string.IsNullOrWhiteSpace(request.code_challenge) || !string.Equals(request.code_challenge_method, OAuthConstants.CodeChallengeMethods.S256, StringComparison.Ordinal))
                    return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "PKCE S256 is required for this client");
            }
        }

        var scopes = (request.scope ?? OidcConstants.Scopes.OpenId).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!scopes.Contains(OidcConstants.Scopes.OpenId))
            return ClientError(OAuthConstants.ErrorCodes.InvalidScope, "scope must include 'openid'");

        // Enforce requested scopes are a subset of the assigned client scopes
        var allowedScopes = await db.ClientScopes
            .AsNoTracking()
            .Where(cs => cs.ClientId == client.Id)
            .Select(cs => cs.ScopeName)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Protected scopes must be explicitly assigned to the client, even if the client
        // has no other scope assignments.
        if (scopes.Contains(OidcConstants.Scopes.Tenants, StringComparer.Ordinal))
        {
            if (!allowedScopes.Contains(OidcConstants.Scopes.Tenants, StringComparer.Ordinal))
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidScope, "The 'tenants' scope is not enabled for this client.");
            }
        }
        // ADR-0010: the admin API scope only for designated admin clients, whatever is assigned.
        if (scopes.Contains(AdminApiAccess.Scope, StringComparer.Ordinal) && !AdminApiAccess.ClientMayObtain(client))
        {
            return ClientError(OAuthConstants.ErrorCodes.InvalidScope, $"The '{AdminApiAccess.Scope}' scope is not available to this client.");
        }
        // R7: default-deny. A client may request only the scopes assigned to it; a client with no assignments
        // may request nothing but 'openid'. (Existing clients were backfilled by migration ClientScopeAndGrantDefaults.)
        var disallowedScopes = scopes
            .Where(s => !allowedScopes.Contains(s, StringComparer.Ordinal)
                && !string.Equals(s, OidcConstants.Scopes.OpenId, StringComparison.Ordinal))
            .ToArray();
        if (disallowedScopes.Length > 0)
        {
            return ClientError(OAuthConstants.ErrorCodes.InvalidScope, $"The following scopes are not allowed for this client: {string.Join(", ", disallowedScopes)}");
        }

        // RFC 8707 resource (optional): must be absolute URI when present
        if (!string.IsNullOrEmpty(request.resource) && !UrlComparison.IsValidAbsolute(request.resource))
            return ClientError(OAuthConstants.ErrorCodes.InvalidTarget, "resource must be an absolute URI");
        if (!string.IsNullOrEmpty(request.resource) && !ResourceIndicatorPolicy.IsAllowed(client, _options.ApiAudiences, request.resource))
            return ClientError(OAuthConstants.ErrorCodes.InvalidTarget, "resource is not allowed for this client");

        // response_mode (optional): support standard modes and JARM modes
        string? responseMode = request.response_mode;
        if (!string.IsNullOrEmpty(responseMode))
        {
            var validModes = new[]
            {
                OidcConstants.ResponseModes.Query,
                OidcConstants.ResponseModes.Fragment,
                OidcConstants.ResponseModes.FormPost,
                OidcConstants.ResponseModes.QueryJwt,
                    OidcConstants.ResponseModes.FragmentJwt,
                    OidcConstants.ResponseModes.FormPostJwt
            };
            if (!validModes.Contains(responseMode, StringComparer.Ordinal))
            {
                return ClientError(OAuthConstants.ErrorCodes.UnsupportedResponseMode,
                    $"Unsupported response_mode '{responseMode}'. Supported modes: query, fragment, form_post, query.jwt, fragment.jwt, form_post.jwt");
            }
        }

        // OAuth 2.0 Multiple Response Type Encoding Practices §2.1: for response types that contain tokens or
        // id_tokens (implicit flow), the query encoding MUST NOT be used and fragment is the default; only
        // fragment and form_post may be requested. Default it here so the response generator produces
        // fragment-encoded (and error) responses without special-casing the flow everywhere.
        if (isImplicit)
        {
            if (string.Equals(responseMode, OidcConstants.ResponseModes.Query, StringComparison.Ordinal)
                || string.Equals(responseMode, OidcConstants.ResponseModes.QueryJwt, StringComparison.Ordinal))
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest,
                    "response_mode=query is not allowed for implicit response types; use fragment or form_post");
            }

            if (string.Equals(responseMode, OidcConstants.ResponseModes.FragmentJwt, StringComparison.Ordinal)
                || string.Equals(responseMode, OidcConstants.ResponseModes.FormPostJwt, StringComparison.Ordinal))
            {
                return ClientError(OAuthConstants.ErrorCodes.UnsupportedResponseMode,
                    $"response_mode '{responseMode}' is not supported for implicit response types");
            }

            if (string.IsNullOrEmpty(responseMode))
            {
                responseMode = OidcConstants.ResponseModes.Fragment;
            }
        }
        else if (string.IsNullOrEmpty(responseMode))
        {
            responseMode = OidcConstants.ResponseModes.Query;
        }

        // prompt (optional)
        string[]? promptValues = null;
        if (!string.IsNullOrWhiteSpace(request.prompt))
        {
            promptValues = request.prompt
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var supported = new[] { "none", "login", "consent", "select_account" };
            var invalid = promptValues.Where(p => !supported.Contains(p, StringComparer.Ordinal)).ToArray();
            if (invalid.Length > 0)
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest,
                    $"Unsupported prompt value(s): {string.Join(", ", invalid)}");
            }

            if (promptValues.Contains("none", StringComparer.Ordinal) && promptValues.Length > 1)
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "prompt=none must not be combined with other prompt values");
            }
        }

        // max_age (optional)
        int? maxAgeSeconds = null;
        if (!string.IsNullOrWhiteSpace(request.max_age))
        {
            if (!int.TryParse(request.max_age, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "max_age must be a non-negative integer");
            }
            maxAgeSeconds = parsed;
        }

        // acr_values (optional)
        string[]? acrValues = null;
        if (!string.IsNullOrWhiteSpace(request.acr_values))
        {
            acrValues = request.acr_values
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        // OIDC claims parameter (optional): validate and normalize so it can be persisted with the auth code.
        string? normalizedClaimsJson = null;
        if (!string.IsNullOrWhiteSpace(request.claims))
        {
            if (!OidcClaimsRequestParser.TryNormalizeClaimsParameter(
                    request.claims,
                    OidcClaimsRequestParser.DefaultMaxBytes,
                    out var normalized,
                    out var claimsError))
            {
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, claimsError ?? "Invalid claims parameter");
            }
            normalizedClaimsJson = normalized;

            // A claim requested through `claims` implicitly requests the scope that covers it, so the client's scope
            // allow-list and the consent screen see it. Claims are then released by scope only, never by the claims
            // parameter alone (which bypassed both). A covering scope the client may not request is not added and
            // the claim is simply not returned (OIDC Core 5.5.1).
            var implied = ImpliedScopesForClaims(normalizedClaimsJson)
                .Where(s => !scopes.Contains(s, StringComparer.Ordinal)
                            && allowedScopes.Contains(s, StringComparer.Ordinal)) // R7: default-deny, no "nothing assigned = anything"
                .ToArray();
            if (implied.Length > 0)
            {
                scopes = [.. scopes, .. implied];
            }
        }

        // RFC 9396: authorization_details (optional) — must be a JSON array where each element has a "type" field.
        string? normalizedAuthorizationDetailsJson = null;
        if (!string.IsNullOrWhiteSpace(request.authorization_details))
        {
            var authDetailsError = ValidateAuthorizationDetails(request.authorization_details, out normalizedAuthorizationDetailsJson);
            if (authDetailsError is not null)
                return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, authDetailsError);
        }

        // Per OIDC Core 3.1.2.1, state is a client-managed CSRF/binding parameter. RequireState is an
        // optional defense-in-depth toggle; the IdP does not track state server-side by design.
        // Off by default so OIDC compliance (state is optional per spec) is preserved.
        if (_options.RequireState && string.IsNullOrWhiteSpace(request.state))
            return ClientError(OAuthConstants.ErrorCodes.InvalidRequest, "state parameter is required");

        return new AuthorizeValidationResult(
            IsValid: true,
            ClientId: client.ClientId,
            RedirectUri: request.redirect_uri,
            ResponseType: responseType,
            Scopes: scopes,
            Nonce: request.nonce,
            CodeChallenge: request.code_challenge,
            CodeChallengeMethod: request.code_challenge_method,
            RequireConsent: client.RequireConsent,
            Resource: request.resource,
            ResponseMode: responseMode,
            State: request.state,
            ClaimsJson: normalizedClaimsJson,
            PromptValues: promptValues,
            MaxAgeSeconds: maxAgeSeconds ?? client.DefaultMaxAge,
            AcrValues: acrValues ?? DeserializeDefaultAcrValues(client.DefaultAcrValuesJson),
            AuthorizationDetailsJson: normalizedAuthorizationDetailsJson
        );
    }

    private static IEnumerable<string> ImpliedScopesForClaims(string? claimsJson)
    {
        if (string.IsNullOrWhiteSpace(claimsJson))
        {
            yield break;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(claimsJson);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in new[] { "id_token", "userinfo" })
        {
            if (doc.RootElement.TryGetProperty(target, out var members) && members.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var member in members.EnumerateObject())
                {
                    names.Add(member.Name);
                }
            }
        }

        if (names.Overlaps(OidcConstants.Claims.ProfileScopeClaims)) yield return OidcConstants.Scopes.Profile;
        if (names.Contains(OidcConstants.Claims.Email) || names.Contains(OidcConstants.Claims.EmailVerified)) yield return OidcConstants.Scopes.Email;
        if (names.Contains(OidcConstants.Claims.Roles) || names.Contains(OidcConstants.Claims.Realm)) yield return OidcConstants.Scopes.Roles;
    }

    private static string[]? DeserializeDefaultAcrValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json);
            return values is { Length: > 0 } ? values : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates RFC 9396 authorization_details value: must be a JSON array where each element is an object with a "type" string field.
    /// Returns null on success, or an error description string on failure. Sets normalizedJson to the compact-serialized form.
    /// </summary>
    private static string? ValidateAuthorizationDetails(string raw, out string? normalizedJson)
    {
        normalizedJson = null;
        if (raw.Length > 65536)
        {
            return "authorization_details value exceeds maximum allowed size";
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return "authorization_details must be a JSON array";

            int index = 0;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                    return $"authorization_details[{index}] must be a JSON object";

                if (!element.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                    return $"authorization_details[{index}] must contain a 'type' string field";

                var typeValue = typeProp.GetString();
                if (string.IsNullOrWhiteSpace(typeValue))
                    return $"authorization_details[{index}].type must not be empty";

                index++;
            }

            if (index == 0)
                return "authorization_details must not be an empty array";

            normalizedJson = doc.RootElement.GetRawText();
            return null;
        }
        catch (JsonException)
        {
            return "authorization_details must be valid JSON";
        }
    }

    private static AuthorizeValidationResult Error(string code, string description) => new(
        IsValid: false,
        Error: code,
        ErrorDescription: description
    );
}
