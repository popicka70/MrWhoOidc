using System;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MrWhoOidc.WebAuth.Infrastructure;
using MrWhoOidc.WebAuth.Infrastructure.Startup;
using MrWhoOidc.WebAuth.Middleware;
using MrWhoOidc.WebAuth.Observability;
using Microsoft.AspNetCore.Http;

namespace MrWhoOidc.WebAuth.Infrastructure.Pipeline;

/// <summary>
/// Encapsulates the standard HTTP middleware pipeline for the OIDC server host.
/// Extracted from Program.cs to reduce composition root size while preserving ordering.
/// </summary>
public static class PipelineExtensions
{
    public static WebApplication UseMrWhoOidcPipeline(this WebApplication app, TaskCompletionSource<bool> migrationCompletionSource)
    {
        // Wait for migrations to complete before processing any requests
        // This middleware must be very early in the pipeline, before UseRouting
        app.Use(async (context, next) =>
        {
            // Wait for migrations to complete (will be instant after first completion)
            await migrationCompletionSource.Task;
            await next(context);
        });

        // Forwarded headers: safe-by-default (loopback only) unless explicitly configured.
        // NOTE: Never trust X-Forwarded-* from arbitrary clients in production.
        var forwardedEnabled = ForwardedHeadersConfigurator.TryBuild(app.Configuration, app.Environment, app.Logger, out var fwdOptions);
        if (app.Configuration.GetValue<bool>("Security:CertificateForwarding:Enabled"))
        {
            // Strip the forwarded client certificate unless it comes from a trusted proxy; this must see the
            // real TCP peer, i.e. run before UseForwardedHeaders rewrites RemoteIpAddress.
            var trustAll = app.Configuration.GetValue<bool>("ForwardedHeaders:UnsafeTrustAll")
                           || app.Configuration.GetValue<bool>("Testing:UnsafeTrustAllForwardedHeaders");
            app.UseForwardedClientCertificateGuard(forwardedEnabled ? fwdOptions : null, trustAll, app.Logger);
        }

        if (forwardedEnabled)
        {
            app.UseForwardedHeaders(fwdOptions);
        }

        // Optional host allow-list enforcement (recommended in production when honoring X-Forwarded-Host).
        // Controlled via ForwardedHeaders:EnforceHostAllowList.
        app.UseMiddleware<HostAllowListMiddleware>();

        if (app.Configuration.GetValue<bool>("Security:CertificateForwarding:Enabled"))
        {
            app.UseCertificateForwarding();
        }

        var requireHttps = ResolveHttpsRedirectionRequirement(app);

        var exposeDetailedErrors = app.Environment.IsDevelopment()
            && app.Configuration.GetValue<bool>("Diagnostics:ExposeDetailedErrors");
        if (exposeDetailedErrors)
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/Error");
        }

        if (!app.Environment.IsDevelopment())
        {
            app.UseHsts();
        }

        // HTTPS redirection is controlled by Security:HttpsRedirectMode:
        // - Always: always redirect HTTP->HTTPS
        // - Never: never redirect
        // - Auto (default): redirect only when app is configured with an HTTPS endpoint/certificate
        // Legacy Security:RequireHttps (if present) still acts as an explicit override.
        if (requireHttps)
        {
            app.UseHttpsRedirection();
        }

        // Security headers for user-facing HTML pages (Razor Pages).
        // Kept separate from protocol endpoints to avoid breaking OAuth/OIDC responses.
        app.UseMiddleware<SecurityHeadersMiddleware>();

        app.UseMiddleware<CorrelationTrackingMiddleware>();
        app.UseWhen(static ctx => ctx.Request.Path.StartsWithSegments("/admin/api", StringComparison.OrdinalIgnoreCase), branch =>
        {
            branch.UseMiddleware<AdminCorrelationMiddleware>();
        });

        // Diagnostics for 400s (safe metadata only). Note: Kestrel parse-time rejects won't reach this.
        if (app.Environment.IsDevelopment())
        {
            app.UseMiddleware<BadRequestDiagnosticsMiddleware>();
        }

        app.UseRouting();

        // Multi-tenancy: resolve tenant from path early in pipeline
        app.UseTenantResolution();

        // Session storage (required for tenant discovery flow)
        app.UseSession();

        // Track tenant selections in session for tenant-unaware routes
        app.UseMiddleware<TenantSelectionTrackingMiddleware>();

        // Localization (single supported culture placeholder; future expansion can move to configuration)
        var supportedCultures = new[] { "en-US" };
        var localizationOptions = new RequestLocalizationOptions()
            .SetDefaultCulture(supportedCultures[0])
            .AddSupportedCultures(supportedCultures)
            .AddSupportedUICultures(supportedCultures);
        app.UseRequestLocalization(localizationOptions);

        app.UseCors();

        // Rate limiting must run BEFORE authentication so that brute-force requests
        // do not reach the authentication pipeline. Placing it after UseAuthentication()
        // would allow attackers to exhaust auth resources before being throttled.
        // The limiter increments through IDistributedStateStore, so its budget is shared by
        // every replica regardless of the selected backend.
        app.UseMiddleware<DistributedRateLimiterMiddleware>();
        app.UseRateLimiter();

