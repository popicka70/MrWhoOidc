using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services.Assistance;
using MrWhoOidc.Auth.Services.SupportAccess;
using MrWhoOidc.Auth.Services.Token;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Services;

namespace MrWhoOidc.WebAuth.Security.Admin;

/// <summary>
/// Authorization handler for tenant admin access.
/// Checks if the user has the tenant-admin role in the current tenant's default realm.
/// Platform admins must use support access to access tenant admin functions.
/// Supports per-endpoint operation kind enforcement for read-only support access.
/// Handles both TenantAdminRequirement (policy-level) and
/// TenantAdminOperationRequirement (per-endpoint operation kind).
/// </summary>
public sealed class TenantAdminAuthorizationHandler : AuthorizationHandler<IAuthorizationRequirement>
{
    private readonly AuthDbContext _db;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ITenantSwitchingService _tenantSwitchingService;
    private readonly IOptions<TenantAdminAuthOptions> _options;
    private readonly IOptions<PlatformAdminAuthOptions> _platformAdminOptions;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<TenantAdminAuthorizationHandler> _logger;
    private readonly IDefaultTenantContext _defaultTenantContext;
    private readonly ITenantSupportAccessStore _supportAccessStore;
    private readonly IAuditSink _audit;
    private readonly ITenantSupportAccessMetrics _metrics;

    public TenantAdminAuthorizationHandler(
        AuthDbContext db,
        ITenantAccessor tenantAccessor,
        ITenantSwitchingService tenantSwitchingService,
        IOptions<TenantAdminAuthOptions> options,
        IOptions<PlatformAdminAuthOptions> platformAdminOptions,
        IHttpContextAccessor httpContextAccessor,
        ILogger<TenantAdminAuthorizationHandler> logger,
        IDefaultTenantContext defaultTenantContext,
        ITenantSupportAccessStore supportAccessStore,
        IAuditSink audit,
        ITenantSupportAccessMetrics metrics)
    {
        _db = db;
        _tenantAccessor = tenantAccessor;
        _tenantSwitchingService = tenantSwitchingService;
        _options = options;
        _platformAdminOptions = platformAdminOptions;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _defaultTenantContext = defaultTenantContext;
        _supportAccessStore = supportAccessStore;
        _audit = audit;
        _metrics = metrics;
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        IAuthorizationRequirement requirement)
    {
        // This handler is registered for IAuthorizationRequirement, so it is offered every requirement of every
        // policy. Only the tenant-admin requirements are its business: succeeding anything else let a tenant admin
        // satisfy "platform-admin", "admin" and any role requirement.
        if (requirement is not (TenantAdminRequirement or TenantAdminOperationRequirement))
        {
            return;
        }

        // Impersonation bearer tokens must never elevate tenant-admin APIs.
        if (context.User?.FindFirst(TargetSessionOverlayResolver.ImpersonationIdClaim) is not null)
        {
            return;
        }

        // Get user ID from claims
        var sub = context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(sub, out var userId))
        {
            _logger.LogDebug("[TenantAdminAuth] No valid user ID claim found");
            return;
        }

        var httpContext = _httpContextAccessor.HttpContext;
        var requestPath = httpContext?.Request.Path.Value;
        _logger.LogInformation("[TenantAdminAuth] Evaluating user {UserId} for path {Path}", userId, requestPath);

        var operationKind = ResolveOperationKind(requirement, httpContext);
        _logger.LogDebug("[TenantAdminAuth] Operation requirement: {Kind}", operationKind);

