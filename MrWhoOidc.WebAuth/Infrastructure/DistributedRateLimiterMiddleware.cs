using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MrWhoOidc.WebAuth.Infrastructure.DistributedState;

namespace MrWhoOidc.WebAuth.Infrastructure;

public class DistributedRateLimiterMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IDistributedStateStore _store;
    private readonly ILogger<DistributedRateLimiterMiddleware> _logger;

    public DistributedRateLimiterMiddleware(RequestDelegate next, IDistributedStateStore store, ILogger<DistributedRateLimiterMiddleware> logger)
    {
        _next = next;
        _store = store;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value?.ToLowerInvariant();
        if (string.IsNullOrEmpty(path))
        {
            await _next(context);
            return;
        }

        // Client-authenticated OAuth endpoints (and tenant-prefixed equivalents). The client_id is not yet
        // authenticated here, so the partition is tenant + client_id + caller IP (see RateLimitPartitionKeys).
        var oauthPolicy = IsEndpoint(path, "/token") ? "token"
            : IsEndpoint(path, "/introspect") ? "introspect"
            : IsEndpoint(path, "/par") ? "par"
            : IsEndpoint(path, "/revoke") ? "revoke"
            : null;
        if (oauthPolicy is not null)
        {
            var form = await TryReadFormAsync(context);
            if (form is not null)
            {
                var formClientId = form["client_id"].ToString();
                if (!string.IsNullOrEmpty(formClientId))
                {
                    // Lets synchronous limiter partitions (e.g. rl-par) use the value without reading the body.
                    context.Items[RateLimitPartitionKeys.FormClientIdItemKey] = formClientId;
                }
            }

            var limit = 60;
            if (oauthPolicy == "token")
            {
                var isExchange = string.Equals(form?["grant_type"].ToString(), "urn:ietf:params:oauth:grant-type:token-exchange", StringComparison.Ordinal);
                oauthPolicy = isExchange ? "token-exchange" : "token";
                limit = isExchange ? 40 : 100;
            }
            else if (oauthPolicy == "introspect")
            {
                limit = 80;
            }

            var key = RateLimitPartitionKeys.ForClient(context, RateLimitPartitionKeys.GetClientId(context));
            var (allowed, retryAfter, remaining, effectiveLimit, resetAt) = await TryConsumeAsync(oauthPolicy, key, limit, TimeSpan.FromMinutes(1));
            if (!allowed)
            {
                WriteRateLimitHeaders(context, retryAfter, remaining, effectiveLimit, resetAt);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("Too Many Requests");
                return;
            }
        }

        // --- Delegated Access rate limits ---
        // Partition by authenticated user (when present) and caller IP — never by unauthenticated Basic header alone.

        // Rate-limit delegation create: /account/delegated-access/create (POST)
        if (IsEndpoint(path, "/account/delegated-access/create"))
        {
            string key = ExtractUserOrIpPartitionKey(context);
            var (allowed, retryAfter, remaining, limit, resetAt) = await TryConsumeAsync("delegation-create", key, 5, TimeSpan.FromMinutes(1));
            if (!allowed)
            {
                WriteRateLimitHeaders(context, retryAfter, remaining, limit, resetAt);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("Too Many Requests");
                return;
            }
        }

        // Rate-limit delegation accept: /account/delegated-access/invitations/{token} (POST)
        // Match prefix since the token segment is variable.
        if (IsTenantAwarePrefix(path, "/account/delegated-access/invitations/"))
        {
            string key = ExtractUserOrIpPartitionKey(context);
            var (allowed, retryAfter, remaining, limit, resetAt) = await TryConsumeAsync("delegation-accept", key, 10, TimeSpan.FromMinutes(1));
            if (!allowed)
            {
                WriteRateLimitHeaders(context, retryAfter, remaining, limit, resetAt);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("Too Many Requests");
                return;
            }
        }

        // Rate-limit delegation activate: /account/delegated-access/{id}/activate (POST)
        // Match the fixed suffix after the variable grant-id segment.
        var normalizedPath = NormalizePath(path);
        if (normalizedPath.EndsWith("/activate", StringComparison.Ordinal) && normalizedPath.Contains("/delegated-access/", StringComparison.Ordinal))
        {
            string key = ExtractUserOrIpPartitionKey(context);
            var (allowed, retryAfter, remaining, limit, resetAt) = await TryConsumeAsync("delegation-activate", key, 20, TimeSpan.FromMinutes(1));
            if (!allowed)
            {
                WriteRateLimitHeaders(context, retryAfter, remaining, limit, resetAt);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("Too Many Requests");
                return;
            }
        }

        await _next(context);
    }

    /// <summary>
    /// Returns true if the request path matches the given endpoint, accounting for
    /// trailing slashes and tenant-prefixed paths (e.g. /t/{slug}/token/ as well as /token/).
    /// </summary>
    private static bool IsEndpoint(string lowerPath, string endpoint)
    {
        var normalizedPath = NormalizePath(lowerPath);
        var normalizedEndpoint = NormalizePath(endpoint);
        if (normalizedPath == normalizedEndpoint) return true;
        // Tenant-prefixed: /t/{slug}{endpoint}
        var tenantSuffix = ExtractTenantSuffix(normalizedPath);
        return tenantSuffix is not null && tenantSuffix == normalizedEndpoint;
    }

    private static bool IsTenantAwarePrefix(string lowerPath, string prefix)
    {
        if (lowerPath.StartsWith(prefix, StringComparison.Ordinal)) return true;
        var tenantSuffix = ExtractTenantSuffix(lowerPath);
        return tenantSuffix is not null && tenantSuffix.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string NormalizePath(string path)
        => path.Length > 1 ? path.TrimEnd('/') : path;

    private static string? ExtractTenantSuffix(string lowerPath)
    {
        if (!lowerPath.StartsWith("/t/", StringComparison.Ordinal))
        {
            return null;
        }

        var afterSlug = lowerPath.IndexOf('/', 3); // skip past /t/
        return afterSlug >= 0 ? lowerPath[afterSlug..] : null;
    }

    private static string ExtractUserOrIpPartitionKey(HttpContext ctx)
    {
        var ip = ExtractIp(ctx) ?? "unknown";
        if (ctx.User?.Identity?.IsAuthenticated == true)
        {
            var userId = ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? ctx.User.FindFirst("sub")?.Value;
            if (!string.IsNullOrEmpty(userId))
            {
                return $"u:{userId}|ip:{ip}";
            }
        }

        return $"ip:{ip}";
    }

    private static string? ExtractIp(HttpContext ctx)
        => ctx.Connection.RemoteIpAddress?.ToString();

    private static async Task<IFormCollection?> TryReadFormAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || !context.Request.HasFormContentType)
        {
            return null;
        }

        try
        {
            // Buffered by ASP.NET Core, so the endpoint handler reads the same form without re-reading the body.
            return await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            return null; // malformed body: limit by tenant + IP only; the endpoint rejects it later
        }
    }

    private async Task<(bool allowed, TimeSpan? retryAfter, long remaining, long limit, DateTimeOffset resetAt)> TryConsumeAsync(string policy, string keyBase, int limit, TimeSpan window)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var bucket = now.ToUnixTimeSeconds() / (long)window.TotalSeconds;
            var storeKey = $"rl:{policy}:{keyBase}:{bucket}";
            var ttl = TimeSpan.FromSeconds((long)window.TotalSeconds);

            // Atomic increment (and first-write TTL) in the store backend.
            var count = await _store.IncrementAsync(storeKey, ttl);

            var allowed = count <= limit;
            var remaining = Math.Max(0, limit - count);
            // Reset time is end-of-bucket (deterministic), not "now + ttl" (which can be tiny
            // if the key was just refreshed by another process). This guarantees a positive
            // Retry-After on every 429.
            var resetAt = DateTimeOffset.FromUnixTimeSeconds((bucket + 1) * (long)window.TotalSeconds);
            var retry = allowed ? (TimeSpan?)null : (resetAt - now);
            if (retry is { TotalSeconds: < 1 })
            {
                // Floor at 1 second so clients always have a positive Retry-After.
                retry = TimeSpan.FromSeconds(1);
            }
            return (allowed, retry, remaining, limit, resetAt);
        }
        catch (Exception ex)
        {
            // Fail-open on store errors; log once per policy/key pair (rate-limited by logger config)
            _logger.LogWarning(ex, "Distributed rate limiter error for {Policy}/{Key}", policy, keyBase);
            return (true, null, limit, limit, DateTimeOffset.UtcNow);
        }
    }

    private static void WriteRateLimitHeaders(HttpContext context, TimeSpan? retryAfter, long remaining, long limit, DateTimeOffset resetAt)
    {
        if (retryAfter.HasValue)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.Value.TotalSeconds));
            context.Response.Headers["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture);
        }
        context.Response.Headers["X-RateLimit-Limit"] = limit.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-RateLimit-Remaining"] = Math.Max(0, remaining).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-RateLimit-Reset"] = ((long)resetAt.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
    }
}
