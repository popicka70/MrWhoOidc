using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.SubjectIdentifiers;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.WebAuth.Extensions;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Tokens;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Linq;

namespace MrWhoOidc.WebAuth.Handlers;

/// <summary>
/// Handles the Backchannel Authentication endpoint (OpenID Connect CIBA Core 1.0).
/// </summary>
public interface ICibaAuthenticationHandler
{
    Task<IResult> HandleAsync(HttpContext http);
}

public sealed class CibaAuthenticationHandler : ICibaAuthenticationHandler
{
    private readonly OidcOptions _oidcOptions;
    private readonly IOptions<AuthOptions> _authOptions;
    private readonly AuthDbContext _db;
    private readonly ITokenValidator _tokenValidator;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ICibaNotificationService _notificationService;
    private readonly ILogger<CibaAuthenticationHandler> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IJwksCache? _jwksCache;
    private readonly IClientJwksProvider _clientJwksProvider;
    private readonly MrWhoOidc.WebAuth.Services.IClientAuthenticator _clientAuthenticator;

    public CibaAuthenticationHandler(
        OidcOptions oidcOptions,
        IOptions<AuthOptions> authOptions,
        AuthDbContext db,
        IClientStore clients,
        IClientAssertionValidator assertions,
        ITokenValidator tokenValidator,
        ITenantAccessor tenantAccessor,
        ICibaNotificationService notificationService,
        ILogger<CibaAuthenticationHandler> logger,
        IHttpClientFactory? httpClientFactory = null,
        IJwksCache? jwksCache = null,
        IClientJwksProvider? clientJwksProvider = null,
        MrWhoOidc.WebAuth.Services.IClientAuthenticator? clientAuthenticator = null)
    {
        _oidcOptions = oidcOptions;
        _authOptions = authOptions;
        _db = db;
        _tokenValidator = tokenValidator;
        _tenantAccessor = tenantAccessor;
        _notificationService = notificationService;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _jwksCache = jwksCache;
        _clientJwksProvider = clientJwksProvider ?? new ClientJwksResolver();
        _clientAuthenticator = clientAuthenticator ?? MrWhoOidc.WebAuth.Services.ClientAuthenticator.Compose(clients, assertions, authOptions);
    }

    public async Task<IResult> HandleAsync(HttpContext http)
    {
        var corr = Activity.Current?.Id ?? Guid.NewGuid().ToString("N");
        var options = _authOptions.Value;

        // Feature check
        if (!options.EnableCiba)
        {
            return Results.NotFound();
        }

        // Must be POST with form content
        if (!http.Request.HasFormContentType)
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "Form content expected", corr);
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var tenantId = _tenantAccessor.CurrentTenant?.TenantId ?? Guid.Empty;
        var issuer = http.GetIssuer(_oidcOptions);

        // === Client Authentication (REQUIRED for CIBA per spec) ===
        var (clientId, _) = ReadClientCredentials(http);
        if (string.IsNullOrEmpty(clientId)) clientId = form[OAuthConstants.Parameters.ClientId].ToString();

