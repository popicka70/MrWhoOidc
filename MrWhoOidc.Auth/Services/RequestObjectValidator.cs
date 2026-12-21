using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Utils;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Services.Authorization;

namespace MrWhoOidc.Auth.Services;

public interface IRequestObjectValidator
{
    Task<RequestObjectValidationResult> ValidateAsync(string requestJwt, string expectedAudience, CancellationToken ct = default);

    /// <summary>
    /// Validates with explicit options. Implementations that do not support an option fall back to the strict
    /// default behaviour (replay check always applied).
    /// </summary>
    Task<RequestObjectValidationResult> ValidateAsync(string requestJwt, string expectedAudience, RequestObjectValidationOptions options, CancellationToken ct = default)
        => ValidateAsync(requestJwt, expectedAudience, ct);
}

/// <summary>Per-call request object validation options.</summary>
/// <param name="SkipReplayCheck">
/// Skip the jti/nonce replay cache. Only for re-processing the same request object when an interactive
/// authorization (login/consent) that this browser started for it resumes; signature, lifetime and
/// audience are still validated. Any other (new) use must keep the replay check.
/// </param>
public sealed record RequestObjectValidationOptions(bool SkipReplayCheck = false)
{
    public static RequestObjectValidationOptions Default { get; } = new();
}

public sealed class RequestObjectValidationResult
{
    public bool IsValid { get; init; }
    public string? Error { get; init; }
    public string? ErrorDescription { get; init; }

    public string? ClientId { get; init; }
    public AuthorizeRequest? Request { get; init; }
}

public interface IJarReplayCache
{
    // Returns true when the key was added (not present), false when a non-expired entry already existed
    ValueTask<bool> TryAddAsync(string key, DateTimeOffset expiresAt, CancellationToken ct = default);
}

public sealed class RequestObjectValidator : IRequestObjectValidator
{
    private readonly AuthDbContext _db;
    private readonly ILogger<RequestObjectValidator> _logger;
    private readonly IOptions<AuthOptions> _authOptions;
    private readonly IJarReplayCache _replayCache;
    private readonly IRequestObjectDecryptor _requestObjectDecryptor;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IJwksCache? _jwksCache;
    private readonly IClientJwksProvider _clientJwksProvider;

    public RequestObjectValidator(
        AuthDbContext db,
        ILogger<RequestObjectValidator> logger,
        IOptions<AuthOptions> authOptions,
        IJarReplayCache replayCache,
        IRequestObjectDecryptor requestObjectDecryptor,
        IHttpClientFactory? httpClientFactory = null,
        IJwksCache? jwksCache = null,
        IClientJwksProvider? clientJwksProvider = null)
    {
        _db = db;
        _logger = logger;
        _authOptions = authOptions;
        _replayCache = replayCache;
        _requestObjectDecryptor = requestObjectDecryptor;
        _httpClientFactory = httpClientFactory;
        _jwksCache = jwksCache;
        _clientJwksProvider = clientJwksProvider ?? new ClientJwksResolver();
    }

    public Task<RequestObjectValidationResult> ValidateAsync(string requestJwt, string expectedAudience, CancellationToken ct = default)
        => ValidateAsync(requestJwt, expectedAudience, RequestObjectValidationOptions.Default, ct);

    public async Task<RequestObjectValidationResult> ValidateAsync(string requestJwt, string expectedAudience, RequestObjectValidationOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(requestJwt))
            return Invalid("invalid_request_object", "Missing request object");

