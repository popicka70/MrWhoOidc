using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MrWhoOidc.Auth.Licensing.Models;
using MrWhoOidc.Auth.Licensing.Options;

namespace MrWhoOidc.Auth.Licensing.Validators;

internal sealed class LicenseValidator : ILicenseValidator
{
    private const string LegacyIssuer = "MrWhoOidc-License-Authority";
    private const string KeyGenIssuer = "MrWhoOidc-KeyGen";
    private const string LicensingServiceIssuer = "LicensingService";
    private const string ScopeClaim = "license_scope";
    private const string TenantIdClaim = "tenant_id";
    private const string TenantSlugClaim = "tenant_slug";
    private const string IssuedToClaim = "issued_to";
    private const string DefaultTenantFeaturesClaim = "default_tenant_features";
    private const string AllowedIssuersClaim = "allowed_issuers";
    private const string DeploymentModeClaim = "deployment_mode";
    private const string ParentLicenseIdClaim = "parent_license_jti";
    private const string LicenseIdClaim = "jti";

    private static readonly string[] AllowedIssuers = new[] { KeyGenIssuer, LegacyIssuer, LicensingServiceIssuer };

    internal static IReadOnlyCollection<string> SupportedIssuers => AllowedIssuers;
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private readonly LicensingOptions _options;
    private readonly ILogger<LicenseValidator> _logger;
    private readonly JwtSecurityTokenHandler _tokenHandler;
    private readonly TimeProvider _timeProvider;

    public LicenseValidator(
        IOptions<LicensingOptions> options,
        ILogger<LicenseValidator> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tokenHandler = new JwtSecurityTokenHandler
        {
            // Avoid mapping inbound claim types to WS-Fed defaults so we can use raw names from the license payload.
            MapInboundClaims = false
        };
    }

