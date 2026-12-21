using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using MrWhoOidc.WebAuth.Infrastructure.Health;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.WebAuth.Admin.Api;
using MrWhoOidc.WebAuth.Admin.Dto;
using MrWhoOidc.WebAuth.Admin.Helpers;
using MrWhoOidc.WebAuth.Background;
using MrWhoOidc.WebAuth.Handlers;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Settings;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Security;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.WebAuth.Services;
using MrWhoOidc.WebAuth.Security.Admin;

namespace MrWhoOidc.WebAuth.Infrastructure.EndpointMapping;

/// <summary>
/// Maps admin management REST APIs (providers, claim mappings, provider keys, client-provider mappings,
/// client JWKS management, back-channel logout outbox controls) plus the lightweight backchannel health endpoint.
/// Extracted from Program.cs to shrink composition root. Behavior preserved verbatim.
/// </summary>
public static class AdminApiEndpointMappingExtensions
{
    /// <summary>
    /// Attaches a TenantAdminOperationRequirement to the route, specifying the operation kind.
    /// This enables read-only enforcement for support access sessions.
    /// </summary>
    private static RouteHandlerBuilder WithOperation(this RouteHandlerBuilder routes, TenantAdminOperationKind kind)
    {
        routes.AttachRequirement(new TenantAdminOperationRequirement { Kind = kind });
        return routes;
    }

    /// <summary>
    /// Attaches a TenantAdminOperationRequirement to a RouteGroupBuilder.
    /// </summary>
    private static RouteGroupBuilder WithOperation(this RouteGroupBuilder routes, TenantAdminOperationKind kind)
    {
        routes.AttachRequirement(new TenantAdminOperationRequirement { Kind = kind });
        return routes;
    }

    /// <summary>
    /// Attaches an IAuthorizationRequirement to a route handler builder.
    /// </summary>
    private static RouteHandlerBuilder AttachRequirement(this RouteHandlerBuilder routes, IAuthorizationRequirement requirement)
    {
        routes.WithMetadata(requirement);
        return routes;
    }

    /// <summary>
    /// Attaches an IAuthorizationRequirement to a RouteGroupBuilder.
    /// </summary>
    private static RouteGroupBuilder AttachRequirement(this RouteGroupBuilder routes, IAuthorizationRequirement requirement)
    {
        routes.WithMetadata(requirement);
        return routes;
    }

    public static void MapMrWhoAdminApiEndpoints(this WebApplication app)
    {
        // Admin Management APIs (tenant-admin, ProblemDetails on errors)
        // M-CSRF: every unsafe method on the admin API is antiforgery protected. A bearer-authenticated
        // client (the CLI, the MCP server) is exempt; a cookie-authenticated request must carry the token.
        var admin = app.MapGroup("/admin/api").RequireAuthorization("tenant-admin").RequireRateLimiting("rl-admin")
            .RequireCookieAntiforgeryForUnsafeMethods();

        // Multi-tenant admin API routes for tenant-aware endpoints
        var tenantAdmin = app.MapGroup("/t/{slug}/admin/api").RequireAuthorization("tenant-admin").RequireRateLimiting("rl-admin")
            .RequireCookieAntiforgeryForUnsafeMethods();

        // Friendly entry points for the admin UI.
        app.MapGet("/admin", static () => Results.Redirect("/admin/clients", permanent: false));
        app.MapGet("/t/{slug}/admin", static (string slug) => Results.Redirect($"/t/{slug}/admin/clients", permanent: false));

        // Client Secrets Management (Phase 2: Secret Rotation)
        MapClientSecretsEndpoints(admin);
        MapClientSecretsEndpoints(tenantAdmin);

        // Tenant Icon Endpoints (mapped to both admin groups)
        MapTenantIconEndpoints(admin);
        MapTenantIconEndpoints(tenantAdmin);

        // Resource listing endpoints (tenant-scoped and platform-wide)
        MapTenantResourceListEndpoints(admin);
        MapTenantResourceListEndpoints(tenantAdmin);

        // Realm CRUD
        MapRealmEndpoints(admin);
        MapRealmEndpoints(tenantAdmin);

        // Client single-get, create, delete
        MapClientMutationEndpoints(admin);
        MapClientMutationEndpoints(tenantAdmin);

        // Scope create, update, delete
        MapScopeMutationEndpoints(admin);
        MapScopeMutationEndpoints(tenantAdmin);

        // User admin: list, get, create, update, delete
        MapUserAdminEndpoints(admin);
        MapUserAdminEndpoints(tenantAdmin);

        // Tenant invitations
        MapInvitationEndpoints(admin);
        MapInvitationEndpoints(tenantAdmin);

        // Tenant registration settings
        MapRegistrationSettingsEndpoints(admin);
        MapRegistrationSettingsEndpoints(tenantAdmin);

        // Client update
        MapClientUpdateEndpoints(admin);
        MapClientUpdateEndpoints(tenantAdmin);

        // User update
        MapUserUpdateEndpoints(admin);
        MapUserUpdateEndpoints(tenantAdmin);

        // Role CRUD
        MapRoleEndpoints(admin);
        MapRoleEndpoints(tenantAdmin);

        // User ↔ Role assignments
        MapUserRoleEndpoints(admin);
        MapUserRoleEndpoints(tenantAdmin);

        // User ↔ Client assignments
        MapUserClientEndpoints(admin);
        MapUserClientEndpoints(tenantAdmin);

        // OP sessions (F1): the sessions of a user, and the revocation of one of them.
        MapUserSessionEndpoints(admin);
        MapUserSessionEndpoints(tenantAdmin);

        // Client ↔ Scope management
        MapClientScopeEndpoints(admin);
        MapClientScopeEndpoints(tenantAdmin);

        // Provider endpoints (CRUD, claim-mappings, provider-keys, client↔provider mappings, client JWKS)
        ProviderAndBclEndpoints.MapProviderEndpoints(admin);
        ProviderAndBclEndpoints.MapProviderEndpoints(tenantAdmin);

        // BCL outbox admin endpoints
        // /admin/api is guarded by the tenant-admin policy, so it must stay tenant-scoped like /t/{slug}/admin/api.
        ProviderAndBclEndpoints.MapBclOutboxEndpoints(admin, isPlatformAdmin: false);
        ProviderAndBclEndpoints.MapBclOutboxEndpoints(tenantAdmin, isPlatformAdmin: false);

        // Domain claim verification
        MapDomainClaimEndpoints(admin);
        MapDomainClaimEndpoints(tenantAdmin);

        app.MapGet("/version", static (HttpContext http, IHostEnvironment env) =>
        {
            RuntimeVersionMetadata.ApplyResponseHeaders(http.Response);
            RuntimeVersionMetadata.ApplyNoStoreHeaders(http.Response);

            return Results.Ok(RuntimeVersionMetadata.CreatePayload(env.EnvironmentName));
        }).WithName("RuntimeVersion");

        // Liveness: the process is up and serving requests. Deliberately touches no dependency
        // (database, shared state) so a dependency outage does not make the orchestrator restart healthy pods.
        app.MapGet("/health", static (HttpContext http, IHostEnvironment env) =>
        {
            RuntimeVersionMetadata.ApplyResponseHeaders(http.Response);
            RuntimeVersionMetadata.ApplyNoStoreHeaders(http.Response);

            return Results.Ok(new
            {
                status = "healthy",
                runtime = RuntimeVersionMetadata.CreatePayload(env.EnvironmentName),
                checks = new
                {
                    ready = "/health/ready",
                    issuer = "/health/issuer",
                    globalAuth = "/health/global-auth",
                    clientSecrets = "/health/client-secrets",
                    backchannel = "/health/backchannel",
                    forwardedHeaders = "/health/forwarded-headers"
                }
            });
        }).WithName("RootHealth");

        // Readiness: database reachable with no pending migrations, plus Redis when the Redis provider is selected.
        // Anonymous for probes, so the body carries only the overall status (no check names or errors).
        app.MapGet("/health/ready", static async (HttpContext http, HealthCheckService health, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            RuntimeVersionMetadata.ApplyNoStoreHeaders(http.Response);

            HealthReport report;
            try
            {
                report = await health.CheckHealthAsync(r => r.Tags.Contains(ReadinessTags.Ready), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger("ReadinessHealth").LogError(ex, "Readiness probe failed.");
                return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (report.Status == HealthStatus.Healthy)
            {
                return Results.Ok(new { status = "healthy" });
            }

            var logger = loggerFactory.CreateLogger("ReadinessHealth");
            foreach (var (name, entry) in report.Entries.Where(e => e.Value.Status != HealthStatus.Healthy))
            {
                logger.LogWarning(entry.Exception, "Readiness check {Check} reported {Status}: {Description}", name, entry.Status, entry.Description);
            }

            return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).WithName("ReadinessHealth")
            .AllowAnonymous();

        // Lightweight health endpoint for BCL dispatcher
        app.MapGet("/health/backchannel", async (AuthDbContext db, BackchannelRuntimeState state, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var backlog = await db.BackchannelLogoutNotifications
                .AsNoTracking()
                .LongCountAsync(n => n.Status == "pending" && (n.NextAttemptAt == null || n.NextAttemptAt <= now), ct);
            var openCircuits = state.Circuits
                .Where(kv => kv.Value.OpenUntil is not null && kv.Value.OpenUntil > DateTimeOffset.UtcNow)
                .Select(kv => new { clientId = kv.Key, kv.Value.Failures, kv.Value.OpenUntil })
                .OrderByDescending(x => x.Failures)
                .Take(20)
                .ToList();
            return Results.Ok(new { enabled = state.EmissionEnabled, backlog, openCircuits });
        }).WithName("BackchannelHealth")
            // Operator diagnostics: client and tenant ids, account statistics, proxy trust. Only /health stays anonymous.
            .RequireAuthorization("platform-admin")
            .RequireRateLimiting("rl-admin");

        // Client secret health endpoint
        app.MapGet("/health/client-secrets", async (AuthDbContext db, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var degradedThreshold = now.AddDays(3); // Degraded if secrets expire within 3 days
            var warningThreshold = now.AddDays(7);   // Warning if secrets expire within 7 days

            // Check for clients with all secrets expired
            var criticalClients = await db.Clients
                .AsNoTracking()
                .Where(c => c.ClientSecrets.Any() && !c.ClientSecrets.Any(s =>
                    s.ActivatedAtUtc != null
                    && s.RevokedAtUtc == null
                    && (s.ExpiresAtUtc == null || s.ExpiresAtUtc > now)))
                .Select(c => new { clientId = c.ClientId, tenantId = c.TenantId })
                .ToListAsync(ct);

            // Check for secrets expiring soon
            var degradedSecrets = await db.ClientSecrets
                .AsNoTracking()
                .Include(s => s.Client)
                .Where(s => s.ActivatedAtUtc != null
                         && s.RevokedAtUtc == null
                         && s.ExpiresAtUtc != null
                         && s.ExpiresAtUtc > now
                         && s.ExpiresAtUtc <= degradedThreshold)
                .ToListAsync(ct);

            var warningSecrets = await db.ClientSecrets
                .AsNoTracking()
                .Include(s => s.Client)
                .Where(s => s.ActivatedAtUtc != null
                         && s.RevokedAtUtc == null
                         && s.ExpiresAtUtc != null
                         && s.ExpiresAtUtc > degradedThreshold
                         && s.ExpiresAtUtc <= warningThreshold)
                .ToListAsync(ct);

            var status = criticalClients.Count > 0 ? "unhealthy"
                       : degradedSecrets.Count > 0 ? "degraded"
                       : "healthy";

            var response = new
            {
                status,
                criticalClients = criticalClients.Count,
                degradedSecrets = degradedSecrets.Count,
                warningSecrets = warningSecrets.Count,
                details = new
                {
                    clientsWithoutActiveSecrets = criticalClients,
                    secretsExpiringWithin3Days = degradedSecrets.Select(s => new
                    {
                        clientId = s.Client.ClientId,
                        secretId = s.Id,
                        description = s.Description,
                        expiresAt = s.ExpiresAtUtc,
                        daysRemaining = (s.ExpiresAtUtc!.Value - now).TotalDays
                    }),
                    secretsExpiringWithin7Days = warningSecrets.Select(s => new
                    {
                        clientId = s.Client.ClientId,
                        secretId = s.Id,
                        description = s.Description,
                        expiresAt = s.ExpiresAtUtc,
                        daysRemaining = (s.ExpiresAtUtc!.Value - now).TotalDays
                    })
                }
            };

            return status == "unhealthy" ? Results.Problem(
                statusCode: 503,
                title: "Unhealthy",
                detail: $"{criticalClients.Count} client(s) have no active secrets",
                instance: "/health/client-secrets")
                : Results.Ok(response);
        }).WithName("ClientSecretHealth")
            // Operator diagnostics: client and tenant ids, account statistics, proxy trust. Only /health stays anonymous.
            .RequireAuthorization("platform-admin")
            .RequireRateLimiting("rl-admin");

        // Global authentication health endpoint
        app.MapGet("/health/global-auth", async (AuthDbContext db, CancellationToken ct) =>
        {
            // Check UserAccount table is accessible and has accounts
            var totalAccounts = await db.UserAccounts.AsNoTracking().LongCountAsync(ct);
            var accountsWithPassword = await db.UserAccounts.AsNoTracking()
                .LongCountAsync(a => a.PasswordHash != null && a.PasswordHash != "", ct);
            var accountsWithMfa = await db.UserAccounts.AsNoTracking()
                .LongCountAsync(a => a.TotpEnabled, ct);
            var lockedAccounts = await db.UserAccounts.AsNoTracking()
                .LongCountAsync(a => a.LockedOutUntil != null && a.LockedOutUntil > DateTimeOffset.UtcNow, ct);

            // Determine status
            var status = totalAccounts == 0 ? "degraded" : "healthy";

            return Results.Ok(new
            {
                status,
                totalAccounts,
                accountsWithPassword,
                accountsWithMfa,
                currentlyLockedOut = lockedAccounts,
                migrationProgress = totalAccounts > 0
                    ? Math.Round(100.0 * accountsWithPassword / totalAccounts, 2)
                    : 0.0
            });
        }).WithName("GlobalAuthHealth")
            // Operator diagnostics: client and tenant ids, account statistics, proxy trust. Only /health stays anonymous.
            .RequireAuthorization("platform-admin")
            .RequireRateLimiting("rl-admin");

        // OIDC issuer configuration health endpoint
        app.MapGet("/health/issuer", (Microsoft.Extensions.Options.IOptions<OidcOptions> oidcOptions, IWebHostEnvironment env) =>
        {
            static (bool ok, string? problem) ValidateAbsoluteHttps(string? value, bool requireHttps)
            {
                if (string.IsNullOrWhiteSpace(value)) return (false, "missing");
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return (false, "not_absolute_uri");
                if (!string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query)) return (false, "must_not_include_query_or_fragment");
                if (requireHttps && !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return (false, "must_use_https");
                return (true, null);
            }

            var requireHttps = !env.IsDevelopment();

            var issuer = string.IsNullOrWhiteSpace(oidcOptions.Value.Issuer) ? null : oidcOptions.Value.Issuer.TrimEnd('/');
            var publicBaseUrl = string.IsNullOrWhiteSpace(oidcOptions.Value.PublicBaseUrl) ? null : oidcOptions.Value.PublicBaseUrl.TrimEnd('/');

            var hasExplicit = issuer is not null || publicBaseUrl is not null;

            var issuerCheck = ValidateAbsoluteHttps(issuer, requireHttps);
            var baseCheck = ValidateAbsoluteHttps(publicBaseUrl, requireHttps);

            // In production-like environments we expect an explicit public base to avoid Host/proxy ambiguity.
            if (!env.IsDevelopment() && !hasExplicit)
            {
                return Results.Problem(
                    statusCode: 503,
                    title: "Unhealthy",
                    detail: "Neither Oidc:Issuer nor Oidc:PublicBaseUrl is configured. Set one explicitly for correct issuer and endpoint URLs behind proxies.",
                    instance: "/health/issuer");
            }

            // Validate any configured values.
            if (issuer is not null && !issuerCheck.ok)
            {
                return Results.Problem(
                    statusCode: 503,
                    title: "Unhealthy",
                    detail: $"Oidc:Issuer is invalid ({issuerCheck.problem}).",
                    instance: "/health/issuer");
            }
            if (publicBaseUrl is not null && !baseCheck.ok)
            {
                return Results.Problem(
                    statusCode: 503,
                    title: "Unhealthy",
                    detail: $"Oidc:PublicBaseUrl is invalid ({baseCheck.problem}).",
                    instance: "/health/issuer");
            }

            return Results.Ok(new
            {
                status = hasExplicit ? "healthy" : "degraded",
                environment = env.EnvironmentName,
                requireHttps,
                issuer,
                publicBaseUrl
            });
        }).WithName("IssuerHealth");

        // Forwarded headers configuration health endpoint
        app.MapGet("/health/forwarded-headers", (
            HttpContext http,
            IConfiguration configuration,
            Microsoft.Extensions.Options.IOptions<OidcOptions> oidcOptions,
            IWebHostEnvironment env) =>
        {
            static string? GetHost(string? url)
            {
                if (string.IsNullOrWhiteSpace(url)) return null;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
                return string.IsNullOrWhiteSpace(uri.Host) ? null : uri.Host;
            }

            static int CountForwardedForEntries(string? headerValue)
            {
                if (string.IsNullOrWhiteSpace(headerValue)) return 0;
                return headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
            }

            var forwardedEnabled = configuration.GetValue<bool?>("ForwardedHeaders:Enabled") ?? true;
            var requireHeaderSymmetry = configuration.GetValue<bool?>("ForwardedHeaders:RequireHeaderSymmetry") ?? false;
            var forwardLimit = configuration.GetValue<int?>("ForwardedHeaders:ForwardLimit") ?? 1;
            var unsafeTrustAll = configuration.GetValue<bool>("ForwardedHeaders:UnsafeTrustAll")
                                 || configuration.GetValue<bool>("Testing:UnsafeTrustAllForwardedHeaders");
            var enforceHostAllowList = configuration.GetValue<bool>("ForwardedHeaders:EnforceHostAllowList");

            var configuredAllowedHosts = configuration.GetSection("ForwardedHeaders:AllowedHosts").Get<string[]>() ?? Array.Empty<string>();
            var allowedHosts = configuredAllowedHosts
                .Select(static x => x?.Trim())
                .Where(static x => !string.IsNullOrWhiteSpace(x))
                .Select(static x => x!)
                .ToArray();

            var canonicalHost = GetHost(oidcOptions.Value.PublicBaseUrl) ?? GetHost(oidcOptions.Value.Issuer);
            if (allowedHosts.Length == 0 && !string.IsNullOrWhiteSpace(canonicalHost))
            {
                allowedHosts = [canonicalHost];
            }

            var knownProxyCount = (configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>())
                .Count(static x => !string.IsNullOrWhiteSpace(x));
            var knownNetworkCount = (configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? Array.Empty<string>())
                .Count(static x => !string.IsNullOrWhiteSpace(x));

            var xff = http.Request.Headers["X-Forwarded-For"].ToString();
            var xfp = http.Request.Headers["X-Forwarded-Proto"].ToString();
            var xfh = http.Request.Headers["X-Forwarded-Host"].ToString();

            var requireProxyTrustConfig = !env.IsDevelopment() && forwardedEnabled;
            var hasProxyTrustConfig = unsafeTrustAll || knownProxyCount > 0 || knownNetworkCount > 0;
            var hasHostAllowList = allowedHosts.Length > 0;

            var status = "healthy";
            if (requireProxyTrustConfig && !hasProxyTrustConfig)
            {
                status = "degraded";
            }
            if (!env.IsDevelopment() && enforceHostAllowList && !hasHostAllowList)
            {
                status = "degraded";
            }

            return Results.Ok(new
            {
                status,
                environment = env.EnvironmentName,
                forwardedEnabled,
                requireHeaderSymmetry,
                forwardLimit,
                unsafeTrustAll,
                enforceHostAllowList,
                allowedHosts,
                knownProxies = knownProxyCount,
                knownNetworks = knownNetworkCount,
                canonicalHost,
                request = new
                {
                    scheme = http.Request.Scheme,
                    host = http.Request.Host.Value,
                    hasXForwardedFor = !string.IsNullOrWhiteSpace(xff),
                    xForwardedForCount = CountForwardedForEntries(xff),
                    hasXForwardedProto = !string.IsNullOrWhiteSpace(xfp),
                    xForwardedProto = string.IsNullOrWhiteSpace(xfp) ? null : xfp,
                    hasXForwardedHost = !string.IsNullOrWhiteSpace(xfh),
                    xForwardedHost = string.IsNullOrWhiteSpace(xfh) ? null : xfh
                }
            });
        }).WithName("ForwardedHeadersHealth")
            // Operator diagnostics: client and tenant ids, account statistics, proxy trust. Only /health stays anonymous.
            .RequireAuthorization("platform-admin")
            .RequireRateLimiting("rl-admin");

        // Platform Admin: On-demand tenant seeding (platform-admin only)
        var platformAdmin = app.MapGroup("/platform-admin/api").RequireAuthorization("platform-admin").RequireRateLimiting("rl-admin")
            .RequireCookieAntiforgeryForUnsafeMethods();

        ProviderAndBclEndpoints.MapPlatformProviderEndpoints(platformAdmin);

        MapPlatformResourceListEndpoints(platformAdmin);
        MapPlatformUserAccountEndpoints(platformAdmin);

        // Tenant CRUD (get, update, delete — seed is already mapped above)
        MapTenantCrudEndpoints(platformAdmin);
        MapPlatformDomainClaimEndpoints(platformAdmin);

        LicenseEndpoints.MapLicenseEndpoints(admin, tenantAdmin, platformAdmin);
        RateLimitingEndpoints.MapRateLimitingEndpoints(admin, tenantAdmin, platformAdmin);

        platformAdmin.MapPost("/seed-tenant", async (
            MrWhoOidc.WebAuth.Services.ITenantSeedingService seedingService,
            SeedTenantRequest request,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.TenantSlug))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "TenantSlug is required");

            if (string.IsNullOrWhiteSpace(request.TenantName))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "TenantName is required");

            var result = await seedingService.SeedSampleTenantAsync(
                request.TenantSlug,
                request.TenantName,
                request.AdminEmail,
                request.AdminPassword,
                ct);

            if (!result.IsSuccess)
                return Results.Problem(statusCode: 400, title: "Seeding failed", detail: result.ErrorMessage);

            return Results.Ok(new
            {
                success = true,
                tenantId = result.TenantId,
                tenantSlug = result.TenantSlug,
                tenantName = result.TenantName,
                adminEmail = result.AdminEmail,
                adminPassword = result.AdminPassword,
                adminClientId = result.AdminClientId,
                webClientId = result.WebClientId,
                loginUrl = result.LoginUrl,
                adminUrl = result.AdminUrl
            });
        }).WithName("SeedTenant");