        // If this is a JWE, decrypt it to the inner (nested) signed JWT first.
        // We require nested JWT so the request object still has client-authenticity via signature.
        if (requestJwt.Split('.').Length == 5)
        {
            try
            {
                var inner = await _requestObjectDecryptor.TryDecryptToInnerJwtAsync(requestJwt, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(inner))
                {
                    _logger.LogWarning("JAR: encrypted request object did not contain a nested JWT");
                    return Invalid("invalid_request_object", "Encrypted request object missing nested JWT");
                }

                requestJwt = inner;
            }
            catch (NotSupportedException ex)
            {
                _logger.LogWarning(ex, "JAR: unsupported request object encryption");
                return Invalid("invalid_request_object", "Unsupported request object encryption");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "JAR: failed to decrypt request object");
                return Invalid("invalid_request_object", "Failed to decrypt request object");
            }
        }

        JwtSecurityToken unsigned;
        try
        {
            var handler = new JwtSecurityTokenHandler();
            unsigned = handler.ReadJwtToken(requestJwt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JAR: malformed request object");
            return Invalid("invalid_request_object", "Malformed request object");
        }

        // Lifetime hardening: enforce max lifetime window exp - (nbf or iat)
        var opts = _authOptions.Value;
        var requestObjectMaxLifetimeSeconds = opts.RequestObjectMaxLifetimeSeconds > 0
            ? opts.RequestObjectMaxLifetimeSeconds
            : 300;
        var requestObjectClockSkewSeconds = opts.RequestObjectClockSkewSeconds > 0
            ? opts.RequestObjectClockSkewSeconds
            : 120;
        if (opts.RequestObjectMaxLifetimeSeconds <= 0)
        {
            _logger.LogWarning("JAR: non-positive RequestObjectMaxLifetimeSeconds is ignored; using {MaxLifetimeSeconds}s", requestObjectMaxLifetimeSeconds);
        }

        try
        {
            long? ReadLong(object? o)
                => o is null ? null : (o is long l ? l : (long.TryParse(o.ToString(), out var v) ? v : null));

            var payload = unsigned.Payload;
            payload.TryGetValue("exp", out var expObj);
            payload.TryGetValue("nbf", out var nbfObj);
            payload.TryGetValue("iat", out var iatObj);
            var exp = ReadLong(expObj);
            var nbf = ReadLong(nbfObj);
            var iat = ReadLong(iatObj);
            var start = nbf ?? iat;
            if (exp is not null && start is not null)
            {
                var window = exp.Value - start.Value;
                if (window > requestObjectMaxLifetimeSeconds + requestObjectClockSkewSeconds)
                {
                    _logger.LogWarning("JAR: request object lifetime too long (window={Window}s, max={Max}s)", window, requestObjectMaxLifetimeSeconds);
                    return Invalid("invalid_request_object", "Request object lifetime too long");
                }
            }
        }
        catch
        {
            // ignore lifetime parsing errors; validation below will catch invalid times
        }

        // Resolve client_id from explicit client_id when present.
        // Otherwise only fall back to iss when sub is absent or matches iss,
        // which avoids selecting a keyset from an unrelated untrusted claim.
        var issuerClaim = unsigned.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Iss)?.Value ?? unsigned.Issuer;
        var subjectClaim = unsigned.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
        var clientId = unsigned.Claims.FirstOrDefault(c => c.Type == "client_id")?.Value;
        if (string.IsNullOrWhiteSpace(clientId)
            && !string.IsNullOrWhiteSpace(issuerClaim)
            && (string.IsNullOrWhiteSpace(subjectClaim) || string.Equals(subjectClaim, issuerClaim, StringComparison.Ordinal)))
        {
            clientId = issuerClaim;
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            _logger.LogWarning("JAR: missing client_id in request object");
            return Invalid("invalid_request_object", "Missing client_id in request object");
        }

        // Ensure the client exists
        var client = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.ClientId == clientId, ct).ConfigureAwait(false);
        if (client is null)
        {
            _logger.LogWarning("JAR: unknown client_id {ClientId}", clientId);
            return Invalid("unauthorized_client", "Unknown client_id in request object");
        }

        IReadOnlyCollection<SecurityKey> signingKeys;
        try
        {
            signingKeys = await _clientJwksProvider.GetSigningKeysAsync(
                client,
                _httpClientFactory,
                _jwksCache,
                _authOptions.Value.ClientJwksCacheSeconds,
                forceRefresh: false,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // jwks_uri unreachable, failing or oversized: the request object cannot be verified.
            _logger.LogWarning(ex, "JAR: fetching jwks_uri failed for client {ClientId}", clientId);
            return Invalid("invalid_request_object", "Unable to resolve client keys");
        }

        // A client that rotated the keys in its jwks_uri may sign request objects with a kid we have not
        // cached yet. Refetch once on kid miss so rotation takes effect immediately instead of after the
        // cache TTL.
        var requestObjectKid = unsigned.Header?.Kid;
        if (!string.IsNullOrEmpty(requestObjectKid)
            && !string.IsNullOrEmpty(client.PublicJwksUri)
            && signingKeys.Count > 0
            && signingKeys.All(k => k.KeyId != requestObjectKid))
        {
            try
            {
                signingKeys = await _clientJwksProvider.GetSigningKeysAsync(
                    client,
                    _httpClientFactory,
                    _jwksCache,
                    _authOptions.Value.ClientJwksCacheSeconds,
                    forceRefresh: true,
                    ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "JAR: refetching jwks_uri after unknown kid failed for client {ClientId}", clientId);
                return Invalid("invalid_request_object", "Unable to resolve client keys");
            }
        }

        if (signingKeys.Count == 0)
        {
            _logger.LogWarning("JAR: no JWK/JWKS configured for client {ClientId}", clientId);
            return Invalid("invalid_request_object", "No JWK/JWKS configured for client");
        }

        // Determine allowed alg set (global allow-list + per-client override)
        var allowedAlgs = opts.RequestObjectAllowedAlgorithmsPerClient.TryGetValue(clientId, out var perClient)
            ? perClient
            : opts.RequestObjectAllowedAlgorithms;

        // RFC 7591 / OIDC Core 6.3: when the client registered request_object_signing_alg, the OP must
        // only accept request objects signed with that algorithm; the registration takes precedence over
        // the generic per-client allow-list.
        if (!string.IsNullOrWhiteSpace(client.RequestObjectSigningAlg))
        {
            allowedAlgs = [client.RequestObjectSigningAlg];
        }

        // Map to IdentityModel algs for TokenValidationParameters.ValidAlgorithms
        static string MapAlg(string alg) => alg switch
        {
            "RS256" => SecurityAlgorithms.RsaSha256,
            "PS256" => SecurityAlgorithms.RsaSsaPssSha256,
            "ES256" => SecurityAlgorithms.EcdsaSha256,
            "ES384" => SecurityAlgorithms.EcdsaSha384,
            "ES512" => SecurityAlgorithms.EcdsaSha512,
            _ => alg
        };
        var validAlgs = allowedAlgs.Select(MapAlg).ToArray();

        // Validate signature, audience, lifetime, issuer/subject (iss and sub == client_id) with allowed algs
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = clientId,
            ValidateAudience = true,
            ValidAudiences = GetValidAudiences(expectedAudience),
            ValidateLifetime = true,
            // RFC 9126 §5.1 / OIDC Core §6.1: exp in a request object is RECOMMENDED, not REQUIRED.
            // Conformant clients (the OIDF suite's signed request objects omit it) must still validate,
            // so only exp/nbf/iat that ARE present are lifetime-checked; the replay TTL below bounds reuse.
            RequireExpirationTime = false,
            ClockSkew = TimeSpan.FromSeconds(requestObjectClockSkewSeconds),
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys,
            ValidAlgorithms = validAlgs
        };

        ClaimsPrincipal principal;
        try
        {
            var handler = new JwtSecurityTokenHandler();
            principal = handler.ValidateToken(requestJwt, parameters, out _);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JAR: signature or lifetime validation failed for client {ClientId}", clientId);
            return Invalid("invalid_request_object", "Signature or lifetime validation failed");
        }

        // iss and sub must equal client_id (defensive)
        var iss = principal.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Iss)?.Value ?? unsigned.Issuer;
        var sub = principal.Claims.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier || c.Type == "sub")?.Value;
        if (!string.Equals(iss, clientId, StringComparison.Ordinal) || (sub != null && !string.Equals(sub, clientId, StringComparison.Ordinal)))
        {
            _logger.LogWarning("JAR: iss/sub mismatch for client {ClientId} (iss={Iss}, sub={Sub})", clientId, iss, sub);
            return Invalid("invalid_request_object", "iss/sub mismatch");
        }

        // Replay protection: jti (preferred) or nonce, with TTL derived from exp or configured default
        var jti = unsigned.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Jti)?.Value;
        if (string.IsNullOrEmpty(jti) && unsigned.Payload.TryGetValue("jti", out var jtiObjRaw))
        {
            jti = jtiObjRaw?.ToString();
        }
        var nonce = unsigned.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value;
        if (string.IsNullOrEmpty(nonce) && unsigned.Payload.TryGetValue("nonce", out var nonceObjRaw))
        {
            nonce = nonceObjRaw?.ToString();
        }
        var keyId = !string.IsNullOrEmpty(jti)
            ? jti
            : (!string.IsNullOrEmpty(nonce)
                ? $"nonce:{nonce}"
                : $"jws:{CryptoHelper.ComputeSha256Hex(requestJwt)}");
        if (!options.SkipReplayCheck)
        {
            long? ReadLong2(object? o)
                => o is null ? null : (o is long l ? l : (long.TryParse(o.ToString(), out var v) ? v : null));
            unsigned.Payload.TryGetValue("exp", out var expObj2);
            var exp2 = ReadLong2(expObj2);
            var now = DateTimeOffset.UtcNow;
            var ttl = exp2 is not null ? DateTimeOffset.FromUnixTimeSeconds(exp2.Value + requestObjectClockSkewSeconds) - now
                                        : TimeSpan.FromSeconds(Math.Max(60, opts.RequestObjectReplayTtlSeconds));
            if (ttl <= TimeSpan.Zero) ttl = TimeSpan.FromSeconds(60);
            var expiresAt = now.Add(ttl);
            // Include issuer (clientId) + audience + jti/nonce to scope replay keys across different audiences
            var replayKey = $"jar:{clientId}:{expectedAudience}:{keyId}";
            if (!await _replayCache.TryAddAsync(replayKey, expiresAt, ct).ConfigureAwait(false))
            {
                _logger.LogWarning("JAR: replay detected for client {ClientId} key {KeyId}", clientId, keyId);
                return Invalid("invalid_request_object", "Replay detected (jti/nonce) ");
            }
        }

        // Extract OpenID parameters from payload
        var payload2 = unsigned.Payload;
        var req = new AuthorizeRequest(
            response_type: payload2.TryGetValue("response_type", out var rt) ? rt?.ToString() : null,
            client_id: clientId,
            redirect_uri: payload2.TryGetValue("redirect_uri", out var ru) ? ru?.ToString() : null,
            scope: payload2.TryGetValue("scope", out var sc) ? sc?.ToString() : null,
            state: payload2.TryGetValue("state", out var st) ? st?.ToString() : null,
            nonce: payload2.TryGetValue("nonce", out var no) ? no?.ToString() : null,
            code_challenge: payload2.TryGetValue("code_challenge", out var cc) ? cc?.ToString() : null,
            code_challenge_method: payload2.TryGetValue("code_challenge_method", out var ccm) ? ccm?.ToString() : null,
            resource: payload2.TryGetValue("resource", out var res) ? res?.ToString() : null,
            response_mode: payload2.TryGetValue("response_mode", out var rm) ? rm?.ToString() : null,
            // The signed request object is authoritative for these too (RFC 9101 §6.3); dropping them let
            // the unsigned query values (e.g. prompt) take over.
            prompt: ReadParameter(payload2, "prompt"),
            max_age: ReadParameter(payload2, "max_age"),
            id_token_hint: ReadParameter(payload2, "id_token_hint"),
            login_hint: ReadParameter(payload2, "login_hint"),
            acr_values: ReadParameter(payload2, "acr_values"),
            display: ReadParameter(payload2, "display"),
            ui_locales: ReadParameter(payload2, "ui_locales"),
            claims: ReadParameter(payload2, "claims"),
            authorization_details: payload2.TryGetValue("authorization_details", out var ad) ? ad?.ToString() : null
        );

        return new RequestObjectValidationResult
        {
            IsValid = true,
            ClientId = clientId,
            Request = req
        };
    }

    // The authorization endpoint is the historical audience; RFC 9101 §4 / OIDC Core §6.1 say aud SHOULD be
    // the issuer identifier, so accept that as well.
    private static string[] GetValidAudiences(string expectedAudience)
    {
        const string AuthorizeSuffix = "/authorize";
        if (expectedAudience.EndsWith(AuthorizeSuffix, StringComparison.Ordinal))
        {
            var issuer = expectedAudience[..^AuthorizeSuffix.Length];
            if (!string.IsNullOrEmpty(issuer)) return new[] { expectedAudience, issuer, issuer + "/" };
        }

        return new[] { expectedAudience };
    }

    // Request object members are JSON; objects (claims) are re-serialized to the JSON text the query form carries.
    private static string? ReadParameter(JwtPayload payload, string name)
    {
        if (!payload.TryGetValue(name, out var value) || value is null) return null;
        return value switch
        {
            string text => text,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
            IConvertible convertible => convertible.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => System.Text.Json.JsonSerializer.Serialize(value)
        };
    }

    static RequestObjectValidationResult Invalid(string code, string description) => new()
    {
        IsValid = false,
        Error = code,
        ErrorDescription = description
    };
}
