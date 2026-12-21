using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace MrWhoOidc.Auth.IdentityProviders;

// Minimal OIDC provider config schema to validate stored JSON
public sealed class OidcProviderConfig
{
    [Required]
    [Url]
    public string Authority { get; set; } = string.Empty;

    [Url]
    public string? DiscoveryUrl { get; set; }

    [Required]
    public string ClientId { get; set; } = string.Empty;

    public string? ClientSecret { get; set; } // or client assertion key ref

    public string ResponseType { get; set; } = "code";

    public string[] Scopes { get; set; } = new[] { "openid", "profile", "email" };

    public bool UsePKCE { get; set; } = true;
    public bool UseJAR { get; set; } = false;
    public bool UsePAR { get; set; } = false;

    public string? RequestedAcrValues { get; set; }
    public string? Prompt { get; set; }
    public string? ResponseMode { get; set; }

    public int ClockSkewSeconds { get; set; } = 120;

    public TokenValidationOptions TokenValidation { get; set; } = new();

    public bool BackChannelLogout { get; set; } = true;

    /// <summary>
    /// Whether this provider's <c>acr</c>/<c>amr</c> describe how the user authenticated in a way this server may rely
    /// on. Off by default: an upstream (possibly added by a tenant admin) asserting amr=mfa or an arbitrary acr
    /// otherwise satisfied local acr_values and the device/CIBA MFA gates. Turn it on only for an IdP whose
    /// authentication policy you control or contractually trust.
    /// </summary>
    public bool TrustUpstreamAuthenticationContext { get; set; } = false;

    public Dictionary<string, string>? ExtraAuthParams { get; set; }

    public static (bool ok, string? error) TryParse(string json, out OidcProviderConfig? cfg)
        => TryParse(json, out cfg, allowHttp: true);

    public static (bool ok, string? error) TryParse(string json, out OidcProviderConfig? cfg, bool allowHttp)
    {
        cfg = null;
        try
        {
            cfg = JsonSerializer.Deserialize<OidcProviderConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (cfg is null) return (false, "Empty config");
            // Minimal validation
            if (string.IsNullOrWhiteSpace(cfg.Authority)) return (false, "Authority is required");
            if (!IsAllowedUri(cfg.Authority, allowHttp))
                return (false, allowHttp ? "Authority must be an absolute http or https URI" : "Authority must be an absolute https URI");
            if (!string.IsNullOrWhiteSpace(cfg.DiscoveryUrl) && !IsAllowedUri(cfg.DiscoveryUrl, allowHttp))
                return (false, allowHttp ? "DiscoveryUrl must be an absolute http or https URI" : "DiscoveryUrl must be an absolute https URI");
            if (string.IsNullOrWhiteSpace(cfg.ClientId)) return (false, "ClientId is required");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool IsAllowedUri(string value, bool allowHttp)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
               || (allowHttp && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)));
}

public sealed class TokenValidationOptions
{
    public bool ValidateIssuer { get; set; } = true;
    public bool ValidateAudience { get; set; } = true;
    public bool ValidateLifetime { get; set; } = true;
}
