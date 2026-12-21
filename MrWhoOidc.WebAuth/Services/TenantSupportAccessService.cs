using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.SupportAccess;
using MrWhoOidc.WebAuth.Observability;

namespace MrWhoOidc.WebAuth.Services;

/// <summary>
/// Service for platform admin tenant support access.
/// Uses durable TenantSupportAccessSession model persisted via ITenantSupportAccessStore.
/// </summary>
public interface ITenantSupportAccessService
{
    /// <summary>
    /// Start support access for the given tenant.
    /// Only platform admins can start support access.
    /// </summary>
    Task<bool> StartSupportAccessAsync(HttpContext context, ClaimsPrincipal user, Guid tenantId, string reason, int? expiryMinutes = null, string? ticketReference = null);

    /// <summary>
    /// Stop support access and return to platform admin view.
    /// </summary>
    Task StopSupportAccessAsync(HttpContext context);

    /// <summary>
    /// Revoke an active support session, including one started by another platform administrator.
    /// </summary>
    Task<bool> RevokeSupportAccessAsync(ClaimsPrincipal revoker, Guid sessionId, string reason, HttpContext? context = null);

    /// <summary>
    /// Get the currently support-accessed tenant ID, if any.
    /// </summary>
    Task<Guid?> GetSupportAccessTenantIdAsync(HttpContext context);

    /// <summary>
    /// Check if the current user has active support access.
    /// </summary>
    Task<bool> IsSupportAccessActiveAsync(HttpContext context);

    /// <summary>
    /// Get support access details for display (tenant name, slug, reason, expiry, etc.)
    /// </summary>
    Task<TenantSupportAccessInfo?> GetSupportAccessInfoAsync(HttpContext context);
}

