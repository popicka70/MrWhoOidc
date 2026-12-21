using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Protocols;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using MrWhoOidc.WebAuth.Extensions;
using MrWhoOidc.WebAuth.Infrastructure.Logging;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Services;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using MrWhoOidc.Security;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.Auth.Persistence;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services.Assistance;
using MrWhoOidc.Auth.Services.Token;
using MrWhoOidc.Auth.Utils;

namespace MrWhoOidc.WebAuth.Handlers;

public interface IUserInfoHandler
{
    Task<IResult> HandleAsync(HttpContext http);
}

public sealed class UserInfoHandler(
    OidcOptions options,
    IOptions<AuthOptions> authOptions,
    ITokenValidator validator,
    IJwtService jwt,
    OidcEndpointMetrics metrics,
    IDPoPValidator dpop,
    IDPoPReplayCache replayCache,
    IDPoPNonceStore nonceStore,
    ILogger<UserInfoHandler> logger,
    AuthDbContext db,
    IHttpClientFactory? httpClientFactory = null,
    IJwksCache? jwksCache = null,
    IClientJwksProvider? clientJwksProvider = null,
    IMtlsThumbprintResolver? mtlsThumbprintResolver = null) : IUserInfoHandler
{
    private sealed record ClaimConstraint(bool Essential, string? Value, string[]? Values);
    private sealed record UserInfoDbData(string? Username, string? Name, string? Email, bool? EmailVerified, DateTimeOffset CreatedAt);

    private static readonly JsonSerializerOptions EmbeddedClaimsJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IClientJwksProvider _clientJwksProvider = clientJwksProvider ?? new ClientJwksResolver();
    private readonly IMtlsThumbprintResolver _mtlsThumbprintResolver =
        mtlsThumbprintResolver ?? new MtlsThumbprintResolver();

    public async Task<IResult> HandleAsync(HttpContext http)
    {
        var sw = Stopwatch.StartNew();
        string outcome = "success";
        try
        {
            metrics.UserInfoRequests.Add(1);
            var auth = http.Request.Headers.Authorization.ToString();
            var bearerPrefix = OAuthConstants.TokenTypes.Bearer + " ";
            if (!string.IsNullOrEmpty(auth) && !auth.StartsWith(bearerPrefix, StringComparison.Ordinal))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: missing or invalid Authorization header from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            var headerToken = string.IsNullOrEmpty(auth)
                ? null
                : auth.Substring(bearerPrefix.Length).Trim();
            string? bodyToken = null;

            if (HttpMethods.IsPost(http.Request.Method) && http.Request.HasFormContentType)
            {
                var form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
                bodyToken = form[OAuthConstants.Parameters.AccessToken].ToString();
            }

            if (!string.IsNullOrEmpty(headerToken) && !string.IsNullOrEmpty(bodyToken))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 400: multiple bearer token transports from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(
                    ErrorResults.InvalidRequest("Multiple bearer token transports are not allowed."),
                    "invalid_request");
            }

            var token = headerToken ?? bodyToken;
            if (string.IsNullOrEmpty(token))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: missing bearer token from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            var issuer = http.GetIssuer(options);

            // Require typ=at+jwt to avoid accepting other JWT types (e.g., id_token).
            try
            {
                var unsigned = new JwtSecurityTokenHandler().ReadJwtToken(token);
                if (!string.Equals(unsigned.Header.Typ, SecurityConstants.JwtTokenTypes.AtJwt, StringComparison.OrdinalIgnoreCase))
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: invalid typ={Typ} from {IP}", unsigned.Header.Typ ?? "(null)", http.Connection.RemoteIpAddress?.ToString());
                    metrics.UserInfoFailures.Add(1);
                    return WithWwwAuthenticate(ErrorResults.InvalidToken());
                }
            }
            catch
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: token not parseable as JWT from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            // Audience is enforced post-validation by the per-client audience allow-policy below (lines ~143-173).
            var (ok, principal, _) = await validator.ValidateAsync(token, issuer, skipAudienceValidation: true).ConfigureAwait(false);
            if (!ok || principal is not { })
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: token validation failed from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            // Require scope claim to distinguish access tokens from ID tokens.
            // (This server's access tokens always include OAuth 'scope'; ID tokens do not.)
            var scopeClaim = principal.FindFirst("scope")?.Value;
            if (string.IsNullOrWhiteSpace(scopeClaim))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: missing scope claim from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            // Audience hardening: require at least one audience and enforce a conservative allow policy.
            // Allow if:
            // - audience matches configured ApiAudiences, OR
            // - audience is an absolute URI and its host matches the issuer host.
            // This reduces cross-audience acceptance while keeping common deployments working.
            var audiences = principal.Claims.Where(c => c.Type == "aud").Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).ToArray();
            if (audiences.Length == 0)
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: missing aud claim from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            var allowedApiAudiences = authOptions.Value.ApiAudiences ?? Array.Empty<string>();
            Uri? issuerUri = null;
            _ = Uri.TryCreate(issuer, UriKind.Absolute, out issuerUri);

            var azp = principal.FindFirst("azp")?.Value;

            var audienceAllowed = audiences.Any(a => allowedApiAudiences.Contains(a, StringComparer.Ordinal)) ||
                                 (!string.IsNullOrEmpty(azp) && audiences.Any(a => string.Equals(a, azp, StringComparison.Ordinal))) ||
                                 (issuerUri is not null && audiences.Any(a => Uri.TryCreate(a, UriKind.Absolute, out var audUri) && string.Equals(audUri.Host, issuerUri.Host, StringComparison.OrdinalIgnoreCase)));

            if (!audienceAllowed)
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: audience not allowed from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            var confirmationClaims = principal!.FindAll("cnf").ToArray();
            if (confirmationClaims.Length > 1)
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: multiple confirmation claims from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            TokenConfirmation confirmation = default;
            if (confirmationClaims.Length == 1 && !TokenConfirmation.TryParse(confirmationClaims[0].Value, out confirmation))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: invalid confirmation claim from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            if (confirmation.X5tS256 is not null)
            {
                var certificate = await http.Connection.GetClientCertificateAsync(http.RequestAborted).ConfigureAwait(false);
                var presentedThumbprint = _mtlsThumbprintResolver.ResolveThumbprint(certificate);
                if (!string.Equals(presentedThumbprint, confirmation.X5tS256, StringComparison.Ordinal))
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: cnf.x5t#S256 mismatch from {IP}", http.Connection.RemoteIpAddress?.ToString());
                    metrics.UserInfoFailures.Add(1);
                    return WithWwwAuthenticate(ErrorResults.InvalidToken());
                }
            }

            if (confirmation.Jkt is not null)
            {
                // Use actual request URL for DPoP validation (what client sees), not PublicBaseUrl
                var endpointUrl = http.GetEndpointUrl();
                var validation = await dpop.ValidateForEndpointAsync(http, endpointUrl, token).ConfigureAwait(false);

                var clientIp = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                if (!validation.Ok)
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: invalid DPoP proof reason={Reason} from {IP}", validation.Error ?? "unknown", clientIp);
                    metrics.UserInfoFailures.Add(1);
                    http.Response.Headers["WWW-Authenticate"] = "DPoP error=invalid_dpop";
                    return ErrorResults.InvalidToken();
                }

                if (string.IsNullOrEmpty(validation.Jkt) || !string.Equals(validation.Jkt, confirmation.Jkt, StringComparison.Ordinal))
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: cnf.jkt mismatch from {IP}", clientIp);
                    metrics.UserInfoFailures.Add(1);
                    http.Response.Headers["WWW-Authenticate"] = "DPoP error=invalid_dpop";
                    return ErrorResults.InvalidToken();
                }

                // Nonce challenge support (only after proof is valid and matches token binding)
                (bool nonceOk, string serverNonce) = await nonceStore
                    .ValidateOrIssueAsync(endpointUrl, clientIp, validation.Jkt, validation.Nonce)
                    .ConfigureAwait(false);
                if (!nonceOk)
                {
                    http.Response.Headers["DPoP-Nonce"] = serverNonce;
                    http.Response.Headers["WWW-Authenticate"] = "DPoP error=use_dpop_nonce";
                    logger.LogInformation("/userinfo nonce challenge issued to {IP}", clientIp);
                    return Results.Unauthorized();
                }

                // Replay protection: DPoP jti must not repeat within window
                if (string.IsNullOrEmpty(validation.Jti) || validation.Iat is null)
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: DPoP missing jti/iat from {IP}", clientIp);
                    metrics.UserInfoFailures.Add(1);
                    http.Response.Headers["WWW-Authenticate"] = "DPoP error=invalid_dpop";
                    return ErrorResults.InvalidToken();
                }
                var key = $"{validation.Jkt}:{validation.Jti}";
                var expires = DateTimeOffset.FromUnixTimeSeconds(validation.Iat.Value).AddMinutes(5);
                if (!await replayCache.TryAddAsync(key, expires, http.RequestAborted).ConfigureAwait(false))
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: DPoP replay detected for {Key} from {IP}", key, clientIp);
                    metrics.UserInfoFailures.Add(1);
                    http.Response.Headers["WWW-Authenticate"] = "DPoP error=replay";
                    return ErrorResults.InvalidToken();
                }
            }

            var scopes = (scopeClaim ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var sub = principal.FindFirstValue("sub");

            // V1: a client_credentials token (sub = client_id) names no end-user, so it has no userinfo.
            if (ClientSubject.IsClientToken(principal))
            {
                outcome = "failure";
                logger.LogWarning("/userinfo 401: client token presented from {IP}", http.Connection.RemoteIpAddress?.ToString());
                metrics.UserInfoFailures.Add(1);
                return WithWwwAuthenticate(ErrorResults.InvalidToken());
            }

            // OIDC claims parameter support (best-effort): if the access token carries an embedded
            // requested userinfo claims list, we filter the response down to those claims.
            HashSet<string>? requestedUserInfoClaims = null;
            var requestedUserInfoClaimsJson = principal.FindFirst("mrwho_userinfo_claims")?.Value;
            if (!string.IsNullOrWhiteSpace(requestedUserInfoClaimsJson))
            {
                try
                {
                    var arr = JsonSerializer.Deserialize<string[]>(requestedUserInfoClaimsJson);
                    if (arr is { Length: > 0 })
                    {
                        requestedUserInfoClaims = arr
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Select(s => s.Trim())
                            .ToHashSet(StringComparer.Ordinal);
                    }
                }
                catch
                {
                    // ignore invalid embedded value
                }
            }

            // Also honor embedded constraints for userinfo claims.
            Dictionary<string, ClaimConstraint>? requestedUserInfoConstraints = null;
            var requestedUserInfoConstraintsJson = principal.FindFirst("mrwho_userinfo_claims_constraints")?.Value;
            if (!string.IsNullOrWhiteSpace(requestedUserInfoConstraintsJson))
            {
                try
                {
                    requestedUserInfoConstraints = JsonSerializer.Deserialize<Dictionary<string, ClaimConstraint>>(requestedUserInfoConstraintsJson, EmbeddedClaimsJsonOptions);
                }
                catch
                {
                    // ignore invalid embedded value
                }
            }

            static bool WantsClaim(string claimName, HashSet<string>? requestedClaims, Dictionary<string, ClaimConstraint>? requestedConstraints)
                => (requestedClaims?.Contains(claimName) ?? false) || (requestedConstraints?.ContainsKey(claimName) ?? false);

            // Profile and email claims need their scope: the claims parameter selects within the consented scopes,
            // it does not add to them (/authorize adds the covering scope for claims-parameter claims).
            var wantsProfileClaims = scopes.Contains(OidcConstants.Scopes.Profile);

            var wantsEmailClaims = scopes.Contains(OidcConstants.Scopes.Email);

            // Resolve user data from DB when the token does not carry profile/email claims.
            // This keeps access tokens lean while allowing /userinfo to return scoped claims and
            // claims requested explicitly via the OIDC claims parameter.
            // sub is the user id for public clients and an opaque pairwise identifier for pairwise
            // clients; resolve it to the local user either way.
            Guid? localUserId = wantsProfileClaims || wantsEmailClaims || scopes.Contains("roles")
                ? await MrWhoOidc.Auth.Services.SubjectIdentifiers.PairwiseSubjectService
                    .ResolveUserIdAsync(db, sub, http.RequestAborted).ConfigureAwait(false)
                : null;

            UserInfoDbData? userData = null;
            if (wantsProfileClaims || wantsEmailClaims)
            {
                if (localUserId is not { } subjectUserId)
                {
                    outcome = "failure";
                    logger.LogWarning("/userinfo 401: invalid subject claim from {IP}", http.Connection.RemoteIpAddress?.ToString());
                    metrics.UserInfoFailures.Add(1);
                    return WithWwwAuthenticate(ErrorResults.InvalidToken());
                }

                userData = await db.Users.AsNoTracking()
                    .Where(u => u.Id == subjectUserId)
                    .Select(u => new UserInfoDbData(u.Username, u.Name, u.Email, u.EmailVerified, u.CreatedAt))
                    .FirstOrDefaultAsync()
                    .ConfigureAwait(false);
            }

            var payload = new Dictionary<string, object?>
            {
                ["sub"] = sub
            };

            // Include claims permitted by scopes or explicitly requested via the claims parameter.
            if (wantsProfileClaims)
            {
                var includeAllProfileClaims = scopes.Contains(OidcConstants.Scopes.Profile);
                foreach (var claim in BuildProfilePayload(principal, userData, issuer))
                {
                    if (includeAllProfileClaims || WantsClaim(claim.Key, requestedUserInfoClaims, requestedUserInfoConstraints))
                    {
                        payload[claim.Key] = claim.Value;
                    }
                }
            }
            if (wantsEmailClaims)
            {
                var email = principal.FindFirstValue(OidcConstants.Claims.Email) ?? userData?.Email;
                if (!string.IsNullOrEmpty(email)) payload[OidcConstants.Claims.Email] = email;

                var emailVerifiedClaim = principal.FindFirst(OidcConstants.Claims.EmailVerified)?.Value;
                if (!string.IsNullOrEmpty(emailVerifiedClaim) && bool.TryParse(emailVerifiedClaim, out var b))
                {
                    payload["email_verified"] = b;
                }
                else if (userData?.EmailVerified is bool verified)
                {
                    payload["email_verified"] = verified;
                }

                // Optional: include array of all emails (primary + verified alternates)
                if (localUserId is { } userId)
                {
                    var verifiedOnly = true; // configurable later
                    var alt = db.UserAlternativeEmails.AsNoTracking()
                        .Where(a => a.UserId == userId && (!verifiedOnly || a.IsVerified))
                        .Select(a => a.Email)
                        .ToArray();
                    if (!string.IsNullOrEmpty(email) || alt.Length > 0)
                    {
                        payload["emails"] = string.IsNullOrEmpty(email) ? alt : new[] { email }.Concat(alt).ToArray();
                    }
                }
            }

            // Tenants list exposure when tenants scope is granted
            if (scopes.Contains(OidcConstants.Scopes.Tenants))
            {
                var tenantsJson = principal.FindFirstValue(OidcConstants.Scopes.Tenants);
                if (!string.IsNullOrWhiteSpace(tenantsJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(tenantsJson);
                        payload[OidcConstants.Scopes.Tenants] = doc.RootElement.Clone();
                    }
                    catch
                    {
                        // If it's not valid JSON, fall back to string.
                        payload[OidcConstants.Scopes.Tenants] = tenantsJson;
                    }
                }
            }

            // Roles exposure when roles scope is granted
            if (scopes.Contains("roles"))
            {
                // Roles are contextual to the client; infer from azp or aud (prefer azp when present)
                var clientId = principal.FindFirst("azp")?.Value ?? principal.FindFirst("aud")?.Value;
                if (!string.IsNullOrEmpty(clientId))
                {
                    if (localUserId is { } userId)
                    {
                        // Find client record to resolve ClientId (Guid)
                        var client = db.Clients.AsNoTracking().FirstOrDefault(c => c.ClientId == clientId);
                        if (client is not null)
                        {
                            var isAssistance = principal.FindFirst(UserAssistanceConstants.AssistanceId) is not null
                                || principal.FindFirst(UserAssistanceClaimTypes.SessionId) is not null;
                            HashSet<Guid>? assistanceEffectiveRoleIds = null;
                            if (isAssistance)
                            {
                                var rawEffectiveRoles = principal.FindFirst(UserAssistanceClaimTypes.EffectiveRoleIds)?.Value;
                                assistanceEffectiveRoleIds = UserAssistanceRoleResolver.ParseRoleIds(rawEffectiveRoles);
                            }

                            var roleIds = db.UserClientRoleAssignments.AsNoTracking()
                                .Where(a => a.UserId == userId && a.ClientId == client.Id && a.IsActive)
                                .Select(a => a.RoleId);
                            var rolesQuery = db.Roles.AsNoTracking()
                                .Where(r => r.IsActive && roleIds.Contains(r.Id));
                            if (assistanceEffectiveRoleIds is not null)
                            {
                                rolesQuery = rolesQuery.Where(r => assistanceEffectiveRoleIds.Contains(r.Id));
                            }

                            var roles = rolesQuery
                                .Select(r => r.Name)
                                .ToArray();
                            if (roles.Length > 0)
                            {
                                payload["roles"] = roles;
                            }
                            // Include realm claim
                            payload["realm"] = db.Realms.AsNoTracking().Where(r => r.Id == client.RealmId).Select(r => r.Name).FirstOrDefault();
                        }
                    }
                }
            }

            if (requestedUserInfoClaims is { Count: > 0 })
            {
                // Always include sub; only include other requested claims.
                var keys = payload.Keys.ToArray();
                foreach (var k in keys)
                {
                    if (string.Equals(k, "sub", StringComparison.Ordinal)) continue;
                    if (!requestedUserInfoClaims.Contains(k)) payload.Remove(k);
                }
            }

            if (requestedUserInfoConstraints is { Count: > 0 })
            {
                static string? ScalarToString(object? value)
                {
                    return value switch
                    {
                        null => null,
                        string s => s,
                        bool b => b ? "true" : "false",
                        int i => i.ToString(CultureInfo.InvariantCulture),
                        long l => l.ToString(CultureInfo.InvariantCulture),
                        double d => d.ToString(CultureInfo.InvariantCulture),
                        float f => f.ToString(CultureInfo.InvariantCulture),
                        decimal m => m.ToString(CultureInfo.InvariantCulture),
                        JsonElement el => el.ValueKind switch
                        {
                            JsonValueKind.String => el.GetString(),
                            JsonValueKind.Number => el.TryGetInt64(out var li) ? li.ToString(CultureInfo.InvariantCulture) : el.GetRawText(),
                            JsonValueKind.True => "true",
                            JsonValueKind.False => "false",
                            _ => null
                        },
                        _ => value.ToString()
                    };
                }

                static IEnumerable<string> GetAllValues(object? value)
                {
                    if (value is null) return Array.Empty<string>();
                    if (value is string s) return new[] { s };
                    if (value is string[] arr) return arr;
                    if (value is IEnumerable<string> seq) return seq;

                    var scalar = ScalarToString(value);
                    return scalar is null ? Array.Empty<string>() : new[] { scalar };
                }

                foreach (var kvp in requestedUserInfoConstraints)
                {
                    var claimName = kvp.Key;
                    if (string.Equals(claimName, "sub", StringComparison.Ordinal)) continue;

                    var constraint = kvp.Value;
                    payload.TryGetValue(claimName, out var current);
                    var actualValues = GetAllValues(current).Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
                    var hasAny = actualValues.Length > 0;

                    // OIDC Core §5.5.1: an unavailable claim is omitted, never an error, even when essential.
                    if (constraint.Value is null && (constraint.Values is null || constraint.Values.Length == 0))
                    {
                        if (constraint.Essential && !hasAny)
                        {
                            logger.LogDebug("/userinfo essential claim {Claim} not available; omitted", claimName);
                        }
                        continue;
                    }

                    bool matches;
                    if (constraint.Value is not null)
                    {
                        matches = hasAny && actualValues.Any(v => string.Equals(v, constraint.Value, StringComparison.Ordinal));
                    }
                    else
                    {
                        matches = hasAny && actualValues.Any(v => constraint.Values!.Contains(v, StringComparer.Ordinal));
                    }

                    if (matches)
                    {
                        continue;
                    }

                    // Only acr has spec-defined failure semantics for an essential value (OIDC Core §5.5.1.1).
                    if (constraint.Essential && string.Equals(claimName, OidcConstants.Claims.Acr, StringComparison.Ordinal))
                    {
                        outcome = "failure";
                        http.Response.Headers["Cache-Control"] = "no-store";
                        return ErrorResults.InvalidRequest($"Essential userinfo claim '{claimName}' cannot satisfy the requested value constraint.");
                    }

                    // Otherwise omit the claim (OIDC Core §5.5.1).
                    logger.LogDebug("/userinfo claim {Claim} does not match the requested value; omitted", claimName);
                    payload.Remove(claimName);
                }
            }

            // Security metadata: always propagate actor/overlay markers after claims-parameter filtering so a
            // relying party cannot strip impersonation or assistance attribution.
            var actClaim = principal.FindFirst("act")?.Value;
            if (!string.IsNullOrEmpty(actClaim))
            {
                try
                {
                    using var actDoc = JsonDocument.Parse(actClaim);
                    payload["act"] = actDoc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    payload["act"] = actClaim;
                }
            }

            var impersonationIdClaim = principal.FindFirst(TargetSessionOverlayResolver.ImpersonationIdClaim)?.Value;
            if (!string.IsNullOrEmpty(impersonationIdClaim))
            {
                payload[TargetSessionOverlayResolver.ImpersonationIdClaim] = impersonationIdClaim;
            }

            var assistanceIdClaim = principal.FindFirst(UserAssistanceConstants.AssistanceId)?.Value;
            if (!string.IsNullOrEmpty(assistanceIdClaim))
            {
                payload[UserAssistanceConstants.AssistanceId] = assistanceIdClaim;
            }

            var assistanceModeClaim = principal.FindFirst(UserAssistanceConstants.AssistanceMode)?.Value;
            if (!string.IsNullOrEmpty(assistanceModeClaim))
            {
                payload[UserAssistanceConstants.AssistanceMode] = assistanceModeClaim;
            }

            // Optional: return signed/encrypted JWT UserInfo response when requested by client metadata.
            // This is driven by per-client OIDC metadata fields stored on Client.
            // OIDC Core §5.5.2 / RFC 9068 §2.2: the authorized party is the client the token was issued to.
            // azp carries it when present; otherwise the JWT access token's client_id claim is equivalent
            // for a single-audience token, so the signed-response decision must not silently fall back to
            // a plain JSON response just because azp was omitted.
            var clientIdForResponse = azp ?? principal?.FindFirst(OAuthConstants.Parameters.ClientId)?.Value;
            Client? clientForResponse = null;
            if (!string.IsNullOrWhiteSpace(clientIdForResponse))
            {
                clientForResponse = await db.Clients.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ClientId == clientIdForResponse)
                    .ConfigureAwait(false);
            }

            var wantsSignedUserInfo = !string.IsNullOrWhiteSpace(clientForResponse?.UserInfoSignedResponseAlg);
            // A registered alg alone requests encryption (enc then defaults); never fall back to plaintext.
            var wantsEncryptedUserInfo = !string.IsNullOrWhiteSpace(clientForResponse?.UserInfoEncryptedResponseAlg);

            if (wantsSignedUserInfo || wantsEncryptedUserInfo)
            {
                if (string.IsNullOrWhiteSpace(clientIdForResponse))
                {
                    outcome = "failure";
                    http.Response.Headers["Cache-Control"] = "no-store";
                    return ErrorResults.InvalidRequest("Cannot issue a JWT UserInfo response without a client identifier (azp).");
                }

                // Ensure we are truthful: this OP uses a single active signing algorithm per tenant.
                // If a client requests a different UserInfo signing alg, we fail fast.
                var requestedAlg = clientForResponse?.UserInfoSignedResponseAlg;
                if (!string.IsNullOrWhiteSpace(requestedAlg))
                {
                    if (string.Equals(requestedAlg, "none", StringComparison.OrdinalIgnoreCase))
                    {
                        outcome = "failure";
                        http.Response.Headers["Cache-Control"] = "no-store";
                        return ErrorResults.InvalidRequest("Unsigned (alg=none) UserInfo JWT responses are not supported.");
                    }

                    var tenantAccessor = http.RequestServices.GetService(typeof(ITenantAccessor)) as ITenantAccessor;
                    var tenantId = tenantAccessor?.CurrentTenant?.TenantId;

                    var activeSigningAlg = await db.SigningKeys
                        .AsNoTracking()
                        .Where(k => k.TenantId == tenantId && k.Use == "sig" && k.RetiredAt == null)
                        .OrderByDescending(k => k.CreatedAt)
                        .ThenByDescending(k => k.Id)
                        .Select(k => k.Alg)
                        .FirstOrDefaultAsync()
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(activeSigningAlg))
                    {
                        activeSigningAlg = SecurityConstants.JwtAlgorithms.RS256;
                    }

                    if (!string.Equals(requestedAlg, activeSigningAlg, StringComparison.Ordinal))
                    {
                        outcome = "failure";
                        http.Response.Headers["Cache-Control"] = "no-store";
                        return ErrorResults.InvalidRequest($"Client requests userinfo_signed_response_alg '{requestedAlg}', but this tenant currently signs with '{activeSigningAlg}'.");
                    }
                }

                var claims = BuildClaims(payload);

                var exp = DateTimeOffset.UtcNow.AddMinutes(5);

                string jwtToken;
                if (wantsEncryptedUserInfo)
                {
                    var enc = await TryGetUserInfoEncryptingCredentialsAsync(clientForResponse, http.RequestAborted).ConfigureAwait(false);
                    if (enc is null)
                    {
                        outcome = "failure";
                        http.Response.Headers["Cache-Control"] = "no-store";
                        return ErrorResults.InvalidRequest("Client requests encrypted UserInfo response, but encryption configuration is invalid.");
                    }

                    // Produce a signed+encrypted JWT (nested JWS inside JWE) for maximal interoperability.
                    jwtToken = await jwt.CreateJwtEncryptedAsync(issuer, clientIdForResponse, claims, exp, enc, tokenType: "JWT", ct: http.RequestAborted).ConfigureAwait(false);
                }
                else
                {
                    jwtToken = await jwt.CreateJwtAsync(issuer, clientIdForResponse, claims, exp, tokenType: "JWT", ct: http.RequestAborted).ConfigureAwait(false);
                }

                logger.LogInformation("/userinfo 200 (jwt) for sub_hash={SubHash}", LogTokenization.HashId(payload["sub"]?.ToString()));
                metrics.UserInfoSuccess.Add(1);
                var resultJwt = Results.Text(jwtToken, "application/jwt", Encoding.UTF8);
                // RFC 6750 §5.3: a response with user claims must not be stored by a cache.
                return new CacheHeaderResult(resultJwt, "no-store");
            }

            logger.LogInformation("/userinfo 200 for sub_hash={SubHash}", LogTokenization.HashId(payload["sub"]?.ToString()));
            metrics.UserInfoSuccess.Add(1);
            var resultJson = Results.Json(payload);
            return new CacheHeaderResult(resultJson, "no-store");
        }
        finally
        {
            sw.Stop();
            metrics.UserInfoDurationMs.Record(sw.Elapsed.TotalMilliseconds, new TagList { new("outcome", outcome) });
        }
    }

    static IResult WithWwwAuthenticate(IResult result, string error = "invalid_token")
        => new WwwAuthenticateResult(result, $"Bearer error=\"{error}\"");

    private async Task<EncryptingCredentials?> TryGetUserInfoEncryptingCredentialsAsync(Client? client, CancellationToken ct)
    {
        if (client is null) return null;
        if (string.IsNullOrWhiteSpace(client.UserInfoEncryptedResponseAlg)) return null;

        // OIDC Dynamic Client Registration §2: userinfo_encrypted_response_enc defaults to A128CBC-HS256.
        var enc = string.IsNullOrWhiteSpace(client.UserInfoEncryptedResponseEnc)
            ? SecurityAlgorithms.Aes128CbcHmacSha256
            : client.UserInfoEncryptedResponseEnc;

        // Supported: RSA-OAEP with A256CBC-HS512 (advertised) or the A128CBC-HS256 default.
        if (!string.Equals(client.UserInfoEncryptedResponseAlg, SecurityAlgorithms.RsaOAEP, StringComparison.Ordinal)
            || !(string.Equals(enc, SecurityAlgorithms.Aes256CbcHmacSha512, StringComparison.Ordinal)
                || string.Equals(enc, SecurityAlgorithms.Aes128CbcHmacSha256, StringComparison.Ordinal)))
        {
            return null;
        }

        try
        {
            var key = await _clientJwksProvider.GetEncryptionKeyAsync(
                client,
                httpClientFactory,
                jwksCache,
                authOptions.Value.ClientJwksCacheSeconds,
                ct).ConfigureAwait(false);

            if (key is null || !string.Equals(key.Kty, "RSA", StringComparison.OrdinalIgnoreCase)) return null;

            return new EncryptingCredentials(key, SecurityAlgorithms.RsaOAEP, enc);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, object?> BuildProfilePayload(ClaimsPrincipal principal, UserInfoDbData? userData, string issuer)
    {
        var displayName = principal.FindFirstValue(OidcConstants.Claims.Name)
            ?? userData?.Name
            ?? userData?.Username
            ?? "user";

        var preferredUsername = principal.FindFirstValue(OidcConstants.Claims.PreferredUsername)
            ?? userData?.Username
            ?? userData?.Email?.Split('@')[0]
            ?? displayName;

        var (givenName, middleName, familyName) = SplitDisplayName(displayName, preferredUsername);
        var origin = TryGetOrigin(issuer) ?? issuer.TrimEnd('/');

        var profileUrl = principal.FindFirstValue(OidcConstants.Claims.Profile)
            ?? issuer;
        var pictureUrl = principal.FindFirstValue(OidcConstants.Claims.Picture)
            ?? $"{origin.TrimEnd('/')}/favicon.ico";
        var websiteUrl = principal.FindFirstValue(OidcConstants.Claims.Website)
            ?? origin;
        var locale = principal.FindFirstValue(OidcConstants.Claims.Locale);
        if (string.IsNullOrWhiteSpace(locale))
        {
            locale = !string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
                ? CultureInfo.CurrentUICulture.Name
                : CultureInfo.CurrentCulture.Name;
        }

        if (string.IsNullOrWhiteSpace(locale))
        {
            locale = "en-US";
        }

        var updatedAt = TryParseUnixTimestamp(principal.FindFirstValue(OidcConstants.Claims.UpdatedAt))
            ?? userData?.CreatedAt.ToUnixTimeSeconds()
            ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [OidcConstants.Claims.Name] = displayName,
            [OidcConstants.Claims.GivenName] = principal.FindFirstValue(OidcConstants.Claims.GivenName) ?? givenName,
            [OidcConstants.Claims.FamilyName] = principal.FindFirstValue(OidcConstants.Claims.FamilyName) ?? familyName,
            [OidcConstants.Claims.MiddleName] = principal.FindFirstValue(OidcConstants.Claims.MiddleName) ?? middleName,
            [OidcConstants.Claims.Nickname] = principal.FindFirstValue(OidcConstants.Claims.Nickname) ?? preferredUsername,
            [OidcConstants.Claims.PreferredUsername] = preferredUsername,
            [OidcConstants.Claims.Profile] = profileUrl,
            [OidcConstants.Claims.Picture] = pictureUrl,
            [OidcConstants.Claims.Website] = websiteUrl,
            [OidcConstants.Claims.Gender] = principal.FindFirstValue(OidcConstants.Claims.Gender) ?? "unspecified",
            [OidcConstants.Claims.Birthdate] = principal.FindFirstValue(OidcConstants.Claims.Birthdate) ?? "1970-01-01",
            [OidcConstants.Claims.Zoneinfo] = principal.FindFirstValue(OidcConstants.Claims.Zoneinfo) ?? TimeZoneInfo.Utc.Id,
            [OidcConstants.Claims.Locale] = locale,
            [OidcConstants.Claims.UpdatedAt] = updatedAt
        };
    }

    private static (string GivenName, string MiddleName, string FamilyName) SplitDisplayName(string displayName, string fallbackToken)
    {
        var tokens = displayName
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            return (fallbackToken, fallbackToken, fallbackToken);
        }

        if (tokens.Length == 1)
        {
            return (tokens[0], fallbackToken, tokens[0]);
        }

        if (tokens.Length == 2)
        {
            return (tokens[0], fallbackToken, tokens[1]);
        }

        return (tokens[0], string.Join(' ', tokens.Skip(1).Take(tokens.Length - 2)), tokens[^1]);
    }

    private static long? TryParseUnixTimestamp(string? value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static string? TryGetOrigin(string issuer)
        => Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri)
            ? issuerUri.GetLeftPart(UriPartial.Authority)
            : null;

    private static List<Claim> BuildClaims(Dictionary<string, object?> payload)
    {
        var claims = new List<Claim>();
        foreach (var kvp in payload)
        {
            var type = kvp.Key;
            var value = kvp.Value;
            switch (value)
            {
                case null:
                    continue;
                case string s:
                    if (!string.IsNullOrWhiteSpace(s)) claims.Add(new Claim(type, s));
                    break;
                case bool b:
                    claims.Add(new Claim(type, b ? "true" : "false", ClaimValueTypes.Boolean));
                    break;
                case int i:
                    claims.Add(new Claim(type, i.ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer32));
                    break;
                case long l:
                    claims.Add(new Claim(type, l.ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
                    break;
                case string[] arr:
                    foreach (var item in arr)
                    {
                        if (!string.IsNullOrWhiteSpace(item)) claims.Add(new Claim(type, item));
                    }
                    break;
                case JsonElement el:
                    claims.Add(new Claim(type, el.GetRawText(), JsonClaimValueTypes.Json));
                    break;
                default:
                    claims.Add(new Claim(type, value.ToString() ?? string.Empty));
                    break;
            }
        }
        return claims;
    }
}

internal sealed class CacheHeaderResult(IResult inner, string cacheControl) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers["Cache-Control"] = cacheControl;
        return inner.ExecuteAsync(httpContext);
    }
}

internal sealed class WwwAuthenticateResult(IResult inner, string value) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers["WWW-Authenticate"] = value;
        return inner.ExecuteAsync(httpContext);
    }
}
