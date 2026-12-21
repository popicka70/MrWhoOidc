using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Observability;
using MrWhoOidc.Auth.Persistence;

namespace MrWhoOidc.Auth.Services;

/// <summary>
/// Service for managing and retrieving OIDC clients.
/// </summary>
public interface IClientStore
{
    /// <summary>
    /// Finds a client by its public ClientId. Results are cached using HybridCache.
    /// </summary>
    /// <param name="clientId">The client ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The client if found; otherwise, null.</returns>
    Task<Client?> FindByClientIdAsync(string clientId, CancellationToken ct = default);

    /// <summary>
    /// Validates a client secret against the stored hashes. 
    /// Supports both modern multi-secret rotation and legacy single-secret hashes.
    /// Emits authentication metrics for success and failure.
    /// </summary>
    /// <param name="clientId">The client ID.</param>
    /// <param name="clientSecret">The plain-text client secret.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the secret is valid; otherwise, false.</returns>
    Task<bool> ValidateClientSecretAsync(string clientId, string? clientSecret, CancellationToken ct = default);

    /// <summary>
    /// Returns a queryable for clients, respecting tenant isolation.
    /// The queryable is backed by a scoped <see cref="AuthDbContext"/>; callers MUST
    /// enumerate it within the same DI scope before the context is disposed. Deferred
    /// execution after the request scope ends will throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A queryable of clients scoped to the current tenant.</returns>
    IQueryable<Client> QueryClients(CancellationToken ct = default);
    /// <summary>
    /// Invalidates cached client metadata for the specified client.
    /// Call this after client updates, deletions, or configuration changes.
    /// </summary>
    /// <param name="clientId">The client ID.</param>
    /// <param name="tenantId">The tenant ID.</param>
    /// <param name="ct">Cancellation token.</param>
    Task InvalidateClientCacheAsync(string clientId, Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Gets the primary (most recently created) secret for a client.
    /// </summary>
    /// <param name="clientRecordId">The internal database ID of the client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The primary secret if found; otherwise, null.</returns>
    Task<ClientSecret?> GetPrimarySecretAsync(Guid clientRecordId, CancellationToken ct = default);
    Task<List<ClientSecret>> GetActiveSecretsAsync(Guid clientRecordId, CancellationToken ct = default);
    Task<ClientSecret> CreateSecretAsync(Guid clientRecordId, string secretValue, string? description, string? createdBy, DateTime? expiresAtUtc = null, CancellationToken ct = default);
    [Obsolete("Use ActivateSecretAsync(Guid clientRecordId, Guid secretId, string activatedBy, CancellationToken ct) to bind the secret to its owning client.")]
    Task<bool> ActivateSecretAsync(Guid secretId, string activatedBy, CancellationToken ct = default);
    [Obsolete("Use SetPrimarySecretAsync(Guid clientRecordId, Guid secretId, string updatedBy, CancellationToken ct) to bind the secret to its owning client.")]
    Task<bool> SetPrimarySecretAsync(Guid secretId, string updatedBy, CancellationToken ct = default);
    [Obsolete("Use RevokeSecretAsync(Guid clientRecordId, Guid secretId, string revokedBy, CancellationToken ct) to bind the secret to its owning client.")]
    Task<bool> RevokeSecretAsync(Guid secretId, string revokedBy, CancellationToken ct = default);
    Task<bool> ActivateSecretAsync(Guid clientRecordId, Guid secretId, string activatedBy, CancellationToken ct = default)
        => throw new NotSupportedException("Client-bound ActivateSecretAsync is not implemented.");
    Task<bool> SetPrimarySecretAsync(Guid clientRecordId, Guid secretId, string updatedBy, CancellationToken ct = default)
        => throw new NotSupportedException("Client-bound SetPrimarySecretAsync is not implemented.");
    Task<bool> RevokeSecretAsync(Guid clientRecordId, Guid secretId, string revokedBy, CancellationToken ct = default)
        => throw new NotSupportedException("Client-bound RevokeSecretAsync is not implemented.");
    Task<bool> RecordSecretUsageAsync(Guid secretId, CancellationToken ct = default);
}

internal sealed class ClientStore(
    AuthDbContext db,
    IPasswordHasher hasher,
    ITenantAccessor tenantAccessor,
    HybridCache cache,
    ILogger<ClientStore> logger,
    IServiceScopeFactory scopeFactory,
    IClientSecretMetrics? metrics = null) : IClientStore
{
    public async Task<Client?> FindByClientIdAsync(string clientId, CancellationToken ct = default)
    {
        var tenantId = tenantAccessor.CurrentTenant?.TenantId ?? Guid.Empty;
        var cacheKey = $"client:metadata:{tenantId}:{clientId}";

        var options = new HybridCacheEntryOptions
        {
            Expiration = TimeSpan.FromMinutes(15),          // L2 (Redis) expiration
            LocalCacheExpiration = TimeSpan.FromMinutes(5)  // L1 (memory) expiration
        };

        var tags = new List<string>
        {
            "clients",
            $"client:{clientId}",
            $"tenant:{tenantId}"
        };

        return await cache.GetOrCreateAsync(
            cacheKey,
            async cancel =>
            {
                var query = db.Clients.AsNoTracking().Where(c => c.ClientId == clientId);

                // Filter by tenant if tenant context is available
                if (tenantAccessor.CurrentTenant != null)
                {
                    query = query.Where(c => c.TenantId == tenantAccessor.CurrentTenant.TenantId);
                }

                return await query.FirstOrDefaultAsync(cancel);
            },
            options,
            tags,
            ct
        ).ConfigureAwait(false);
    }

    public async Task<bool> ValidateClientSecretAsync(string clientId, string? clientSecret, CancellationToken ct = default)
    {
        var query = db.Clients
            .AsNoTracking()
            .Include(c => c.ClientSecrets)
            .Where(c => c.ClientId == clientId);

        // Filter by tenant if tenant context is available
        if (tenantAccessor.CurrentTenant != null)
        {
            query = query.Where(c => c.TenantId == tenantAccessor.CurrentTenant.TenantId);
        }

        var client = await query.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (client is null) return false;

        var now = DateTime.UtcNow;

        // Check new ClientSecrets collection first
        var activeSecrets = client.ClientSecrets
            .Where(s => s.ActivatedAtUtc != null
                     && s.RevokedAtUtc == null
                     && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > now))
            .ToList();

        // Once any ClientSecrets row exists for the client (even expired, inactive, or revoked),
        // never fall back to the superseded legacy ClientSecretHash.
        if (client.ClientSecrets.Count > 0)
        {
            ClientSecret? matchedActiveSecret = null;
            foreach (var secret in activeSecrets)
            {
                var isMatch = !string.IsNullOrEmpty(clientSecret) && VerifySecretBounded(clientSecret, secret.SecretHash);
                if (isMatch && matchedActiveSecret is null)
                {
                    matchedActiveSecret = secret;
                }
            }

            if (matchedActiveSecret is not null)
            {
                metrics?.AuthenticationSuccess.Add(1, new KeyValuePair<string, object?>("client_id", clientId), new KeyValuePair<string, object?>("is_primary", matchedActiveSecret.IsPrimary));

                var currentTenant = tenantAccessor.CurrentTenant;
                if (scopeFactory != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = scopeFactory.CreateScope();
                            if (currentTenant != null)
                            {
                                var bgTenantAccessor = scope.ServiceProvider.GetRequiredService<ITenantAccessor>();
                                bgTenantAccessor.SetTenant(currentTenant);
                            }

                            // D17: without a tenant the (fail-closed) filter would hide the secret; the update is keyed
                            // by the secret id that was just authenticated, so run it in an explicit system scope.
                            using var systemScope = currentTenant is null ? TenantFilterScope.BeginSystemScope() : null;
                            var scopedClientStore = scope.ServiceProvider.GetRequiredService<IClientStore>();
                            await scopedClientStore.RecordSecretUsageAsync(matchedActiveSecret.Id, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Background error tracking secret usage for secret {SecretId}", matchedActiveSecret.Id);
                        }
                    }, CancellationToken.None);
                }

                return true;
            }