public class TenantSupportAccessService(
    AuthDbContext db,
    IAuthorizationService authorizationService,
    ITenantSupportAccessStore store,
    ILogger<TenantSupportAccessService> logger,
    IAuditSink audit,
    ITenantSupportAccessMetrics metrics,
    Microsoft.Extensions.Options.IOptions<AuthOptions> authOptions) : ITenantSupportAccessService
{
    private const string SupportAccessSessionIdKey = "SupportAccessSessionId";

    private const int DefaultExpiryMinutes = 15;

    public async Task<bool> StartSupportAccessAsync(HttpContext context, ClaimsPrincipal user, Guid tenantId, string reason, int? expiryMinutes = null, string? ticketReference = null)
    {
        // Check feature flag: Tenant Support Access must be enabled
        var options = authOptions.Value;
        if (!options.EnableTenantSupportAccess)
        {
            logger.LogWarning("TenantSupportAccess is disabled via EnableTenantSupportAccess flag.");
            return false;
        }

        // Verify user is platform admin
        var isPlatformAdmin = (await authorizationService.AuthorizeAsync(user, "platform-admin")).Succeeded;
        if (!isPlatformAdmin)
        {
            return false;
        }

        // Get platform admin user ID
        var userIdClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var platformAdminUserId))
        {
            logger.LogWarning("Cannot start support access: invalid user ID claim");
            return false;
        }

        // Validate reason
        if (string.IsNullOrWhiteSpace(reason))
        {
            logger.LogWarning("Cannot start support access: reason is required");
            return false;
        }

        // Verify tenant exists and is active
        var tenant = await db.Tenants
            .Where(t => t.Id == tenantId && t.Status == TenantStatus.Active)
            .FirstOrDefaultAsync();

        if (tenant == null)
        {
            logger.LogWarning("Cannot start support access: tenant {TenantId} not found or inactive", tenantId);
            return false;
        }

        var platformAdminAccountId = Guid.TryParse(
            user.FindFirst(UserClaimTypes.UserAccountId)?.Value, out var parsedAccountId)
            ? parsedAccountId
            : (Guid?)null;

        var now = DateTimeOffset.UtcNow;
        var isRelational = db.Database.IsRelational();
        await using var tx = isRelational
            ? await db.Database.BeginTransactionAsync(context.RequestAborted).ConfigureAwait(false)
            : null;

        await ExpireStaleSupportAccessAsync(platformAdminUserId, platformAdminAccountId, now, context.RequestAborted)
            .ConfigureAwait(false);

        var hasActiveSession = await db.TenantSupportAccessSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(session => (session.PlatformAdminUserAccountId == platformAdminUserId
                                  || (platformAdminAccountId.HasValue && session.PlatformAdminUserAccountId == platformAdminAccountId.Value))
                && session.Status == SupportAccessStatus.Active
                && session.ExpiresAt > now);
        if (hasActiveSession)
        {
            logger.LogWarning(
                "Cannot start support access: platform admin {UserId} already has an active session",
                platformAdminUserId);
            return false;
        }

        // One elevated context at a time: real user impersonation and support access are mutually exclusive.
        var hasActiveImpersonation = await db.UserImpersonationSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(session => session.Status == UserImpersonationStatus.Active
                && session.ExpiresAt > now
                && (session.ActorUserId == platformAdminUserId
                    || session.ActorUserAccountId == platformAdminUserId
                    || (platformAdminAccountId.HasValue
                        && (session.ActorUserAccountId == platformAdminAccountId.Value
                            || session.ActorUserId == platformAdminAccountId.Value))));
        if (hasActiveImpersonation)
        {
            logger.LogWarning(
                "Cannot start support access: platform admin {UserId} has an active user impersonation session",
                platformAdminUserId);
            return false;
        }

        // Consent-based assistance is mutually exclusive with every other elevated context.
        var hasActiveAssistance = await db.UserAssistanceSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(session => session.Status == UserAssistanceStatus.Active
                && session.SessionExpiresAt > now
                && (session.HelperUserAccountId == platformAdminUserId
                    || session.HelperUserId == platformAdminUserId
                    || session.RequesterUserAccountId == platformAdminUserId
                    || session.RequesterUserId == platformAdminUserId
                    || (platformAdminAccountId.HasValue
                        && (session.HelperUserAccountId == platformAdminAccountId.Value
                            || session.RequesterUserAccountId == platformAdminAccountId.Value))));
        if (hasActiveAssistance)
        {
            logger.LogWarning(
                "Cannot start support access: platform admin {UserId} has an active user assistance session",
                platformAdminUserId);
            return false;
        }

        // Calculate expiry time
        var resolvedExpiryMinutes = expiryMinutes ?? DefaultExpiryMinutes;
        resolvedExpiryMinutes = Math.Clamp(resolvedExpiryMinutes, 1, 60);
        var expiresAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(resolvedExpiryMinutes);

        // Create durable session entity
        var session = new TenantSupportAccessSession
        {
            Id = GuidHelper.NewId(),
            PlatformAdminUserAccountId = platformAdminUserId,
            TenantId = tenantId,
            Mode = SupportAccessMode.ReadOnly,
            Status = SupportAccessStatus.Active,
            Reason = reason,
            TicketReference = ticketReference,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt
        };

        // Persist via store
        try
        {
            await store.CreateAsync(session);
            if (tx is not null)
            {
                await tx.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex,
                "Cannot start support access: platform admin {UserId} conflicted with an existing active session",
                platformAdminUserId);
            if (tx is not null)
            {
                await tx.RollbackAsync(context.RequestAborted).ConfigureAwait(false);
            }
            return false;
        }

        // Emit audit event
        var auditPayload = new
        {
            session_id = session.Id.ToString(),
            actor_id = platformAdminUserId.ToString(),
            tenant_id = tenantId.ToString(),
            reason = reason,
            ticket_reference = ticketReference ?? null,
            mode = "ReadOnly",
            expires_at = expiresAt.ToUniversalTime().ToString("O")
        };
        audit.Emit("tenant_support_access.started", auditPayload);

        // Record metrics
        metrics.TenantSupportAccessStarts.Add(1, new KeyValuePair<string, object?>("tenant_id", tenantId.ToString()));

        // Store only the session ID in ASP.NET session
        context.Session.SetString(SupportAccessSessionIdKey, session.Id.ToString());

        logger.LogInformation(
            "Platform admin {UserId} started support access for tenant {TenantId} (reason: {Reason}, session: {SessionId})",
            platformAdminUserId, tenantId, reason, session.Id);

        return true;
    }

    public async Task StopSupportAccessAsync(HttpContext context)
    {
        var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var currentUserId))
        {
            context.Session.Remove(SupportAccessSessionIdKey);
            return;
        }

        // Retrieve session ID from session
        var sessionIdStr = context.Session.GetString(SupportAccessSessionIdKey);
        if (string.IsNullOrEmpty(sessionIdStr))
        {
            return;
        }

        if (!Guid.TryParse(sessionIdStr, out var sessionId))
        {
            context.Session.Remove(SupportAccessSessionIdKey);
            return;
        }

        // Load the durable session directly from DB (we don't know tenant yet for store lookup)
        var existingSession = await db.TenantSupportAccessSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId
                && s.PlatformAdminUserAccountId == currentUserId);

        if (existingSession == null)
        {
            // Session not found in store; just clear the session key
            context.Session.Remove(SupportAccessSessionIdKey);
            return;
            }

        // Update session status to Ended
        existingSession.Status = SupportAccessStatus.Ended;
        existingSession.EndedAt = DateTimeOffset.UtcNow;
        existingSession.ConcurrencyToken = GuidHelper.NewId();

        await store.UpdateAsync(existingSession);

        // Emit audit event
        var auditPayload = new
        {
            session_id = sessionId.ToString(),
            actor_id = existingSession.PlatformAdminUserAccountId.ToString(),
            tenant_id = existingSession.TenantId.ToString(),
            reason = existingSession.Reason,
            duration_minutes = (int)(DateTimeOffset.UtcNow - existingSession.CreatedAt).TotalMinutes
        };
        audit.Emit("tenant_support_access.ended", auditPayload);

        // Record metrics: stop count and session duration histogram
        metrics.TenantSupportAccessStops.Add(1, new KeyValuePair<string, object?>("tenant_id", existingSession.TenantId.ToString()));
        metrics.TenantSupportAccessSessionDuration.Record(
            (double)(DateTimeOffset.UtcNow - existingSession.CreatedAt).TotalMilliseconds,
            new KeyValuePair<string, object?>("reason", existingSession.Reason));

        logger.LogInformation(
            "Platform admin ended support access session {SessionId} for tenant {TenantId}",
            sessionId, existingSession.TenantId);

        // Clear session
        context.Session.Remove(SupportAccessSessionIdKey);
    }

    public async Task<bool> RevokeSupportAccessAsync(
        ClaimsPrincipal revoker,
        Guid sessionId,
        string reason,
        HttpContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            return false;
        }

        if (!(await authorizationService.AuthorizeAsync(revoker, "platform-admin")).Succeeded)
        {
            return false;
        }

        var revokerIdClaim = revoker.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(revokerIdClaim, out var revokerId))
        {
            return false;
        }

        var session = await db.TenantSupportAccessSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == sessionId
                && candidate.Status == SupportAccessStatus.Active);
        if (session is null)
        {
            return false;
        }

        await store.RevokeAsync(sessionId, revokerId, reason.Trim());

        audit.Emit("tenant_support_access.revoked", new
        {
            session_id = sessionId.ToString(),
            actor_id = revokerId.ToString(),
            original_actor_id = session.PlatformAdminUserAccountId.ToString(),
            tenant_id = session.TenantId.ToString(),
            reason = reason.Trim()
        });
        metrics.TenantSupportAccessRevocations.Add(
            1,
            new KeyValuePair<string, object?>("tenant_id", session.TenantId.ToString()));

        if (context is not null
            && string.Equals(context.Session.GetString(SupportAccessSessionIdKey), sessionId.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            context.Session.Remove(SupportAccessSessionIdKey);
        }

        logger.LogWarning(
            "Platform admin {RevokerId} revoked support access session {SessionId} for tenant {TenantId}",
            revokerId, sessionId, session.TenantId);
        return true;
    }

    public async Task<Guid?> GetSupportAccessTenantIdAsync(HttpContext context)
    {
        var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var currentUserId))
        {
            return null;
        }

        var sessionIdStr = context.Session.GetString(SupportAccessSessionIdKey);
        if (string.IsNullOrEmpty(sessionIdStr))
        {
            return null;
        }

        var sessionId = Guid.TryParse(sessionIdStr, out var parsedId) ? parsedId : (Guid?)null;
        if (sessionId == null)
        {
            return null;
        }

        // Load the session directly from DB to get tenant ID
        var session = await db.TenantSupportAccessSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId
                && s.PlatformAdminUserAccountId == currentUserId
                && s.Status == SupportAccessStatus.Active
                && s.ExpiresAt > DateTimeOffset.UtcNow);

        if (session == null)
        {
            return null;
        }

        return session.TenantId;
    }

    public async Task<bool> IsSupportAccessActiveAsync(HttpContext context)
    {
        var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var currentUserId))
        {
            return false;
        }

        var sessionIdStr = context.Session.GetString(SupportAccessSessionIdKey);
        if (string.IsNullOrEmpty(sessionIdStr))
        {
            return false;
        }

        var sessionId = Guid.TryParse(sessionIdStr, out var parsedId) ? parsedId : (Guid?)null;
        if (sessionId == null)
        {
            return false;
        }

        var session = await db.TenantSupportAccessSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId
                && s.PlatformAdminUserAccountId == currentUserId);

        return session != null && session.Status == SupportAccessStatus.Active && session.ExpiresAt > DateTimeOffset.UtcNow;
    }

    public async Task<TenantSupportAccessInfo?> GetSupportAccessInfoAsync(HttpContext context)
    {
        var userIdClaim = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdClaim, out var currentUserId))
        {
            return null;
        }

        var sessionIdStr = context.Session.GetString(SupportAccessSessionIdKey);
        if (string.IsNullOrEmpty(sessionIdStr))
        {
            return null;
        }

        var sessionId = Guid.TryParse(sessionIdStr, out var parsedId) ? parsedId : (Guid?)null;
        if (sessionId == null)
        {
            return null;
        }

        // Load the durable session. D17: keyed by the caller's own session id + account; the banner is also
        // rendered on tenantless pages, where the lookup is explicitly cross-tenant.
        using var systemScope = db.BeginSystemScopeWhenTenantless();
        var session = await db.TenantSupportAccessSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId
                && s.PlatformAdminUserAccountId == currentUserId);

        if (session == null)
        {
            return null;
        }

        // Load tenant info for display
        var tenant = await db.Tenants
            .Where(t => t.Id == session.TenantId)
            .Select(t => new
            {
                t.Name,
                t.Slug,
                t.IssuerUri
            })
            .FirstOrDefaultAsync();

        if (tenant == null)
        {
            return null;
        }

        // Map to TenantSupportAccessInfo
        return new TenantSupportAccessInfo
        {
            SessionId = session.Id,
            TenantId = session.TenantId,
            TenantName = tenant.Name,
            TenantSlug = tenant.Slug,
            IssuerUri = tenant.IssuerUri,
            StartTime = session.CreatedAt,
            ExpiresAt = session.ExpiresAt,
            Reason = session.Reason,
            TicketReference = session.TicketReference,
            Status = session.Status
        };
    }

    private async Task ExpireStaleSupportAccessAsync(
        Guid platformAdminUserId,
        Guid? platformAdminAccountId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        using var scope = TenantFilterScope.BeginCrossTenantScope();
        var stale = await db.TenantSupportAccessSessions
            .IgnoreQueryFilters()
            .Where(s => s.Status == SupportAccessStatus.Active
                        && s.ExpiresAt <= now
                        && (s.PlatformAdminUserAccountId == platformAdminUserId
                            || (platformAdminAccountId.HasValue && s.PlatformAdminUserAccountId == platformAdminAccountId.Value)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (stale.Count == 0)
        {
            return;
        }

        foreach (var item in stale)
        {
            item.Status = SupportAccessStatus.Expired;
            item.EndedAt = now;
            item.ConcurrencyToken = GuidHelper.NewId();
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Information about the current support access session.
/// </summary>
public class TenantSupportAccessInfo
{
    public Guid SessionId { get; set; }
    public Guid TenantId { get; set; }
    public string TenantName { get; set; } = string.Empty;
    public string TenantSlug { get; set; } = string.Empty;
    public string IssuerUri { get; set; } = string.Empty;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? TicketReference { get; set; }
    public SupportAccessStatus Status { get; set; }

    public string Duration
    {
        get
        {
            var duration = DateTimeOffset.UtcNow - StartTime;
            if (duration.TotalMinutes < 1)
            {
                return "< 1 min";
            }
            else if (duration.TotalHours < 1)
            {
                return $"{(int)duration.TotalMinutes} min";
            }
            else
            {
                return $"{(int)duration.TotalHours}h {duration.Minutes}m";
            }
        }
    }

    public string RemainingTime
    {
        get
        {
            if (Status != SupportAccessStatus.Active)
            {
                return "Ended";
            }

            var remaining = ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining.TotalSeconds <= 0)
            {
                return "Expired";
            }

            var totalMinutes = (int)Math.Ceiling(remaining.TotalMinutes);
            var minutes = totalMinutes % 60;
            var hours = totalMinutes / 60;

            if (hours > 0)
            {
                return $"{hours}h {minutes}m";
            }
            else
            {
                return $"{minutes}m";
            }
        }
    }
}
