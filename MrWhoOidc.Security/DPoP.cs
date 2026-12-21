using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MrWhoOidc.Security;

public interface IDPoPValidator
{
    Task<DPoPValidationResult> ValidateForEndpointAsync(HttpContext http, string absoluteEndpointUrl, string? accessToken = null, CancellationToken ct = default);
}

public readonly record struct DPoPValidationResult(bool Ok, string? Jkt, string? Jti, long? Iat, string? Nonce, string? Error);

public interface IDPoPReplayCache
{
    /// <summary>Returns true when the key was added; false when a live entry already exists.</summary>
    ValueTask<bool> TryAddAsync(string key, DateTimeOffset expiresAt, CancellationToken ct = default);
}

public interface IDPoPNonceStore
{
    Task<(bool ok, string nonce)> ValidateOrIssueAsync(string endpoint, string clientIp, string? jkt, string? provided, CancellationToken ct = default);
}

public sealed class DPoPValidator : IDPoPValidator
{
    private static readonly string[] AllowedAlgs = [SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.RsaSha256];
    private readonly ILogger<DPoPValidator> _logger;
    private readonly TimeSpan _iatLeeway;

    public DPoPValidator(ILogger<DPoPValidator> logger, IOptions<DPoPValidationOptions>? options = null)
    {
        _logger = logger;
        _iatLeeway = ResolveIatLeeway(options?.Value, logger);
    }

    private static TimeSpan ResolveIatLeeway(DPoPValidationOptions? options, ILogger logger)
    {
        const int defaultSeconds = 60;
        const int maxSeconds = 120;

        var seconds = options?.IatLeewaySeconds ?? defaultSeconds;
        if (seconds < 0)
        {
            // A negative leeway is not a valid window; fall back to the default.
            logger.LogWarning("Configured DPoP iat leeway {Seconds}s is negative; using {DefaultSeconds}s.", seconds, defaultSeconds);
            seconds = defaultSeconds;
        }

        // A configured 0 means "no leeway": the iat must be exactly within the window. It used to be silently
        // turned into the default, so an operator who asked for a strict window got a 60 s one.
        if (seconds > maxSeconds)
        {
            logger.LogWarning("Configured DPoP iat leeway {Seconds}s exceeds the maximum {MaxSeconds}s and will be clamped.", seconds, maxSeconds);
            seconds = maxSeconds;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    public Task<DPoPValidationResult> ValidateForEndpointAsync(HttpContext http, string absoluteEndpointUrl, string? accessToken = null, CancellationToken ct = default)
    {
        var header = http.Request.Headers["DPoP"].ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "missing_dpop"));
        }

        JsonDocument? parsedJwkDoc = null;
        IDisposable? disposableKey = null;
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var unsigned = handler.ReadJwtToken(header);