            // Check if secret matched but was expired/revoked
            var expiredSecrets = client.ClientSecrets
                .Where(s => s.ActivatedAtUtc != null
                         && s.RevokedAtUtc == null
                         && s.ExpiresAtUtc != null
                         && s.ExpiresAtUtc <= now)
                .ToList();

            ClientSecret? matchedExpiredSecret = null;
            foreach (var expiredSecret in expiredSecrets)
            {
                var isMatch = !string.IsNullOrEmpty(clientSecret) && VerifySecretBounded(clientSecret, expiredSecret.SecretHash);
                if (isMatch && matchedExpiredSecret is null)
                {
                    matchedExpiredSecret = expiredSecret;
                }
            }

            if (matchedExpiredSecret is not null)
            {
                metrics?.AuthenticationFailure.Add(1, new KeyValuePair<string, object?>("client_id", clientId), new KeyValuePair<string, object?>("reason", "expired"));

                logger.LogWarning(
                    "Client secret expired: ClientId={ClientId}, SecretId={SecretId}, ExpiredAt={ExpiredAt}, Description={Description}",
                    clientId,
                    matchedExpiredSecret.Id,
                    matchedExpiredSecret.ExpiresAtUtc,
                    matchedExpiredSecret.Description);
                return false;
            }

            // No matching secret found
            metrics?.AuthenticationFailure.Add(1, new KeyValuePair<string, object?>("client_id", clientId), new KeyValuePair<string, object?>("reason", "invalid"));
            return false;
        }

