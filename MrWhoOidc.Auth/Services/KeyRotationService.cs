using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Crypto;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services.KeyManagement;
using MrWhoOidc.Auth.Services.Token;
using MrWhoOidc.Auth.Settings;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;

namespace MrWhoOidc.Auth.Services;

public interface IKeyRotationService
{
    Task EnsureInitializedAsync(CancellationToken ct = default);

    /// <summary>
    /// Forces an immediate signing (and encryption) key rotation for the current tenant, bypassing the age
    /// and RSA-size conditions. The previous keys stay published in the JWKS for their retention window, so
    /// tokens they signed remain verifiable. Used by the operator rotation endpoint (and the OP signing-key
    /// rotation conformance test); the normal scheduled rotation is <see cref="EnsureInitializedAsync"/>.
    /// </summary>
    Task<ForcedRotationResult?> ForceRotateAsync(CancellationToken ct = default);
}

/// <summary>What an on-demand rotation changed: the kids of the keys that were replaced and minted.</summary>
public sealed record ForcedRotationResult(
    string OldSigningKid,
    string NewSigningKid,
    string? OldEncryptionKid,
    string? NewEncryptionKid);

internal sealed class KeyRotationService(
    AuthDbContext db,
    IOptions<KeyRotationOptions> options,
    IOptions<AuthOptions> authOptions,
    ITenantSettingsService tenantSettings,
    ITokenLifetimeResolver tokenLifetimes,
    IKeyStore keyStore,
    ITenantAccessor tenantAccessor,
    ILogger<KeyRotationService> logger,
    ISecretProtector? secretProtector = null,
    ICachedKeyProvider? cachedKeyProvider = null) : IKeyRotationService
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SigningUse = "sig";
    private const string EncryptionUse = "enc";

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        var opts = options.Value;
        if (!opts.Enabled) return;

        var tenantId = tenantAccessor.CurrentTenant?.TenantId ?? throw new InvalidOperationException("Tenant context required");
        var now = DateTimeOffset.UtcNow;

        // Every replica runs this check; the decide+insert must be serialized or two replicas that both see an
        // aged-out key would each insert a new one.
        var rotation = await RunWithRotationLockAsync(
            tenantId,
            token => RotateAsync(tenantId, opts, now, token, force: false),
            ct).ConfigureAwait(false);

        if (rotation is { } r)
        {
            // Invalidate the cached signing key
            await keyStore.InvalidateActiveSigningKeyCacheAsync(tenantId, ct).ConfigureAwait(false);
            await keyStore.InvalidateActiveEncryptionKeyCacheAsync(tenantId, ct).ConfigureAwait(false);
            await keyStore.InvalidatePublicJwksCacheAsync(tenantId, ct).ConfigureAwait(false);
            cachedKeyProvider?.InvalidateCache();

            if (r.ForRsaSizeUpgrade)
            {
                logger.LogInformation(
                    "Rotated signing key due to RSA size upgrade. OldKid={OldKid}, OldSizeBits={OldSizeBits}, NewSizeBits={NewSizeBits}, NewKid={Kid}, TenantId={TenantId}",
                    r.OldKid,
                    r.OldRsaKeySizeBits,
                    opts.RsaKeySizeBits,
                    r.NewKid,
                    tenantId);
            }
            else
            {
                logger.LogInformation("Rotated signing key due to age. NewKid={Kid}, TenantId={TenantId}", r.NewKid, tenantId);
            }

            if (r.EncryptionOldKid is { } encOldKid)
            {
                logger.LogInformation(
                    "Rotated encryption key due to age. OldKid={OldKid}, NewKid={NewKid}, TenantId={TenantId}",
                    encOldKid,
                    r.NewEncryptionKid,
                    tenantId);
            }
        }

        // A key must stay in the JWKS as long as something signed with it can still be valid: the key is used
        // for up to the rotation interval, and the tokens it signed live for the tenant's token lifetime (plus
        // the clock skew). The configured overlap is the minimum, not the maximum.
        var retention = opts.RotationInterval + await ResolveRetentionOverlapAsync(tenantId, opts, ct).ConfigureAwait(false);
        var retireBefore = now - retention;
        var oldKeys = await db.SigningKeys
            .Where(k => k.TenantId == tenantId
                     && (k.Use == SigningUse || k.Use == EncryptionUse)
                     && k.RetiredAt == null
                     && k.CreatedAt < retireBefore)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (oldKeys.Count > 0)
        {
            foreach (var k in oldKeys)
            {
                k.RetiredAt = now;
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Invalidate JWKS cache since retired keys are no longer served
            await keyStore.InvalidatePublicJwksCacheAsync(tenantId, ct).ConfigureAwait(false);
            await keyStore.InvalidateActiveEncryptionKeyCacheAsync(tenantId, ct).ConfigureAwait(false);
            cachedKeyProvider?.InvalidateCache();

            logger.LogInformation("Retired {Count} old signing or encryption keys for TenantId={TenantId}", oldKeys.Count, tenantId);
        }
    }

    public async Task<ForcedRotationResult?> ForceRotateAsync(CancellationToken ct = default)
    {
        var opts = options.Value;
        var tenantId = tenantAccessor.CurrentTenant?.TenantId ?? throw new InvalidOperationException("Tenant context required");
        var now = DateTimeOffset.UtcNow;

        // A rotation needs a current key to replace. Provision on demand so the endpoint works even on a
        // tenant that has never signed anything.
        await keyStore.GetActiveSigningKeyAsync(ct).ConfigureAwait(false);

        var rotation = await RunWithRotationLockAsync(
            tenantId,
            token => RotateAsync(tenantId, opts, now, token, force: true),
            ct).ConfigureAwait(false);

        if (rotation is null)
        {
            return null;
        }

        // The old keys stay in the database (unretired) so tokens they signed remain verifiable for the
        // retention window; only the active-key and public JWKS caches need invalidation.
        await keyStore.InvalidateActiveSigningKeyCacheAsync(tenantId, ct).ConfigureAwait(false);
        await keyStore.InvalidateActiveEncryptionKeyCacheAsync(tenantId, ct).ConfigureAwait(false);
        await keyStore.InvalidatePublicJwksCacheAsync(tenantId, ct).ConfigureAwait(false);
        cachedKeyProvider?.InvalidateCache();

        logger.LogInformation(
            "Forced signing key rotation. OldKid={OldKid}, NewKid={NewKid}, TenantId={TenantId}",
            rotation.OldKid,
            rotation.NewKid,
            tenantId);

        if (rotation.EncryptionOldKid is { } encOldKid)
        {
            logger.LogInformation(
                "Forced encryption key rotation. OldKid={OldKid}, NewKid={NewKid}, TenantId={TenantId}",
                encOldKid,
                rotation.NewEncryptionKid,
                tenantId);
        }

        return new ForcedRotationResult(
            rotation.OldKid,
            rotation.NewKid,
            rotation.EncryptionOldKid,
            rotation.NewEncryptionKid);
    }

    private sealed record RotationResult(
        string OldKid,
        string NewKid,
        bool ForRsaSizeUpgrade,
        int OldRsaKeySizeBits,
        string? EncryptionOldKid,
        string? NewEncryptionKid);

    /// <summary>
    /// Runs <paramref name="work"/> while holding a PostgreSQL transaction-scoped advisory lock keyed by
    /// (tenantId, "rotate"), mirroring KeyStore's provisioning lock. Other providers (InMemory/SQLite in tests)
    /// have no cross-process replicas to coordinate, and an ambient transaction already provides the atomicity,
    /// so the work runs directly in those cases.
    /// </summary>
    private async Task<RotationResult?> RunWithRotationLockAsync(
        Guid tenantId,
        Func<CancellationToken, Task<RotationResult?>> work,
        CancellationToken ct)
    {
        if (!string.Equals(db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal)
            || db.Database.CurrentTransaction is not null)
        {
            return await work(ct).ConfigureAwait(false);
        }

        var lockKey = KeyStore.ComputeAdvisoryLockKey(tenantId, "rotate");
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async (CancellationToken token) =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.ReadCommitted, token).ConfigureAwait(false);

                await db.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock(@p0)", [lockKey], token).ConfigureAwait(false);

                var result = await work(token).ConfigureAwait(false);
                await tx.CommitAsync(token).ConfigureAwait(false);
                return result;
            }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rotates the signing key and the encryption key of the tenant. The encryption key was never rotated, so a
    /// single key encrypted every response of the tenant for its whole lifetime.
    /// </summary>
    private async Task<RotationResult?> RotateAsync(Guid tenantId, KeyRotationOptions opts, DateTimeOffset now, CancellationToken ct, bool force = false)
    {
        var signing = await RotateKeyIfDueAsync(tenantId, SigningUse, opts, now, ct, force).ConfigureAwait(false);
        var encryption = await RotateKeyIfDueAsync(tenantId, EncryptionUse, opts, now, ct, force).ConfigureAwait(false);

        if (signing is null && encryption is null)
        {
            return null;
        }

        return new RotationResult(
            signing?.OldKid ?? string.Empty,
            signing?.NewKid ?? string.Empty,
            signing?.ForRsaSizeUpgrade ?? false,
            signing?.OldRsaKeySizeBits ?? 0,
            encryption?.OldKid,
            encryption?.NewKid);
    }

    private sealed record KeyRotation(string OldKid, string NewKid, bool ForRsaSizeUpgrade, int OldRsaKeySizeBits);

    /// <summary>
    /// Reads the current key of the given use (inside the lock, when one is held) and inserts a new one if it is
    /// due. Returns null when no rotation happened. When <paramref name="force"/> is set, the age and RSA-size
    /// conditions are bypassed and the current key is replaced immediately.
    /// </summary>
    private async Task<KeyRotation?> RotateKeyIfDueAsync(Guid tenantId, string use, KeyRotationOptions opts, DateTimeOffset now, CancellationToken ct, bool force = false)
    {
        // Find the current active key
        var current = await db.SigningKeys
            .Where(k => k.TenantId == tenantId && k.Use == use)
            .OrderByDescending(k => k.CreatedAt)
            .ThenByDescending(k => k.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (current is null)
        {
            // No key yet, KeyStore will create on demand; nothing else to do
            return null;
        }

        var rotateForAge = force || now - current.CreatedAt >= opts.RotationInterval;
        var currentRsaKeySizeBits = 0;
        var rotateForRsaSizeUpgrade = false;
        var currentJwkJson = secretProtector?.UnprotectSigningKeyJwk(current.JwkJson) ?? current.JwkJson;
        if (!rotateForAge && TryGetRsaKeySizeBits(currentJwkJson, out currentRsaKeySizeBits))
        {
            rotateForRsaSizeUpgrade = currentRsaKeySizeBits < opts.RsaKeySizeBits;
        }

        // Rotate when the key aged out or when the configured RSA size was increased beyond the active key.
        if (!rotateForAge && !rotateForRsaSizeUpgrade)
        {
            return null;
        }

        var alg = string.IsNullOrWhiteSpace(opts.SigningAlgorithm) ? SecurityConstants.JwtAlgorithms.RS256 : opts.SigningAlgorithm;
        var kid = Guid.NewGuid().ToString("N");
        string jwkJson;
        string storedAlg;

        if (string.Equals(use, EncryptionUse, StringComparison.Ordinal))
        {
            using var rsa = RSA.Create(opts.RsaKeySizeBits);
            var rsaJwk = RsaJwk.FromRSA(rsa, kid, alg: "RSA-OAEP", includePrivate: true, use: EncryptionUse);
            jwkJson = rsaJwk.ToJson(includePrivate: true);
            storedAlg = rsaJwk.Alg;
        }
        else if (alg.StartsWith("ES", StringComparison.OrdinalIgnoreCase))
        {
            var curve = alg.ToUpperInvariant() switch
            {
                "ES256" => ECCurve.NamedCurves.nistP256,
                "ES384" => ECCurve.NamedCurves.nistP384,
                "ES512" => ECCurve.NamedCurves.nistP521,
                _ => ECCurve.NamedCurves.nistP256
            };
            using var ecdsa = ECDsa.Create(curve);
            var ecJwk = EcJwk.FromECDsa(ecdsa, kid, alg: alg.ToUpperInvariant(), includePrivate: true);
            jwkJson = ecJwk.ToJson(includePrivate: true);
            storedAlg = ecJwk.Alg;
        }
        else
        {
            using var rsa = RSA.Create(opts.RsaKeySizeBits);
            var rsaJwk = RsaJwk.FromRSA(rsa, kid, alg: alg.ToUpperInvariant(), includePrivate: true);
            jwkJson = rsaJwk.ToJson(includePrivate: true);
            storedAlg = rsaJwk.Alg;
        }

        db.SigningKeys.Add(new SigningKey
        {
            Kid = kid,
            Use = use,
            Alg = storedAlg,
            JwkJson = secretProtector?.ProtectSigningKeyJwk(jwkJson) ?? jwkJson, // never persist plaintext private keys
            CreatedAt = now,
            TenantId = tenantId
        });

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return new KeyRotation(current.Kid, kid, rotateForRsaSizeUpgrade, currentRsaKeySizeBits);
    }

    /// <summary>
    /// How long a key must stay in the JWKS after its rotation: the tenant's longest signed token (the access
    /// token and the ID token, including a per-client machine-to-machine override) plus the clock skew, or the
    /// configured overlap - whichever is longer.
    /// </summary>
    private async Task<TimeSpan> ResolveRetentionOverlapAsync(Guid tenantId, KeyRotationOptions opts, CancellationToken ct)
    {
        var settings = await tenantSettings.GetCurrentTenantSettingsAsync().ConfigureAwait(false);
        var representative = new Client();
        var access = tokenLifetimes.ResolveAccessTokenLifetime(representative, settings);
        var identity = tokenLifetimes.ResolveIdentityTokenLifetime(representative, settings);
        var window = access > identity ? access : identity;

        // A machine-to-machine client may have a longer access token than the tenant default.
        var perClient = await db.Clients
            .Where(c => c.TenantId == tenantId && c.M2MAccessTokenLifetimeSeconds != null)
            .Select(c => c.M2MAccessTokenLifetimeSeconds!.Value)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (perClient.Count > 0)
        {
            var longest = TimeSpan.FromSeconds(perClient.Max());
            if (longest > window)
            {
                window = longest;
            }
        }

        var skew = TimeSpan.FromSeconds(Math.Max(authOptions.Value.TokenValidationClockSkewSeconds, 0));
        var required = window + skew;
        return required > opts.Overlap ? required : opts.Overlap;
    }

    private static bool TryGetRsaKeySizeBits(string jwkJson, out int keySizeBits)
    {
        keySizeBits = 0;

        try
        {
            var jwk = new JsonWebKey(jwkJson);
            if (!string.Equals(jwk.Kty, "RSA", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(jwk.N))
            {
                return false;
            }

            keySizeBits = Base64UrlEncoder.DecodeBytes(jwk.N).Length * 8;
            return keySizeBits > 0;
        }
        catch
        {
            return false;
        }
    }
}
