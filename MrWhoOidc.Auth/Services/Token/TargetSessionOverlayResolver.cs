using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services.Assistance;
using MrWhoOidc.Auth.Settings;

namespace MrWhoOidc.Auth.Services.Token;

/// <summary>
/// Shared overlay resolution and token-marking helper for target OP sessions created by real user impersonation
/// or consent-based user assistance. Ensures all token issuers (authorization code, refresh, implicit, device,
/// and CIBA) enforce session liveness, read-only token policy, effective role intersection, dedicated acr/amr
/// assurance claims, and RFC 8693 actor metadata identically.
/// </summary>
public static class TargetSessionOverlayResolver
{
    public const string ImpersonationIdClaim = "impersonation_id";
    public const string ImpersonationAcr = "urn:mrwho:acr:impersonation";
    public const string ImpersonationAmr = "impersonation";
    public const string ImpersonationIdp = "impersonation";
    public const string ImpersonationSessionClaim = "urn:mrwho:impersonation-session-id";
    public const string ImpersonationActorAccountClaim = "urn:mrwho:impersonator-user-account-id";
    public const string ImpersonationActorUserClaim = "urn:mrwho:impersonator-user-id";

    public const string AssistanceAcr = "urn:mrwho:acr:assistance";
    public const string AssistanceAmr = "assistance";
    public const string AssistanceIdp = "assistance";