        if (string.IsNullOrWhiteSpace(clientId))
        {
            _logger.LogWarning("[CIBA] Missing client_id corr={Corr}", corr);
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "Missing client_id", corr);
        }

        // Verify client exists
        var client = await _db.Clients.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClientId == clientId && c.TenantId == tenantId, http.RequestAborted);

        if (client == null)
        {
            _logger.LogWarning("[CIBA] Unknown client corr={Corr} client={ClientId}", corr, clientId);
            return CibaError(OAuthConstants.ErrorCodes.InvalidClient, "Unknown client", corr);
        }

        // CIBA requires client authentication (confidential clients only, CIBA Core §7.1), through the
        // shared authenticator: one method per request, Basic/form client_id match, registered method.
        var auth = await _clientAuthenticator.AuthenticateAsync(http, new MrWhoOidc.WebAuth.Services.ClientAuthenticationContext
        {
            Usage = MrWhoOidc.Auth.Services.Authentication.ClientAuthenticationUsage.Other,
            AdditionalAudiences = [issuer + "/bc-authorize", issuer],
            RequireConfidentialClient = true
        }).ConfigureAwait(false);
        if (!auth.IsSuccess || !string.Equals(auth.Client?.ClientId, client.ClientId, StringComparison.Ordinal))
        {
            _logger.LogWarning("[CIBA] Client authentication failed corr={Corr} client={ClientId}", corr, clientId);
            return auth.ErrorResult ?? ErrorResults.InvalidClient(http, "Client authentication failed", corr);
        }

        // /bc-authorize must honour the client's CIBA permission, not only the token endpoint;
        // otherwise any client could push authentication requests at users.
        if (!client.AllowCiba)
        {
            _logger.LogWarning("[CIBA] Client not allowed to use CIBA corr={Corr} client={ClientId}", corr, clientId);
            return CibaError(OAuthConstants.ErrorCodes.UnauthorizedClient, "Client is not allowed to use CIBA", corr);
        }

        // === User Identification (ONE of login_hint, login_hint_token, id_token_hint REQUIRED) ===
        var loginHint = form[OAuthConstants.Parameters.LoginHint].ToString();
        var loginHintToken = form[OAuthConstants.Parameters.LoginHintToken].ToString();
        var idTokenHint = form[OAuthConstants.Parameters.IdTokenHint].ToString();

        string? userIdentifierHint = null;
        string? hintType = null;

        int hintCount = (string.IsNullOrWhiteSpace(loginHint) ? 0 : 1)
                      + (string.IsNullOrWhiteSpace(loginHintToken) ? 0 : 1)
                      + (string.IsNullOrWhiteSpace(idTokenHint) ? 0 : 1);

        if (hintCount == 0)
        {
            _logger.LogWarning("[CIBA] No user hint provided corr={Corr} client={ClientId}", corr, clientId);
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest,
                "One of login_hint, login_hint_token, or id_token_hint is required", corr);
        }

        if (hintCount > 1)
        {
            _logger.LogWarning("[CIBA] Multiple user hints provided corr={Corr} client={ClientId}", corr, clientId);
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest,
                "Only one of login_hint, login_hint_token, or id_token_hint should be provided", corr);
        }

        if (!string.IsNullOrWhiteSpace(loginHint))
        {
            userIdentifierHint = loginHint;
            hintType = "login_hint";
        }
        else if (!string.IsNullOrWhiteSpace(loginHintToken))
        {
            // login_hint_token would be a signed JWT containing user info - validate and extract subject
            var subject = await ValidateLoginHintTokenAsync(loginHintToken, client, issuer, http.RequestAborted);
            if (subject == null)
            {
                return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "Invalid login_hint_token", corr);
            }
            userIdentifierHint = subject;
            hintType = "login_hint_token";
        }
        else if (!string.IsNullOrWhiteSpace(idTokenHint))
        {
            // id_token_hint must be a valid OP-issued ID token bound to the calling client and include a subject.
            var subject = await ExtractSubjectFromIdTokenAsync(idTokenHint, client.ClientId, issuer, http.RequestAborted);
            if (subject == null)
            {
                return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "Invalid id_token_hint", corr);
            }
            userIdentifierHint = subject;
            hintType = "id_token_hint";
        }

        // Resolve the hint to a concrete, active user now (CIBA Core §7.3, §13 unknown_user_id). The stored
        // identifier is that user's id, so only that user can approve the request.
        var targetUserId = await ResolveHintedUserAsync(userIdentifierHint!, tenantId, client, http.RequestAborted);
        if (targetUserId is null)
        {
            _logger.LogWarning("[CIBA] Hint did not identify an active user corr={Corr} client={ClientId} hint={HintType}", corr, clientId, hintType);
            return CibaError("unknown_user_id", "The user identified by the hint is not known", corr);
        }
        userIdentifierHint = targetUserId.Value.ToString();

        // === Optional Parameters ===
        var scopeParam = form[OAuthConstants.Parameters.Scope].ToString();
        var requestedScopes = string.IsNullOrWhiteSpace(scopeParam)
            ? ["openid"]
            : scopeParam.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // CIBA requires openid scope
        if (!requestedScopes.Contains("openid", StringComparer.OrdinalIgnoreCase))
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidScope, "openid scope is required for CIBA", corr);
        }

        var bindingMessage = form[OAuthConstants.Parameters.BindingMessage].ToString();
        if (!string.IsNullOrEmpty(bindingMessage) && bindingMessage.Length > 200)
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidBindingMessage, "binding_message too long", corr);
        }

        var userCode = form[OAuthConstants.Parameters.UserCode].ToString();
        if (!string.IsNullOrEmpty(userCode))
        {
            if (!options.CibaUserCodeParameterSupported)
            {
                return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "user_code parameter not supported", corr);
            }
            // Validate user_code format
            if (userCode.Length > 20)
            {
                return CibaError(OAuthConstants.ErrorCodes.InvalidUserCode, "user_code too long", corr);
            }
        }

        var clientNotificationToken = form[OAuthConstants.Parameters.ClientNotificationToken].ToString();
        var deliveryMode = DetermineDeliveryMode(options.CibaTokenDeliveryModesSupported, clientNotificationToken);
        if ((string.Equals(deliveryMode, "ping", StringComparison.OrdinalIgnoreCase)
                || string.Equals(deliveryMode, "push", StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(clientNotificationToken))
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest,
                "client_notification_token is required for selected token delivery mode", corr);
        }

        if (!string.IsNullOrWhiteSpace(clientNotificationToken) && !IsValidClientNotificationToken(clientNotificationToken))
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "Invalid client_notification_token", corr);
        }

        var acrValues = form[OAuthConstants.Parameters.AcrValues].ToString();
        var resource = form[OAuthConstants.Parameters.Resource].ToString();
        var audience = form[OAuthConstants.Parameters.Audience].ToString();
        var target = !string.IsNullOrEmpty(resource) ? resource : (!string.IsNullOrEmpty(audience) ? audience : null);

        // The stored value becomes the access token audience at /token, so it must be a known resource.
        if (target is not null && !MrWhoOidc.Auth.Services.Authorization.ResourceIndicatorPolicy.IsAllowed(client, options.ApiAudiences, target))
        {
            return CibaError(OAuthConstants.ErrorCodes.InvalidTarget, "resource is not allowed for this client", corr);
        }

        // requested_expiry is optional (default to server config)
        int? requestedExpiry = null;
        var requestedExpiryStr = form[OAuthConstants.Parameters.RequestedExpiry].ToString();
        if (!string.IsNullOrEmpty(requestedExpiryStr))
        {
            if (!int.TryParse(requestedExpiryStr, out var re) || re <= 0)
            {
                return CibaError(OAuthConstants.ErrorCodes.InvalidRequest, "requested_expiry must be a positive integer", corr);
            }
            requestedExpiry = re;
        }

        // Calculate expiration
        var expiresInSeconds = requestedExpiry ?? options.CibaAuthRequestLifetimeSeconds;
        // Cap at max lifetime
        if (expiresInSeconds > options.CibaAuthRequestLifetimeSeconds)
        {
            expiresInSeconds = options.CibaAuthRequestLifetimeSeconds;
        }
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds);

        // Generate auth_req_id (only its SHA-256 hash is persisted at rest — OIDC-8).
        var authReqId = GenerateAuthReqId();
        var authReqIdHash = CryptoHelper.ComputeSha256Hex(authReqId);

        // Store CIBA request
        var entry = new CibaAuthenticationRequest
        {
            TenantId = tenantId,
            AuthReqId = authReqIdHash,
            ClientId = clientId,
            UserIdentifierHint = userIdentifierHint,
            HintType = hintType,
            ScopesJson = System.Text.Json.JsonSerializer.Serialize(requestedScopes),
            BindingMessage = string.IsNullOrEmpty(bindingMessage) ? null : bindingMessage,
            // OIDC-8: never persist user_code in plaintext (MaxLength(20) cannot hold ciphertext/hash, and column is unused on read).
            UserCode = null,
            AcrValues = string.IsNullOrEmpty(acrValues) ? null : acrValues,
            ClientNotificationToken = string.IsNullOrEmpty(clientNotificationToken) ? null : clientNotificationToken,
            Resource = target,
            Status = CibaRequestStatus.Pending,
            ExpiresAt = expiresAt,
            IntervalSeconds = options.CibaPollingIntervalSeconds,
            ClientIpAddress = http.Connection.RemoteIpAddress?.ToString(),
            RequestedExpiresIn = requestedExpiry
        };

        _db.CibaAuthenticationRequests.Add(entry);
        await _db.SaveChangesAsync(http.RequestAborted);

        var authReqIdBucket = Bucketization.Bucket(authReqId);
        _logger.LogInformation("[CIBA] Backchannel authentication initiated corr={Corr} client={ClientId} authReqIdHash={AuthReqIdHash} hint={HintType}",
            corr, clientId, authReqIdBucket, hintType);

        // Pass a detached copy carrying the raw auth_req_id solely for outbound notification/URL construction
        // without mutating the tracked entity (which keeps only the SHA-256 hash).
        var notificationEntry = new CibaAuthenticationRequest
        {
            Id = entry.Id,
            TenantId = entry.TenantId,
            AuthReqId = authReqId,
            ClientId = entry.ClientId,
            UserIdentifierHint = entry.UserIdentifierHint,
            HintType = entry.HintType,
            ScopesJson = entry.ScopesJson,
            BindingMessage = entry.BindingMessage,
            UserCode = null,
            AcrValues = entry.AcrValues,
            ClientNotificationToken = entry.ClientNotificationToken,
            Resource = entry.Resource,
            Status = entry.Status,
            UserId = entry.UserId,
            CreatedAt = entry.CreatedAt,
            ExpiresAt = entry.ExpiresAt,
            IntervalSeconds = entry.IntervalSeconds,
            LastPolledAt = entry.LastPolledAt,
            PingNotificationSent = entry.PingNotificationSent,
            ClientIpAddress = entry.ClientIpAddress,
            SessionId = entry.SessionId,
            RequestedExpiresIn = entry.RequestedExpiresIn
        };

        // Trigger notification to user (implementation-specific)
        // This could be push notification, SMS, email, etc.
        try
        {
            await _notificationService.NotifyUserAsync(notificationEntry, http.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CIBA] Failed to send user notification corr={Corr} authReqIdHash={AuthReqIdHash}", corr, authReqIdBucket);
            // Don't fail the request - the user can still be notified through other means
        }

        // Build response per CIBA spec
        var response = new Dictionary<string, object>
        {
            ["auth_req_id"] = authReqId,
            ["expires_in"] = expiresInSeconds,
            ["interval"] = options.CibaPollingIntervalSeconds
        };

        http.Response.Headers["Cache-Control"] = "no-store";
        http.Response.Headers["Pragma"] = "no-cache";

        return Results.Json(response, statusCode: StatusCodes.Status200OK);
    }

    /// <summary>
    /// Maps a hint (user id, pairwise subject scoped to the client's sector, email or username) to an active user in this tenant.
    /// </summary>
    private async Task<Guid?> ResolveHintedUserAsync(string hint, Guid tenantId, Client client, CancellationToken ct)
    {
        Guid? candidate = null;
        if (Guid.TryParse(hint, out var asId))
        {
            candidate = asId;
        }
        else if (string.Equals(client.SubjectType, "pairwise", StringComparison.OrdinalIgnoreCase))
        {
            // OIDC-13: only resolve pairwise subjects for pairwise clients, strictly scoped to that client's sector.
            string? sectorIdentifier = null;
            try
            {
                sectorIdentifier = await new SectorIdentifierResolver(_httpClientFactory!)
                    .ResolveSectorIdentifierAsync(client, ct)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                sectorIdentifier = null;
            }

            if (!string.IsNullOrWhiteSpace(sectorIdentifier))
            {
                candidate = await _db.PairwiseSubjectIdentifiers.AsNoTracking()
                    .Where(p => p.Subject == hint && p.TenantId == tenantId && p.SectorIdentifier == sectorIdentifier)
                    .Select(p => (Guid?)p.UserId)
                    .FirstOrDefaultAsync(ct);
            }
        }

        var normalized = EmailNormalizer.NormalizeForLookup(hint);
        return await _db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.Status != UserStatus.Deactivated &&
                        (candidate != null ? u.Id == candidate : ((normalized != null && u.NormalizedEmail == normalized) || u.Username == hint)))
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static (string? clientId, string? clientSecret) ReadClientCredentials(HttpContext http)
    {
        return MrWhoOidc.WebAuth.Infrastructure.BasicClientCredentialsParser.ReadFromAuthorizationHeader(http.Request.Headers.Authorization.FirstOrDefault());
    }

    private static string GenerateAuthReqId()
    {
        // CIBA spec recommends sufficient entropy (similar to authorization codes)
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private static string DetermineDeliveryMode(string[]? configuredModes, string? clientNotificationToken)
    {
        var modes = (configuredModes ?? Array.Empty<string>())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().ToLowerInvariant())
            .ToArray();

        if (modes.Length == 0)
        {
            return "poll";
        }

        if (modes.Length == 1)
        {
            return modes[0];
        }

        if (!string.IsNullOrWhiteSpace(clientNotificationToken))
        {
            if (modes.Contains("ping", StringComparer.Ordinal)) return "ping";
            if (modes.Contains("push", StringComparer.Ordinal)) return "push";
        }

        return modes.Contains("poll", StringComparer.Ordinal) ? "poll" : modes[0];
    }

    private static bool IsValidClientNotificationToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 1024)
        {
            return false;
        }

        for (var i = 0; i < token.Length; i++)
        {
            if (char.IsControl(token[i]) || char.IsWhiteSpace(token[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TokenHasExpectedAudience(JwtSecurityToken jwt, string expectedAudience)
    {
        if (string.IsNullOrWhiteSpace(expectedAudience))
        {
            return true;
        }

        var audiences = jwt.Audiences?.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray() ?? Array.Empty<string>();
        if (audiences.Length == 0)
        {
            // Require an explicit audience claim targeted at this OP.
            return false;
        }

        return audiences.Contains(expectedAudience, StringComparer.Ordinal);
    }

    private async Task<string?> ValidateLoginHintTokenAsync(string token, Client client, string issuer, CancellationToken ct)
    {
        // login_hint_token must be a signed JWT from the client and targeted at this OP.
        try
        {
            var keys = await _clientJwksProvider.GetSigningKeysAsync(
                client,
                _httpClientFactory,
                _jwksCache,
                _authOptions.Value.ClientJwksCacheSeconds,
                forceRefresh: false,
                ct: ct).ConfigureAwait(false);
            if (keys.Count == 0)
            {
                _logger.LogWarning("[CIBA] login_hint_token rejected: client has no signing keys configured client={ClientId}", client.ClientId);
                return null;
            }

            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            if (!handler.CanReadToken(token))
            {
                return null;
            }

            var jwt = handler.ReadJwtToken(token);
            if (!TokenHasExpectedAudience(jwt, issuer))
            {
                _logger.LogWarning("[CIBA] login_hint_token rejected: audience mismatch client={ClientId}", client.ClientId);
                return null;
            }

            var loginHintClockSkew = TimeSpan.FromSeconds(_authOptions.Value.CibaLoginHintTokenClockSkewSeconds);
            var tvp = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = client.ClientId,
                ValidateAudience = true,
                ValidAudience = issuer,
                ValidateLifetime = true,
                ClockSkew = loginHintClockSkew,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = keys,
                NameClaimType = "sub",
                RoleClaimType = "role"
            };

            var principal = handler.ValidateToken(token, tvp, out _);
            var subject = principal.FindFirstValue("sub");
            return string.IsNullOrWhiteSpace(subject) ? null : subject;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ExtractSubjectFromIdTokenAsync(string idToken, string callerClientId, string issuer, CancellationToken ct)
    {
        // id_token_hint is validated against the OP issuer first; caller client binding (azp / aud) is enforced below.
        var (ok, principal, _) = await _tokenValidator.ValidateAsync(idToken, issuer, ct, skipAudienceValidation: true).ConfigureAwait(false);
        if (!ok || principal == null)
        {
            return null;
        }

        // Only an ID token is a valid hint; an access or logout token for the same subject is not.
        if (!IdTokenHintPolicy.IsIdTokenHint(idToken, principal))
        {
            return null;
        }

        // OIDC-13: bind id_token_hint to the calling client (azp if present, otherwise aud must contain callerClientId).
        var azp = principal.FindFirstValue("azp");
        var audiences = principal.FindAll("aud")
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToArray();

        if (string.IsNullOrWhiteSpace(azp) && audiences.Length == 0)
        {
            try
            {
                var jwt = new JwtSecurityTokenHandler { MapInboundClaims = false }.ReadJwtToken(idToken);
                azp = jwt.Claims.FirstOrDefault(c => c.Type == "azp")?.Value;
                audiences = jwt.Audiences?.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray() ?? Array.Empty<string>();
            }
            catch
            {
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(azp))
        {
            if (!string.Equals(azp, callerClientId, StringComparison.Ordinal))
            {
                _logger.LogWarning("[CIBA] id_token_hint rejected: azp does not match calling client {ClientHash}", Bucketization.Bucket(callerClientId));
                return null;
            }
        }
        else if (!audiences.Contains(callerClientId, StringComparer.Ordinal))
        {
            _logger.LogWarning("[CIBA] id_token_hint rejected: aud does not contain calling client {ClientHash}", Bucketization.Bucket(callerClientId));
            return null;
        }

        var subject = principal.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        return subject;
    }

    private static IResult CibaError(string error, string description, string correlationId)
    {
        return Results.Json(new Dictionary<string, object>
        {
            ["error"] = error,
            ["error_description"] = description
        }, statusCode: StatusCodes.Status400BadRequest);
    }
}
