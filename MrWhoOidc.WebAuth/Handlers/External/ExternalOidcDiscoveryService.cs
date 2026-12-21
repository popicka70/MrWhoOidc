using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MrWhoOidc.Auth.Utils;

namespace MrWhoOidc.WebAuth.Handlers.External;

/// <summary>
/// Discovery response from an external OIDC provider.
/// </summary>
public sealed class DiscoveryResponse
{
    public required string AuthorizationEndpoint { get; init; }
    public string? PushedAuthorizationRequestEndpoint { get; init; }
    public required string TokenEndpoint { get; init; }
    public string? UserinfoEndpoint { get; init; }
    public required string JwksUri { get; init; }
    public string? Issuer { get; init; }
}

/// <summary>
/// Result of a discovery operation.
/// </summary>
public sealed class DiscoveryResult
{
    public bool Success { get; init; }
    public DiscoveryResponse? Response { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Handles OIDC discovery operations for external providers.
/// </summary>
public interface IExternalOidcDiscoveryService
{
    Task<DiscoveryResult> DiscoverAsync(string authority, string? discoveryUrl, CancellationToken cancellationToken);
}

internal sealed class ExternalOidcDiscoveryService : IExternalOidcDiscoveryService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ExternalOidcDiscoveryService> _logger;

    public ExternalOidcDiscoveryService(
        IHttpClientFactory httpFactory,
        IConfiguration configuration,
        ILogger<ExternalOidcDiscoveryService> logger)
    {
        _httpFactory = httpFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<DiscoveryResult> DiscoverAsync(
        string authority,
        string? discoveryUrl,
        CancellationToken cancellationToken)
    {
        var discoUrl = string.IsNullOrWhiteSpace(discoveryUrl)
            ? authority.TrimEnd('/') + "/.well-known/openid-configuration"
            : discoveryUrl;

        var allowHttp = IsLocalHttpAllowed();
        if (!TryResolveExpectedHost(authority, discoUrl, allowHttp, out _, out var discoveryError))
        {
            return new DiscoveryResult
            {
                Success = false,
                ErrorCode = "invalid_discovery_url",
                ErrorMessage = discoveryError
            };
        }

        try
        {
            var (httpc, disposeHttp) = CreateOutboundHttpClient(TimeSpan.FromSeconds(10));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var _ = disposeHttp ? httpc : null;
            using var resp = await httpc.GetAsync(discoUrl, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Discovery failed with status {Status} for {Url}", (int)resp.StatusCode, discoUrl);
                return new DiscoveryResult
                {
                    Success = false,
                    ErrorCode = "discovery_failed",
                    ErrorMessage = $"Discovery failed: {(int)resp.StatusCode}"
                };
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;

            var discovery = new DiscoveryResponse
            {
                AuthorizationEndpoint = root.GetProperty("authorization_endpoint").GetString()!,
                PushedAuthorizationRequestEndpoint = root.TryGetProperty("pushed_authorization_request_endpoint", out var parEl)
                    ? parEl.GetString()
                    : null,
                TokenEndpoint = root.GetProperty("token_endpoint").GetString()!,
                UserinfoEndpoint = root.TryGetProperty("userinfo_endpoint", out var uiEl)
                    ? uiEl.GetString()
                    : null,
                JwksUri = root.GetProperty("jwks_uri").GetString()!,
                Issuer = root.TryGetProperty("issuer", out var issEl)
                    ? issEl.GetString()
                    : null
            };

            if (!ValidateIssuer(authority, discovery.Issuer, out var issuerError))
            {
                _logger.LogWarning("Discovery issuer validation failed for {Url}: {Error}", discoUrl, issuerError);
                return new DiscoveryResult
                {
                    Success = false,
                    ErrorCode = "invalid_discovery_issuer",
                    ErrorMessage = issuerError
                };
            }

            if (!ValidateEndpoints(discovery, allowHttp, out var endpointError))
            {
                _logger.LogWarning("Discovery endpoint validation failed for {Url}: {Error}", discoUrl, endpointError);
                return new DiscoveryResult
                {
                    Success = false,
                    ErrorCode = "invalid_discovery_endpoint",
                    ErrorMessage = endpointError
                };
            }

            return new DiscoveryResult
            {
                Success = true,
                Response = discovery
            };
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("Discovery timeout for {Url}", discoUrl);
            return new DiscoveryResult
            {
                Success = false,
                ErrorCode = "discovery_timeout",
                ErrorMessage = "Discovery request timed out"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Discovery error for {Url}", discoUrl);
            return new DiscoveryResult
            {
                Success = false,
                ErrorCode = "discovery_exception",
                // The exception message can carry internal details, so it stays in the log.
                ErrorMessage = "Discovery request failed."
            };
        }
    }

    private static bool TryResolveExpectedHost(string authority, string discoveryUrl, bool allowHttp, out string expectedHost, out string error)
    {
        expectedHost = string.Empty;
        error = string.Empty;

        if (!Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri) || !IsAllowedScheme(authorityUri, allowHttp))
        {
            error = allowHttp
                ? "Authority must be an absolute http or https URI"
                : "Authority must be an absolute https URI";
            return false;
        }

        if (!Uri.TryCreate(discoveryUrl, UriKind.Absolute, out var discoveryUri) || !IsAllowedScheme(discoveryUri, allowHttp))
        {
            error = allowHttp
                ? "Discovery URL must be an absolute http or https URI"
                : "Discovery URL must be an absolute https URI";
            return false;
        }

        expectedHost = authorityUri.IdnHost;
        if (!string.Equals(discoveryUri.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            error = "Discovery URL host must match authority host";
            return false;
        }

        return true;
    }

    private static bool ValidateIssuer(string authority, string? discoveryIssuer, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(discoveryIssuer))
        {
            error = "Discovery response is missing issuer";
            return false;
        }

        var normalizedAuthority = authority.Trim().TrimEnd('/');
        var normalizedIssuer = discoveryIssuer.Trim().TrimEnd('/');
        if (string.Equals(normalizedIssuer, normalizedAuthority, StringComparison.Ordinal))
        {
            return true;
        }

        // Allow Entra-style {tenantid} issuer templates only when scheme, host, port, and surrounding path
        // segments match the configured multi-tenant authority (common/organizations/consumers).
        if (normalizedIssuer.Contains("{tenantid}", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(normalizedAuthority, UriKind.Absolute, out var authorityUri)
            && Uri.TryCreate(normalizedIssuer, UriKind.Absolute, out var issuerUri)
            && string.Equals(authorityUri.Scheme, issuerUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(authorityUri.IdnHost, issuerUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            && authorityUri.Port == issuerUri.Port
            && string.IsNullOrEmpty(authorityUri.Query)
            && string.IsNullOrEmpty(issuerUri.Query)
            && string.IsNullOrEmpty(authorityUri.Fragment)
            && string.IsNullOrEmpty(issuerUri.Fragment))
        {
            var authoritySegments = authorityUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var issuerSegments = issuerUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (authoritySegments.Length == issuerSegments.Length)
            {
                var templateMatches = 0;
                var allMatch = true;
                for (var i = 0; i < authoritySegments.Length; i++)
                {
                    var isTemplate = string.Equals(issuerSegments[i], "{tenantid}", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(issuerSegments[i], "%7Btenantid%7D", StringComparison.OrdinalIgnoreCase);
                    if (isTemplate)
                    {
                        var authSeg = authoritySegments[i];
                        if (string.Equals(authSeg, "common", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(authSeg, "organizations", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(authSeg, "consumers", StringComparison.OrdinalIgnoreCase))
                        {
                            templateMatches++;
                            continue;
                        }

                        allMatch = false;
                        break;
                    }

                    if (!string.Equals(authoritySegments[i], issuerSegments[i], StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (allMatch && templateMatches == 1)
                {
                    return true;
                }
            }
        }

        error = "Discovery issuer does not match configured authority";
        return false;
    }

    // Validates that the discovery document advertises well-formed absolute https (or http when guarded dev/test
    // flag is enabled) endpoints. We intentionally do NOT require endpoint hosts to match the authority host:
    // real-world providers legitimately serve endpoints from different hosts (e.g. Google's authority is
    // accounts.google.com while its token endpoint is oauth2.googleapis.com, and Microsoft's userinfo endpoint
    // is graph.microsoft.com). SSRF to internal addresses is already prevented by the SSRF-safe HTTP client used
    // for all outbound discovery/token/JWKS calls.
    private static bool ValidateEndpoints(DiscoveryResponse discovery, bool allowHttp, out string error)
    {
        error = string.Empty;

        return ValidateEndpoint(discovery.AuthorizationEndpoint, nameof(discovery.AuthorizationEndpoint), required: true, allowHttp, out error)
            && ValidateEndpoint(discovery.TokenEndpoint, nameof(discovery.TokenEndpoint), required: true, allowHttp, out error)
            && ValidateEndpoint(discovery.JwksUri, nameof(discovery.JwksUri), required: true, allowHttp, out error)
            && ValidateEndpoint(discovery.PushedAuthorizationRequestEndpoint, nameof(discovery.PushedAuthorizationRequestEndpoint), required: false, allowHttp, out error)
            && ValidateEndpoint(discovery.UserinfoEndpoint, nameof(discovery.UserinfoEndpoint), required: false, allowHttp, out error);
    }

    private static bool ValidateEndpoint(string? endpoint, string name, bool required, bool allowHttp, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            if (!required) return true;
            error = $"Discovery response is missing {name}";
            return false;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !IsAllowedScheme(uri, allowHttp))
        {
            error = allowHttp
                ? $"Discovery endpoint {name} must be an absolute http or https URI"
                : $"Discovery endpoint {name} must be an absolute https URI";
            return false;
        }

        return true;
    }

    private static bool IsAllowedScheme(Uri uri, bool allowHttp)
        => string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           || (allowHttp && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));

    private bool IsLocalHttpAllowed()
    {
        if (!_configuration.GetValue<bool>("Testing:AllowLocalExternalOidcHttp"))
        {
            return false;
        }

        // Guard against accidental production enablement: only allow in Development/Staging/Testing
        var env = _configuration["ASPNETCORE_ENVIRONMENT"] ?? _configuration["Environment"];
        if (!string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(env, "Staging", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(env, "Testing", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Testing:AllowLocalExternalOidcHttp is enabled but the environment is not Development/Staging/Testing. "
                + "This flag disables SSRF protections and must not be enabled in production.");
        }

        return true;
    }

    private (HttpClient Client, bool Dispose) CreateOutboundHttpClient(TimeSpan timeout)
    {
        if (IsLocalHttpAllowed())
        {
            var client = _httpFactory.CreateClient();
            return (client, false);
        }

        return (NetworkSecurity.CreateSafeHttpClient(timeout), true);
    }
}