    public Task<LicenseValidationResult> ValidateSignatureAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(licenseKey))
        {
            return Task.FromResult(LicenseValidationResult.InvalidFormat());
        }

        List<IDisposable>? disposables = null;
        try
        {
            var parameters = CreateValidationParametersWithDisposables(out disposables);
            var principal = _tokenHandler.ValidateToken(licenseKey, parameters, out var validatedToken);

            if (validatedToken is not JwtSecurityToken jwt)
            {
                _logger.LogWarning("License token was not recognized as JWT.");
                return Task.FromResult(LicenseValidationResult.InvalidFormat());
            }

            var licenseInfo = ParseLicense(jwt, principal.Claims);
            return Task.FromResult(LicenseValidationResult.Success(licenseInfo));
        }
        catch (SecurityTokenExpiredException ex)
        {
            _logger.LogWarning(ex, "License token expired.");
            return Task.FromResult(LicenseValidationResult.Expired());
        }
        catch (SecurityTokenNotYetValidException ex)
        {
            _logger.LogWarning(ex, "License token is not yet valid.");
            return Task.FromResult(LicenseValidationResult.NotYetValid());
        }
        catch (SecurityTokenInvalidSignatureException ex)
        {
            _logger.LogWarning(ex, "License token signature invalid.");
            return Task.FromResult(LicenseValidationResult.InvalidSignature());
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "License token failed validation due to invalid argument.");
            return Task.FromResult(LicenseValidationResult.InvalidFormat());
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "License token failed validation due to invalid format.");
            return Task.FromResult(LicenseValidationResult.InvalidFormat());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error validating license token signature.");
            return Task.FromResult(LicenseValidationResult.Failure("validation_error", "Unexpected error validating license."));
        }
        finally
        {
            DisposeAll(disposables);
        }
    }

    public Task<LicenseInfo?> ParseLicenseAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(licenseKey))
        {
            return Task.FromResult<LicenseInfo?>(null);
        }

        List<IDisposable>? disposables = null;
        try
        {
            // Stored licenses are re-verified on every load: a row tampered with in the database (or
            // signed by a key that is no longer trusted) must not grant features. Lifetime is left to
            // ValidateBusinessRulesAsync so the configured grace period still applies.
            var parameters = CreateValidationParametersWithDisposables(out disposables);
            parameters.ValidateLifetime = false;
            var principal = _tokenHandler.ValidateToken(licenseKey, parameters, out var validatedToken);
            if (validatedToken is not JwtSecurityToken token)
            {
                _logger.LogWarning("License token was not recognized as JWT.");
                return Task.FromResult<LicenseInfo?>(null);
            }

            var licenseInfo = ParseLicense(token, principal.Claims);
            return Task.FromResult<LicenseInfo?>(licenseInfo);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException)
        {
            _logger.LogWarning(ex, "Failed to parse license token.");
            return Task.FromResult<LicenseInfo?>(null);
        }
        catch (Exception ex) when (ex is SecurityTokenException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "License token failed signature verification; ignoring it.");
            return Task.FromResult<LicenseInfo?>(null);
        }
        finally
        {
            DisposeAll(disposables);
        }
    }

    public Task<LicenseValidationResult> ValidateBusinessRulesAsync(LicenseInfo licenseInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(licenseInfo);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            _ = LicenseTierExtensions.FromTierString(licenseInfo.Tier);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            _logger.LogWarning(ex, "License tier '{Tier}' was not recognized.", licenseInfo.Tier);
            return Task.FromResult(LicenseValidationResult.InvalidFormat());
        }

        foreach (var (key, value) in licenseInfo.Limits)
        {
            if (value < -1)
            {
                _logger.LogWarning("License limit '{LimitKey}' has invalid value {LimitValue}.", key, value);
                return Task.FromResult(LicenseValidationResult.Failure("invalid_limit", $"Limit '{key}' has invalid value '{value}'."));
            }
        }

        var now = _timeProvider.GetUtcNow();
        var validFrom = licenseInfo.ValidFrom;
        var validUntil = licenseInfo.ValidUntil;

        if (validUntil <= validFrom)
        {
            _logger.LogWarning("License valid period is inconsistent: from {ValidFrom} to {ValidUntil}.", validFrom, validUntil);
            return Task.FromResult(LicenseValidationResult.InvalidFormat());
        }

        if (validFrom > now + ClockSkew)
        {
            _logger.LogWarning("License not yet valid. Starts at {ValidFrom} (UTC).", validFrom);
            return Task.FromResult(LicenseValidationResult.NotYetValid());
        }

        var expired = validUntil < now;

        var inGraceWindow = false;
        if (!_options.StrictValidation && expired && _options.GracePeriodDays > 0)
        {
            var graceWindowEnd = AddDaysClamped(validUntil, _options.GracePeriodDays);
            inGraceWindow = now <= graceWindowEnd;
        }

        if (expired && !inGraceWindow)
        {
            _logger.LogWarning("License expired at {ValidUntil} (UTC).", validUntil);
            return Task.FromResult(LicenseValidationResult.Expired());
        }

        if (licenseInfo.Scope == LicenseScope.Tenant)
        {
            foreach (var feature in licenseInfo.EnabledFeatures)
            {
                if (FeatureFlags.IsPlatformOnlyFeature(feature))
                {
                    _logger.LogWarning("License contains platform-only feature {Feature} but is scoped to a tenant.", feature);
                    return Task.FromResult(LicenseValidationResult.PlatformOnlyFeatureNotAllowed(feature));
                }
            }
        }

        if (licenseInfo.TierEnum != LicenseTier.Community && !string.IsNullOrWhiteSpace(_options.PlatformIssuer))
        {
            if (licenseInfo.AllowedIssuers.Count == 0 || !licenseInfo.AllowedIssuers.Any(allowed => IsIssuerMatch(allowed, _options.PlatformIssuer)))
            {
                _logger.LogWarning("License does not allow issuer {Issuer}.", _options.PlatformIssuer);
                return Task.FromResult(LicenseValidationResult.Failure("invalid_issuer", $"License does not allow issuer '{_options.PlatformIssuer}'."));
            }
        }

        var updated = licenseInfo with
        {
            IsExpired = expired,
            IsValid = !expired || inGraceWindow
        };

        return Task.FromResult(LicenseValidationResult.Success(updated));
    }

    private static DateTimeOffset AddDaysClamped(DateTimeOffset value, int days)
    {
        if (days == 0)
        {
            return value;
        }

        try
        {
            return value.AddDays(days);
        }
        catch (ArgumentOutOfRangeException)
        {
            return days > 0 ? DateTimeOffset.MaxValue : DateTimeOffset.MinValue;
        }
    }

    // Known kid values used by license signing services
    private static readonly string[] KnownKeyIds = new[]
    {
        "mrwho-oidc-licensing-key",
        "licensing-key",
        "licensing-public-key"
    };

    private TokenValidationParameters CreateValidationParameters()
        => CreateValidationParametersWithDisposables(out _);

    private TokenValidationParameters CreateValidationParametersWithDisposables(out List<IDisposable> disposables)
    {
        disposables = new List<IDisposable>();
        var keys = CreateSigningKeys(disposables);
        if (keys.Count == 0)
        {
            DisposeAll(disposables);
            throw new InvalidOperationException("Licensing public key is not configured.");
        }

        // Use IssuerSigningKeyResolver to ensure ALL keys are tried during validation.
        // JwtSecurityTokenHandler may only try the first kid-matched key from IssuerSigningKeys,
        // which fails when multiple key sources share the same kid values.
        var allKeys = keys.ToArray();
        var validIssuers = AllowedIssuers
            .Concat(_options.AdditionalTrustedIssuers ?? Array.Empty<string>())
            .Where(issuer => !string.IsNullOrWhiteSpace(issuer))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new TokenValidationParameters
        {
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeyResolver = (_, _, _, _) => allKeys,
            // In strict mode both audience and issuer are validated (mirroring ValidateIssuer).
            // NOTE: LicensingOptions has no audience setting; license tokens carry no 'aud' claim,
            // so RequireAudience stays false and tokens WITH an unexpected aud claim are rejected
            // against the empty ValidAudiences list in strict mode.
            ValidateAudience = _options.StrictValidation,
            RequireAudience = false,
            ValidateIssuer = _options.StrictValidation,
            ValidIssuer = KeyGenIssuer,
            ValidIssuers = validIssuers,
            ValidateLifetime = true,
            ClockSkew = ClockSkew,
            RequireExpirationTime = true,
            ValidAlgorithms = new[] { SecurityAlgorithms.EcdsaSha256 },
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
        };
    }

    private List<SecurityKey> CreateSigningKeys(List<IDisposable> disposables)
    {
        var keys = new List<SecurityKey>();

        try
        {
            var primaryPem = ResolvePrimaryPublicKeyPem();
            if (!string.IsNullOrWhiteSpace(primaryPem))
            {
                keys.AddRange(CreateKnownKidKeys(primaryPem, disposables));
            }

            AddKeysFromJwks(keys, _options.PrimaryJwksJson, "primary");

            if (!string.IsNullOrWhiteSpace(_options.AdditionalPublicKeyPem))
            {
                _logger.LogInformation(
                    "Additional licensing public key configured; adding {Count} extra signing keys.",
                    KnownKeyIds.Length);
                keys.AddRange(CreateKnownKidKeys(_options.AdditionalPublicKeyPem, disposables));
            }
            else
            {
                _logger.LogDebug("No additional licensing public key configured.");
            }

            AddKeysFromJwks(keys, _options.AdditionalJwksJson, "additional");

            return keys;
        }
        catch
        {
            DisposeAll(disposables);
            throw;
        }
    }

    private string? ResolvePrimaryPublicKeyPem()
    {
        if (!string.IsNullOrWhiteSpace(_options.PublicKeyPem))
        {
            return _options.PublicKeyPem;
        }

        if (!string.IsNullOrWhiteSpace(_options.PublicKeyPemPath))
        {
            if (!File.Exists(_options.PublicKeyPemPath))
            {
                throw new FileNotFoundException(
                    $"Configured licensing public key file was not found: {_options.PublicKeyPemPath}",
                    _options.PublicKeyPemPath);
            }

            return File.ReadAllText(_options.PublicKeyPemPath);
        }

        if (_options.UseEmbeddedPublicKeyFallback)
        {
            _logger.LogDebug("Using embedded licensing public key fallback.");
            return EmbeddedLicensingKeys.PrimaryPublicKeyPem;
        }

        return null;
    }

    private static IEnumerable<SecurityKey> CreateKnownKidKeys(string publicKeyPem, List<IDisposable> disposables)
    {
        var keys = new List<SecurityKey>(KnownKeyIds.Length);
        foreach (var kid in KnownKeyIds)
        {
            var ecdsa = CreateEcdsaFromPem(publicKeyPem);
            disposables.Add(ecdsa);
            keys.Add(new ECDsaSecurityKey(ecdsa) { KeyId = kid });
        }

        return keys;
    }

    private static void DisposeAll(List<IDisposable>? disposables)
    {
        if (disposables is null)
        {
            return;
        }

        foreach (var d in disposables)
        {
            d.Dispose();
        }
    }

    private void AddKeysFromJwks(List<SecurityKey> keys, string? jwksJson, string label)
    {
        if (string.IsNullOrWhiteSpace(jwksJson))
        {
            return;
        }

        var jwks = new JsonWebKeySet(jwksJson);
        if (jwks.Keys.Count == 0)
        {
            _logger.LogWarning("Configured {Label} JWKS document did not contain any keys.", label);
            return;
        }

        foreach (var key in jwks.Keys)
        {
            keys.Add(key);
        }

        _logger.LogInformation("Loaded {Count} {Label} JWKS signing keys for license validation.", jwks.Keys.Count, label);
    }

    private LicenseInfo ParseLicense(JwtSecurityToken token, IEnumerable<Claim> claims)
    {
        var tier = token.Payload.TryGetValue("tier", out var tierValue) ? tierValue?.ToString() : claims.FirstOrDefault(c => c.Type == "tier")?.Value;
        if (string.IsNullOrWhiteSpace(tier))
        {
            throw new FormatException("License token missing 'tier' claim.");
        }

        var organization = token.Payload.TryGetValue("organization", out var orgValue) ? orgValue?.ToString() : claims.FirstOrDefault(c => c.Type == "organization")?.Value;

        var validFrom = ResolveValidFrom(token);
        var validUntil = ResolveValidUntil(token);

        var features = ParseFeatures(token.Payload.TryGetValue("features", out var featuresValue) ? featuresValue : null, claims, "features");
        var defaultTenantFeatures = ParseFeatures(token.Payload.TryGetValue(DefaultTenantFeaturesClaim, out var defaultFeaturesValue) ? defaultFeaturesValue : null, claims, DefaultTenantFeaturesClaim);
        var allowedIssuers = ParseFeatures(token.Payload.TryGetValue(AllowedIssuersClaim, out var allowedIssuersValue) ? allowedIssuersValue : null, claims, AllowedIssuersClaim);
        var limits = ParseLimits(token.Payload.TryGetValue("limits", out var limitsValue) ? limitsValue : null, claims);

        var scopeInfo = ResolveScope(token, claims);
        var issuedTo = ResolveIssuedTo(token, claims);
        var tenantId = ParseGuidClaim(token.Payload.TryGetValue(TenantIdClaim, out var tenantIdValue) ? tenantIdValue?.ToString() : claims.FirstOrDefault(c => c.Type == TenantIdClaim)?.Value);
        var tenantSlug = ResolveStringClaim(token, TenantSlugClaim, claims);

        // Parse deployment mode (defaults to MultiTenant for backward compatibility)
        var deploymentModeStr = ResolveStringClaim(token, DeploymentModeClaim, claims);
        var deploymentMode = DeploymentModeExtensions.FromClaimValue(deploymentModeStr);

        // Parse parent license ID (for sublicenses)
        var parentLicenseId = ResolveStringClaim(token, ParentLicenseIdClaim, claims);

        // Parse license ID (jti)
        var licenseId = ResolveStringClaim(token, LicenseIdClaim, claims) ?? token.Id;

        var now = _timeProvider.GetUtcNow();
        var isExpired = validUntil <= now;

        return new LicenseInfo(
            tier,
            organization,
            validFrom,
            validUntil,
            features,
            limits,
            isExpired,
            !isExpired,
            scopeInfo.Scope,
            issuedTo,
            tenantId,
            tenantSlug,
            defaultTenantFeatures,
            scopeInfo.HasExplicitScopeClaim,
            allowedIssuers,
            deploymentMode,
            parentLicenseId,
            licenseId);
    }

    private static DateTimeOffset ResolveValidFrom(JwtSecurityToken token)
    {
        if (token.ValidFrom != DateTime.MinValue)
        {
            var utc = DateTime.SpecifyKind(token.ValidFrom, DateTimeKind.Utc);
            return new DateTimeOffset(utc);
        }

        if (token.Payload.ValidFrom != DateTime.MinValue)
        {
            var nbfUtc = DateTime.SpecifyKind(token.Payload.ValidFrom, DateTimeKind.Utc);
            return new DateTimeOffset(nbfUtc);
        }

        if (token.Payload.IssuedAt != DateTime.MinValue)
        {
            var iatUtc = DateTime.SpecifyKind(token.Payload.IssuedAt, DateTimeKind.Utc);
            return new DateTimeOffset(iatUtc);
        }

        throw new FormatException("License token missing 'nbf' or 'iat' claim.");
    }

    private static DateTimeOffset ResolveValidUntil(JwtSecurityToken token)
    {
        if (token.ValidTo == DateTime.MinValue)
        {
            throw new FormatException("License token missing 'exp' claim.");
        }

        var utc = DateTime.SpecifyKind(token.ValidTo, DateTimeKind.Utc);
        return new DateTimeOffset(utc);
    }

    private static IReadOnlySet<string> ParseFeatures(object? value, IEnumerable<Claim> claims, string claimType)
    {
        var features = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (value is not null)
        {
            PopulateFeaturesFromValue(features, value);
        }
        else
        {
            foreach (var claim in claims.Where(c => string.Equals(c.Type, claimType, StringComparison.Ordinal)))
            {
                PopulateFeaturesFromValue(features, claim.Value);
            }
        }

        return features;
    }

    private static void PopulateFeaturesFromValue(ISet<string> features, object value)
    {
        switch (value)
        {
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in element.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var featureValue = item.GetString();
                            if (!string.IsNullOrWhiteSpace(featureValue))
                            {
                                features.Add(featureValue);
                            }
                        }
                    }
                }
                else if (element.ValueKind == JsonValueKind.String)
                {
                    var featureValue = element.GetString();
                    if (!string.IsNullOrWhiteSpace(featureValue))
                    {
                        features.Add(featureValue);
                    }
                }
                break;
            case IEnumerable<object> enumerable:
                foreach (var item in enumerable)
                {
                    PopulateFeaturesFromValue(features, item);
                }
                break;
            case string str:
                if (IsJsonLike(str))
                {
                    using var doc = JsonDocument.Parse(str);
                    PopulateFeaturesFromValue(features, doc.RootElement);
                }
                else if (!string.IsNullOrWhiteSpace(str))
                {
                    features.Add(str);
                }
                break;
            case Claim claim:
                PopulateFeaturesFromValue(features, claim.Value);
                break;
        }
    }

    private static IReadOnlyDictionary<string, long> ParseLimits(object? value, IEnumerable<Claim> claims)
    {
        if (value is null)
        {
            foreach (var claim in claims.Where(c => string.Equals(c.Type, "limits", StringComparison.Ordinal)))
            {
                var fromClaim = ParseLimitsValue(claim.Value);
                if (fromClaim.Count > 0)
                {
                    return fromClaim;
                }
            }

            return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        }

        return ParseLimitsValue(value);
    }

    private static (LicenseScope Scope, bool HasExplicitScopeClaim) ResolveScope(JwtSecurityToken token, IEnumerable<Claim> claims)
    {
        var scopeClaim = ResolveStringClaim(token, ScopeClaim, claims);
        if (string.IsNullOrWhiteSpace(scopeClaim))
        {
            return (LicenseScope.Platform, false);
        }

        return scopeClaim.ToLowerInvariant() switch
        {
            "platform" => (LicenseScope.Platform, true),
            "tenant" => (LicenseScope.Tenant, true),
            _ => throw new FormatException($"Unsupported license scope '{scopeClaim}'.")
        };
    }

    private static string? ResolveIssuedTo(JwtSecurityToken token, IEnumerable<Claim> claims)
    {
        return ResolveStringClaim(token, IssuedToClaim, claims)
            ?? ResolveStringClaim(token, TenantSlugClaim, claims)
            ?? token.Subject;
    }

    private static string? ResolveStringClaim(JwtSecurityToken token, string claimName, IEnumerable<Claim> claims)
    {
        if (token.Payload.TryGetValue(claimName, out var claimValue) && claimValue is not null)
        {
            return claimValue.ToString();
        }

        return claims.FirstOrDefault(c => string.Equals(c.Type, claimName, StringComparison.Ordinal))?.Value;
    }

    private static Guid? ParseGuidClaim(string? value)
    {
        if (Guid.TryParse(value, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static IReadOnlyDictionary<string, long> ParseLimitsValue(object value)
    {
        return value switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.Object => ParseLimitsFromJson(element),
            JsonElement element when element.ValueKind == JsonValueKind.String => ParseLimitsValue(element.GetString() ?? string.Empty),
            IDictionary<string, object> dictionary => ParseLimitsFromDictionary(dictionary),
            IDictionary<string, string> stringDictionary => ParseLimitsFromStringDictionary(stringDictionary),
            string str => ParseLimitsFromString(str),
            _ => throw new FormatException("Unsupported limits claim format.")
        };
    }

    private static IReadOnlyDictionary<string, long> ParseLimitsFromJson(JsonElement element)
    {
        var limits = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            limits[property.Name] = ParseLimitNumber(property.Value);
        }

        return limits;
    }

    private static IReadOnlyDictionary<string, long> ParseLimitsFromDictionary(IDictionary<string, object> dictionary)
    {
        var limits = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in dictionary)
        {
            limits[kvp.Key] = ConvertToInt64(kvp.Value);
        }

        return limits;
    }

    private static IReadOnlyDictionary<string, long> ParseLimitsFromStringDictionary(IDictionary<string, string> dictionary)
    {
        var limits = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in dictionary)
        {
            limits[kvp.Key] = Convert.ToInt64(kvp.Value, CultureInfo.InvariantCulture);
        }

        return limits;
    }

    private static IReadOnlyDictionary<string, long> ParseLimitsFromString(string str)
    {
        if (string.IsNullOrWhiteSpace(str))
        {
            return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        }

        if (!IsJsonLike(str))
        {
            throw new FormatException("Limits claim must be JSON object.");
        }

        using var doc = JsonDocument.Parse(str);
        return ParseLimitsValue(doc.RootElement);
    }

    private static long ParseLimitNumber(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String && long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new FormatException("Limit value must be a number.");
    }

    private static long ConvertToInt64(object value)
    {
        return value switch
        {
            long l => l,
            int i => i,
            decimal d => Convert.ToInt64(d, CultureInfo.InvariantCulture),
            double dbl => Convert.ToInt64(dbl, CultureInfo.InvariantCulture),
            string str when long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonElement element => ParseLimitNumber(element),
            _ => throw new FormatException("Unable to parse limit value to integer.")
        };
    }

    private static bool IsJsonLike(string value)
    {
        var trimmed = value.Trim();
        return (trimmed.StartsWith("[") && trimmed.EndsWith("]")) || (trimmed.StartsWith("{") && trimmed.EndsWith("}"));
    }

    private static ECDsa CreateEcdsaFromPem(string pem)
    {
        var normalized = pem.Trim();
        if (!normalized.Contains("BEGIN PUBLIC KEY", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Licensing public key must be provided in PEM format.");
        }

        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(normalized);
            return ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    private static bool IsIssuerMatch(string allowedPattern, string actualIssuer)
    {
        if (string.Equals(allowedPattern, actualIssuer, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(allowedPattern, UriKind.Absolute, out var allowedUri) &&
            Uri.TryCreate(actualIssuer, UriKind.Absolute, out var actualUri))
        {
            var allowedPath = allowedUri.AbsolutePath.TrimEnd('/');
            var actualPath = actualUri.AbsolutePath.TrimEnd('/');
            return string.Equals(allowedUri.Scheme, actualUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(allowedUri.Host, actualUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   allowedUri.Port == actualUri.Port &&
                   string.Equals(allowedPath, actualPath, StringComparison.Ordinal);
        }

        return false;
    }

    public Task<LicenseValidationResult> ValidateSublicenseAsync(
        LicenseInfo sublicense,
        LicenseInfo platformLicense,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sublicense);
        ArgumentNullException.ThrowIfNull(platformLicense);
        cancellationToken.ThrowIfCancellationRequested();

        // Sublicense must be tenant-scoped
        if (sublicense.Scope != LicenseScope.Tenant)
        {
            _logger.LogWarning("Sublicense validation failed: sublicense must have tenant scope, got {Scope}.", sublicense.Scope);
            return Task.FromResult(LicenseValidationResult.Failure(
                "invalid_sublicense_scope",
                "Sublicense must have tenant scope."));
        }

        // Platform license must be platform-scoped
        if (platformLicense.Scope != LicenseScope.Platform)
        {
            _logger.LogWarning("Sublicense validation failed: platform license must have platform scope, got {Scope}.", platformLicense.Scope);
            return Task.FromResult(LicenseValidationResult.Failure(
                "invalid_platform_scope",
                "Platform license must have platform scope."));
        }

        // Sublicense expiry cannot exceed platform license expiry
        if (sublicense.ValidUntil > platformLicense.ValidUntil)
        {
            _logger.LogWarning(
                "Sublicense validation failed: sublicense expiry {SublicenseExpiry} exceeds platform expiry {PlatformExpiry}.",
                sublicense.ValidUntil,
                platformLicense.ValidUntil);
            return Task.FromResult(LicenseValidationResult.Failure(
                "sublicense_expiry_exceeds_platform",
                $"Sublicense expiry ({sublicense.ValidUntil:yyyy-MM-dd}) cannot exceed platform license expiry ({platformLicense.ValidUntil:yyyy-MM-dd})."));
        }

        // All sublicense features must exist in platform license
        var invalidFeatures = sublicense.EnabledFeatures
            .Where(f => !platformLicense.EnabledFeatures.Contains(f))
            .ToList();

        if (invalidFeatures.Count > 0)
        {
            var featureList = string.Join(", ", invalidFeatures);
            _logger.LogWarning(
                "Sublicense validation failed: features [{Features}] are not available in platform license.",
                featureList);
            return Task.FromResult(LicenseValidationResult.Failure(
                "sublicense_features_exceed_platform",
                $"Sublicense contains features not available in platform license: {featureList}"));
        }

        // Sublicense tier cannot exceed platform license tier
        if (sublicense.TierEnum > platformLicense.TierEnum)
        {
            _logger.LogWarning(
                "Sublicense validation failed: tier '{SublicenseTier}' exceeds platform tier '{PlatformTier}'.",
                sublicense.Tier,
                platformLicense.Tier);
            return Task.FromResult(LicenseValidationResult.Failure(
                "sublicense_tier_exceeds_platform",
                $"Sublicense tier '{sublicense.Tier}' cannot exceed platform license tier '{platformLicense.Tier}'."));
        }

        // Sublicense limits cannot exceed platform limits (including effective tier defaults)
        var platformDefaults = LicenseDefaultLimits.GetDefaults(platformLicense.TierEnum);
        var sublicenseDefaults = LicenseDefaultLimits.GetDefaults(sublicense.TierEnum);
        var allLimitKeys = new HashSet<string>(platformLicense.Limits.Keys, StringComparer.OrdinalIgnoreCase);
        allLimitKeys.UnionWith(sublicense.Limits.Keys);
        allLimitKeys.UnionWith(platformDefaults.Keys);
        allLimitKeys.UnionWith(sublicenseDefaults.Keys);

        foreach (var limitKey in allLimitKeys)
        {
            var hasExplicitPlatform = platformLicense.Limits.TryGetValue(limitKey, out var explicitPlatformValue);
            var hasExplicitSublicense = sublicense.Limits.TryGetValue(limitKey, out var explicitSublicenseValue);

            if (hasExplicitSublicense)
            {
                if (!hasExplicitPlatform)
                {
                    if (explicitSublicenseValue < 0)
                    {
                        _logger.LogWarning(
                            "Sublicense validation failed: limit '{LimitKey}' set to unlimited but not defined in platform license.",
                            limitKey);
                        return Task.FromResult(LicenseValidationResult.Failure(
                            "sublicense_limit_exceeds_platform",
                            $"Sublicense limit '{limitKey}' cannot be unlimited when not defined in platform license."));
                    }

                    if (platformDefaults.TryGetValue(limitKey, out var platformDefault)
                        && platformDefault != -1
                        && explicitSublicenseValue > platformDefault)
                    {
                        _logger.LogWarning(
                            "Sublicense validation failed: limit '{LimitKey}' value {SublicenseValue} exceeds platform default limit {PlatformValue}.",
                            limitKey,
                            explicitSublicenseValue,
                            platformDefault);
                        return Task.FromResult(LicenseValidationResult.Failure(
                            "sublicense_limit_exceeds_platform",
                            $"Sublicense limit '{limitKey}' ({explicitSublicenseValue}) cannot exceed platform license limit ({platformDefault})."));
                    }

                    continue;
                }

                if (explicitPlatformValue == -1)
                {
                    continue;
                }

                if (explicitSublicenseValue == -1)
                {
                    _logger.LogWarning(
                        "Sublicense validation failed: limit '{LimitKey}' set to unlimited but platform limit is {PlatformValue}.",
                        limitKey,
                        explicitPlatformValue);
                    return Task.FromResult(LicenseValidationResult.Failure(
                        "sublicense_limit_exceeds_platform",
                        $"Sublicense limit '{limitKey}' cannot be unlimited when platform license has limit of {explicitPlatformValue}."));
                }

                if (explicitSublicenseValue > explicitPlatformValue)
                {
                    _logger.LogWarning(
                        "Sublicense validation failed: limit '{LimitKey}' value {SublicenseValue} exceeds platform limit {PlatformValue}.",
                        limitKey,
                        explicitSublicenseValue,
                        explicitPlatformValue);
                    return Task.FromResult(LicenseValidationResult.Failure(
                        "sublicense_limit_exceeds_platform",
                        $"Sublicense limit '{limitKey}' ({explicitSublicenseValue}) cannot exceed platform license limit ({explicitPlatformValue})."));
                }

                continue;
            }

            // Sublicense omits this limit, so runtime enforcement falls back to the sublicense tier default.
            if (!sublicenseDefaults.TryGetValue(limitKey, out var effectiveSublicenseDefault))
            {
                continue;
            }

            long? effectivePlatformLimit = hasExplicitPlatform
                ? explicitPlatformValue
                : platformDefaults.TryGetValue(limitKey, out var platformDefaultValue)
                    ? platformDefaultValue
                    : null;

            if (effectivePlatformLimit.HasValue
                && effectivePlatformLimit.Value != -1
                && (effectiveSublicenseDefault == -1 || effectiveSublicenseDefault > effectivePlatformLimit.Value))
            {
                _logger.LogWarning(
                    "Sublicense validation failed: default limit '{LimitKey}' value {SublicenseValue} exceeds platform limit {PlatformValue}.",
                    limitKey,
                    effectiveSublicenseDefault,
                    effectivePlatformLimit.Value);
                return Task.FromResult(LicenseValidationResult.Failure(
                    "sublicense_limit_exceeds_platform",
                    $"Sublicense limit '{limitKey}' ({effectiveSublicenseDefault}) cannot exceed platform license limit ({effectivePlatformLimit.Value})."));
            }
        }

        _logger.LogDebug("Sublicense validation passed for tenant {TenantId}.", sublicense.LicensedTenantId);
        return Task.FromResult(LicenseValidationResult.Success(sublicense));
    }
}
