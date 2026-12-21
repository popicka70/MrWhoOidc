using System.Diagnostics;
using System.Text.RegularExpressions;

namespace MrWhoOidc.KeyGen.Middleware;

/// <summary>
/// Middleware that adds a correlation ID to each request for tracing and logging purposes.
/// </summary>
public partial class CorrelationIdMiddleware
{
    private const string CorrelationIdHeader = "X-Correlation-ID";
    private const int MaxCorrelationIdLength = 64;
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Only accept well-formed correlation IDs from callers to prevent header/log injection.
        var incoming = context.Request.Headers[CorrelationIdHeader].FirstOrDefault();
        var correlationId = IsValidCorrelationId(incoming)
            ? incoming!
            : Guid.NewGuid().ToString();

        // Add to response headers
        context.Response.Headers[CorrelationIdHeader] = correlationId;

        // Add to Activity for distributed tracing
        Activity.Current?.SetTag("correlationId", correlationId);

        // Add to HttpContext items for access in downstream components
        context.Items["CorrelationId"] = correlationId;

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["RequestPath"] = context.Request.Path,
            ["RequestMethod"] = context.Request.Method
        }))
        {
            await _next(context);
        }
    }

    private static bool IsValidCorrelationId(string? value)
        => !string.IsNullOrEmpty(value)
           && value.Length <= MaxCorrelationIdLength
           && CorrelationIdPattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex CorrelationIdPattern();
}