        app.UseAuthentication();
        // User impersonation overlays the target principal after the actor cookie is validated and before any
        // membership or authorization decision. Control paths keep the administrator principal.
        app.UseUserImpersonation();
        // Consent-based user assistance uses a separate durable session and a separate overlay; the middleware
        // skips control paths and skips when an admin-impersonation overlay is already installed.
        app.UseUserAssistance();
        // Needs the authenticated (overlaid) user, so it cannot live in UseTenantResolution() above.
        app.UseTenantMembership();
        app.UseAuthorization();

        // D17: tenantless platform surfaces (/platform-admin, /health) run in an explicit cross-tenant system scope.
        app.UseMiddleware<MrWhoOidc.WebAuth.Middleware.PlatformSystemScopeMiddleware>();

        app.Use(async (context, next) =>
        {
            if (TryMapLegacyLicensePageRedirect(context.Request.Path, out var redirectPath))
            {
                context.Response.Redirect(redirectPath, permanent: false);
                return;
            }

            await next(context);
        });

        // Tenant-aware redirect: redirect users from tenant-unaware URLs to tenant-specific versions
        app.UseTenantAwareRedirect();

        // Handle status code pages (must be after authentication/authorization)
        // IMPORTANT: Only handle 4xx/5xx status codes for user-facing pages. Do NOT transform API/protocol responses.
        app.UseStatusCodePages(async context =>
        {
            var http = context.HttpContext;
            var response = http.Response;
            var request = http.Request;

            // If protocol/auth headers are present or JSON content is being returned, do not interfere
            var contentType = response.ContentType ?? string.Empty;
            if (response.Headers.ContainsKey("WWW-Authenticate") ||
                response.Headers.ContainsKey("DPoP-Nonce") ||
                contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                return; // preserve original response (e.g., OAuth/DPoP challenges)
            }

            // Skip status code page for API/protocol endpoints
            var p = request.Path;
            if (p.StartsWithSegments("/.well-known", out _) ||
                p.StartsWithSegments("/jwks", out _) ||
                p.StartsWithSegments("/token", out _) ||
                p.StartsWithSegments("/revoke", out _) ||
                p.StartsWithSegments("/introspect", out _) ||
                p.StartsWithSegments("/par", out _) ||
                p.StartsWithSegments("/userinfo", out _) ||
                p.StartsWithSegments("/api", out _) ||
                p.StartsWithSegments("/connect", out _) ||
                p.StartsWithSegments("/auth/external", out _))
            {
                return; // leave status code and body untouched
            }

            // For user-facing routes, re-execute pipeline to render error page
            // For 404 errors, include kebab-case URL suggestion if applicable
            var originalPath = request.Path.Value ?? "/";

            if (response.StatusCode == 404)
            {
                // Check if PascalCase URL might have kebab-case equivalent
                var suggestion = MrWhoOidc.WebAuth.Extensions.UrlConversionHelper.SuggestKebabCase(originalPath);

                request.Path = "/NotFound";
                if (!string.IsNullOrEmpty(suggestion))
                {
                    request.QueryString = new QueryString($"?path={Uri.EscapeDataString(originalPath)}&suggestion={Uri.EscapeDataString(suggestion)}");
                }
                else
                {
                    request.QueryString = new QueryString($"?path={Uri.EscapeDataString(originalPath)}");
                }
            }
            else
            {
                // Other status codes (401, 403, 500, etc.)
                request.Path = "/Error";
                request.QueryString = new QueryString($"?statusCode={response.StatusCode}");
            }

            await context.Next(http);
        });

        // Conditionally map static assets (skipped in certain test scenarios)
        if (!app.Configuration.GetValue<bool>("Testing:DisableStaticAssets"))
        {
            app.MapStaticAssets();
        }

        return app;
    }

    private static bool ResolveHttpsRedirectionRequirement(WebApplication app)
    {
        var legacyRequireHttps = app.Configuration.GetValue<bool?>("Security:RequireHttps");
        if (legacyRequireHttps.HasValue)
        {
            return legacyRequireHttps.Value;
        }

        var mode = app.Configuration["Security:HttpsRedirectMode"];
        if (string.Equals(mode, "always", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(mode, "never", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Auto mode (default): redirect only if app is configured to terminate HTTPS itself.
        return HttpsCertificateStartupValidator.RequiresHttpsEndpoint(app.Configuration);
    }

    private static bool TryMapLegacyLicensePageRedirect(PathString path, out string redirectPath)
    {
        redirectPath = string.Empty;

        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Length > 1 ? value.TrimEnd('/') : value;
        var tenantPrefix = string.Empty;
        var routePath = normalized;

        if (normalized.StartsWith("/t/", StringComparison.OrdinalIgnoreCase))
        {
            var afterSlug = normalized.IndexOf('/', 3);
            if (afterSlug <= 3)
            {
                return false;
            }

            var slug = normalized[3..afterSlug];
            if (!MrWhoOidc.Auth.MultiTenancy.TenantSlug.IsValid(slug))
            {
                return false;
            }

            tenantPrefix = $"/t/{slug}";
            routePath = normalized[afterSlug..];
        }

        string? targetSuffix = routePath.ToLowerInvariant() switch
        {
            "/admin/license" => "/admin/clients",
            "/admin/license/platform" => "/platform-admin",
            "/platform-admin/license" => "/platform-admin",
            _ => null
        };

        if (targetSuffix is null)
        {
            return false;
        }

        var candidate = string.Concat(tenantPrefix, targetSuffix);
        if (!MrWhoOidc.WebAuth.Infrastructure.Security.SafeRedirect.IsSafeLocalPath(candidate))
        {
            return false;
        }

        redirectPath = candidate;
        return true;
    }
}