        // Consent-based assistance: the overlay subject is the requester, but the helper only receives the
        // effective role set (full target or requester/helper intersection). Never fall back to the requester's
        // DB role assignments, and enforce read-only mode on every write operation.
        var assistanceSessionId = context.User.FindFirst(UserAssistanceClaimTypes.SessionId)?.Value;
        var assistanceId = context.User.FindFirst(UserAssistanceConstants.AssistanceId)?.Value;
        if (!string.IsNullOrWhiteSpace(assistanceSessionId) || !string.IsNullOrWhiteSpace(assistanceId))
        {
            var mode = context.User.FindFirst(UserAssistanceClaimTypes.Mode)?.Value
                       ?? context.User.FindFirst(UserAssistanceConstants.AssistanceMode)?.Value;
            if (string.Equals(mode, UserAssistanceClaimTypes.ReadOnlyMode, StringComparison.Ordinal)
                && operationKind != TenantAdminOperationKind.Read)
            {
                _logger.LogWarning(
                    "[TenantAdminAuth] DENIED - read-only assistance cannot perform {Kind} operation",
                    operationKind);
                return;
            }

            var effectiveRoleIdsJson = context.User.FindFirst(UserAssistanceClaimTypes.EffectiveRoleIds)?.Value;
            var effectiveRoleIds = UserAssistanceRoleResolver.ParseRoleIds(effectiveRoleIdsJson);
            if (effectiveRoleIds.Count == 0)
            {
                _logger.LogWarning("[TenantAdminAuth] DENIED - assistance overlay has no effective role ids");
                return;
            }

            var assistanceTenantId = GetEffectiveTenantId();
            if (assistanceTenantId is null)
            {
                _logger.LogWarning("[TenantAdminAuth] DENIED - no tenant context for assistance overlay");
                return;
            }

            var assistanceRoleName = _options.Value.TenantAdminRoleName;
            var assistanceRealmName = _options.Value.RealmName;
            var assistanceRoleId = await _db.Roles.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(r => r.TenantId == assistanceTenantId.Value
                            && r.Name == assistanceRoleName
                            && r.IsActive)
                .Join(_db.Realms.AsNoTracking().IgnoreQueryFilters(),
                    r => r.RealmId, rl => rl.Id,
                    (r, rl) => new { r.Id, rl.Name, rl.TenantId })
                .Where(x => x.TenantId == assistanceTenantId.Value && x.Name == assistanceRealmName)
                .Select(x => (Guid?)x.Id)
                .FirstOrDefaultAsync()
                .ConfigureAwait(false);

            if (assistanceRoleId is { } roleId && effectiveRoleIds.Contains(roleId))
            {
                _logger.LogDebug(
                    "[TenantAdminAuth] GRANTED via effective assistance role {RoleId}",
                    roleId);
                context.Succeed(requirement);
            }
            else
            {
                _logger.LogWarning(
                    "[TenantAdminAuth] DENIED - effective assistance role set does not include {Role}",
                    assistanceRoleName);
            }

            return;
        }

        // Helper: Get effective tenant ID (middleware-resolved or session fallback)
        Guid? GetEffectiveTenantId()
        {
            var tid = _tenantAccessor.CurrentTenant?.TenantId;
            _logger.LogInformation("[TenantAdminAuth] Middleware tenant: {MiddlewareTenant}", tid?.ToString() ?? "(null)");

            if (tid == null && httpContext != null)
            {
                var sessionAvailable = httpContext.Session != null;
                var hasSessionCookie = httpContext.Request.Cookies.ContainsKey("__Host-mrwhooidc-session");
                _logger.LogInformation("[TenantAdminAuth] Session available: {SessionAvailable}, HasSessionCookie: {HasCookie}", sessionAvailable, hasSessionCookie);

                tid = _tenantSwitchingService.GetPreferredTenantId(httpContext);
                _logger.LogInformation("[TenantAdminAuth] Session tenant: {SessionTenant}", tid?.ToString() ?? "(null)");
            }
            return tid;
        }

        // Check for an active support session
        var supportAccessSessionIdStr = httpContext?.Session != null
            ? httpContext.Session.GetString("SupportAccessSessionId")
            : null;

