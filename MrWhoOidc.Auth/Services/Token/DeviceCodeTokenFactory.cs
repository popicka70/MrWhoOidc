using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services.Assistance;
using MrWhoOidc.Auth.Services.Authorization;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.Auth.Services.SubjectIdentifiers;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MrWhoOidc.Auth.Services.Token;

/// <summary>
/// Implementation of IDeviceCodeTokenFactory for RFC 8628 device authorization grant.
/// Issues access tokens and refresh tokens for users who authorized a device.
/// </summary>
public sealed class DeviceCodeTokenFactory(
    AuthDbContext db,
    IJwtService jwt,
    ITenantSettingsService settingsService,
    IScopeResolver scopeResolver,
    ITokenLifetimeResolver lifetimeResolver,
    IPairwiseSubjectService pairwiseSubjects) : IDeviceCodeTokenFactory
{
    public async Task<(bool ok, object? payload, string? error, int status)> CreateTokenAsync(DeviceCodeTokenRequest request, CancellationToken ct = default)
    {
        var settings = await settingsService.GetCurrentTenantSettingsAsync().ConfigureAwait(false);

        // Get client
        var client = await db.Clients.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClientId == request.ClientId, ct)
            .ConfigureAwait(false);

        if (client is null)
        {
            return (false, new { error = OAuthConstants.ErrorCodes.InvalidClient }, OAuthConstants.ErrorCodes.InvalidClient, 400);
        }

        // Get user
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == request.UserId, ct)
            .ConfigureAwait(false);

        if (user is null)
        {
            return (false, new { error = OAuthConstants.ErrorCodes.InvalidGrant, error_description = "User not found" }, OAuthConstants.ErrorCodes.InvalidGrant, 400);
        }

        // M-Deact: the device grant and the CIBA grant share this factory. A grant that was approved while
        // the user was active must not mint tokens after the account was deactivated.
        if (user.Status == UserStatus.Deactivated)
        {
            return (false,
                new { error = OAuthConstants.ErrorCodes.InvalidGrant, error_description = "User account has been deactivated." },
                OAuthConstants.ErrorCodes.InvalidGrant,
                400);
        }

        // Enforce impersonation and consent-based assistance controls uniformly across Device and CIBA grants.
        var overlayResult = await TargetSessionOverlayResolver.ResolveAsync(
            db,
            request.SessionId,
            settings,
            new UserAssistanceRoleResolver(db),
            ct).ConfigureAwait(false);
        if (!overlayResult.Allowed)
        {
            return (false,
                new { error = OAuthConstants.ErrorCodes.InvalidGrant, error_description = overlayResult.ErrorDescription ?? "Session is no longer active." },
                OAuthConstants.ErrorCodes.InvalidGrant,
                400);
        }

        var overlay = overlayResult.Overlay;
        var assistanceEffectiveRoleIds = overlay.AssistanceEffectiveRoleIds;

        // Filter scopes to allowed ones
        var allowedScopeNames = await db.ClientScopes.AsNoTracking()
            .Where(cs => cs.ClientId == client.Id)
            .Select(cs => cs.ScopeName)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);

        var granted = new List<string>();
        var includeRefreshToken = false;

        foreach (var scope in request.Scopes)
        {
            if (string.IsNullOrWhiteSpace(scope)) continue;

            // R7: same rule as the authorization endpoint. 'openid' is always allowed; every other scope
            // (including the standard OIDC ones and offline_access) must be assigned to the client.
            if (string.Equals(scope, OidcConstants.Scopes.OpenId, StringComparison.Ordinal))
            {
                granted.Add(scope);
                continue;
            }

            if (string.Equals(scope, OidcConstants.Scopes.OfflineAccess, StringComparison.Ordinal))
            {
                if (allowedScopeNames.Contains(scope, StringComparer.Ordinal))
                {
                    includeRefreshToken = true;
                    granted.Add(scope);
                }
                continue;
            }

            // ADR-0010: the admin scope only for designated admin clients, even if a tenant admin assigned it.
            if (string.Equals(scope, AdminApiAccess.Scope, StringComparison.Ordinal) && !AdminApiAccess.ClientMayObtain(client))
            {
                continue;
            }

            // Check client-specific scope allowance
            if (allowedScopeNames.Contains(scope, StringComparer.Ordinal))
            {
                granted.Add(scope);
            }
        }

        // Build access token claims. sub honours the client's subject type (pairwise clients get their
        // per-sector identifier, as in the code flow); device flow and CIBA both issue through here.
        var subject = await pairwiseSubjects.GetSubjectAsync(client, user.Id, ct).ConfigureAwait(false);
        var jti = Guid.NewGuid().ToString("N");
        var claims = new List<Claim>
        {
            new(OidcConstants.Claims.Subject, subject),
            new("client_id", request.ClientId),
            new("jti", jti)
        };

        // Add scope claim
        if (granted.Count > 0)
        {
            claims.Add(new("scope", string.Join(' ', granted)));
        }

        // Add user profile claims if profile scope requested
        if (granted.Contains(OidcConstants.Scopes.Profile, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(user.Name))
            {
                claims.Add(new(OidcConstants.Claims.Name, user.Name));
            }
        }

        // Add email claim if email scope requested
        if (granted.Contains(OidcConstants.Scopes.Email, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(user.Email))
            {
                claims.Add(new(OidcConstants.Claims.Email, user.Email));
                claims.Add(new(OidcConstants.Claims.EmailVerified, user.EmailVerified.ToString().ToLowerInvariant()));
            }
        }

        var confirmation = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(request.DpopJkt))
        {
            confirmation["jkt"] = request.DpopJkt;
        }
        if (!string.IsNullOrEmpty(request.MtlsX5tS256))
        {
            confirmation["x5t#S256"] = request.MtlsX5tS256;
        }
        if (confirmation.Count > 0)
        {
            claims.Add(new("cnf", JsonSerializer.Serialize(confirmation), System.IdentityModel.Tokens.Jwt.JsonClaimValueTypes.Json));
        }

        // Add realm if available
        var realmName = await db.Realms.AsNoTracking()
            .Where(r => r.Id == client.RealmId)
            .Select(r => r.Name)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (!string.IsNullOrEmpty(realmName))
        {
            claims.Add(new("realm", realmName));
        }

        // Add roles if the "roles" scope was granted.
        // Realm roles come from the client's realm only, as in the code flow: the token says realm=<client realm>,
        // so roles from other realms would let a resource server that checks (realm, role) accept e.g. an "admin"
        // role held in an unrelated realm. The first-party CLI (system client, approval gated on admin policies)
        // is the exception: it needs to see platform-admin from the platform realm.
        if (granted.Contains(OidcConstants.Scopes.Roles, StringComparer.OrdinalIgnoreCase) && client.TenantId != Guid.Empty)
        {
            var allRealms = client.IsSystemClient;
            var realmRolesQuery =
                from assignment in db.UserRealmRoleAssignments.AsNoTracking()
                where assignment.UserId == user.Id && assignment.IsActive
                    && (allRealms || assignment.RealmId == client.RealmId)
                join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                join realm in db.Realms.AsNoTracking() on assignment.RealmId equals realm.Id
                where role.IsActive && realm.TenantId == client.TenantId
                select role;

            var clientRolesQuery =
                from assignment in db.UserClientRoleAssignments.AsNoTracking()
                where assignment.UserId == user.Id && assignment.ClientId == client.Id && assignment.IsActive
                join role in db.Roles.AsNoTracking() on assignment.RoleId equals role.Id
                where role.IsActive
                select role;

            if (assistanceEffectiveRoleIds is not null)
            {
                realmRolesQuery = realmRolesQuery.Where(role => assistanceEffectiveRoleIds.Contains(role.Id));
                clientRolesQuery = clientRolesQuery.Where(role => assistanceEffectiveRoleIds.Contains(role.Id));
            }

            var roleNames = await realmRolesQuery.Select(role => role.Name)
                .Union(clientRolesQuery.Select(role => role.Name))
                .Distinct()
                .ToArrayAsync(ct)
                .ConfigureAwait(false);

            foreach (var roleName in roleNames)
            {
                claims.Add(new(OidcConstants.Claims.Roles, roleName));
            }
        }

        // Add tenant_id if relevant
        var hasCustomScopes = granted.Any(s => !scopeResolver.IsStandardScope(s));
        if (hasCustomScopes && client.TenantId != Guid.Empty)
        {
            claims.Add(new("tenant_id", client.TenantId.ToString()));
        }

        TargetSessionOverlayResolver.ApplyOverlayAssurance(claims, overlay);
        TargetSessionOverlayResolver.ApplyAccessTokenClaims(claims, overlay);

        // Determine token lifetime
        var accessTokenLifetime = lifetimeResolver.ResolveAccessTokenLifetime(client, settings);
        var accessTokenExpiry = DateTimeOffset.UtcNow.Add(accessTokenLifetime);

        // Create access token
        var tokenType = string.IsNullOrEmpty(request.DpopJkt) ? "Bearer" : "DPoP";
        var accessToken = await jwt.CreateJwtAsync(
            request.Issuer,
            request.Audience,
            claims,
            accessTokenExpiry,
            tokenType: SecurityConstants.JwtTokenTypes.AtJwt,
            ct: ct).ConfigureAwait(false);

        // Record the access token like the code and refresh flows do, so RFC 7009 revocation (by token) and the
        // revocation checks in TokenValidator / introspection (by hash or jti) see it. CIBA shares this factory.
        // When a refresh token is issued too, both belong to one grant: the refresh token starts the family (its id
        // is the family id) and the access token joins it, so revoking the refresh token revokes the access token.
        Guid? familyId = includeRefreshToken ? GuidHelper.NewId() : null;
        var accessTokenRow = new Persistence.Token
        {
            FamilyId = familyId,
            TenantId = request.TenantId ?? client.TenantId,
            Type = "access",
            TokenHash = CryptoHelper.ComputeSha256Base64(accessToken),
            UserId = user.Id,
            ClientId = request.ClientId,
            ScopesJson = JsonSerializer.Serialize(granted),
            Audience = request.Audience,
            Jti = jti,
            CnfJkt = request.DpopJkt,
            CnfX5tS256 = request.MtlsX5tS256,
            ExpiresAt = accessTokenExpiry,
            IpAddress = request.IpAddress,
            UserAgent = request.UserAgent,
            // F1: the token belongs to the OP session that approved the request.
            SessionId = request.SessionId,
            ActJson = overlay.ActJson
        };
        db.Tokens.Add(accessTokenRow);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // Build response
        var response = new Dictionary<string, object?>
        {
            ["access_token"] = accessToken,
            ["token_type"] = tokenType,
            ["expires_in"] = (int)accessTokenLifetime.TotalSeconds
        };

        if (granted.Count > 0)
        {
            response["scope"] = string.Join(' ', granted);
        }

        // Create refresh token if offline_access was requested
        if (includeRefreshToken)
        {
            var refreshTokenLifetime = lifetimeResolver.ResolveRefreshTokenLifetime(client, settings);
            var refreshTokenExpiry = DateTimeOffset.UtcNow.Add(refreshTokenLifetime);

            var refreshToken = GenerateRefreshToken();
            var refreshTokenHash = ComputeTokenHash(refreshToken);

            // Store refresh token in database
            var tokenRecord = new Persistence.Token
            {
                Id = familyId!.Value,
                FamilyId = familyId,
                TenantId = request.TenantId ?? client.TenantId,
                Type = "refresh",
                TokenHash = refreshTokenHash,
                UserId = user.Id,
                ClientId = request.ClientId,
                ScopesJson = JsonSerializer.Serialize(granted),
                Audience = request.Audience,
                Jti = jti,
                CnfJkt = request.DpopJkt,
                CnfX5tS256 = request.MtlsX5tS256,
                ExpiresAt = refreshTokenExpiry,
                IpAddress = request.IpAddress,
                UserAgent = request.UserAgent,
                // F1: the refresh token belongs to the OP session that approved the request, so ending that
                // session ends the token.
                SessionId = request.SessionId
            };

            db.Tokens.Add(tokenRecord);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            response["refresh_token"] = refreshToken;
        }

        return (true, response, null, 200);
    }

    private static string GenerateRefreshToken()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private static string ComputeTokenHash(string token)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(token);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToBase64String(hash);
    }
}