            if (!string.Equals(unsigned.Header.Typ, "dpop+jwt", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "invalid_typ"));
            }

            JsonElement jwkElement;
            if (unsigned.Header.TryGetValue("jwk", out var headerJwk) && headerJwk is JsonElement existingElement)
            {
                jwkElement = existingElement;
            }
            else if (headerJwk is string jwkString)
            {
                parsedJwkDoc = JsonDocument.Parse(jwkString);
                jwkElement = parsedJwkDoc.RootElement;
            }
            else
            {
                // attempt to read from raw header
                var rawHeaderJson = unsigned.EncodedHeader;
                var headerBytes = Base64UrlEncoder.DecodeBytes(rawHeaderJson);
                parsedJwkDoc = JsonDocument.Parse(headerBytes);
                if (!parsedJwkDoc.RootElement.TryGetProperty("jwk", out jwkElement))
                    return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "missing_jwk"));
            }

            var key = CreateSecurityKeyFromJwk(jwkElement, out disposableKey);
            if (key is null)
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "unsupported_jwk"));
            }

            var parameters = new TokenValidationParameters
            {
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ValidateAudience = false,
                ValidateIssuer = false,
                ValidateLifetime = false,
                ValidAlgorithms = AllowedAlgs,
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
            };

            handler.ValidateToken(header, parameters, out var validatedToken);
            var jwt = (JwtSecurityToken)validatedToken;

            // Validate required claims
            var htm = jwt.Payload.TryGetValue("htm", out var htmObj) ? htmObj?.ToString() : null;
            var htu = jwt.Payload.TryGetValue("htu", out var htuObj) ? htuObj?.ToString() : null;
            var iat = jwt.Payload.TryGetValue("iat", out var iatObj) ? iatObj : null;
            var jti = jwt.Payload.TryGetValue("jti", out var jtiObj) ? jtiObj?.ToString() : null;
            var nonce = jwt.Payload.TryGetValue("nonce", out var nonceObj) ? nonceObj?.ToString() : null;

            if (string.IsNullOrEmpty(htm) || string.IsNullOrEmpty(htu) || string.IsNullOrEmpty(jti))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "missing_claims"));
            }

            if (!string.Equals(htm, http.Request.Method, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "htm_mismatch"));
            }

            // Compare absolute URLs ignoring trailing slash differences
            var expected = new Uri(absoluteEndpointUrl).GetLeftPart(UriPartial.Path).TrimEnd('/');
            var provided = new Uri(htu).GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (!string.Equals(expected, provided, StringComparison.Ordinal))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "htu_mismatch"));
            }

            if (iat is null || !long.TryParse(iat.ToString(), out var iatSec))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "invalid_iat"));
            }
            var iatTime = DateTimeOffset.FromUnixTimeSeconds(iatSec);
            var now = DateTimeOffset.UtcNow;
            if (iatTime < now - _iatLeeway || iatTime > now + _iatLeeway)
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "iat_out_of_range"));
            }

            // Validate ath if access token provided
            if (!string.IsNullOrEmpty(accessToken))
            {
                var ath = jwt.Payload.TryGetValue("ath", out var athObj) ? athObj?.ToString() : null;
                if (string.IsNullOrEmpty(ath))
                {
                    return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "missing_ath"));
                }
                var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(accessToken));
                var tokenHashB64Url = Base64UrlEncoder.Encode(tokenHash);
                if (!string.Equals(ath, tokenHashB64Url, StringComparison.Ordinal))
                {
                    return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "ath_mismatch"));
                }
            }

            // Compute JWK thumbprint (RFC 7638) to include as cnf.jkt
            var jkt = ComputeJwkThumbprint(jwkElement);
            if (string.IsNullOrEmpty(jkt))
            {
                return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "thumbprint_error"));
            }

            return Task.FromResult(new DPoPValidationResult(true, jkt, jti, iatSec, nonce, null));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DPoP proof validation failed for {Method} {Endpoint}", http.Request.Method, absoluteEndpointUrl);
            return Task.FromResult(new DPoPValidationResult(false, null, null, null, null, "validation_error"));
        }
        finally
        {
            disposableKey?.Dispose();
            parsedJwkDoc?.Dispose();
        }
    }

    private static SecurityKey? CreateSecurityKeyFromJwk(JsonElement jwk, out IDisposable? disposableKey)
    {
        disposableKey = null;

        // RFC 9449 §4.2: the header carries a public key. A JWK with private members means the client leaked its
        // key into every request; refuse it rather than bind tokens to it.
        foreach (var member in new[] { "d", "p", "q", "dp", "dq", "qi", "oth", "k" })
        {
            if (jwk.TryGetProperty(member, out _)) return null;
        }

        if (!jwk.TryGetProperty("kty", out var ktyEl)) return null;
        var kty = ktyEl.GetString();
        if (string.Equals(kty, "EC", StringComparison.Ordinal))
        {
            if (!jwk.TryGetProperty("crv", out var crvEl) || !jwk.TryGetProperty("x", out var xEl) || !jwk.TryGetProperty("y", out var yEl)) return null;
            var crv = crvEl.GetString();
            var xStr = xEl.GetString();
            var yStr = yEl.GetString();
            if (!IsValidBase64Url(xStr) || !IsValidBase64Url(yStr)) return null;
            var x = Base64UrlEncoder.DecodeBytes(xStr);
            var y = Base64UrlEncoder.DecodeBytes(yStr);
            var ecParams = new ECParameters
            {
                Q = new ECPoint { X = x, Y = y },
                // Only ES256 proofs are accepted, so only P-256 keys.
                Curve = crv switch
                {
                    "P-256" => ECCurve.NamedCurves.nistP256,
                    _ => default
                }
            };
            if (ecParams.Curve.Oid.Value is null)
            {
                return null;
            }
            var ecdsa = ECDsa.Create();
            try
            {
                ecdsa.ImportParameters(ecParams);
                disposableKey = ecdsa;
                return new ECDsaSecurityKey(ecdsa) { KeyId = null };
            }
            catch
            {
                ecdsa.Dispose();
                throw;
            }
        }
        if (string.Equals(kty, "RSA", StringComparison.Ordinal))
        {
            if (!jwk.TryGetProperty("n", out var nEl) || !jwk.TryGetProperty("e", out var eEl)) return null;
            var nStr = nEl.GetString();
            var eStr = eEl.GetString();
            if (!IsValidBase64Url(nStr) || !IsValidBase64Url(eStr)) return null;
            var n = Base64UrlEncoder.DecodeBytes(nStr);
            var e = Base64UrlEncoder.DecodeBytes(eStr);
            if (n.Length < 256) return null; // RSA keys below 2048 bits are refused.
            var rsa = RSA.Create();
            try
            {
                rsa.ImportParameters(new RSAParameters { Modulus = n, Exponent = e });
                disposableKey = rsa;
                return new RsaSecurityKey(rsa) { KeyId = null };
            }
            catch
            {
                rsa.Dispose();
                throw;
            }
        }
        return null;
    }

    private static string ComputeJwkThumbprint(JsonElement jwk)
    {
        if (!jwk.TryGetProperty("kty", out var ktyEl)) return string.Empty;
        var kty = ktyEl.GetString();
        string json;
        if (string.Equals(kty, "EC", StringComparison.Ordinal))
        {
            if (!jwk.TryGetProperty("crv", out var crvEl) || !jwk.TryGetProperty("x", out var xEl) || !jwk.TryGetProperty("y", out var yEl)) return string.Empty;
            var crv = crvEl.GetString();
            var x = xEl.GetString();
            var y = yEl.GetString();
            if (!string.Equals(crv, "P-256", StringComparison.Ordinal) || !IsValidBase64Url(x) || !IsValidBase64Url(y)) return string.Empty;
            // Members MUST be ordered lexicographically by member name
            json = $"{{\"crv\":\"{crv}\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}";
        }
        else if (string.Equals(kty, "RSA", StringComparison.Ordinal))
        {
            if (!jwk.TryGetProperty("e", out var eEl) || !jwk.TryGetProperty("n", out var nEl)) return string.Empty;
            var e = eEl.GetString();
            var n = nEl.GetString();
            if (!IsValidBase64Url(e) || !IsValidBase64Url(n)) return string.Empty;
            json = $"{{\"e\":\"{e}\",\"kty\":\"RSA\",\"n\":\"{n}\"}}";
        }
        else return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(json);
        var hash = SHA256.HashData(bytes);
        return Base64UrlEncoder.Encode(hash);
    }

    private static bool IsValidBase64Url(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            var valid = (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '-'
                || ch == '_';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class InMemoryDPoPReplayCache : IDPoPReplayCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _store = new(StringComparer.Ordinal);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private long _nextCleanupTicks = DateTimeOffset.UtcNow.UtcTicks;

    public ValueTask<bool> TryAddAsync(string key, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        CleanupIfDue(now);
        if (_store.TryGetValue(key, out var existing))
        {
            if (existing > now) return ValueTask.FromResult(false);
            _store.TryRemove(key, out _);
        }
        return ValueTask.FromResult(_store.TryAdd(key, expiresAt));
    }

    private void CleanupIfDue(DateTimeOffset now)
    {
        var scheduledTicks = System.Threading.Interlocked.Read(ref _nextCleanupTicks);
        if (scheduledTicks > now.UtcTicks)
        {
            return;
        }

        var nextCleanupTicks = now.Add(CleanupInterval).UtcTicks;
        if (System.Threading.Interlocked.CompareExchange(ref _nextCleanupTicks, nextCleanupTicks, scheduledTicks) != scheduledTicks)
        {
            return;
        }

        foreach (var kv in _store)
        {
            if (kv.Value <= now) _store.TryRemove(kv.Key, out _);
        }
    }
}

public sealed class InMemoryDPoPNonceStore : IDPoPNonceStore
{
    private record Entry(string Nonce, DateTimeOffset ExpiresAt);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _store = new(StringComparer.Ordinal);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private long _nextCleanupTicks = DateTimeOffset.UtcNow.UtcTicks;

    public Task<(bool ok, string nonce)> ValidateOrIssueAsync(string endpoint, string clientIp, string? jkt, string? provided, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        CleanupIfDue(now);
        var key = Key(endpoint, clientIp, jkt);
        if (!_store.TryGetValue(key, out var entry) || entry.ExpiresAt <= now)
        {
            var nonce = CreateNonce();
            _store[key] = new Entry(nonce, now.Add(Ttl));
            return Task.FromResult((false, nonce));
        }
        if (string.IsNullOrEmpty(provided) || !string.Equals(provided, entry.Nonce, StringComparison.Ordinal))
        {
            var nonce = CreateNonce();
            _store[key] = new Entry(nonce, now.Add(Ttl));
            return Task.FromResult((false, nonce));
        }
        return Task.FromResult((true, entry.Nonce));
    }

    static string Key(string endpoint, string clientIp, string? jkt) => $"dpop:nonce:{endpoint}:{HashIp(clientIp)}:{(jkt ?? "no")}";

    // Hash the client IP so it is never stored in plaintext in cache keys (which may be
    // surfaced in diagnostics or a distributed cache like Redis).
    static string HashIp(string clientIp)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(clientIp ?? string.Empty));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    static string CreateNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');

    void CleanupIfDue(DateTimeOffset now)
    {
        var scheduledTicks = System.Threading.Interlocked.Read(ref _nextCleanupTicks);
        if (scheduledTicks > now.UtcTicks)
        {
            return;
        }

        var nextCleanupTicks = now.Add(CleanupInterval).UtcTicks;
        if (System.Threading.Interlocked.CompareExchange(ref _nextCleanupTicks, nextCleanupTicks, scheduledTicks) != scheduledTicks)
        {
            return;
        }

        foreach (var kv in _store)
        {
            if (kv.Value.ExpiresAt <= now)
            {
                _store.TryRemove(kv.Key, out _);
            }
        }
    }
}