        if (!string.IsNullOrEmpty(supportAccessSessionIdStr) && Guid.TryParse(supportAccessSessionIdStr, out var sessionId))
        {
            // Load the durable session and verify tenant association
            var currentTenantId = GetEffectiveTenantId();
            _logger.LogDebug("[TenantAdminAuth] Support access check - SessionId: {SessionId}, CurrentTenant: {Current}", sessionId, currentTenantId);

            var session = await _supportAccessStore.GetByIdAsync(sessionId, currentTenantId ?? Guid.Empty)
                .ConfigureAwait(false);

            if (session is null)
            {
                var validationPayload = new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "session_not_found",
                    path = requestPath ?? "(unknown)"
                };
                _audit.Emit("tenant_support_access.validation_failed", validationPayload);
                _metrics.TenantSupportAccessValidationFailures.Add(1, new KeyValuePair<string, object?>("reason", "session_not_found"));
                _logger.LogWarning("[TenantAdminAuth] DENIED - Support access session {SessionId} not found for tenant {CurrentTenantId}", sessionId, currentTenantId);
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            if (session.PlatformAdminUserAccountId != userId)
            {
                _audit.Emit("tenant_support_access.validation_failed", new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "actor_mismatch",
                    path = requestPath ?? "(unknown)"
                });
                _metrics.TenantSupportAccessValidationFailures.Add(
                    1,
                    new KeyValuePair<string, object?>("reason", "actor_mismatch"));
                _logger.LogWarning(
                    "[TenantAdminAuth] DENIED - Support session {SessionId} belongs to a different actor",
                    sessionId);
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            // Re-verify that the actor still possesses the platform-admin role
            // Perform a DB query against UserRealmRoleAssignments for the platform realm
            var platformRealmName = _platformAdminOptions.Value.RealmName;
            var platformAdminRoleName = _platformAdminOptions.Value.PlatformAdminRoleName;
            var platformTenantId = await _defaultTenantContext.GetDefaultTenantIdAsync()
                .ConfigureAwait(false);

            if (platformTenantId is null)
            {
                _logger.LogWarning("[TenantAdminAuth] DENIED - Cannot determine platform tenant ID");
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            // The request runs in the target tenant, whose query filters hide the platform tenant's role assignments,
            // roles and realms; the predicates below pin the platform tenant explicitly, so bypass the filters here.
            var hasPlatformAdminRole = await _db.UserRealmRoleAssignments.AsNoTracking().IgnoreQueryFilters()
                .Join(_db.Roles.IgnoreQueryFilters(), a => a.RoleId, r => r.Id, (a, r) => new { a, r })
                .Join(_db.Realms.IgnoreQueryFilters(), ar => ar.r.RealmId, rl => rl.Id, (ar, rl) => new { ar.a, ar.r, rl })
                .AnyAsync(x => x.a.UserId == userId
                            && x.a.IsActive
                            && x.a.RealmId == x.rl.Id
                            && x.r.IsActive
                            && x.r.Name == platformAdminRoleName
                            && x.r.TenantId == platformTenantId.Value
                            && x.rl.TenantId == platformTenantId.Value
                            && x.rl.Name == platformRealmName);

            if (!hasPlatformAdminRole)
            {
                var validationPayload = new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "platform_admin_role_missing",
                    path = requestPath ?? "(unknown)"
                };
                _audit.Emit("tenant_support_access.validation_failed", validationPayload);
                _metrics.TenantSupportAccessValidationFailures.Add(1, new KeyValuePair<string, object?>("reason", "platform_admin_role_missing"));
                _logger.LogWarning("[TenantAdminAuth] DENIED - Actor no longer has platform-admin role");
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            // Verify target tenant is active
            var tenant = await _db.Tenants
                .FirstOrDefaultAsync(t => t.Id == currentTenantId)
                .ConfigureAwait(false);

            if (tenant is null || tenant.Status != TenantStatus.Active)
            {
                var validationPayload = new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "tenant_inactive",
                    path = requestPath ?? "(unknown)"
                };
                _audit.Emit("tenant_support_access.validation_failed", validationPayload);
                _metrics.TenantSupportAccessValidationFailures.Add(1, new KeyValuePair<string, object?>("reason", "tenant_inactive"));
                _logger.LogWarning("[TenantAdminAuth] DENIED - Target tenant {TenantId} not found or inactive", currentTenantId);
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            // Check session status and expiration
            if (session.Status != SupportAccessStatus.Active)
            {
                var validationPayload = new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "session_not_active",
                    status = session.Status.ToString(),
                    path = requestPath ?? "(unknown)"
                };
                _audit.Emit("tenant_support_access.validation_failed", validationPayload);
                _metrics.TenantSupportAccessValidationFailures.Add(1, new KeyValuePair<string, object?>("reason", "session_not_active"));
                _logger.LogWarning("[TenantAdminAuth] DENIED - Support session {SessionId} is not active (status: {Status})",
                    sessionId, session.Status);
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (session.ExpiresAt <= now)
            {
                var validationPayload = new
                {
                    session_id = sessionId.ToString(),
                    actor_id = userId.ToString(),
                    tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                    reason = "session_expired",
                    expires_at = session.ExpiresAt.ToUniversalTime().ToString("O"),
                    path = requestPath ?? "(unknown)"
                };
                _audit.Emit("tenant_support_access.validation_failed", validationPayload);
                _metrics.TenantSupportAccessValidationFailures.Add(1, new KeyValuePair<string, object?>("reason", "session_expired"));
                _logger.LogWarning("[TenantAdminAuth] DENIED - Support session {SessionId} has expired", sessionId);
                httpContext?.Session?.Remove("SupportAccessSessionId");
                return;
            }

            // Check if the operation kind is allowed by the session mode
            if (session.Mode == SupportAccessMode.ReadOnly)
            {
                // ReadOnly mode - only plain Read operations are allowed. Fail closed: writes, security-sensitive
                // writes and security-sensitive reads (secret inventories, exports) are all denied.
                if (operationKind != TenantAdminOperationKind.Read)
                {
                    _logger.LogWarning("[TenantAdminAuth] DENIED - ReadOnly support session cannot perform {Kind} operation",
                        operationKind);
                    var deniedPayload = new
                    {
                        session_id = sessionId.ToString(),
                        actor_id = userId.ToString(),
                        tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                        operation_kind = operationKind.ToString(),
                        reason = operationKind == TenantAdminOperationKind.SecuritySensitiveRead
                            ? "sensitive_read_denied_readonly"
                            : "write_denied_readonly",
                        path = requestPath ?? "(unknown)"
                    };
                    _audit.Emit("tenant_support_access.write_denied", deniedPayload);
                    _metrics.TenantSupportAccessWriteDenials.Add(1, new KeyValuePair<string, object?>("operation_kind", operationKind.ToString()));
                    return;
                }
            }

            // All checks passed - grant access via support session
            var usedPayload = new
            {
                session_id = sessionId.ToString(),
                actor_id = userId.ToString(),
                tenant_id = currentTenantId?.ToString() ?? "(unknown)",
                operation_kind = operationKind?.ToString() ?? "none",
                path = requestPath ?? "(unknown)"
            };
            _audit.Emit("tenant_support_access.used", usedPayload);
            _metrics.TenantSupportAccessUses.Add(1, new KeyValuePair<string, object?>("tenant_id", currentTenantId?.ToString() ?? "(unknown)"));
            _logger.LogDebug("[TenantAdminAuth] GRANTED via support access for session {SessionId}", sessionId);
            context.Succeed(requirement);
            return;
        }

        // No support session active - fall back to normal tenant-admin role check
        // All operation kinds are granted for regular tenant admins
        var tenantId = GetEffectiveTenantId();

        if (tenantId == null)
        {
            _logger.LogWarning("[TenantAdminAuth] DENIED - No tenant context available for user {UserId}, path {Path}", userId, requestPath);
            return;
        }

        var realmName = _options.Value.RealmName;
        var roleName = _options.Value.TenantAdminRoleName;

        _logger.LogDebug("[TenantAdminAuth] Checking role {Role} in realm {Realm} for tenant {TenantId}", roleName, realmName, tenantId);

        // D17: the effective tenant may come from the session (no request tenant on /platform-admin, /notfound);
        // the query pins it explicitly (rl.TenantId), so the fail-closed tenant filter is bypassed.
        var hasRole = await _db.UserRealmRoleAssignments.AsNoTracking()
            .IgnoreQueryFilters()
            .Join(_db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { a, r })
            .Join(_db.Realms, ar => ar.r.RealmId, rl => rl.Id, (ar, rl) => new { ar.a, ar.r, rl })
            .AnyAsync(x => x.a.UserId == userId
                            && x.a.IsActive
                            && x.r.IsActive
                            && x.r.Name == roleName
                            && x.rl.TenantId == tenantId
                            && x.rl.Name == realmName);

        if (hasRole)
        {
            _logger.LogDebug("[TenantAdminAuth] GRANTED via role assignment for user {UserId}", userId);
            context.Succeed(requirement);
        }
        else
        {
            _logger.LogDebug("[TenantAdminAuth] DENIED - user {UserId} lacks role {Role} in tenant {TenantId}", userId, roleName, tenantId);
        }
    }

    internal static TenantAdminOperationKind? ResolveOperationKind(
        IAuthorizationRequirement requirement,
        HttpContext? httpContext)
    {
        if (requirement is TenantAdminOperationRequirement operationRequirement)
        {
            return operationRequirement.Kind;
        }

        if (requirement is not TenantAdminRequirement)
        {
            return null;
        }

        if (httpContext is null)
        {
            return TenantAdminOperationKind.Write;
        }

        var method = httpContext.Request.Method;
        return HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
                ? TenantAdminOperationKind.Read
                : TenantAdminOperationKind.Write;
    }
}
