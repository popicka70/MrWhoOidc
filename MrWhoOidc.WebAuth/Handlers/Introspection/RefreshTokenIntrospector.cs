using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Token;

namespace MrWhoOidc.WebAuth.Handlers.Introspection;

/// <summary>
/// Introspects refresh tokens (owner-only).
/// </summary>
public sealed class RefreshTokenIntrospector(
    AuthDbContext db,
    IClientStore clientStore,
    ResponseShaper responseShaper,
    IOptions<AuthOptions> authOptions,
    ILogger<RefreshTokenIntrospector> logger,
    MrWhoOidc.Auth.Services.SubjectIdentifiers.IPairwiseSubjectService pairwiseSubjects,
    IOpSessionService? opSessions = null)
{
    public async Task<(Dictionary<string, object?>? Response, IResult? ErrorResult)> IntrospectAsync(
        IntrospectionContext context)
    {
        if (!authOptions.Value.AllowRefreshTokenIntrospection)
        {
            return (new Dictionary<string, object?> { ["active"] = false }, null);
        }

        var tokenHash = context.Request.Token.ComputeTokenHash();
        var entity = await db.Tokens
            .AsNoTracking()
            .FirstOrDefaultAsync(
                t => t.Type == "refresh" && t.TokenHash == tokenHash,
                context.HttpContext.RequestAborted
            ).ConfigureAwait(false);

        if (entity is null)
        {
            return (null, null); // Not a refresh token
        }

        // Only the issuing client can introspect its refresh token
        if (!string.Equals(entity.ClientId, context.Request.ClientId, StringComparison.Ordinal))
        {
            IntrospectionAuditor.LogAudit(
                logger,
                context.Request.ClientId,
                context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                "forbidden",
                null
            );
            return (new Dictionary<string, object?> { ["active"] = false }, null);
        }

        var isActive = entity.RevokedAt is null && entity.ExpiresAt > DateTimeOffset.UtcNow;
        if (!isActive)
        {
            IntrospectionAuditor.LogAudit(
                logger,
                context.Request.ClientId,
                context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                "inactive",
                null
            );
            return (new Dictionary<string, object?> { ["active"] = false }, null);
        }

        if (entity.SessionId is { } sessionId)
        {
            if (opSessions is not null)
            {
                var sessionStatus = await opSessions.CheckAsync(sessionId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                if (sessionStatus != OpSessionStatus.Valid)
                {
                    var keptByLogoutPolicy = sessionStatus == OpSessionStatus.Revoked
                        && await opSessions.AllowsRefreshAfterLogoutAsync(sessionId, entity.ClientId, context.HttpContext.RequestAborted).ConfigureAwait(false);
                    if (!keptByLogoutPolicy)
                    {
                        IntrospectionAuditor.LogAudit(
                            logger,
                            context.Request.ClientId,
                            context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                            "inactive_session",
                            null
                        );
                        return (new Dictionary<string, object?> { ["active"] = false }, null);
                    }
                }
            }

            var overlayResult = await TargetSessionOverlayResolver.ResolveAsync(
                db,
                sessionId,
                settings: null,
                assistanceRoleResolver: null,
                ct: context.HttpContext.RequestAborted).ConfigureAwait(false);
            if (!overlayResult.Allowed)
            {
                IntrospectionAuditor.LogAudit(
                    logger,
                    context.Request.ClientId,
                    context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                    "inactive_overlay_session",
                    null
                );
                return (new Dictionary<string, object?> { ["active"] = false }, null);
            }
        }

        var scopes = JsonSerializer.Deserialize<string[]>(entity.ScopesJson) ?? Array.Empty<string>();
        var subject = await OpaqueTokenIntrospector.ResolveSubjectAsync(db, pairwiseSubjects, entity, context.HttpContext.RequestAborted).ConfigureAwait(false);
        var response = new Dictionary<string, object?>
        {
            ["active"] = true,
            ["token_type"] = "refresh_token",
            ["scope"] = string.Join(' ', scopes),
            ["sub"] = subject,
            ["username"] = subject,
            ["iss"] = context.Issuer,
            ["exp"] = entity.ExpiresAt.ToUnixTimeSeconds(),
            ["client_id"] = context.Request.ClientId
        };

        // Apply privacy shaping
        var client = await clientStore.FindByClientIdAsync(context.Request.ClientId).ConfigureAwait(false);
        if (client is not null)
        {
            response = responseShaper.ShapeResponse(response, client);
        }

        IntrospectionAuditor.LogAudit(
            logger,
            context.Request.ClientId,
            context.HttpContext.Connection.RemoteIpAddress?.ToString(),
            "active",
            null
        );

        return (response, null);
    }
}
