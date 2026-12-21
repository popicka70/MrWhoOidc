using System.Text.RegularExpressions;
using MrWhoOidc.Auth.Persistence;

namespace MrWhoOidc.Auth.Services;

/// <summary>
/// Service for accessing tenant branding configuration.
/// </summary>
public interface ITenantBrandingService
{
    /// <summary>
    /// Gets the branding configuration for a specific tenant.
    /// </summary>
    /// <param name="tenantId">The tenant ID</param>
    /// <returns>Branding configuration, or null if not found</returns>
    Task<TenantBranding?> GetBrandingAsync(Guid tenantId);

    /// <summary>
    /// Gets the branding configuration for the current tenant from context.
    /// </summary>
    /// <returns>Branding configuration, or default branding if not found</returns>
    Task<TenantBranding> GetCurrentTenantBrandingAsync();
}

/// <summary>
/// Represents tenant branding configuration.
/// </summary>
public class TenantBranding
{
    public string? LogoUrl { get; set; }
    public string? PrimaryColor { get; set; }
    public string? AccentColor { get; set; }
    public string TenantName { get; set; } = string.Empty;

    /// <summary>Brand title for the login page and the browser tab title suffix.</summary>
    public string? LoginTitle { get; set; }

    /// <summary>Favicon URL served by the tenant's own site.</summary>
    public string? FaviconUrl { get; set; }

    /// <summary>Public terms-of-service URL.</summary>
    public string? TermsOfServiceUrl { get; set; }

    /// <summary>Public privacy-policy URL.</summary>
    public string? PrivacyPolicyUrl { get; set; }

    /// <summary>Raw custom CSS as stored on the tenant.</summary>
    public string? CustomCss { get; set; }

    /// <summary>
    /// The suffix used for the browser tab title: the login title when set, otherwise the
    /// platform's default product name.
    /// </summary>
    public string TitleSuffix => string.IsNullOrWhiteSpace(LoginTitle) ? "MrWhoOidc.WebAuth" : LoginTitle;

    /// <summary>
    /// Custom CSS safe to embed in a <c>&lt;style&gt;</c> tag. Uses strict allow/deny validation
    /// (rejecting HTML delimiters, escapes, <c>@import</c>, <c>expression(</c>, scripting schemes,
    /// and external <c>url(...)</c> references). Returns <c>null</c> if the CSS fails validation.
    /// </summary>
    public string? SafeCustomCss => SanitizeCustomCss(CustomCss);