        // Credential migration endpoints (platform-admin only)
#pragma warning disable CS0618
        platformAdmin.MapGet("/migrate-credentials/status", async (
            MrWhoOidc.Auth.Services.IPasswordMigrationService migrationService,
            CancellationToken ct) =>
        {
            var status = await migrationService.GetMigrationStatusAsync(ct);
            return Results.Ok(new
            {
                totalAccounts = status.TotalAccounts,
                migratedAccounts = status.MigratedAccounts,
                pendingAccounts = status.PendingAccounts,
                percentComplete = Math.Round(status.PercentComplete, 2)
            });
        }).WithName("GetMigrationStatus");

        platformAdmin.MapPost("/migrate-credentials", async (
            MrWhoOidc.Auth.Services.IPasswordMigrationService migrationService,
            MigrateBatchRequest? request,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("PasswordMigration");
            var batchSize = request?.BatchSize ?? 100;
            if (batchSize < 1 || batchSize > 1000)
            {
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "BatchSize must be between 1 and 1000");
            }

            logger.LogInformation("🔄 [Migration] Starting batch migration with size {BatchSize}", batchSize);

            var result = await migrationService.MigrateBatchAsync(batchSize, ct);

            logger.LogInformation(
                "✅ [Migration] Batch complete: Processed={Processed}, Success={Success}, Failed={Failed}, Skipped={Skipped}, Duration={Duration}ms",
                result.ProcessedCount, result.SuccessCount, result.FailureCount, result.SkippedCount, result.Duration.TotalMilliseconds);

            return Results.Ok(new
            {
                processedCount = result.ProcessedCount,
                successCount = result.SuccessCount,
                failureCount = result.FailureCount,
                skippedCount = result.SkippedCount,
                durationMs = (int)result.Duration.TotalMilliseconds
            });
        }).WithName("MigrateBatch");

        platformAdmin.MapPost("/migrate-credentials/{accountId:guid}", async (
            Guid accountId,
            MrWhoOidc.Auth.Services.IPasswordMigrationService migrationService,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("PasswordMigration");
            logger.LogInformation("🔄 [Migration] Migrating single account {AccountId}", accountId);

            var result = await migrationService.MigrateUserCredentialsAsync(accountId, ct);

            if (!result.Success)
            {
                logger.LogWarning("❌ [Migration] Failed for account {AccountId}: {Message}", accountId, result.Message);
                return Results.Problem(statusCode: 400, title: "Migration failed", detail: result.Message);
            }

            logger.LogInformation(
                "✅ [Migration] Account {AccountId} migrated. Skipped={Skipped}, Tenants={Tenants}",
                accountId, result.Skipped, result.AffectedTenants);

            return Results.Ok(new
            {
                success = true,
                skipped = result.Skipped,
                affectedTenants = result.AffectedTenants,
                message = result.Message
            });
        }).WithName("MigrateSingleAccount");
