using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services.Token;

namespace MrWhoOidc.WebAuth.Security.Admin;

public sealed class AdminAuthorizationHandler : AuthorizationHandler<AdminRequirement>
{
    private readonly AuthDbContext _db;
    private readonly Microsoft.Extensions.Options.IOptions<AdminAuthOptions> _options;

    public AdminAuthorizationHandler(AuthDbContext db, Microsoft.Extensions.Options.IOptions<AdminAuthOptions> options)
    {
        _db = db;
        _options = options;
    }

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRequirement requirement)
    {
        if (context.User?.FindFirst(UserAssistanceClaimTypes.SessionId) is not null
            || context.User?.FindFirst(UserAssistanceConstants.AssistanceId) is not null
            || context.User?.FindFirst(TargetSessionOverlayResolver.ImpersonationSessionClaim) is not null
            || context.User?.FindFirst(TargetSessionOverlayResolver.ImpersonationIdClaim) is not null)
        {
            return;
        }

        var sub = context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(sub, out var userId))
            return;

        var realmName = _options.Value.RealmName;
        var roleName = _options.Value.AdminRoleName;

        // Check if user has the admin role in the admin realm (realm-scoped)
        var hasRole = await _db.UserRealmRoleAssignments.AsNoTracking()
            .Join(_db.Roles, a => a.RoleId, r => r.Id, (a, r) => new { a, r })
            .Join(_db.Realms, ar => ar.r.RealmId, rl => rl.Id, (ar, rl) => new { ar.a, ar.r, rl })
            .AnyAsync(x => x.a.UserId == userId && x.a.IsActive && x.r.IsActive
                           && x.r.Name == roleName && x.rl.Name == realmName);

        if (hasRole)
            context.Succeed(requirement);
    }
}