    private static readonly Regex HexColorRegex = new(@"^#([A-Fa-f0-9]{6}|[A-Fa-f0-9]{3})$", RegexOptions.Compiled);
    private static readonly Regex CssCommentRegex = new(@"/\*.*?\*/", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex CssForbiddenTokenRegex = new(
        @"(@import|@charset|expression\s*\(|image-set\s*\(|javascript\s*:|vbscript\s*:|-moz-binding|behavior\s*:)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CssUrlStartRegex = new(@"url\s*\(", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CssUrlCallRegex = new(@"url\s*\(([^)]*)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CssFragmentRegex = new(@"^#[A-Za-z0-9_-]+$", RegexOptions.Compiled);

    /// <summary>Validates custom tenant CSS and returns an error message when unsafe, or null when valid.</summary>
    public static string? ValidateCustomCss(string? css)
    {
        if (string.IsNullOrWhiteSpace(css))
        {
            return null;
        }

        // Reject raw HTML delimiters, comment markers, and CSS escapes before comment stripping
        // so obfuscated sequences (e.g. \69mport, \75rl(, <<</style) cannot slip through.
        if (css.Contains('<') || css.Contains('>') || css.Contains('\\'))
        {
            return "Custom CSS must not contain '<', '>', or backslash escape characters.";
        }

        // Reject unclosed comments and strip closed comments until stable.
        var stripped = css;
        while (true)
        {
            var next = CssCommentRegex.Replace(stripped, " ");
            if (ReferenceEquals(next, stripped) || string.Equals(next, stripped, StringComparison.Ordinal))
            {
                break;
            }
            stripped = next;
        }

        if (stripped.Contains("/*", StringComparison.Ordinal) || stripped.Contains("*/", StringComparison.Ordinal))
        {
            return "Custom CSS contains an unclosed or stray comment delimiter.";
        }

        if (stripped.Contains('<') || stripped.Contains('>') || stripped.Contains("<!--", StringComparison.Ordinal) || stripped.Contains("-->", StringComparison.Ordinal))
        {
            return "Custom CSS must not contain HTML delimiters or comment markers.";
        }

        if (CssForbiddenTokenRegex.IsMatch(stripped))
        {
            return "Custom CSS contains disallowed directives or functions (@import, @charset, expression, image-set, behavior, -moz-binding, or script schemes).";
        }

        var urlStartCount = CssUrlStartRegex.Matches(stripped).Count;
        var urlMatches = CssUrlCallRegex.Matches(stripped);
        if (urlStartCount != urlMatches.Count)
        {
            return "Custom CSS contains a malformed url() reference.";
        }

        foreach (Match match in urlMatches)
        {
            var rawArg = match.Groups[1].Value.Trim();
            if (rawArg.Length == 0)
            {
                return "Custom CSS contains an empty url() reference.";
            }

            string target;
            if ((rawArg[0] == '\'' && rawArg[^1] == '\'' && rawArg.Length >= 2)
                || (rawArg[0] == '"' && rawArg[^1] == '"' && rawArg.Length >= 2))
            {
                target = rawArg[1..^1].Trim();
            }
            else
            {
                target = rawArg;
            }

            if (target.Contains('\'') || target.Contains('"') || target.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return "Custom CSS contains an invalid url() value.";
            }

            var isFragment = CssFragmentRegex.IsMatch(target);
            var isRootRelative = target.StartsWith('/')
                && !target.StartsWith("//", StringComparison.Ordinal)
                && !target.StartsWith("/\\", StringComparison.Ordinal);
            if (!isFragment && !isRootRelative)
            {
                return "Custom CSS url() references may only use same-origin relative paths starting with '/' or local '#fragment' identifiers.";
            }
        }

        return null;
    }

    /// <summary>Returns trimmed CSS if it passes strict validation, otherwise <c>null</c>.</summary>
    public static string? SanitizeCustomCss(string? css)
    {
        if (string.IsNullOrWhiteSpace(css))
        {
            return null;
        }

        return ValidateCustomCss(css) is null ? css : null;
    }

    /// <summary>Returns true if <paramref name="color"/> is null/empty or a valid 3- or 6-digit hex color.</summary>
    public static bool IsValidHexColor(string? color)
        => string.IsNullOrWhiteSpace(color) || HexColorRegex.IsMatch(color.Trim());

    /// <summary>
    /// Returns true if <paramref name="url"/> is null/empty or an absolute <c>https://</c> URL
    /// (or <c>http://</c> when <paramref name="allowHttp"/> is true, e.g. in Development).
    /// </summary>
    public static bool IsValidBrandingUrl(string? url, bool allowHttp)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || (allowHttp && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gets the primary color or a default if not set or invalid.
    /// </summary>
    public string GetPrimaryColorOrDefault() =>
        !string.IsNullOrWhiteSpace(PrimaryColor) && HexColorRegex.IsMatch(PrimaryColor.Trim())
            ? PrimaryColor.Trim()
            : "#007bff";

    /// <summary>
    /// Gets the accent color or a default if not set or invalid.
    /// </summary>
    public string GetAccentColorOrDefault() =>
        !string.IsNullOrWhiteSpace(AccentColor) && HexColorRegex.IsMatch(AccentColor.Trim())
            ? AccentColor.Trim()
            : "#6c757d";

    /// <summary>
    /// Gets whether custom branding is configured.
    /// </summary>
    public bool HasCustomBranding =>
        !string.IsNullOrEmpty(LogoUrl) ||
        !string.IsNullOrEmpty(PrimaryColor) ||
        !string.IsNullOrEmpty(AccentColor) ||
        !string.IsNullOrEmpty(LoginTitle) ||
        !string.IsNullOrEmpty(FaviconUrl) ||
        !string.IsNullOrEmpty(TermsOfServiceUrl) ||
        !string.IsNullOrEmpty(PrivacyPolicyUrl) ||
        !string.IsNullOrEmpty(CustomCss);
}