#pragma warning restore CS0618
    }

    private static void MapTenantResourceListEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/clients", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
            {
                return Results.Problem(statusCode: 403, title: "No tenant context");
            }

            var rows = await db.Clients.AsNoTracking()
                .Where(c => c.TenantId == currentTenantId.Value)
                .Join(db.Tenants.AsNoTracking(), c => c.TenantId, t => t.Id, (c, t) => new { Client = c, Tenant = t })
                .Join(db.Realms.AsNoTracking(), x => x.Client.RealmId, r => r.Id, (x, r) => new
                {
                    x.Client.Id,
                    x.Client.ClientId,
                    x.Client.ClientName,
                    x.Client.RequirePkce,
                    x.Client.RequireConsent,
                    x.Client.RequirePar,
                    x.Client.RevokeRefreshOnLogout,
                    x.Client.IsSystemClient,
                    x.Client.GrantTypesJson,
                    x.Client.Scope,
                    x.Client.TenantId,
                    TenantSlug = x.Tenant.Slug,
                    TenantName = x.Tenant.Name,
                    RealmId = r.Id,
                    RealmName = r.Name,
                    HasJwks = !string.IsNullOrEmpty(x.Client.PublicJwksJson) || !string.IsNullOrEmpty(x.Client.PublicJwksUri)
                })
                .OrderBy(x => x.ClientId)
                .ToListAsync(ct);

            return Results.Ok(rows.Select(row => new
            {
                row.Id,
                row.ClientId,
                row.ClientName,
                row.TenantId,
                row.TenantSlug,
                row.TenantName,
                row.RealmId,
                row.RealmName,
                row.RequirePkce,
                row.RequireConsent,
                row.RequirePar,
                row.RevokeRefreshOnLogout,
                row.HasJwks,
                row.IsSystemClient,
                GrantTypes = ParseJsonArray(row.GrantTypesJson),
                Scopes = ParseScopeList(row.Scope)
            }));
        })
            .WithOperation(TenantAdminOperationKind.Read);

        group.MapGet("/scopes", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
            {
                return Results.Problem(statusCode: 403, title: "No tenant context");
            }

            var rows = await db.Scopes.AsNoTracking()
                .Where(scope => scope.IsGlobal || scope.TenantId == currentTenantId.Value)
                .OrderBy(scope => scope.IsGlobal ? 0 : 1)
                .ThenBy(scope => scope.Name)
                .GroupJoin(
                    db.Tenants.AsNoTracking(),
                    scope => scope.TenantId,
                    tenant => (Guid?)tenant.Id,
                    (scope, tenants) => new
                    {
                        scope.Name,
                        scope.Description,
                        scope.IsExposed,
                        scope.IsGlobal,
                        scope.TenantId,
                        TenantSlug = tenants.Select(t => t.Slug).FirstOrDefault(),
                        TenantName = tenants.Select(t => t.Name).FirstOrDefault()
                    })
                .ToListAsync(ct);

            return Results.Ok(rows);
        })
            .WithOperation(TenantAdminOperationKind.Read);
    }

    // ── Realm CRUD ──────────────────────────────────────────────────────────

    private static void MapRealmEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/realms", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var list = await db.Realms.AsNoTracking()
                .Where(r => r.TenantId == currentTenantId.Value)
                .OrderBy(r => r.Name)
                .Select(r => new { r.Id, r.Name, r.DisplayName, r.AllowUnconfirmedLogin, r.CreatedAt })
                .ToListAsync(ct);
            return Results.Ok(list);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapGet("/realms/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var realm = await db.Realms.AsNoTracking()
                .Where(r => r.Id == id && r.TenantId == currentTenantId.Value)
                .Select(r => new { r.Id, r.Name, r.DisplayName, r.AllowUnconfirmedLogin, r.CreatedAt })
                .FirstOrDefaultAsync(ct);
            return realm is null
                ? Results.Problem(statusCode: 404, title: "Not Found")
                : Results.Ok(realm);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/realms", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            RealmInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (string.IsNullOrWhiteSpace(input.Name))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "name is required");
            var nameVal = input.Name.Trim();
            var exists = await db.Realms.AnyAsync(r => r.TenantId == currentTenantId.Value && r.Name == nameVal, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A realm with that name already exists");
            var realm = new Realm
            {
                TenantId = currentTenantId.Value,
                Name = nameVal,
                DisplayName = input.DisplayName?.Trim(),
                AllowUnconfirmedLogin = input.AllowUnconfirmedLogin ?? true,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.Realms.Add(realm);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/realms/{realm.Id}", new { realm.Id, realm.Name, realm.DisplayName, realm.AllowUnconfirmedLogin });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapPut("/realms/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            RealmInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var realm = await db.Realms.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == currentTenantId.Value, ct);
            if (realm is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            if (!string.IsNullOrWhiteSpace(input.Name))
            {
                var nameVal = input.Name.Trim();
                var conflict = await db.Realms.AnyAsync(r => r.TenantId == currentTenantId.Value && r.Name == nameVal && r.Id != id, ct);
                if (conflict)
                    return Results.Problem(statusCode: 409, title: "Conflict", detail: "A realm with that name already exists");
                realm.Name = nameVal;
            }
            if (input.DisplayName is not null) realm.DisplayName = input.DisplayName.Trim();
            if (input.AllowUnconfirmedLogin.HasValue) realm.AllowUnconfirmedLogin = input.AllowUnconfirmedLogin.Value;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/realms/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var realm = await db.Realms.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == currentTenantId.Value, ct);
            if (realm is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            if (SystemRealms.IsProtected(realm.Name))
                return Results.Problem(
                    statusCode: 403,
                    title: "Forbidden",
                    detail: $"The realm '{realm.Name}' is a seeded system realm (admin/default/platform) and cannot be deleted.");
            var hasClients = await db.Clients.AnyAsync(c => c.RealmId == id, ct);
            if (hasClients)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "Realm has associated clients. Delete all clients in this realm first.");
            db.Realms.Remove(realm);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── Client single-GET, create, delete ────────────────────────────────────

    private static void MapClientMutationEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/clients/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var client = await db.Clients.AsNoTracking()
                .Where(c => c.Id == id && c.TenantId == currentTenantId.Value)
                .Join(db.Realms.AsNoTracking(), c => c.RealmId, r => r.Id, (c, r) => new
                {
                    c.Id,
                    c.ClientId,
                    c.ClientName,
                    c.RealmId,
                    RealmName = r.Name,
                    c.RequirePkce,
                    c.RequireConsent,
                    c.RequirePar,
                    c.RevokeRefreshOnLogout,
                    c.AutoApprovalMode,
                    c.IsSystemClient,
                    c.Scope,
                    c.GrantTypesJson,
                    c.AllowedLoginRedirectUrisJson,
                    c.AllowedLogoutRedirectUrisJson,
                    c.TokenEndpointAuthMethod
                })
                .FirstOrDefaultAsync(ct);
            return client is null
                ? Results.Problem(statusCode: 404, title: "Not Found")
                : Results.Ok(client);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/clients", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IClientStore clientStore,
            IAuthorizationService authorizationService,
            CreateClientInput input,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (string.IsNullOrWhiteSpace(input.ClientId))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "clientId is required");
            if (string.IsNullOrWhiteSpace(input.ClientName))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "clientName is required");
            if (input.RealmId == Guid.Empty)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "realmId is required");
            var realm = await db.Realms.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == input.RealmId && r.TenantId == currentTenantId.Value, ct);
            if (realm is null)
                return Results.Problem(statusCode: 404, title: "Realm not found or does not belong to this tenant");
            var clientIdVal = input.ClientId.Trim();
            if (ClientSubject.IsReservedClientId(clientIdVal))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: ClientSubject.ReservedClientIdMessage);
            var exists = await db.Clients.AnyAsync(c => c.ClientId == clientIdVal, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A client with that clientId already exists");
            var unknownGrant = input.GrantTypes?.FirstOrDefault(g => !ClientProvisioning.IsKnownGrantType(g));
            if (unknownGrant is not null)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: $"Unsupported grant type: {unknownGrant}");
            var isPlatformAdmin = (await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin")).Succeeded;
            var requestedScopes = input.Scope?
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (requestedScopes is { Count: > 0 })
            {
                var forbiddenScope = requestedScopes.FirstOrDefault(s =>
                    !ClientProvisioning.MayAssignProtectedScope(s, isPlatformAdmin, clientMayObtainAdminApi: false));
                if (forbiddenScope is not null)
                {
                    return Results.Problem(
                        statusCode: 403,
                        title: "Forbidden",
                        detail: $"Scope '{forbiddenScope}' may only be assigned by a platform admin to an eligible client.");
                }

                var availableScopes = await db.Scopes
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(s => requestedScopes.Contains(s.Name) && (s.TenantId == null || s.TenantId == currentTenantId.Value))
                    .Select(s => s.Name)
                    .ToListAsync(ct);
                var missingScope = requestedScopes.FirstOrDefault(s =>
                    !availableScopes.Contains(s, StringComparer.Ordinal)
                    && !MrWhoOidc.Auth.Protocols.OidcConstants.Scopes.AllStandardScopes.Contains(s, StringComparer.Ordinal));
                if (missingScope is not null)
                {
                    return Results.Problem(
                        statusCode: 400,
                        title: "Validation failed",
                        detail: $"Unknown scope: {missingScope}");
                }
            }
            var client = new Client
            {
                RegistrationSource = ClientRegistrationSources.Api, // R10
                TenantId = currentTenantId.Value,
                ClientId = clientIdVal,
                ClientName = input.ClientName.Trim(),
                RealmId = input.RealmId,
                RequirePkce = input.RequirePkce ?? true,
                RequireConsent = input.RequireConsent ?? true,
                RevokeRefreshOnLogout = input.RevokeRefreshOnLogout ?? true,
                AutoApprovalMode = input.AutoApprovalMode ?? AutoApprovalMode.No,
                Scope = input.Scope,
                AllowedLoginRedirectUrisJson = input.AllowedLoginRedirectUris is { Count: > 0 }
                    ? JsonSerializer.Serialize(input.AllowedLoginRedirectUris)
                    : null,
                AllowedLogoutRedirectUrisJson = input.AllowedLogoutRedirectUris is { Count: > 0 }
                    ? JsonSerializer.Serialize(input.AllowedLogoutRedirectUris)
                    : null,
                BackChannelLogoutUri = string.IsNullOrWhiteSpace(input.BackChannelLogoutUri) ? null : input.BackChannelLogoutUri.Trim(),
                FrontChannelLogoutUri = string.IsNullOrWhiteSpace(input.FrontChannelLogoutUri) ? null : input.FrontChannelLogoutUri.Trim()
            };
            // R7/#3: explicit grant types (default authorization_code + refresh_token) and scopes (from `scope`,
            // default openid profile email offline_access) - never an implicit "everything allowed" client.
            ClientProvisioning.ApplyGrantTypes(client, input.GrantTypes);
            db.Clients.Add(client);
            await ClientProvisioning.AssignScopesAsync(
                db,
                client,
                requestedScopes,
                ct,
                isPlatformAdmin);
            await db.SaveChangesAsync(ct);

            string? generatedSecret = null;
            if (input.CreateInitialSecret == true)
            {
                generatedSecret = Convert.ToBase64String(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                var username = httpContext.User.Identity?.Name ?? "system";
                var secret = await clientStore.CreateSecretAsync(
                    client.Id, generatedSecret, "Initial secret", username, null, ct);
                await clientStore.ActivateSecretAsync(client.Id, secret.Id, username, ct);
            }

            return Results.Created($"/admin/api/clients/{client.Id}", new
            {
                client.Id,
                client.ClientId,
                client.ClientName,
                client.RealmId,
                client.AutoApprovalMode,
                InitialSecret = generatedSecret,
                Warning = generatedSecret != null ? "Save this secret now. It will not be shown again." : (string?)null
            });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/clients/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IClientStore clientStore,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var client = await db.Clients.FirstOrDefaultAsync(c => c.Id == id && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            if (client.IsSystemClient)
                return Results.Problem(statusCode: 403, title: "System clients cannot be deleted");
            db.Clients.Remove(client);
            await db.SaveChangesAsync(ct);
            await clientStore.InvalidateClientCacheAsync(client.ClientId, client.TenantId, ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── Scope create, update, delete ─────────────────────────────────────────

    private static void MapScopeMutationEndpoints(RouteGroupBuilder admin)
    {
        admin.MapPost("/scopes", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IScopeNameValidator scopeNameValidator,
            ScopeInput input,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "name is required");
            var currentTenant = tenantAccessor.CurrentTenant;
            if (currentTenant is null)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var nameVal = input.Name.Trim();
            var validation = scopeNameValidator.ValidateScopeName(nameVal, isGlobal: false, tenantSlug: currentTenant.Slug);
            if (!validation.IsValid)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: validation.ErrorMessage ?? "Invalid scope name");
            var exists = await db.Scopes.IgnoreQueryFilters().AnyAsync(s => s.Name == nameVal, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A scope with that name already exists");
            var scope = new Scope
            {
                Name = nameVal,
                TenantId = currentTenant.TenantId,
                Description = input.Description?.Trim(),
                IsExposed = input.IsExposed ?? true,
                IsGlobal = false
            };
            db.Scopes.Add(scope);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/scopes/{Uri.EscapeDataString(scope.Name)}", new { scope.Name });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapPut("/scopes/{name}", async (
            string name,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            ScopeInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var scope = await db.Scopes.FirstOrDefaultAsync(
                s => s.Name == name && s.TenantId == currentTenantId.Value && !s.IsGlobal, ct);
            if (scope is null)
                return Results.Problem(statusCode: 404, title: "Not Found or scope is global (not modifiable via this endpoint)");
            if (input.Description is not null) scope.Description = input.Description.Trim();
            if (input.IsExposed.HasValue) scope.IsExposed = input.IsExposed.Value;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/scopes/{name}", async (
            string name,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var scope = await db.Scopes.FirstOrDefaultAsync(
                s => s.Name == name && s.TenantId == currentTenantId.Value && !s.IsGlobal, ct);
            if (scope is null)
                return Results.Problem(statusCode: 404, title: "Not Found or scope is global (not deletable via this endpoint)");
            db.Scopes.Remove(scope);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── User admin: list, get, create, delete ────────────────────────────────

    private static void MapUserAdminEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/users", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            [FromQuery] string? search,
            [FromQuery] int? skip,
            [FromQuery] int? take,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var query = db.Users.AsNoTracking().Where(u => u.TenantId == currentTenantId.Value);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(u => u.Username.Contains(term)
                    || (u.Email != null && u.Email.Contains(term))
                    || (u.Name != null && u.Name.Contains(term)));
            }
            var total = await query.CountAsync(ct);
            var users = await query
                .OrderBy(u => u.Username)
                .Skip(skip ?? 0)
                .Take(Math.Clamp(take ?? 50, 1, 500))
                .Select(u => new { u.Id, u.Username, u.Email, u.EmailVerified, u.Name, u.TotpEnabled, u.CreatedAt })
                .ToListAsync(ct);
            return Results.Ok(new { total, items = users });
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapGet("/users/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.AsNoTracking()
                .Where(u => u.Id == id && u.TenantId == currentTenantId.Value)
                .Select(u => new { u.Id, u.Username, u.Email, u.EmailVerified, u.Name, u.TotpEnabled, u.CreatedAt })
                .FirstOrDefaultAsync(ct);
            return user is null
                ? Results.Problem(statusCode: 404, title: "Not Found")
                : Results.Ok(user);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/users", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IPasswordHasher hasher,
            IUserAccountProvisioner accountProvisioner,
            IWebHostEnvironment env,
            CreateUserInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (string.IsNullOrWhiteSpace(input.Username))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "username is required");
            var usernameVal = input.Username.Trim();
            var usernameExists = await db.Users.AnyAsync(
                u => u.TenantId == currentTenantId.Value && u.Username == usernameVal, ct);
            if (usernameExists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A user with that username already exists in this tenant");

            if (await accountProvisioner.FindConflictingAccountAsync(null, usernameVal, input.Email, ct) is not null)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A user with that username or email already exists; invite them to this tenant instead");

            var password = string.IsNullOrWhiteSpace(input.Password)
                ? GenerateSecurePassword()
                : input.Password;

            // In Development/Staging, admin-created users are auto-confirmed so they can
            // log in immediately without an email round-trip. In production, the email
            // confirmation workflow is required.
            var autoConfirmEmail = env.IsDevelopment() || env.IsStaging();

            var user = new User
            {
                TenantId = currentTenantId.Value,
                Username = usernameVal,
                Email = input.Email?.Trim(),
                NormalizedEmail = EmailNormalizer.NormalizeForLookup(input.Email),
                Name = input.Name?.Trim(),
                EmailVerified = autoConfirmEmail,
                EmailVerifiedAt = autoConfirmEmail ? DateTimeOffset.UtcNow : null,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);

            await accountProvisioner.EnsureAsync(user, currentTenantId.Value, null, false, ct, autoSave: false);

            var account = db.UserAccounts.Local.FirstOrDefault(a => a.Id == user.Id)
                ?? await db.UserAccounts.FirstOrDefaultAsync(a => a.Id == user.Id, ct);
            if (account is null)
                return Results.Problem(statusCode: 500, title: "User account provisioning failed");

            account.PasswordHash = hasher.Hash(password);
            account.PasswordUpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.Created($"/admin/api/users/{user.Id}", new
            {
                user.Id,
                user.Username,
                user.Email,
                user.Name,
                Password = password,
                Warning = "Save this password now. It will not be shown again."
            });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/users/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            db.Users.Remove(user);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    private static string GenerateSecurePassword()
    {
        const string upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        const string lower = "abcdefghijklmnopqrstuvwxyz";
        const string digits = "0123456789";
        const string special = "!@#$%^&*";
        var all = upper + lower + digits + special;
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var chars = new char[16];
        for (int i = 0; i < chars.Length; i++) chars[i] = all[bytes[i] % all.Length];
        // Ensure one of each character class
        chars[0] = upper[bytes[0] % upper.Length];
        chars[1] = lower[bytes[1] % lower.Length];
        chars[2] = digits[bytes[2] % digits.Length];
        chars[3] = special[bytes[3] % special.Length];
        return new string(chars);
    }

    // ── Tenant invitation management ────────────────────────────────────────

    private static void MapInvitationEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/invitations", async (
            ITenantAccessor tenantAccessor,
            ITenantEnrollmentService tenantEnrollment,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var invitations = await tenantEnrollment.ListInvitationsAsync(currentTenantId.Value, ct).ConfigureAwait(false);
            return Results.Ok(invitations.Select(ToInvitationDto));
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/invitations", async (
            ITenantAccessor tenantAccessor,
            ITenantEnrollmentService tenantEnrollment,
            HttpContext httpContext,
            CreateInvitationInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var validDays = input.ValidDays ?? 7;
            if (validDays is < 1 or > 90)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "validDays must be between 1 and 90.");

            try
            {
                var result = await tenantEnrollment.CreateInvitationAsync(
                    currentTenantId.Value,
                    input.Email ?? string.Empty,
                    input.DisplayName,
                    input.IsTenantAdmin,
                    TimeSpan.FromDays(validDays),
                    GetCurrentUserId(httpContext.User),
                    httpContext.User.Identity?.Name,
                    ct).ConfigureAwait(false);

                var invitation = result.Invitation;
                var dto = ToInvitationDto(new TenantInvitationListItem(
                    invitation.Id,
                    invitation.Email,
                    invitation.DisplayName,
                    invitation.Status,
                    invitation.IsTenantAdmin,
                    invitation.CreatedAt,
                    invitation.ExpiresAt,
                    invitation.AcceptedAt,
                    invitation.RevokedAt,
                    invitation.InvitedByUsername));

                return Results.Created($"/admin/api/invitations/{invitation.Id}", new
                {
                    invitation = dto,
                    token = result.Token,
                    invitationLink = BuildInvitationLink(httpContext, result.Token)
                });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DbUpdateException)
            {
                return Results.Problem(statusCode: 400, title: "Invitation could not be created", detail: ex.Message);
            }
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/invitations/{id:guid}", async (
            Guid id,
            ITenantAccessor tenantAccessor,
            ITenantEnrollmentService tenantEnrollment,
            HttpContext httpContext,
            [FromQuery] string? reason,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var revoked = await tenantEnrollment.RevokeInvitationAsync(
                currentTenantId.Value,
                id,
                GetCurrentUserId(httpContext.User),
                string.IsNullOrWhiteSpace(reason) ? "Revoked by CLI or admin API" : reason.Trim(),
                ct).ConfigureAwait(false);

            return revoked
                ? Results.NoContent()
                : Results.Problem(statusCode: 404, title: "Not Found", detail: "Invitation was not found or is no longer pending.");
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    private static object ToInvitationDto(TenantInvitationListItem invitation) => new
    {
        invitation.Id,
        invitation.Email,
        invitation.DisplayName,
        Status = invitation.Status.ToString(),
        invitation.IsTenantAdmin,
        invitation.CreatedAt,
        invitation.ExpiresAt,
        invitation.AcceptedAt,
        invitation.RevokedAt,
        invitation.InvitedByUsername
    };

    private static string BuildInvitationLink(HttpContext httpContext, string token)
    {
        var oidc = httpContext.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<OidcOptions>>()?.Value
            ?? httpContext.RequestServices.GetService<OidcOptions>()
            ?? new OidcOptions();
        var env = httpContext.RequestServices.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>();

        var configuredBaseUrl =
            (!string.IsNullOrWhiteSpace(oidc.PublicBaseUrl) ? oidc.PublicBaseUrl.TrimEnd('/') : null)
            ?? (!string.IsNullOrWhiteSpace(oidc.Issuer) ? oidc.Issuer.TrimEnd('/') : null);

        string baseUrl;
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            baseUrl = configuredBaseUrl;
        }
        else if (env?.IsDevelopment() == true)
        {
            var request = httpContext.Request;
            baseUrl = $"{request.Scheme}://{request.Host}{request.PathBase}".TrimEnd('/');
        }
        else
        {
            throw new InvalidOperationException("Oidc:PublicBaseUrl or Oidc:Issuer must be configured outside Development to build invitation links.");
        }

        return $"{baseUrl}/invitations/{Uri.EscapeDataString(token)}";
    }

    // ── Tenant registration settings ───────────────────────────────────────

    private static void MapRegistrationSettingsEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/registration-settings", async (
            ITenantAccessor tenantAccessor,
            ITenantSettingsService settingsService,
            AuthDbContext db,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var currentTenant = tenantAccessor.CurrentTenant;
            if (currentTenant is null)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var effective = await settingsService.GetTenantSettingsAsync(currentTenant.TenantId).ConfigureAwait(false);
            var overrides = await GetTenantSettingsOverridesAsync(db, currentTenant.TenantId, ct).ConfigureAwait(false);

            return Results.Ok(ToRegistrationSettingsDto(
                currentTenant.Slug,
                BuildTenantRegistrationUrl(httpContext, currentTenant.Slug),
                effective?.Registration,
                overrides.Registration));
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPut("/registration-settings", async (
            ITenantAccessor tenantAccessor,
            ITenantSettingsService settingsService,
            AuthDbContext db,
            HttpContext httpContext,
            RegistrationSettingsInput input,
            CancellationToken ct) =>
        {
            var currentTenant = tenantAccessor.CurrentTenant;
            if (currentTenant is null)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            if (!TryParseRegistrationMode(input.Mode, out var mode))
            {
                return Results.Problem(
                    statusCode: 400,
                    title: "Validation failed",
                    detail: "mode must be one of: platform-only, tenant-only, both.");
            }

            var validationError = ValidateRegistrationSettingsInput(input);
            if (validationError is not null)
            {
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: validationError);
            }

            var settings = await GetTenantSettingsOverridesAsync(db, currentTenant.TenantId, ct).ConfigureAwait(false);
            settings.Registration = new RegistrationTenantSettings
            {
                Mode = mode,
                Headline = NormalizeOptional(input.Headline),
                IntroText = NormalizeOptional(input.IntroText),
                HeroImageUrl = NormalizeOptional(input.HeroImageUrl)
            };

            var updated = await settingsService.UpdateTenantSettingsAsync(currentTenant.TenantId, settings).ConfigureAwait(false);
            if (!updated)
                return Results.Problem(statusCode: 404, title: "Tenant not found");

            var effective = await settingsService.GetTenantSettingsAsync(currentTenant.TenantId).ConfigureAwait(false);
            return Results.Ok(ToRegistrationSettingsDto(
                currentTenant.Slug,
                BuildTenantRegistrationUrl(httpContext, currentTenant.Slug),
                effective?.Registration,
                settings.Registration));
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    private static async Task<TenantSettings> GetTenantSettingsOverridesAsync(AuthDbContext db, Guid tenantId, CancellationToken ct)
    {
        var json = await db.Tenants
            .Where(t => t.Id == tenantId)
            .Select(t => t.SettingsJson)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(json))
        {
            return new TenantSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<TenantSettings>(json) ?? new TenantSettings();
        }
        catch (JsonException)
        {
            return new TenantSettings();
        }
    }

    private static object ToRegistrationSettingsDto(
        string tenantSlug,
        string? registrationUrl,
        RegistrationTenantSettings? effective,
        RegistrationTenantSettings? overrides)
    {
        var effectiveMode = effective?.Mode ?? TenantUserRegistrationMode.PlatformOnly;
        return new
        {
            TenantSlug = tenantSlug,
            Mode = ToRegistrationModeValue(effectiveMode),
            TenantRegistrationUrl = registrationUrl,
            Headline = effective?.Headline,
            IntroText = effective?.IntroText,
            HeroImageUrl = effective?.HeroImageUrl,
            Overrides = new
            {
                Mode = overrides?.Mode is { } overrideMode ? ToRegistrationModeValue(overrideMode) : null,
                Headline = overrides?.Headline,
                IntroText = overrides?.IntroText,
                HeroImageUrl = overrides?.HeroImageUrl
            }
        };
    }

    private static string? ValidateRegistrationSettingsInput(RegistrationSettingsInput input)
    {
        if (input.Headline?.Length > 120)
            return "headline must be 120 characters or fewer.";
        if (input.IntroText?.Length > 500)
            return "introText must be 500 characters or fewer.";
        if (input.HeroImageUrl?.Length > 500)
            return "heroImageUrl must be 500 characters or fewer.";
        if (!string.IsNullOrWhiteSpace(input.HeroImageUrl)
            && (!Uri.TryCreate(input.HeroImageUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            return "heroImageUrl must be an absolute http or https URL.";
        }

        return null;
    }

    private static bool TryParseRegistrationMode(string? value, out TenantUserRegistrationMode mode)
    {
        var normalized = (value ?? string.Empty).Trim().Replace("-", string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            mode = TenantUserRegistrationMode.PlatformOnly;
            return true;
        }

        if (string.Equals(normalized, "both", StringComparison.OrdinalIgnoreCase))
        {
            mode = TenantUserRegistrationMode.PlatformAndTenant;
            return true;
        }

        return Enum.TryParse(normalized, ignoreCase: true, out mode);
    }

    private static string ToRegistrationModeValue(TenantUserRegistrationMode mode) => mode switch
    {
        TenantUserRegistrationMode.PlatformOnly => "platform-only",
        TenantUserRegistrationMode.TenantOnly => "tenant-only",
        TenantUserRegistrationMode.PlatformAndTenant => "both",
        _ => "platform-only"
    };

    private static string? NormalizeOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string BuildTenantRegistrationUrl(HttpContext httpContext, string tenantSlug)
    {
        var request = httpContext.Request;
        return $"{request.Scheme}://{request.Host}/t/{Uri.EscapeDataString(tenantSlug)}/Registrations";
    }

    private static Guid? GetCurrentUserId(ClaimsPrincipal user)
    {
        var sub = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    // ── Client update ────────────────────────────────────────────────────────

    private static void MapClientUpdateEndpoints(RouteGroupBuilder admin)
    {
        admin.MapPut("/clients/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IClientStore clientStore,
            UpdateClientInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var client = await db.Clients.FirstOrDefaultAsync(c => c.Id == id && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            if (client.IsSystemClient)
                return Results.Problem(statusCode: 403, title: "System clients cannot be modified");

            if (input.ClientName is not null) client.ClientName = input.ClientName.Trim();
            if (input.RequirePkce.HasValue) client.RequirePkce = input.RequirePkce.Value;
            if (input.RequireConsent.HasValue) client.RequireConsent = input.RequireConsent.Value;
            if (input.RequirePar.HasValue) client.RequirePar = input.RequirePar.Value;
            if (input.RevokeRefreshOnLogout.HasValue) client.RevokeRefreshOnLogout = input.RevokeRefreshOnLogout.Value;
            if (input.AutoApprovalMode.HasValue) client.AutoApprovalMode = input.AutoApprovalMode.Value;
            if (input.Scope is not null) client.Scope = input.Scope.Trim();
            if (input.GrantTypes is not null)
            {
                var unknownGrant = input.GrantTypes.FirstOrDefault(g => !ClientProvisioning.IsKnownGrantType(g));
                if (unknownGrant is not null)
                    return Results.Problem(statusCode: 400, title: "Validation failed", detail: $"Unsupported grant type: {unknownGrant}");
                // #3: grant types and the per-grant Allow* flags stay in sync; an empty list means the default grants.
                ClientProvisioning.ApplyGrantTypes(client, input.GrantTypes);
            }
            if (input.AllowedLoginRedirectUris is not null)
                client.AllowedLoginRedirectUrisJson = input.AllowedLoginRedirectUris.Count > 0 ? JsonSerializer.Serialize(input.AllowedLoginRedirectUris) : null;
            if (input.AllowedLogoutRedirectUris is not null)
                client.AllowedLogoutRedirectUrisJson = input.AllowedLogoutRedirectUris.Count > 0 ? JsonSerializer.Serialize(input.AllowedLogoutRedirectUris) : null;
            if (input.BackChannelLogoutUri is not null) client.BackChannelLogoutUri = input.BackChannelLogoutUri.Trim();
            if (input.FrontChannelLogoutUri is not null) client.FrontChannelLogoutUri = input.FrontChannelLogoutUri.Trim();
            if (input.TokenEndpointAuthMethod is not null) client.TokenEndpointAuthMethod = input.TokenEndpointAuthMethod.Trim();
            if (input.OboEnabled.HasValue) client.OboEnabled = input.OboEnabled.Value;
            if (input.AllowLocalLogin.HasValue) client.AllowLocalLogin = input.AllowLocalLogin.Value;
            if (input.AllowExternalIdp.HasValue) client.AllowExternalIdp = input.AllowExternalIdp.Value;

            await db.SaveChangesAsync(ct);
            // Authentication decisions (auth method, mTLS thumbprints) read the cached client; drop the stale copy.
            await clientStore.InvalidateClientCacheAsync(client.ClientId, client.TenantId, ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── User update ──────────────────────────────────────────────────────────

    private static void MapUserUpdateEndpoints(RouteGroupBuilder admin)
    {
        admin.MapPut("/users/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IUserAccountProvisioner accountProvisioner,
            UpdateUserInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "Not Found");

            if (input.Name is not null) user.Name = input.Name.Trim();
            if (input.Email is not null)
            {
                var trimmedEmail = input.Email.Trim();
                if (!trimmedEmail.Contains('@') || trimmedEmail.Length < 3)
                    return Results.Problem(statusCode: 400, title: "Validation failed", detail: "Invalid email format");
                if (await accountProvisioner.FindConflictingAccountAsync(user, null, trimmedEmail, ct) is not null)
                    return Results.Problem(statusCode: 409, title: "Conflict", detail: "That email belongs to another account");
                user.Email = trimmedEmail;
                user.NormalizedEmail = EmailNormalizer.NormalizeForLookup(trimmedEmail);
            }

            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── Role CRUD ────────────────────────────────────────────────────────────

    private static void MapRoleEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/roles", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            [FromQuery] Guid? realmId,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var query = db.Roles.AsNoTracking().Where(r => r.TenantId == currentTenantId.Value);
            if (realmId.HasValue)
                query = query.Where(r => r.RealmId == realmId.Value);
            var roles = await query.OrderBy(r => r.Name)
                .Select(r => new { r.Id, r.Name, r.DisplayName, r.RealmId, r.IsActive })
                .ToListAsync(ct);
            return Results.Ok(roles);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapGet("/roles/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var role = await db.Roles.AsNoTracking()
                .Where(r => r.Id == id && r.TenantId == currentTenantId.Value)
                .Select(r => new { r.Id, r.Name, r.DisplayName, r.RealmId, r.IsActive })
                .FirstOrDefaultAsync(ct);
            return role is null
                ? Results.Problem(statusCode: 404, title: "Not Found")
                : Results.Ok(role);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/roles", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            RoleInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (string.IsNullOrWhiteSpace(input.Name))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "name is required");
            if (!input.RealmId.HasValue || input.RealmId.Value == Guid.Empty)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "realmId is required");
            var realm = await db.Realms.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == input.RealmId.Value && r.TenantId == currentTenantId.Value, ct);
            if (realm is null)
                return Results.Problem(statusCode: 404, title: "Realm not found or does not belong to this tenant");
            var nameVal = input.Name.Trim();
            var exists = await db.Roles.AnyAsync(r => r.Name == nameVal && r.RealmId == input.RealmId.Value && r.TenantId == currentTenantId.Value, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "A role with that name already exists in this realm");
            var role = new Role
            {
                TenantId = currentTenantId.Value,
                Name = nameVal,
                DisplayName = string.IsNullOrWhiteSpace(input.DisplayName) ? null : input.DisplayName.Trim(),
                RealmId = input.RealmId.Value,
                IsActive = true
            };
            db.Roles.Add(role);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/roles/{role.Id}", new { role.Id, role.Name, role.DisplayName, role.RealmId });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        admin.MapPut("/roles/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            RoleInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == currentTenantId.Value, ct);
            if (role is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            // Authorization policies match on role names: renaming a system role would lock
            // administrators out of the tenant.
            if (input.Name is not null
                && !string.Equals(role.Name, input.Name.Trim(), StringComparison.Ordinal)
                && SystemRoles.IsProtected(role.Name))
                return Results.Problem(
                    statusCode: 403,
                    title: "Forbidden",
                    detail: $"The role '{role.Name}' is a seeded system role and cannot be renamed.");
            if (input.Name is not null) role.Name = input.Name.Trim();
            if (input.DisplayName is not null) role.DisplayName = string.IsNullOrWhiteSpace(input.DisplayName) ? null : input.DisplayName.Trim();
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        admin.MapDelete("/roles/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == currentTenantId.Value, ct);
            if (role is null)
                return Results.Problem(statusCode: 404, title: "Not Found");
            if (SystemRoles.IsProtected(role.Name))
                return Results.Problem(
                    statusCode: 403,
                    title: "Forbidden",
                    detail: $"The role '{role.Name}' is a seeded system role (admin/licensing-admin/tenant-admin/platform-admin) and cannot be deleted.");
            var hasAssignments = await db.UserRealmRoleAssignments.AnyAsync(a => a.RoleId == id, ct)
                || await db.UserClientRoleAssignments.AnyAsync(a => a.RoleId == id, ct);
            if (hasAssignments)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "Cannot delete role: it is still assigned to one or more users. Remove assignments first.");
            db.Roles.Remove(role);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);
    }

    // ── User ↔ Role assignments ──────────────────────────────────────────────

    private static void MapUserRoleEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/users/{userId:guid}/roles", async (
            Guid userId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var realmRoles = await db.UserRealmRoleAssignments.AsNoTracking()
                .Where(a => a.UserId == userId)
                .Join(db.Roles.AsNoTracking(), a => a.RoleId, r => r.Id, (a, r) => new
                {
                    r.Id,
                    r.Name,
                    r.RealmId,
                    a.IsActive,
                    Scope = "realm"
                })
                .ToListAsync(ct);

            var clientRoles = await db.UserClientRoleAssignments.AsNoTracking()
                .Where(a => a.UserId == userId)
                .Join(db.Roles.AsNoTracking(), a => a.RoleId, r => r.Id, (a, r) => new
                {
                    r.Id,
                    r.Name,
                    ClientId = a.ClientId,
                    a.IsActive,
                    Scope = "client"
                })
                .ToListAsync(ct);

            return Results.Ok(new { realmRoles, clientRoles });
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/users/{userId:guid}/roles", async (
            Guid userId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            UserRoleAssignInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");
            var role = await db.Roles.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == input.RoleId && r.TenantId == currentTenantId.Value, ct);
            if (role is null)
                return Results.Problem(statusCode: 404, title: "Role not found");

            var exists = await db.UserRealmRoleAssignments.AnyAsync(
                a => a.UserId == userId && a.RoleId == input.RoleId && a.RealmId == role.RealmId, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "Role already assigned to this user");

            db.UserRealmRoleAssignments.Add(new UserRealmRoleAssignment
            {
                UserId = userId,
                RoleId = input.RoleId,
                RealmId = role.RealmId,
                IsActive = true
            });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/users/{userId}/roles", new { userId, roleId = input.RoleId, role.RealmId });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        admin.MapDelete("/users/{userId:guid}/roles/{roleId:guid}", async (
            Guid userId,
            Guid roleId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");
            var assignment = await db.UserRealmRoleAssignments
                .FirstOrDefaultAsync(a => a.UserId == userId && a.RoleId == roleId, ct);
            if (assignment is null)
                return Results.Problem(statusCode: 404, title: "Role assignment not found");
            db.UserRealmRoleAssignments.Remove(assignment);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);
    }

    // ── Client ↔ Scope management ────────────────────────────────────────────

    private static void MapClientScopeEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/clients/{clientId:guid}/scopes", async (
            Guid clientId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var client = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == clientId && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Client not found");
            var scopes = await db.ClientScopes.AsNoTracking()
                .Where(cs => cs.ClientId == clientId)
                .Select(cs => new { cs.ScopeName })
                .ToListAsync(ct);
            return Results.Ok(scopes);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/clients/{clientId:guid}/scopes", async (
            Guid clientId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            ClientScopeAssignInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (string.IsNullOrWhiteSpace(input.ScopeName))
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "scopeName is required");
            var client = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == clientId && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Client not found");
            if (client.IsSystemClient)
                return Results.Problem(statusCode: 403, title: "System clients cannot be modified");
            var scopeVal = input.ScopeName.Trim();
            var isPlatformAdmin = (await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin")).Succeeded;
            if (!ClientProvisioning.MayAssignProtectedScope(scopeVal, isPlatformAdmin, MrWhoOidc.Auth.Services.Authorization.AdminApiAccess.ClientMayObtain(client)))
                return Results.Problem(statusCode: 403, title: "Forbidden", detail: "Only a platform admin may assign this protected scope to an eligible client.");
            var scopeExists = await db.Scopes
                .IgnoreQueryFilters()
                .AsNoTracking()
                .AnyAsync(s => s.Name == scopeVal && (s.TenantId == null || s.TenantId == currentTenantId.Value), ct);
            if (!scopeExists)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: $"Unknown scope: {scopeVal}");
            var exists = await db.ClientScopes.AnyAsync(cs => cs.ClientId == clientId && cs.ScopeName == scopeVal, ct);
            if (exists)
                return Results.Problem(statusCode: 409, title: "Conflict", detail: "Scope already assigned to this client");
            db.ClientScopes.Add(new ClientScope { ClientId = clientId, ScopeName = scopeVal });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/clients/{clientId}/scopes", new { clientId, scopeName = scopeVal });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/clients/{clientId:guid}/scopes/{scopeName}", async (
            Guid clientId,
            string scopeName,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            var client = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == clientId && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Client not found");
            if (client.IsSystemClient)
                return Results.Problem(statusCode: 403, title: "System clients cannot be modified");
            var assignment = await db.ClientScopes
                .FirstOrDefaultAsync(cs => cs.ClientId == clientId && cs.ScopeName == scopeName, ct);
            if (assignment is null)
                return Results.Problem(statusCode: 404, title: "Scope assignment not found");
            db.ClientScopes.Remove(assignment);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── User ↔ Client assignments ───────────────────────────────────────────

    private static void MapUserClientEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/users/{userId:guid}/clients", async (
            Guid userId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var assignments = await db.UserClientAssignments.AsNoTracking()
                .Where(a => a.UserId == userId)
                .Join(
                    db.Clients.AsNoTracking().Where(c => c.TenantId == currentTenantId.Value),
                    a => a.ClientId,
                    c => c.Id,
                    (a, c) => new { a, c })
                .Join(
                    db.Realms.AsNoTracking(),
                    ac => ac.c.RealmId,
                    r => r.Id,
                    (ac, r) => new
                    {
                        ac.c.Id,
                        ac.c.ClientId,
                        ac.c.ClientName,
                        ac.c.RealmId,
                        RealmName = r.Name,
                        ac.a.IsActive
                    })
                .ToListAsync(ct);

            return Results.Ok(assignments);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapPost("/users/{userId:guid}/clients", async (
            Guid userId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            UserClientAssignInput input,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");
            if (input.ClientId == Guid.Empty)
                return Results.Problem(statusCode: 400, title: "Validation failed", detail: "clientId is required");

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var client = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == input.ClientId && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Client not found");

            var existing = await db.UserClientAssignments
                .FirstOrDefaultAsync(a => a.UserId == userId && a.ClientId == client.Id && a.RealmId == client.RealmId, ct);

            if (existing is not null)
            {
                if (!existing.IsActive)
                {
                    existing.IsActive = true;
                    await db.SaveChangesAsync(ct);
                    return Results.Ok(new { userId, clientId = client.Id, reactivated = true });
                }

                return Results.Problem(statusCode: 409, title: "Conflict", detail: "Client already assigned to this user");
            }

            db.UserClientAssignments.Add(new UserClientAssignment
            {
                UserId = userId,
                ClientId = client.Id,
                RealmId = client.RealmId,
                IsActive = true
            });

            await db.SaveChangesAsync(ct);
            return Results.Created($"/admin/api/users/{userId}/clients/{client.Id}", new { userId, clientId = client.Id });
        })
            .WithOperation(TenantAdminOperationKind.Write);

        admin.MapDelete("/users/{userId:guid}/clients/{clientId:guid}", async (
            Guid userId,
            Guid clientId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var client = await db.Clients.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == clientId && c.TenantId == currentTenantId.Value, ct);
            if (client is null)
                return Results.Problem(statusCode: 404, title: "Client not found");

            var assignment = await db.UserClientAssignments
                .FirstOrDefaultAsync(a => a.UserId == userId && a.ClientId == client.Id && a.RealmId == client.RealmId, ct);
            if (assignment is null)
                return Results.Problem(statusCode: 404, title: "Client assignment not found");

            db.UserClientAssignments.Remove(assignment);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── OP sessions (F1) ─────────────────────────────────────────────────────

    /// <summary>
    /// The OP sessions (F1) of a user: when they started, when they were last used, the applications that took
    /// part in them and whether they are still alive. The administrator can end a session; ending it also ends
    /// the refresh tokens the session produced.
    /// </summary>
    private static void MapUserSessionEndpoints(RouteGroupBuilder admin)
    {
        admin.MapGet("/users/{userId:guid}/sessions", async (
            Guid userId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IOpSessionService opSessions,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var sessions = await opSessions.ListForUserAsync(currentTenantId.Value, userId, ct);
            if (sessions.Count == 0)
                return Results.Ok(new { sessions = Array.Empty<object>() });

            var clientsBySession = await opSessions.GetClientIdsAsync(
                sessions.Select(s => s.Id).ToArray(),
                ct);

            var now = DateTimeOffset.UtcNow;
            var items = sessions.Select(s => new
            {
                id = s.Id,
                authTime = s.AuthTime,
                lastSeenAt = s.LastSeenAt,
                expiresAt = s.ExpiresAt,
                idleExpiresAt = s.IdleExpiresAt,
                userAgent = s.UserAgent,
                ipHash = s.IpHash,
                acr = s.Acr,
                amr = s.AmrJson,
                upstreamIdp = s.UpstreamIdp,
                revoked = s.RevokedAt is not null,
                revokedAt = s.RevokedAt,
                revokedReason = s.RevokedReason,
                expired = s.ExpiresAt <= now,
                idleExpired = s.IdleExpiresAt <= now,
                clients = clientsBySession.TryGetValue(s.Id, out var ids) ? ids : Array.Empty<string>()
            }).ToList();

            return Results.Ok(new { sessions = items });
        })
            .WithOperation(TenantAdminOperationKind.Read);

        admin.MapDelete("/users/{userId:guid}/sessions/{sessionId:guid}", async (
            Guid userId,
            Guid sessionId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IOpSessionService opSessions,
            IAuditSink audit,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == currentTenantId.Value, ct);
            if (user is null)
                return Results.Problem(statusCode: 404, title: "User not found");

            var session = await opSessions.GetAsync(sessionId, ct);
            if (session is null || session.UserId != userId)
                return Results.Problem(statusCode: 404, title: "Session not found");

            var revokedTokens = await opSessions.RevokeAsync(sessionId, "revoked by an administrator", revokeTokens: true, ct);

            audit.Emit("session.revoked", new
            {
                session_id = audit.HashValue(sessionId.ToString()),
                user_id = audit.HashValue(userId.ToString()),
                reason = "revoked_by_admin",
                actor = audit.HashValue(httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value),
                revoked_tokens = revokedTokens,
                ip = httpContext.Connection.RemoteIpAddress?.ToString()
            });

            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── Tenant CRUD (platform-admin) ─────────────────────────────────────────

    private static void MapTenantCrudEndpoints(RouteGroupBuilder platformAdmin)
    {
        platformAdmin.MapGet("/tenants/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            CancellationToken ct) =>
        {
            var tenant = await db.Tenants.AsNoTracking()
                .Where(t => t.Id == id)
                .Select(t => new
                {
                    t.Id,
                    t.Slug,
                    t.Name,
                    t.Description,
                    t.IssuerUri,
                    Status = t.Status.ToString(),
                    t.AdminEmail,
                    t.MaxUsers,
                    t.MaxClients,
                    t.CreatedAt,
                    UserCount = db.Users.Count(u => u.TenantId == t.Id),
                    ClientCount = db.Clients.Count(c => c.TenantId == t.Id)
                })
                .FirstOrDefaultAsync(ct);
            return tenant is null
                ? Results.Problem(statusCode: 404, title: "Tenant not found")
                : Results.Ok(tenant);
        });

        platformAdmin.MapPut("/tenants/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            UpdateTenantInput input,
            CancellationToken ct) =>
        {
            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (tenant is null)
                return Results.Problem(statusCode: 404, title: "Tenant not found");
            if (input.Name is not null) tenant.Name = input.Name.Trim();
            if (input.Description is not null) tenant.Description = input.Description.Trim();
            if (input.AdminEmail is not null) tenant.AdminEmail = input.AdminEmail.Trim();
            if (input.MaxUsers.HasValue) tenant.MaxUsers = input.MaxUsers.Value;
            if (input.MaxClients.HasValue) tenant.MaxClients = input.MaxClients.Value;
            if (input.Status is not null)
            {
                if (!Enum.TryParse<TenantStatus>(input.Status, true, out var status))
                    return Results.Problem(statusCode: 400, title: "Validation failed", detail: $"Invalid status '{input.Status}'. Valid values: {string.Join(", ", Enum.GetNames<TenantStatus>())}");
                tenant.Status = status;
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        platformAdmin.MapDelete("/tenants/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            CancellationToken ct) =>
        {
            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (tenant is null)
                return Results.Problem(statusCode: 404, title: "Tenant not found");
            tenant.Status = TenantStatus.Deleted;
            tenant.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapPlatformResourceListEndpoints(RouteGroupBuilder platformAdmin)
    {
        platformAdmin.MapGet("/tenants", async (
            AuthDbContext db,
            string? search,
            CancellationToken ct) =>
        {
            var query = db.Tenants.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(t =>
                    t.Slug.Contains(term) ||
                    t.Name.Contains(term) ||
                    (t.Description != null && t.Description.Contains(term)));
            }

            var tenants = await query
                .OrderBy(t => t.CreatedAt)
                .Select(t => new
                {
                    t.Id,
                    t.Slug,
                    t.Name,
                    t.Description,
                    t.IssuerUri,
                    t.Status,
                    t.MaxUsers,
                    t.MaxClients,
                    t.AdminEmail,
                    t.CreatedAt,
                    UserCount = db.Users.Count(u => u.TenantId == t.Id),
                    ClientCount = db.Clients.Count(c => c.TenantId == t.Id)
                })
                .ToListAsync(ct);

            return Results.Ok(tenants.Select(t => new
            {
                t.Id,
                t.Slug,
                t.Name,
                t.Description,
                t.IssuerUri,
                Status = t.Status.ToString(),
                t.MaxUsers,
                t.MaxClients,
                t.AdminEmail,
                t.CreatedAt,
                t.UserCount,
                t.ClientCount
            }));
        }).WithName("PlatformAdminListTenants");

        platformAdmin.MapGet("/clients", async (
            AuthDbContext db,
            string? tenant,
            CancellationToken ct) =>
        {
            var query = db.Clients.AsNoTracking()
                .Join(db.Tenants.AsNoTracking(), c => c.TenantId, t => t.Id, (c, t) => new { Client = c, Tenant = t })
                .Join(db.Realms.AsNoTracking(), x => x.Client.RealmId, r => r.Id, (x, r) => new
                {
                    x.Client.Id,
                    x.Client.ClientId,
                    x.Client.ClientName,
                    x.Client.RequirePkce,
                    x.Client.RequireConsent,
                    x.Client.RequirePar,
                    x.Client.RevokeRefreshOnLogout,
                    x.Client.IsSystemClient,
                    x.Client.GrantTypesJson,
                    x.Client.Scope,
                    x.Client.TenantId,
                    TenantSlug = x.Tenant.Slug,
                    TenantName = x.Tenant.Name,
                    RealmId = r.Id,
                    RealmName = r.Name,
                    HasJwks = !string.IsNullOrEmpty(x.Client.PublicJwksJson) || !string.IsNullOrEmpty(x.Client.PublicJwksUri)
                })
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(tenant))
            {
                var tenantSlug = tenant.Trim();
                query = query.Where(row => row.TenantSlug == tenantSlug);
            }

            var rows = await query
                .OrderBy(row => row.TenantSlug)
                .ThenBy(row => row.ClientId)
                .ToListAsync(ct);

            return Results.Ok(rows.Select(row => new
            {
                row.Id,
                row.ClientId,
                row.ClientName,
                row.TenantId,
                row.TenantSlug,
                row.TenantName,
                row.RealmId,
                row.RealmName,
                row.RequirePkce,
                row.RequireConsent,
                row.RequirePar,
                row.RevokeRefreshOnLogout,
                row.HasJwks,
                row.IsSystemClient,
                GrantTypes = ParseJsonArray(row.GrantTypesJson),
                Scopes = ParseScopeList(row.Scope)
            }));
        }).WithName("PlatformAdminListClients");

        platformAdmin.MapGet("/scopes", async (
            AuthDbContext db,
            string? tenant,
            CancellationToken ct) =>
        {
            var query = db.Scopes.AsNoTracking()
                .GroupJoin(
                    db.Tenants.AsNoTracking(),
                    scope => scope.TenantId,
                    tenantEntity => (Guid?)tenantEntity.Id,
                    (scope, tenants) => new
                    {
                        scope.Name,
                        scope.Description,
                        scope.IsExposed,
                        scope.IsGlobal,
                        scope.TenantId,
                        TenantSlug = tenants.Select(t => t.Slug).FirstOrDefault(),
                        TenantName = tenants.Select(t => t.Name).FirstOrDefault()
                    })
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(tenant))
            {
                var tenantSlug = tenant.Trim();
                query = query.Where(scope => scope.IsGlobal || scope.TenantSlug == tenantSlug);
            }

            var rows = await query
                .OrderBy(scope => scope.IsGlobal ? 0 : 1)
                .ThenBy(scope => scope.TenantSlug)
                .ThenBy(scope => scope.Name)
                .ToListAsync(ct);

            return Results.Ok(rows);
        }).WithName("PlatformAdminListScopes");
    }

    private static void MapPlatformUserAccountEndpoints(RouteGroupBuilder platformAdmin)
    {
        platformAdmin.MapGet("/users/unassigned", async (
            AuthDbContext db,
            [FromQuery] string? search,
            [FromQuery] int? skip,
            [FromQuery] int? take,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var query = db.UserAccounts.AsNoTracking()
                .Where(account => !db.UserTenantMemberships.Any(membership =>
                    membership.UserAccountId == account.Id
                    && membership.Status == TenantMembershipStatus.Active
                    && (membership.ExpiresAt == null || membership.ExpiresAt > now)));

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(account =>
                    account.Username.Contains(term)
                    || (account.Email != null && account.Email.Contains(term))
                    || (account.Name != null && account.Name.Contains(term)));
            }

            var total = await query.CountAsync(ct);
            var accounts = await query
                .OrderBy(account => account.Username)
                .Skip(skip ?? 0)
                .Take(Math.Clamp(take ?? 50, 1, 500))
                .Select(account => new
                {
                    account.Id,
                    account.Username,
                    account.Email,
                    account.Name,
                    account.EmailVerified,
                    account.TotpEnabled,
                    account.LockedOutUntil,
                    account.CreatedAt,
                    MembershipCount = db.UserTenantMemberships.Count(membership => membership.UserAccountId == account.Id),
                    ActiveMembershipCount = db.UserTenantMemberships.Count(membership =>
                        membership.UserAccountId == account.Id
                        && membership.Status == TenantMembershipStatus.Active
                        && (membership.ExpiresAt == null || membership.ExpiresAt > now))
                })
                .ToListAsync(ct);

            return Results.Ok(new { total, items = accounts });
        }).WithName("PlatformAdminListUnassignedUsers");

        platformAdmin.MapGet("/users/unassigned/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var account = await db.UserAccounts.AsNoTracking()
                .Where(account => account.Id == id)
                .Select(account => new
                {
                    account.Id,
                    account.Username,
                    account.Email,
                    account.Name,
                    account.EmailVerified,
                    account.TotpEnabled,
                    account.LockedOutUntil,
                    account.CreatedAt,
                    account.FailedLoginAttempts,
                    account.LastFailedLoginAt,
                    MembershipCount = db.UserTenantMemberships.Count(membership => membership.UserAccountId == account.Id),
                    ActiveMembershipCount = db.UserTenantMemberships.Count(membership =>
                        membership.UserAccountId == account.Id
                        && membership.Status == TenantMembershipStatus.Active
                        && (membership.ExpiresAt == null || membership.ExpiresAt > now))
                })
                .FirstOrDefaultAsync(ct);

            if (account is null || account.ActiveMembershipCount > 0)
            {
                return Results.Problem(statusCode: 404, title: "Unassigned user account not found");
            }

            return Results.Ok(account);
        }).WithName("PlatformAdminGetUnassignedUser");

        platformAdmin.MapDelete("/users/unassigned/{id:guid}", async (
            Guid id,
            AuthDbContext db,
            HttpContext httpContext,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var currentAccountId = GetCurrentUserAccountId(httpContext.User);
            if (currentAccountId == id)
            {
                return Results.Problem(
                    statusCode: 400,
                    title: "Cannot terminate current account",
                    detail: "A platform administrator cannot terminate the currently authenticated account.");
            }

            var account = await db.UserAccounts.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (account is null)
            {
                return Results.Problem(statusCode: 404, title: "Unassigned user account not found");
            }

            var now = DateTimeOffset.UtcNow;
            var hasActiveMembership = await db.UserTenantMemberships.AnyAsync(membership =>
                membership.UserAccountId == id
                && membership.Status == TenantMembershipStatus.Active
                && (membership.ExpiresAt == null || membership.ExpiresAt > now), ct);
            if (hasActiveMembership)
            {
                return Results.Problem(
                    statusCode: 409,
                    title: "Account has active tenant memberships",
                    detail: "Only accounts with no active tenant memberships can be terminated from this endpoint.");
            }

            var resetTokens = await db.PasswordResetTokens
                .Where(token => token.UserAccountId == id)
                .ToListAsync(ct);
            db.PasswordResetTokens.RemoveRange(resetTokens);
            db.UserAccounts.Remove(account);
            await db.SaveChangesAsync(ct);

            loggerFactory.CreateLogger("PlatformUnassignedUsers")
                .LogInformation("Platform admin {AdminUser} terminated unassigned UserAccount {AccountId}",
                    httpContext.User.Identity?.Name ?? "unknown",
                    id);

            return Results.NoContent();
        }).WithName("PlatformAdminTerminateUnassignedUser");
    }

    private static Guid? GetCurrentUserAccountId(ClaimsPrincipal user)
    {
        var userAccountId = user.FindFirstValue(UserClaimTypes.UserAccountId);
        if (Guid.TryParse(userAccountId, out var id))
        {
            return id;
        }

        return GetCurrentUserId(user);
    }

    private static string[] ParseJsonArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string[] ParseScopeList(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return Array.Empty<string>();
        }

        return scope
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Helper method to validate that the current user has access to a provider based on tenant filtering.
    /// Platform admins can access all providers; tenant admins can only access providers in their tenant.
    /// </summary>
    private static async Task<bool> ValidateProviderAccessAsync(
        Guid providerId,
        AuthDbContext db,
        ITenantAccessor tenantAccessor,
        IAuthorizationService authorizationService,
        HttpContext httpContext,
        CancellationToken ct)
    {
        // Check if user is platform admin
        var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
        if (platformAdminResult.Succeeded)
        {
            // Platform admins can access all providers - just verify it exists
            return await db.IdentityProviders.AsNoTracking().AnyAsync(p => p.Id == providerId, ct);
        }

        // For tenant admins, check if provider belongs to their tenant
        var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
        if (!currentTenantId.HasValue)
        {
            return false; // No tenant context
        }

        return await db.IdentityProviders.AsNoTracking()
            .AnyAsync(p => p.Id == providerId && p.TenantId == currentTenantId.Value, ct);
    }

    // ===== CLIENT SECRETS MANAGEMENT =====

    private static void MapClientSecretsEndpoints(RouteGroupBuilder admin)
    {
        // GET /admin/api/clients/{clientId}/secrets - List all secrets for a client
        admin.MapGet("/clients/{clientId:guid}/secrets", async (
            Guid clientId,
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
            var isPlatformAdmin = platformAdminResult.Succeeded;

            // Verify client exists and user has access
            var clientQuery = db.Clients.AsNoTracking().Where(c => c.Id == clientId);
            if (!isPlatformAdmin)
            {
                var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
                if (!currentTenantId.HasValue)
                {
                    return Results.Problem(statusCode: 403, title: "No tenant context");
                }
                clientQuery = clientQuery.Where(c => c.TenantId == currentTenantId.Value);
            }

            var client = await clientQuery.FirstOrDefaultAsync(ct);
            if (client is null)
            {
                return Results.Problem(statusCode: 404, title: "Client not found");
            }
            if (client.IsSystemClient)
            {
                return Results.Problem(statusCode: 403, title: "System client is read-only");
            }

            // Get all secrets for this client
            var secrets = await db.ClientSecrets
                .AsNoTracking()
                .Where(s => s.ClientId == clientId)
                .OrderByDescending(s => s.CreatedAtUtc)
                .Select(s => new
                {
                    s.Id,
                    s.Description,
                    s.CreatedAtUtc,
                    s.ActivatedAtUtc,
                    s.ExpiresAtUtc,
                    s.RevokedAtUtc,
                    s.IsPrimary,
                    s.CreatedBy,
                    s.ActivatedBy,
                    s.RevokedBy,
                    s.LastUsedAtUtc,
                    s.UsageCount,
                    Status = s.RevokedAtUtc != null ? "revoked" :
                             s.ExpiresAtUtc != null && s.ExpiresAtUtc < DateTime.UtcNow ? "expired" :
                             s.ActivatedAtUtc == null ? "inactive" :
                             s.IsPrimary ? "primary" : "active"
                })
                .ToListAsync(ct);

            return Results.Ok(new { clientId, clientName = client.ClientName, secrets });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveRead);

        // POST /admin/api/clients/{clientId}/secrets - Create new secret
        admin.MapPost("/clients/{clientId:guid}/secrets", async (
            Guid clientId,
            CreateSecretRequest request,
            AuthDbContext db,
            IClientStore clientStore,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
            var isPlatformAdmin = platformAdminResult.Succeeded;

            // Verify client exists and user has access
            var clientQuery = db.Clients.AsNoTracking().Where(c => c.Id == clientId);
            if (!isPlatformAdmin)
            {
                var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
                if (!currentTenantId.HasValue)
                {
                    return Results.Problem(statusCode: 403, title: "No tenant context");
                }
                clientQuery = clientQuery.Where(c => c.TenantId == currentTenantId.Value);
            }

            var client = await clientQuery.FirstOrDefaultAsync(ct);
            if (client is null)
            {
                return Results.Problem(statusCode: 404, title: "Client not found");
            }
            if (client.IsSystemClient)
            {
                return Results.Problem(statusCode: 403, title: "System client is read-only");
            }

            // Check max active secrets limit (3)
            var activeCount = await db.ClientSecrets
                .Where(s => s.ClientId == clientId && s.ActivatedAtUtc != null && s.RevokedAtUtc == null)
                .CountAsync(ct);

            if (activeCount >= 3)
            {
                return Results.Problem(
                    statusCode: 400,
                    title: "Maximum active secrets reached",
                    detail: "A client can have a maximum of 3 active secrets. Revoke an existing secret before creating a new one.");
            }

            // Generate secure random secret (32 bytes = 256 bits)
            var secretValue = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

            // Calculate expiry if requested
            DateTime? expiresAtUtc = null;
            if (request.ExpiresInDays.HasValue)
            {
                if (request.ExpiresInDays.Value < 1 || request.ExpiresInDays.Value > 730)
                {
                    return Results.Problem(
                        statusCode: 400,
                        title: "Invalid expiry period",
                        detail: "Expiry must be between 1 and 730 days (2 years).");
                }
                expiresAtUtc = DateTime.UtcNow.AddDays(request.ExpiresInDays.Value);
            }

            // Get current user
            var username = httpContext.User.Identity?.Name ?? "system";

            // Create secret
            var secret = await clientStore.CreateSecretAsync(
                clientId,
                secretValue,
                request.Description,
                username,
                expiresAtUtc,
                ct);

            // Activate immediately if requested
            if (request.ActivateImmediately)
            {
                await clientStore.ActivateSecretAsync(clientId, secret.Id, username, ct);
                secret.ActivatedAtUtc = DateTime.UtcNow;
                secret.ActivatedBy = username;
            }

            // Return secret value (ONLY time it's ever returned!)
            return Results.Ok(new
            {
                secretId = secret.Id,
                secretValue, // ⚠️ CRITICAL: Only returned once!
                description = secret.Description,
                createdAtUtc = secret.CreatedAtUtc,
                expiresAtUtc = secret.ExpiresAtUtc,
                activated = secret.ActivatedAtUtc != null,
                warning = "Save this secret now. You won't be able to see it again."
            });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        // POST /admin/api/clients/{clientId}/secrets/{secretId}/activate - Activate a secret
        admin.MapPost("/clients/{clientId:guid}/secrets/{secretId:guid}/activate", async (
            Guid clientId,
            Guid secretId,
            AuthDbContext db,
            IClientStore clientStore,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!await VerifyMutableClientAccess(clientId, db, tenantAccessor, authorizationService, httpContext, ct))
            {
                return Results.Problem(statusCode: 404, title: "Client not found or access denied");
            }

            var username = httpContext.User.Identity?.Name ?? "system";
            var success = await clientStore.ActivateSecretAsync(clientId, secretId, username, ct);

            if (!success)
            {
                return Results.Problem(statusCode: 404, title: "Secret not found");
            }

            await clientStore.InvalidateClientCacheAsync(
                (await db.Clients.FirstOrDefaultAsync(c => c.Id == clientId, ct))?.ClientId ?? string.Empty,
                tenantAccessor.CurrentTenant?.TenantId ?? Guid.Empty,
                ct);

            return Results.Ok(new { success = true, activatedAtUtc = DateTime.UtcNow });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        // POST /admin/api/clients/{clientId}/secrets/{secretId}/set-primary - Set secret as primary
        admin.MapPost("/clients/{clientId:guid}/secrets/{secretId:guid}/set-primary", async (
            Guid clientId,
            Guid secretId,
            AuthDbContext db,
            IClientStore clientStore,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!await VerifyMutableClientAccess(clientId, db, tenantAccessor, authorizationService, httpContext, ct))
            {
                return Results.Problem(statusCode: 404, title: "Client not found or access denied");
            }

            var username = httpContext.User.Identity?.Name ?? "system";
            var success = await clientStore.SetPrimarySecretAsync(clientId, secretId, username, ct);

            if (!success)
            {
                return Results.Problem(statusCode: 404, title: "Secret not found or not active");
            }

            await clientStore.InvalidateClientCacheAsync(
                (await db.Clients.FirstOrDefaultAsync(c => c.Id == clientId, ct))?.ClientId ?? string.Empty,
                tenantAccessor.CurrentTenant?.TenantId ?? Guid.Empty,
                ct);

            return Results.Ok(new { success = true });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);

        // DELETE /admin/api/clients/{clientId}/secrets/{secretId} - Revoke a secret
        admin.MapDelete("/clients/{clientId:guid}/secrets/{secretId:guid}", async (
            Guid clientId,
            Guid secretId,
            AuthDbContext db,
            IClientStore clientStore,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (!await VerifyMutableClientAccess(clientId, db, tenantAccessor, authorizationService, httpContext, ct))
            {
                return Results.Problem(statusCode: 404, title: "Client not found or access denied");
            }

            var username = httpContext.User.Identity?.Name ?? "system";
            var success = await clientStore.RevokeSecretAsync(clientId, secretId, username, ct);

            if (!success)
            {
                return Results.Problem(
                    statusCode: 400,
                    title: "Cannot revoke secret",
                    detail: "Secret not found or cannot revoke the last active secret (would lock out client).");
            }

            await clientStore.InvalidateClientCacheAsync(
                (await db.Clients.FirstOrDefaultAsync(c => c.Id == clientId, ct))?.ClientId ?? string.Empty,
                tenantAccessor.CurrentTenant?.TenantId ?? Guid.Empty,
                ct);

            return Results.Ok(new { success = true, revokedAtUtc = DateTime.UtcNow });
        })
            .WithOperation(TenantAdminOperationKind.SecuritySensitiveWrite);
    }

    private static async Task<bool> VerifyClientAccess(
        Guid clientId,
        AuthDbContext db,
        ITenantAccessor tenantAccessor,
        IAuthorizationService authorizationService,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
        var isPlatformAdmin = platformAdminResult.Succeeded;

        var clientQuery = db.Clients.AsNoTracking().Where(c => c.Id == clientId);
        if (!isPlatformAdmin)
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue) return false;
            clientQuery = clientQuery.Where(c => c.TenantId == currentTenantId.Value);
        }

        return await clientQuery.AnyAsync(ct);
    }

    private static async Task<bool> VerifyMutableClientAccess(
        Guid clientId,
        AuthDbContext db,
        ITenantAccessor tenantAccessor,
        IAuthorizationService authorizationService,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
        var isPlatformAdmin = platformAdminResult.Succeeded;

        var clientQuery = db.Clients.AsNoTracking().Where(c => c.Id == clientId && !c.IsSystemClient);
        if (!isPlatformAdmin)
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue) return false;
            clientQuery = clientQuery.Where(c => c.TenantId == currentTenantId.Value);
        }

        return await clientQuery.AnyAsync(ct);
    }

    public record CreateSecretRequest(
        string? Description = null,
        int? ExpiresInDays = null,
        bool ActivateImmediately = false
    );

    public record SeedTenantRequest(
        string TenantSlug,
        string TenantName,
        string? AdminEmail = null,
        string? AdminPassword = null
    );

    /// <summary>
    /// Request to migrate user credentials in batches.
    /// </summary>
    public record MigrateBatchRequest(
        int BatchSize = 100,
        int Skip = 0
    );

    private static void MapTenantIconEndpoints(RouteGroupBuilder admin)
    {
        // GET /admin/api/tenants/{tenantId}/icon - Serve tenant icon
        admin.MapGet("/tenants/{tenantId:guid}/icon", async (
            Guid tenantId,
            MrWhoOidc.Auth.Services.ITenantIconService iconService,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("TenantIcon");
            logger.LogInformation("GET tenant icon request for tenant {TenantId} from user {UserId}",
                tenantId, httpContext.User.Identity?.Name ?? "anonymous");

            // Check if user is platform admin
            var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
            var isPlatformAdmin = platformAdminResult.Succeeded;
            logger.LogDebug("User is platform admin: {IsPlatformAdmin}", isPlatformAdmin);

            // Tenant access validation for non-platform admins
            if (!isPlatformAdmin)
            {
                var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
                if (!currentTenantId.HasValue || currentTenantId.Value != tenantId)
                {
                    logger.LogWarning("Access denied: User not authorized for tenant {TenantId}, current tenant: {CurrentTenantId}",
                        tenantId, currentTenantId);
                    return Results.Problem(statusCode: 403, title: "Access denied");
                }
            }

            var icon = await iconService.GetTenantIconAsync(tenantId, ct);
            if (icon == null)
            {
                logger.LogDebug("No icon found for tenant {TenantId}", tenantId);
                return Results.NotFound();
            }

            logger.LogDebug("Serving icon {IconId} for tenant {TenantId}", icon.Id, tenantId);
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(icon.FileData, icon.ContentType, icon.FileName);
        })
            .WithOperation(TenantAdminOperationKind.Read);

        // POST /admin/api/tenants/{tenantId}/icon - Upload tenant icon
        admin.MapPost("/tenants/{tenantId:guid}/icon", async (
            Guid tenantId,
            MrWhoOidc.Auth.Services.ITenantIconService iconService,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("TenantIcon");
            logger.LogInformation("POST tenant icon upload request for tenant {TenantId} from user {UserId}",
                tenantId, httpContext.User.Identity?.Name ?? "anonymous");

            try
            {
                // Check if user is platform admin
                var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
                var isPlatformAdmin = platformAdminResult.Succeeded;
                logger.LogDebug("User is platform admin: {IsPlatformAdmin}", isPlatformAdmin);

                // Tenant access validation for non-platform admins
                if (!isPlatformAdmin)
                {
                    var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
                    if (!currentTenantId.HasValue || currentTenantId.Value != tenantId)
                    {
                        logger.LogWarning("Access denied: User not authorized for tenant {TenantId}, current tenant: {CurrentTenantId}",
                            tenantId, currentTenantId);
                        return Results.Problem(statusCode: 403, title: "Access denied");
                    }
                }

                // Check if request has file
                if (!httpContext.Request.HasFormContentType)
                {
                    logger.LogWarning("Invalid content type for tenant {TenantId}", tenantId);
                    return Results.Problem(statusCode: 400, title: "Invalid content type", detail: "Expected multipart/form-data");
                }

                var form = await httpContext.Request.ReadFormAsync(ct);
                var file = form.Files.FirstOrDefault();
                if (file == null || file.Length == 0)
                {
                    logger.LogWarning("No file provided for tenant {TenantId}", tenantId);
                    return Results.Problem(statusCode: 400, title: "No file provided");
                }

                logger.LogDebug("Processing file upload for tenant {TenantId}: {FileName}, Size: {FileSize}, ContentType: {ContentType}",
                    tenantId, file.FileName, file.Length, file.ContentType);

                // The size is checked before the file is copied into memory: the form reader reports the length
                // without buffering it here, so an oversized upload is refused instead of allocated.
                if (file.Length > TenantIconService.MaxIconBytes)
                {
                    logger.LogWarning("Rejected the icon upload for tenant {TenantId}: {FileSize} bytes exceed the limit of {MaxBytes}",
                        tenantId, file.Length, TenantIconService.MaxIconBytes);
                    return Results.Problem(statusCode: 413, title: "File too large",
                        detail: $"The icon must not be larger than {TenantIconService.MaxIconBytes} bytes.");
                }

                byte[] fileData;
                using (var stream = file.OpenReadStream())
                using (var memoryStream = new MemoryStream())
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                    {
                        if (memoryStream.Length + read > TenantIconService.MaxIconBytes)
                        {
                            logger.LogWarning("Rejected the icon upload for tenant {TenantId}: the file is larger than the limit of {MaxBytes}",
                                tenantId, TenantIconService.MaxIconBytes);
                            return Results.Problem(statusCode: 413, title: "File too large",
                                detail: $"The icon must not be larger than {TenantIconService.MaxIconBytes} bytes.");
                        }

                        await memoryStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    }

                    fileData = memoryStream.ToArray();
                }

                var iconId = await iconService.UploadIconAsync(tenantId, file.FileName ?? "icon", file.ContentType ?? "image/png", fileData, ct);

                logger.LogInformation("Successfully uploaded icon {IconId} for tenant {TenantId}", iconId, tenantId);
                return Results.Created($"/admin/api/tenants/{tenantId}/icon", new { id = iconId, fileName = file.FileName });
            }
            catch (ArgumentException ex)
            {
                logger.LogWarning(ex, "Invalid file upload for tenant {TenantId}: {ErrorMessage}", tenantId, ex.Message);
                return Results.Problem(statusCode: 400, title: "Invalid file", detail: ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error uploading icon for tenant {TenantId}: {ErrorMessage}", tenantId, ex.Message);
                return Results.Problem(statusCode: 500, title: "Upload failed", detail: "An error occurred while uploading the icon");
            }
        })
            .WithOperation(TenantAdminOperationKind.Write);

        // DELETE /admin/api/tenants/{tenantId}/icon - Delete tenant icon
        admin.MapDelete("/tenants/{tenantId:guid}/icon", async (
            Guid tenantId,
            MrWhoOidc.Auth.Services.ITenantIconService iconService,
            ITenantAccessor tenantAccessor,
            IAuthorizationService authorizationService,
            HttpContext httpContext,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("TenantIcon");
            logger.LogInformation("DELETE tenant icon request for tenant {TenantId} from user {UserId}",
                tenantId, httpContext.User.Identity?.Name ?? "anonymous");

            // Check if user is platform admin
            var platformAdminResult = await authorizationService.AuthorizeAsync(httpContext.User, "platform-admin");
            var isPlatformAdmin = platformAdminResult.Succeeded;
            logger.LogDebug("User is platform admin: {IsPlatformAdmin}", isPlatformAdmin);

            // Tenant access validation for non-platform admins
            if (!isPlatformAdmin)
            {
                var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
                if (!currentTenantId.HasValue || currentTenantId.Value != tenantId)
                {
                    logger.LogWarning("Access denied: User not authorized for tenant {TenantId}, current tenant: {CurrentTenantId}",
                            tenantId, currentTenantId);
                    return Results.Problem(statusCode: 403, title: "Access denied");
                    }
            }

            var success = await iconService.DeleteTenantIconAsync(tenantId, ct);
            if (!success)
            {
                logger.LogWarning("Icon not found for tenant {TenantId}", tenantId);
                return Results.NotFound();
            }

            logger.LogInformation("Successfully deleted icon for tenant {TenantId}", tenantId);
            return Results.NoContent();
        })
            .WithOperation(TenantAdminOperationKind.Write);
    }

    // ── Domain claim endpoints ────────────────────────────────────────────────

    /// <summary>
    /// Platform-admin override for domain claims that cannot be verified by DNS. Requires a reason; audited.
    /// </summary>
    private static void MapPlatformDomainClaimEndpoints(RouteGroupBuilder platformAdmin)
    {
        platformAdmin.MapPost("/domain-claims/{id:guid}/verify-manually", async (
            Guid id,
            ManualDomainVerificationInput input,
            ITenantDomainClaimService domainClaims,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reason))
                return Results.Problem(statusCode: 400, title: "A reason is required");

            var sub = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var verified = await domainClaims.MarkClaimVerifiedManuallyAsync(
                id,
                Guid.TryParse(sub, out var actorId) ? actorId : null,
                httpContext.User.Identity?.Name,
                input.Reason,
                ct);
            return verified ? Results.Ok(new { id, status = TenantDomainClaimStatus.Verified }) : Results.NotFound();
        });
    }

    private sealed record ManualDomainVerificationInput(string? Reason);

    private static void MapDomainClaimEndpoints(RouteGroupBuilder group)
    {
        // R2: verification proves domain ownership by DNS: a TXT record at _mrwho-challenge.<domain> carrying the
        // claim's token. Tenant admins can no longer self-verify an arbitrary domain (and auto-join its users).
        group.MapPost("/domain-claims/{id:guid}/verify", async (
            Guid id,
            ITenantDomainClaimService domainClaims,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var result = await domainClaims.VerifyClaimAsync(currentTenantId.Value, id, ct);
            return result.Outcome switch
            {
                TenantDomainClaimVerificationOutcome.NotFound => Results.NotFound(),
                TenantDomainClaimVerificationOutcome.Revoked => Results.Problem(statusCode: 400, title: "Cannot verify revoked claim"),
                TenantDomainClaimVerificationOutcome.RecordNotFound => Results.Problem(
                    statusCode: 409,
                    title: "Verification record not found",
                    detail: $"Publish a DNS TXT record at {result.DnsName} with the value {result.DnsValue}, then retry.",
                    extensions: new Dictionary<string, object?> { ["dnsName"] = result.DnsName, ["dnsValue"] = result.DnsValue }),
                _ => Results.Ok(new { id, domain = result.Domain, status = TenantDomainClaimStatus.Verified })
            };
        })
            .WithOperation(TenantAdminOperationKind.Write);

        group.MapGet("/domain-claims", async (
            AuthDbContext db,
            ITenantAccessor tenantAccessor,
            CancellationToken ct) =>
        {
            var currentTenantId = tenantAccessor.CurrentTenant?.TenantId;
            if (!currentTenantId.HasValue)
                return Results.Problem(statusCode: 403, title: "No tenant context");

            var claims = await db.TenantDomainClaims
                .AsNoTracking()
                .Where(c => c.TenantId == currentTenantId.Value)
                .OrderBy(c => c.Status == TenantDomainClaimStatus.Revoked)
                .ThenBy(c => c.Domain)
                .Select(c => new
                {
                    c.Id,
                    c.Domain,
                    Status = c.Status.ToString(),
                    // What the domain owner must publish to verify a pending claim.
                    DnsName = c.Status == TenantDomainClaimStatus.PendingVerification ? c.VerificationDnsName : null,
                    DnsValue = c.Status == TenantDomainClaimStatus.PendingVerification ? c.VerificationDnsValue : null
                })
                .ToListAsync(ct);

            return Results.Ok(claims);
        })
            .WithOperation(TenantAdminOperationKind.Read);
    }
}