#pragma warning disable CS0618 // Type or member is obsolete - backward compatibility
        // Fall back to legacy single secret for backward compatibility
        if (string.IsNullOrEmpty(client.ClientSecretHash))
        {
            // No secret configured. Only a genuinely public client may proceed without credentials;
            // clients registered for key- or certificate-based auth must never fall through here.
            return string.IsNullOrEmpty(clientSecret) && IsPublicWithoutSecrets(client);
        }
        if (string.IsNullOrEmpty(clientSecret)) return false;

        var isValid = VerifySecretBounded(clientSecret, client.ClientSecretHash);
        if (isValid)
        {
            // Record success metric for legacy secret
            metrics?.AuthenticationSuccess.Add(1,
                new KeyValuePair<string, object?>("client_id", clientId),
                new KeyValuePair<string, object?>("is_primary", true),
                new KeyValuePair<string, object?>("legacy", true));
        }
        else
        {
            // Record failure metric
            metrics?.AuthenticationFailure.Add(1,
                new KeyValuePair<string, object?>("client_id", clientId),
                new KeyValuePair<string, object?>("reason", "invalid_legacy"));
        }

        return isValid;
#pragma warning restore CS0618 // Type or member is obsolete
    }

    public IQueryable<Client> QueryClients(CancellationToken ct = default)
    {
        var query = db.Clients.AsQueryable();

        // Filter by tenant if tenant context is available
        if (tenantAccessor.CurrentTenant != null)
        {
            query = query.Where(c => c.TenantId == tenantAccessor.CurrentTenant.TenantId);
        }

        return query;
    }

    public async Task InvalidateClientCacheAsync(string clientId, Guid tenantId, CancellationToken ct = default)
    {
        var cacheKey = $"client:metadata:{tenantId}:{clientId}";
        await cache.RemoveAsync(cacheKey, ct).ConfigureAwait(false);
    }

    // Multi-secret management methods

    public async Task<ClientSecret?> GetPrimarySecretAsync(Guid clientRecordId, CancellationToken ct = default)
    {
        return await db.ClientSecrets
            .AsNoTracking()
            .Where(s => s.ClientId == clientRecordId && s.IsPrimary && s.RevokedAtUtc == null)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<List<ClientSecret>> GetActiveSecretsAsync(Guid clientRecordId, CancellationToken ct = default)
    {
        return await db.ClientSecrets
            .AsNoTracking()
            .Where(s => s.ClientId == clientRecordId
                     && s.ActivatedAtUtc != null
                     && s.RevokedAtUtc == null
                     && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > DateTime.UtcNow))
            .OrderByDescending(s => s.IsPrimary)
            .ThenByDescending(s => s.ActivatedAtUtc)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<ClientSecret> CreateSecretAsync(
        Guid clientRecordId,
        string secretValue,
        string? description,
        string? createdBy,
        DateTime? expiresAtUtc = null,
        CancellationToken ct = default)
    {
        var secretHash = hasher.Hash(secretValue);

        var secret = new ClientSecret
        {
            Id = GuidHelper.NewId(),
            ClientId = clientRecordId,
            SecretHash = secretHash,
            Description = description,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = expiresAtUtc,
            CreatedBy = createdBy
        };

        db.ClientSecrets.Add(secret);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return secret;
    }

    public Task<bool> ActivateSecretAsync(Guid secretId, string activatedBy, CancellationToken ct = default)
        => ActivateSecretInternalAsync(clientRecordId: null, secretId, activatedBy, ct);

    public Task<bool> ActivateSecretAsync(Guid clientRecordId, Guid secretId, string activatedBy, CancellationToken ct = default)
        => ActivateSecretInternalAsync(clientRecordId, secretId, activatedBy, ct);

    private async Task<bool> ActivateSecretInternalAsync(Guid? clientRecordId, Guid secretId, string activatedBy, CancellationToken ct)
    {
        var secret = await db.ClientSecrets
            .FirstOrDefaultAsync(
                s => s.Id == secretId && (!clientRecordId.HasValue || s.ClientId == clientRecordId.Value),
                ct)
            .ConfigureAwait(false);

        if (secret == null) return false;

        secret.ActivatedAtUtc = DateTime.UtcNow;
        secret.ActivatedBy = activatedBy;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    public Task<bool> SetPrimarySecretAsync(Guid secretId, string updatedBy, CancellationToken ct = default)
        => SetPrimarySecretInternalAsync(clientRecordId: null, secretId, updatedBy, ct);

    public Task<bool> SetPrimarySecretAsync(Guid clientRecordId, Guid secretId, string updatedBy, CancellationToken ct = default)
        => SetPrimarySecretInternalAsync(clientRecordId, secretId, updatedBy, ct);

    private async Task<bool> SetPrimarySecretInternalAsync(Guid? clientRecordId, Guid secretId, string updatedBy, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var secret = await db.ClientSecrets
                .FirstOrDefaultAsync(
                    s => s.Id == secretId && (!clientRecordId.HasValue || s.ClientId == clientRecordId.Value),
                    ct)
                .ConfigureAwait(false);

            if (secret == null) return false;
            if (secret.ActivatedAtUtc == null || secret.RevokedAtUtc != null) return false;
            if (secret.IsPrimary) return true;

            // EF Core InMemory provider doesn't support transactions; tests may treat the
            // TransactionIgnoredWarning as an error. Only use transactions for relational stores.
            if (!db.Database.IsRelational())
            {
                var primarySecretsToClear = await db.ClientSecrets
                    .Where(s => s.ClientId == secret.ClientId && s.Id != secretId && s.IsPrimary)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                foreach (var other in primarySecretsToClear)
                {
                    other.IsPrimary = false;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);

                secret.IsPrimary = true;

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return true;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Clear IsPrimary flag on all other secrets for this client
            var otherSecrets = await db.ClientSecrets
                .Where(s => s.ClientId == secret.ClientId && s.Id != secretId && s.IsPrimary)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var other in otherSecrets)
            {
                other.IsPrimary = false;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            secret.IsPrimary = true;

            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    public Task<bool> RevokeSecretAsync(Guid secretId, string revokedBy, CancellationToken ct = default)
        => RevokeSecretInternalAsync(clientRecordId: null, secretId, revokedBy, ct);

    public Task<bool> RevokeSecretAsync(Guid clientRecordId, Guid secretId, string revokedBy, CancellationToken ct = default)
        => RevokeSecretInternalAsync(clientRecordId, secretId, revokedBy, ct);

    private async Task<bool> RevokeSecretInternalAsync(Guid? clientRecordId, Guid secretId, string revokedBy, CancellationToken ct)
    {
        var secret = await db.ClientSecrets
            .FirstOrDefaultAsync(
                s => s.Id == secretId && (!clientRecordId.HasValue || s.ClientId == clientRecordId.Value),
                ct)
            .ConfigureAwait(false);

        if (secret == null) return false;

        // Check that this is not the last active secret
        var activeCount = await db.ClientSecrets
            .Where(s => s.ClientId == secret.ClientId
                     && s.ActivatedAtUtc != null
                     && s.RevokedAtUtc == null
                     && s.Id != secretId)
            .CountAsync(ct)
            .ConfigureAwait(false);

        if (activeCount == 0)
        {
            // Don't revoke the last active secret (would lock out client)
            return false;
        }

        secret.RevokedAtUtc = DateTime.UtcNow;
        secret.RevokedBy = revokedBy;
        secret.IsPrimary = false; // Clear primary flag when revoking

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    // Client secrets are stored as Argon2id hashes at 128 MiB per verification, and /token, /par, /introspect and
    // /revoke run a verification for anyone who sends a client_id and secret. The hasher's shared Argon2 gate bounds
    // concurrent operations process-wide, and a successful verification is remembered briefly (keyed by a SHA-256 of
    // stored hash + presented secret, memory only) so legitimate clients do not re-hash on every request. Failures are
    // never cached.
    private static readonly TimeSpan VerifiedSecretTtl = TimeSpan.FromMinutes(5);
    private static readonly Microsoft.Extensions.Caching.Memory.MemoryCache VerifiedSecrets = new(
        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { SizeLimit = 10_000 });

    private bool VerifySecretBounded(string clientSecret, string storedHash)
    {
        if (string.IsNullOrEmpty(clientSecret) || string.IsNullOrEmpty(storedHash))
        {
            return false;
        }

        var cacheKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(storedHash + "\n" + clientSecret)));
        if (VerifiedSecrets.TryGetValue(cacheKey, out _))
        {
            return true;
        }

        var ok = hasher.Verify(clientSecret, storedHash);
        if (ok)
        {
            VerifiedSecrets.Set(cacheKey, true, new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = VerifiedSecretTtl,
                Size = 1,
            });
        }

        return ok;
    }

    /// <summary>
    /// A client may authenticate without credentials only when it is public: either explicitly
    /// registered with <c>token_endpoint_auth_method=none</c>, or with no auth method and no
    /// credential material of any kind. A client that ever had secrets (now expired/revoked),
    /// keys or mTLS thumbprints is confidential and must present that credential.
    /// </summary>
    internal static bool IsPublicWithoutSecrets(Client client)
    {
        if (string.Equals(client.TokenEndpointAuthMethod, "none", StringComparison.Ordinal))
        {
            return true;
        }

        return string.IsNullOrEmpty(client.TokenEndpointAuthMethod)
            && client.ClientSecrets.Count == 0
            && string.IsNullOrWhiteSpace(client.PublicJwksJson)
            && string.IsNullOrWhiteSpace(client.PublicJwksUri)
            && string.IsNullOrWhiteSpace(client.M2MMtlsThumbprintsJson);
    }

    public async Task<bool> RecordSecretUsageAsync(Guid secretId, CancellationToken ct = default)
    {
        try
        {
            var secret = await db.ClientSecrets
                .FirstOrDefaultAsync(s => s.Id == secretId, ct)
                .ConfigureAwait(false);

            if (secret == null) return false;

            secret.LastUsedAtUtc = DateTime.UtcNow;
            secret.UsageCount++;

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // Silently fail usage tracking to avoid impacting authentication
            return false;
        }
    }
}