    public static bool HasOverlayClaims(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        if (string.Equals(principal.Identity?.AuthenticationType, ImpersonationIdp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(principal.Identity?.AuthenticationType, AssistanceIdp, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return principal.FindFirst(ImpersonationSessionClaim) is not null
               || principal.FindFirst(ImpersonationIdClaim) is not null
               || principal.FindFirst(UserAssistanceClaimTypes.SessionId) is not null
               || principal.FindFirst(UserAssistanceConstants.AssistanceId) is not null;
    }

    public static async Task<TargetSessionOverlayResult> ResolveAsync(
        AuthDbContext db,
        Guid? targetOpSessionId,
        TenantSettings? settings,
        UserAssistanceRoleResolver? assistanceRoleResolver,
        CancellationToken ct = default)
    {
        if (targetOpSessionId is not { } sessionId || sessionId == Guid.Empty)
        {
            return TargetSessionOverlayResult.Allow(ResolvedSessionOverlay.None);
        }

        var now = DateTimeOffset.UtcNow;

        var impersonation = await db.UserImpersonationSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.TargetOpSessionId == sessionId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (impersonation is not null)
        {
            if (impersonation.Status != UserImpersonationStatus.Active
                || impersonation.ExpiresAt <= now)
            {
                return TargetSessionOverlayResult.Deny("Impersonation session is no longer active.");
            }

            var actJson = JsonSerializer.Serialize(new
            {
                sub = impersonation.ActorUserAccountId.ToString()
            });
            return TargetSessionOverlayResult.Allow(new ResolvedSessionOverlay(
                Impersonation: impersonation,
                Assistance: null,
                ActJson: actJson,
                AssistanceEffectiveRoleIds: null));
        }

        var assistance = await db.UserAssistanceSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.TargetOpSessionId == sessionId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (assistance is not null)
        {
            if (assistance.Status != UserAssistanceStatus.Active
                || assistance.SessionExpiresAt is null
                || assistance.SessionExpiresAt <= now)
            {
                return TargetSessionOverlayResult.Deny("Assistance session is no longer active.");
            }

            var assistanceSettings = AssistanceSettingsResolver.Resolve(settings?.Assistance);
            if (assistance.Mode == UserAssistanceMode.ReadOnly
                && assistanceSettings.ReadOnlyTokenPolicy == AssistanceReadOnlyTokenPolicy.Deny)
            {
                return TargetSessionOverlayResult.Deny("Read-only assistance cannot issue tokens for this tenant.");
            }

            var actJson = JsonSerializer.Serialize(new
            {
                sub = assistance.HelperUserAccountId.ToString()
            });
            var effectiveRoleIds = assistanceRoleResolver is not null
                ? await assistanceRoleResolver.GetEffectiveRoleIdsAsync(assistance, ct).ConfigureAwait(false)
                : UserAssistanceRoleResolver.ParseRoleIds(assistance.EffectiveRoleIdsJson);

            return TargetSessionOverlayResult.Allow(new ResolvedSessionOverlay(
                Impersonation: null,
                Assistance: assistance,
                ActJson: actJson,
                AssistanceEffectiveRoleIds: effectiveRoleIds));
        }

        return TargetSessionOverlayResult.Allow(ResolvedSessionOverlay.None);
    }

    public static async Task<bool> IsOverlaySessionAsync(
        AuthDbContext db,
        Guid sessionId,
        CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty)
        {
            return false;
        }

        var isImpersonation = await db.UserImpersonationSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(s => s.TargetOpSessionId == sessionId, ct)
            .ConfigureAwait(false);
        if (isImpersonation)
        {
            return true;
        }

        return await db.UserAssistanceSessions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(s => s.TargetOpSessionId == sessionId, ct)
            .ConfigureAwait(false);
    }

    public static void ApplyAccessTokenClaims(List<Claim> claims, ResolvedSessionOverlay overlay)
    {
        if (!overlay.IsActive)
        {
            return;
        }

        // Remove any preexisting assurance or actor claims so overlays never inherit actor MFA assurance.
        claims.RemoveAll(c =>
            string.Equals(c.Type, "act", StringComparison.Ordinal)
            || string.Equals(c.Type, ImpersonationIdClaim, StringComparison.Ordinal)
            || string.Equals(c.Type, UserAssistanceConstants.AssistanceId, StringComparison.Ordinal)
            || string.Equals(c.Type, UserAssistanceConstants.AssistanceMode, StringComparison.Ordinal)
            || string.Equals(c.Type, UserAssistanceClaimTypes.EffectiveRoleIds, StringComparison.Ordinal));

        claims.Add(new Claim("act", overlay.ActJson!, JsonClaimValueTypes.Json));

        if (overlay.Impersonation is not null)
        {
            claims.Add(new Claim(ImpersonationIdClaim, overlay.Impersonation.Id.ToString()));
        }
        else if (overlay.Assistance is not null)
        {
            claims.Add(new Claim(UserAssistanceConstants.AssistanceId, overlay.Assistance.Id.ToString()));
            claims.Add(new Claim(
                UserAssistanceConstants.AssistanceMode,
                overlay.Assistance.Mode == UserAssistanceMode.ReadOnly
                    ? UserAssistanceClaimTypes.ReadOnlyMode
                    : UserAssistanceClaimTypes.ReadWriteMode));
            claims.Add(new Claim(
                UserAssistanceClaimTypes.EffectiveRoleIds,
                UserAssistanceRoleResolver.SerializeRoleIds(
                    (IEnumerable<Guid>?)overlay.AssistanceEffectiveRoleIds ?? Array.Empty<Guid>())));
        }
    }

    public static void ApplyIdTokenClaims(List<Claim> idClaims, ResolvedSessionOverlay overlay)
    {
        if (!overlay.IsActive)
        {
            return;
        }

        idClaims.RemoveAll(c =>
            string.Equals(c.Type, "act", StringComparison.Ordinal)
            || string.Equals(c.Type, ImpersonationIdClaim, StringComparison.Ordinal)
            || string.Equals(c.Type, UserAssistanceConstants.AssistanceId, StringComparison.Ordinal)
            || string.Equals(c.Type, UserAssistanceConstants.AssistanceMode, StringComparison.Ordinal));

        idClaims.Add(new Claim("act", overlay.ActJson!, JsonClaimValueTypes.Json));

        if (overlay.Impersonation is not null)
        {
            idClaims.Add(new Claim(ImpersonationIdClaim, overlay.Impersonation.Id.ToString()));
        }
        else if (overlay.Assistance is not null)
        {
            idClaims.Add(new Claim(UserAssistanceConstants.AssistanceId, overlay.Assistance.Id.ToString()));
            idClaims.Add(new Claim(
                UserAssistanceConstants.AssistanceMode,
                overlay.Assistance.Mode == UserAssistanceMode.ReadOnly
                    ? UserAssistanceClaimTypes.ReadOnlyMode
                    : UserAssistanceClaimTypes.ReadWriteMode));
        }
    }

    public static void ApplyOverlayAssurance(List<Claim> claims, ResolvedSessionOverlay overlay)
    {
        if (!overlay.IsActive)
        {
            return;
        }

        claims.RemoveAll(c =>
            string.Equals(c.Type, OidcConstants.Claims.Acr, StringComparison.Ordinal)
            || string.Equals(c.Type, OidcConstants.Claims.Amr, StringComparison.Ordinal)
            || string.Equals(c.Type, OidcConstants.Claims.Idp, StringComparison.Ordinal));

        if (overlay.Idp is not null)
        {
            claims.Add(new Claim(OidcConstants.Claims.Idp, overlay.Idp));
        }

        if (overlay.Acr is not null)
        {
            claims.Add(new Claim(OidcConstants.Claims.Acr, overlay.Acr));
        }

        foreach (var amr in overlay.Amr)
        {
            claims.Add(new Claim(OidcConstants.Claims.Amr, amr));
        }
    }
}

public sealed record TargetSessionOverlayResult(
    bool Allowed,
    string? ErrorDescription,
    ResolvedSessionOverlay Overlay)
{
    public static TargetSessionOverlayResult Allow(ResolvedSessionOverlay overlay)
        => new(true, null, overlay);

    public static TargetSessionOverlayResult Deny(string errorDescription)
        => new(false, errorDescription, ResolvedSessionOverlay.None);
}

public sealed record ResolvedSessionOverlay(
    UserImpersonationSession? Impersonation,
    UserAssistanceSession? Assistance,
    string? ActJson,
    HashSet<Guid>? AssistanceEffectiveRoleIds)
{
    public static readonly ResolvedSessionOverlay None = new(null, null, null, null);

    public bool IsActive => Impersonation is not null || Assistance is not null;

    public string? Idp => Impersonation is not null
        ? TargetSessionOverlayResolver.ImpersonationIdp
        : Assistance is not null
            ? TargetSessionOverlayResolver.AssistanceIdp
            : null;

    public string? Acr => Impersonation is not null
        ? TargetSessionOverlayResolver.ImpersonationAcr
        : Assistance is not null
            ? TargetSessionOverlayResolver.AssistanceAcr
            : null;

    public string[] Amr => Impersonation is not null
        ? [TargetSessionOverlayResolver.ImpersonationAmr]
        : Assistance is not null
            ? [TargetSessionOverlayResolver.AssistanceAmr]
            : Array.Empty<string>();
}
