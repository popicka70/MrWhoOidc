using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using MrWhoOidc.Auth.Entitlements;
using MrWhoOidc.Auth.IdentityProviders;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Security;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Assistance;
using MrWhoOidc.Auth.Services.Authorization;
using MrWhoOidc.Auth.Services.Delegation;
using MrWhoOidc.Auth.Services.Impersonation;
using MrWhoOidc.Auth.Services.KeyManagement;
using MrWhoOidc.Auth.Services.SubjectIdentifiers;
using MrWhoOidc.Auth.Services.Token;
using MrWhoOidc.Auth.Settings;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.Security;
using MrWhoOidc.UnitTests.Helpers;
using MrWhoOidc.WebAuth.Handlers;
using MrWhoOidc.WebAuth.Handlers.Introspection;
using MrWhoOidc.WebAuth.Handlers.Logout;
using MrWhoOidc.WebAuth.Infrastructure.Security;
using MrWhoOidc.WebAuth.Middleware;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Pages.Account;
using MrWhoOidc.WebAuth.Pages.Account.DelegatedAccess;
using MrWhoOidc.WebAuth.Pages.Password;
using MrWhoOidc.WebAuth.Pages.PlatformAdmin.SupportAccessHistory;
using MrWhoOidc.WebAuth.Security.Admin;
using MrWhoOidc.WebAuth.Services;

namespace MrWhoOidc.UnitTests.Security;

[TestClass]
public sealed class SecurityReviewOverlayFixesTests
{
    private const string Issuer = "https://idp.example";

    [TestMethod]
    public void PRIV1_RecentAuthentication_RejectsImpersonationAndAssistanceOverlays()
    {
        var now = DateTimeOffset.UtcNow;
        var impersonated = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, now.ToUnixTimeSeconds().ToString()),
            new Claim(TargetSessionOverlayResolver.ImpersonationSessionClaim, Guid.NewGuid().ToString())
        ], "impersonation"));

        var assisted = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, now.ToUnixTimeSeconds().ToString()),
            new Claim(UserAssistanceClaimTypes.SessionId, Guid.NewGuid().ToString())
        ], "assistance"));

        var normal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, now.ToUnixTimeSeconds().ToString())
        ], "Cookies"));

        Assert.IsFalse(RecentAuthentication.IsRecent(impersonated, TimeSpan.FromMinutes(10), now));
        Assert.IsFalse(RecentAuthentication.IsRecent(assisted, TimeSpan.FromMinutes(10), now));
        Assert.IsTrue(RecentAuthentication.IsRecent(normal, TimeSpan.FromMinutes(10), now));
    }

    [TestMethod]
    public async Task PRIV1_And_OIDC11_WebAuthnMutations_DeniedUnderOverlayAndRequireRecentAuth()
    {
        await using var db = CreateDb();
        var handler = new WebAuthnHandler(
            Mock.Of<IWebAuthnService>(),
            Mock.Of<ITenantAccessor>(),
            db,
            NullLogger<WebAuthnHandler>.Instance,
            Mock.Of<IMultiTenancyOptions>(),
            Mock.Of<ITenantSettingsService>());

        var overlayPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
            new Claim(UserAssistanceClaimTypes.SessionId, Guid.NewGuid().ToString())
        ], "assistance"));

        foreach (var call in new Func<HttpContext, Task<IResult>>[]
                 {
                     handler.RegistrationChallengeAsync,
                     handler.RegistrationCompletionAsync,
                     handler.RenameCredentialAsync,
                     handler.RemoveCredentialAsync
                 })
        {
            var http = CreateJsonHttpContext(overlayPrincipal);
            http.Request.RouteValues["credentialId"] = Guid.NewGuid().ToString();
            var result = await call(http);
            await result.ExecuteAsync(http);
            Assert.AreEqual(StatusCodes.Status403Forbidden, http.Response.StatusCode);
        }

        // OIDC-11: non-overlaid stale session must fail step-up on RemoveCredentialAsync.
        var stalePrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds().ToString())
        ], "Cookies"));
        var staleHttp = CreateJsonHttpContext(stalePrincipal);
        staleHttp.Request.RouteValues["credentialId"] = Guid.NewGuid().ToString();
        var removeResult = await handler.RemoveCredentialAsync(staleHttp);
        await removeResult.ExecuteAsync(staleHttp);
        staleHttp.Response.Body.Position = 0;
        var body = await new StreamReader(staleHttp.Response.Body).ReadToEndAsync();
        Assert.AreEqual(StatusCodes.Status403Forbidden, staleHttp.Response.StatusCode);
        StringAssert.Contains(body, RecentAuthentication.ErrorCode);
    }

    [TestMethod]
    public async Task PRIV1_SensitiveAccountPages_ForbidUnderOverlay()
    {
        await using var db = CreateDb();
        var overlayUser = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.AuthTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
            new Claim(TargetSessionOverlayResolver.ImpersonationSessionClaim, Guid.NewGuid().ToString())
        ], "impersonation"));
        var http = new DefaultHttpContext { User = overlayUser, RequestServices = new ServiceCollection().BuildServiceProvider() };

        var passwordPage = new MrWhoOidc.WebAuth.Pages.Password.IndexModel(db, Mock.Of<IPasswordHasher>(), Mock.Of<IPasswordPolicyService>(), Mock.Of<IUserAccountService>(), NullLogger<MrWhoOidc.WebAuth.Pages.Password.IndexModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = http }
        };
        Assert.IsInstanceOfType<ForbidResult>(await passwordPage.OnPostAsync());

        var emailsPage = new EmailsModel(db, Mock.Of<IEmailConfirmationWorkflow>(), NullLogger<EmailsModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = http }
        };
        Assert.IsInstanceOfType<ForbidResult>(await emailsPage.OnPostAddAsync());
        Assert.IsInstanceOfType<ForbidResult>(await emailsPage.OnPostRemoveAsync(Guid.NewGuid()));

        var delegationPage = new CreateModel(db, Mock.Of<IDelegatedAccessGrantService>(), Mock.Of<IDelegableCapabilityCatalog>(), Mock.Of<ITenantAccessor>(), Options.Create(new AuthOptions { EnableDelegatedAccess = true }))
        {
            PageContext = new PageContext { HttpContext = http }
        };
        Assert.IsInstanceOfType<ForbidResult>(await delegationPage.OnPostCreateGrantAsync(Guid.NewGuid(), Guid.NewGuid(), ["read"], "test", 1));

        var createTenantPage = new CreateTenantModel(Mock.Of<ITenantService>(), Mock.Of<ITenantSwitchingService>(), Mock.Of<IUserImpersonationService>())
        {
            PageContext = new PageContext { HttpContext = http }
        };
        Assert.IsInstanceOfType<ForbidResult>(await createTenantPage.OnPostAsync());
    }

    [TestMethod]
    public async Task PRIV1_And_PRIV12_ImpersonationOverlay_EmitsDedicatedAcrAmr_AndHeartbeatSucceeds()
    {
        await using var db = CreateDb();
        var tenant = new Tenant { Id = Guid.NewGuid(), Name = "Acme", Slug = "acme", Status = TenantStatus.Active };
        var target = new User { Id = Guid.NewGuid(), TenantId = tenant.Id, Username = "alice", Status = UserStatus.Active };
        var targetAccount = new UserAccount { Id = Guid.NewGuid(), Username = "alice", SecurityStamp = "stamp-1" };
        target.UserAccountId = targetAccount.Id;
        var actorUserId = Guid.NewGuid();
        var actorAccountId = Guid.NewGuid();
        var targetOpSessionId = Guid.NewGuid();
        var session = new UserImpersonationSession
        {
            TenantId = tenant.Id,
            TenantName = tenant.Name,
            TenantSlug = tenant.Slug,
            ActorUserId = actorUserId,
            ActorUserAccountId = actorAccountId,
            ActorUsername = "admin",
            TargetUserId = target.Id,
            TargetUserAccountId = targetAccount.Id,
            TargetUsername = "alice",
            TargetSecurityStamp = "stamp-1",
            TargetOpSessionId = targetOpSessionId,
            Status = UserImpersonationStatus.Active,
            Reason = "Investigate",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
            LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            ActorAcr = "urn:mfa:passkey",
            ActorAmrJson = "webauthn hwk user mfa"
        };
        db.Tenants.Add(tenant);
        db.Users.Add(target);
        db.UserAccounts.Add(targetAccount);
        db.UserImpersonationSessions.Add(session);
        await db.SaveChangesAsync();

        var originalToken = session.ConcurrencyToken;
        var authService = new Mock<IAuthorizationService>();
        authService.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), "platform-admin"))
            .ReturnsAsync(AuthorizationResult.Success());
        var opSessions = new Mock<IOpSessionService>();
        opSessions.Setup(s => s.CheckGlobalAsync(targetOpSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpSessionStatus.Valid);

        var service = new UserImpersonationService(
            db,
            authService.Object,
            new UserImpersonationStore(db),
            opSessions.Object,
            new UserAccountService(db),
            Options.Create(new AuthOptions { EnableUserImpersonation = true }),
            new NoopAuditSink(),
            new UserImpersonationMetrics(),
            NullLogger<UserImpersonationService>.Instance);

        var http = new DefaultHttpContext { Session = new TestSession() };
        http.Session.SetString(UserImpersonationService.SessionKeyName, session.Id.ToString());
        var actor = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, actorUserId.ToString()),
            new Claim(UserClaimTypes.UserAccountId, actorAccountId.ToString())
        ], "Cookies"));

        var overlay = await service.ResolveOverlayAsync(http, actor);
        Assert.IsNotNull(overlay);
        Assert.AreEqual(TargetSessionOverlayResolver.ImpersonationAcr, overlay.Principal.FindFirst(OidcConstants.Claims.Acr)?.Value);
        CollectionAssert.AreEqual(
            new[] { TargetSessionOverlayResolver.ImpersonationAmr },
            overlay.Principal.FindAll(OidcConstants.Claims.Amr).Select(c => c.Value).ToArray());

        // PRIV-12: heartbeat must update LastSeenAt and advance ConcurrencyToken (not swallow mismatch).
        var persisted = await db.UserImpersonationSessions.IgnoreQueryFilters().SingleAsync(s => s.Id == session.Id);
        Assert.AreNotEqual(originalToken, persisted.ConcurrencyToken);
        Assert.IsTrue(persisted.LastSeenAt > DateTimeOffset.UtcNow.AddSeconds(-30));
    }

    [TestMethod]
    public async Task PRIV2_And_PRIV4_RefreshTokenExchanger_PreservesImpersonationClaims_AndRejectsExpired()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var realm = new Realm { TenantId = tenantId, Name = "default" };
        var client = new ClientEntity { TenantId = tenantId, RealmId = realm.Id, ClientId = "app" };
        var target = new User { TenantId = tenantId, Username = "alice", Status = UserStatus.Active };
        var targetOpSessionId = Guid.NewGuid();
        var actorAccountId = Guid.NewGuid();
        var imp = new UserImpersonationSession
        {
            TenantId = tenantId,
            ActorUserId = Guid.NewGuid(),
            ActorUserAccountId = actorAccountId,
            TargetUserId = target.Id,
            TargetUserAccountId = Guid.NewGuid(),
            TargetOpSessionId = targetOpSessionId,
            Status = UserImpersonationStatus.Active,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        var rawRefresh = "rt-impersonation-1";
        var refreshRow = new Token
        {
            TenantId = tenantId,
            Type = "refresh",
            TokenHash = CryptoHelper.ComputeSha256Base64(rawRefresh),
            UserId = target.Id,
            ClientId = client.ClientId,
            Audience = "api",
            ScopesJson = "[\"openid\"]",
            SessionId = targetOpSessionId,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        db.Realms.Add(realm);
        db.Clients.Add(client);
        db.Users.Add(target);
        db.UserImpersonationSessions.Add(imp);
        db.Tokens.Add(refreshRow);
        await db.SaveChangesAsync();

        var capturedClaims = new List<Claim>();
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.CreateJwtAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Claim>>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IEnumerable<Claim>, DateTimeOffset, string?, string?, DateTimeOffset?, string, CancellationToken>(
                (_, _, claims, _, _, _, _, _, _) => capturedClaims = claims.ToList())
            .ReturnsAsync("jwt-access-token");

        var opSessions = new Mock<IOpSessionService>();
        opSessions.Setup(s => s.CheckAsync(targetOpSessionId, It.IsAny<CancellationToken>())).ReturnsAsync(OpSessionStatus.Valid);

        var authOpts = Options.Create(new AuthOptions { ApiAudiences = ["api"], EmitAmrInAccessToken = true });
        var exchanger = new RefreshTokenExchanger(
            db,
            jwt.Object,
            new RefreshTokenService(db, MockTenantAccessor.CreateWithTenant(tenantId, "acme"), new MockTenantSettingsService()),
            Mock.Of<IRevocationService>(),
            authOpts,
            new MockTenantSettingsService(),
            Mock.Of<IEntitlementsProvider>(),
            Mock.Of<ITenantsClaimService>(),
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance),
            new AccessTokenClaimBuilder(new MockScopeResolver(), new RoleClaimBuilder(), authOpts),
            new TokenLifetimeResolver(),
            new OpaqueTokenPolicy(authOpts),
            opSessions.Object);

        var okResult = await exchanger.ExchangeAsync(new RefreshTokenExchangeRequest(
            RefreshToken: rawRefresh, ClientId: client.ClientId, Issuer: Issuer, Resource: "api", TenantId: tenantId));
        Assert.IsTrue(okResult.ok, okResult.error);
        Assert.AreEqual(imp.Id.ToString(), capturedClaims.FirstOrDefault(c => c.Type == TargetSessionOverlayResolver.ImpersonationIdClaim)?.Value);
        Assert.IsNotNull(capturedClaims.FirstOrDefault(c => c.Type == "act"));
        Assert.AreEqual(TargetSessionOverlayResolver.ImpersonationAcr, capturedClaims.FirstOrDefault(c => c.Type == OidcConstants.Claims.Acr)?.Value);
        CollectionAssert.AreEqual(new[] { TargetSessionOverlayResolver.ImpersonationAmr }, capturedClaims.Where(c => c.Type == OidcConstants.Claims.Amr).Select(c => c.Value).ToArray());

        var newAccessRow = await db.Tokens.IgnoreQueryFilters().SingleAsync(t => t.Type == "access");
        Assert.AreEqual(targetOpSessionId, newAccessRow.SessionId);
        StringAssert.Contains(newAccessRow.ActJson, actorAccountId.ToString());

        // Expire the impersonation session (without sweeping): refresh must fail closed.
        imp.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
        // Seed a fresh known raw token bound to the expired session.
        var expiredRaw = "rt-impersonation-expired";
        db.Tokens.Add(new Token
        {
            TenantId = tenantId,
            Type = "refresh",
            TokenHash = CryptoHelper.ComputeSha256Base64(expiredRaw),
            UserId = target.Id,
            ClientId = client.ClientId,
            Audience = "api",
            ScopesJson = "[\"openid\"]",
            SessionId = targetOpSessionId,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        await db.SaveChangesAsync();

        var denied = await exchanger.ExchangeAsync(new RefreshTokenExchangeRequest(
            RefreshToken: expiredRaw, ClientId: client.ClientId, Issuer: Issuer, Resource: "api", TenantId: tenantId));
        Assert.IsFalse(denied.ok);
        Assert.AreEqual("invalid_grant", denied.error);
    }

    [TestMethod]
    public async Task PRIV3_ImplicitAndDeviceIssuers_EnforceOverlayMarkersRoleIntersectionAndDenyPolicy()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var realm = new Realm { TenantId = tenantId, Name = "default" };
        var client = new ClientEntity { TenantId = tenantId, RealmId = realm.Id, ClientId = "spa", SubjectType = "public" };
        var sharedRole = new Role { TenantId = tenantId, RealmId = realm.Id, Name = "viewer", IsActive = true };
        var targetOnlyRole = new Role { TenantId = tenantId, RealmId = realm.Id, Name = "billing-admin", IsActive = true };
        var target = new User { TenantId = tenantId, Username = "alice", Status = UserStatus.Active };
        var helper = new User { TenantId = tenantId, Username = "bob", Status = UserStatus.Active };
        var targetOpSessionId = Guid.NewGuid();
        var assistance = new UserAssistanceSession
        {
            TenantId = tenantId,
            RequesterUserId = target.Id,
            RequesterUserAccountId = Guid.NewGuid(),
            HelperUserId = helper.Id,
            HelperUserAccountId = Guid.NewGuid(),
            Mode = UserAssistanceMode.ReadOnly,
            RightsMode = UserAssistanceRightsMode.Intersection,
            Status = UserAssistanceStatus.Active,
            TargetOpSessionId = targetOpSessionId,
            SessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        db.Realms.Add(realm);
        db.Clients.Add(client);
        db.ClientScopes.AddRange(
            new ClientScope { ClientId = client.Id, ScopeName = "openid" },
            new ClientScope { ClientId = client.Id, ScopeName = "roles" });
        db.Roles.AddRange(sharedRole, targetOnlyRole);
        db.Users.AddRange(target, helper);
        db.UserRealmRoleAssignments.AddRange(
            new UserRealmRoleAssignment { UserId = target.Id, RealmId = realm.Id, RoleId = sharedRole.Id, IsActive = true },
            new UserRealmRoleAssignment { UserId = target.Id, RealmId = realm.Id, RoleId = targetOnlyRole.Id, IsActive = true },
            new UserRealmRoleAssignment { UserId = helper.Id, RealmId = realm.Id, RoleId = sharedRole.Id, IsActive = true });
        db.UserAssistanceSessions.Add(assistance);
        await db.SaveChangesAsync();

        var accessClaims = new List<Claim>();
        var idClaims = new List<Claim>();
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.CreateJwtAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Claim>>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IEnumerable<Claim>, DateTimeOffset, string?, string?, DateTimeOffset?, string, CancellationToken>(
                (_, _, claims, _, _, _, _, tokenType, _) =>
                {
                    if (tokenType == SecurityConstants.JwtTokenTypes.AtJwt) accessClaims = claims.ToList();
                    else idClaims = claims.ToList();
                })
            .ReturnsAsync("tok");

        var settings = new TenantSettings();
        var settingsSvc = new Mock<ITenantSettingsService>();
        settingsSvc.Setup(s => s.GetTenantSettingsAsync(tenantId)).ReturnsAsync(settings);
        settingsSvc.Setup(s => s.GetCurrentTenantSettingsAsync()).ReturnsAsync(settings);
        settingsSvc.Setup(s => s.GetPlatformDefaults()).Returns(settings);

        var authOpts = Options.Create(new AuthOptions { ApiAudiences = ["api"], EmitAmrInAccessToken = true, EmitAmrInIdToken = true });
        var keyProvider = new Mock<ICachedKeyProvider>();
        keyProvider.Setup(k => k.GetActiveSigningKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonWebKey(JsonSerializer.Serialize(new { kty = "RSA", alg = "RS256" })));

        var implicitSvc = new ImplicitTokenService(
            db, jwt.Object, keyProvider.Object,
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance),
            new AccessTokenClaimBuilder(new MockScopeResolver(), new RoleClaimBuilder(), authOpts),
            new TokenLifetimeResolver(),
            new OpaqueTokenPolicy(authOpts),
            settingsSvc.Object,
            authOpts,
            NullLogger<ImplicitTokenService>.Instance);

        var implicitResult = await implicitSvc.IssueAsync(new ImplicitTokenRequest(
            client, target.Id,
            new AuthorizeValidationResult(IsValid: true, ClientId: client.ClientId, ResponseType: "id_token token", Scopes: ["openid", "roles"], Resource: "api"),
            Issuer, tenantId, SessionId: targetOpSessionId.ToString("N"), UpstreamAcr: "urn:mfa:passkey", UpstreamAmr: ["mfa"]));
        Assert.IsTrue(implicitResult.Ok, implicitResult.ErrorDescription);
        Assert.AreEqual(assistance.Id.ToString(), accessClaims.FirstOrDefault(c => c.Type == UserAssistanceConstants.AssistanceId)?.Value);
        Assert.AreEqual(assistance.Id.ToString(), idClaims.FirstOrDefault(c => c.Type == UserAssistanceConstants.AssistanceId)?.Value);
        CollectionAssert.AreEqual(new[] { "viewer" }, accessClaims.Where(c => c.Type == OidcConstants.Claims.Roles).Select(c => c.Value).ToArray());
        CollectionAssert.AreEqual(new[] { "viewer" }, idClaims.Where(c => c.Type == OidcConstants.Claims.Roles).Select(c => c.Value).ToArray());
        Assert.AreEqual(TargetSessionOverlayResolver.AssistanceAcr, idClaims.FirstOrDefault(c => c.Type == OidcConstants.Claims.Acr)?.Value);
        var implicitRow = await db.Tokens.IgnoreQueryFilters().SingleAsync(t => t.Type == "access");
        Assert.AreEqual(targetOpSessionId, implicitRow.SessionId);
        Assert.IsNotNull(implicitRow.ActJson);

        // DeviceCodeTokenFactory shares the same resolver.
        var deviceFactory = new DeviceCodeTokenFactory(
            db, jwt.Object, settingsSvc.Object, new MockScopeResolver(), new TokenLifetimeResolver(),
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance));
        var deviceOk = await deviceFactory.CreateTokenAsync(new DeviceCodeTokenRequest(
            client.ClientId, target.Id, ["openid", "roles"], "api", Issuer, TenantId: tenantId, SessionId: targetOpSessionId));
        Assert.IsTrue(deviceOk.ok, deviceOk.error);
        Assert.AreEqual(assistance.Id.ToString(), accessClaims.FirstOrDefault(c => c.Type == UserAssistanceConstants.AssistanceId)?.Value);
        CollectionAssert.AreEqual(new[] { "viewer" }, accessClaims.Where(c => c.Type == OidcConstants.Claims.Roles).Select(c => c.Value).ToArray());

        // ReadOnlyTokenPolicy.Deny blocks both.
        settings.Assistance = new AssistanceTenantSettings { Enabled = true, ReadOnlyTokenPolicy = "deny" };
        Assert.IsFalse((await implicitSvc.IssueAsync(new ImplicitTokenRequest(
            client, target.Id,
            new AuthorizeValidationResult(IsValid: true, ClientId: client.ClientId, ResponseType: "id_token", Scopes: ["openid"]),
            Issuer, tenantId, SessionId: targetOpSessionId.ToString("N")))).Ok);
        Assert.IsFalse((await deviceFactory.CreateTokenAsync(new DeviceCodeTokenRequest(
            client.ClientId, target.Id, ["openid"], "api", Issuer, TenantId: tenantId, SessionId: targetOpSessionId))).ok);
    }

    [TestMethod]
    public async Task PRIV3_DeviceAndCibaPages_RejectApprovalUnderOverlay()
    {
        using var h = new ApprovalPageHarness();
        var user = h.SeedUser("alice");
        h.SeedClient("app");
        var device = h.SeedDeviceCode("app", "ABCD1234");
        var ciba = h.SeedCibaRequest("app", user, out var rawAuthReqId);

        var overlayPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(TargetSessionOverlayResolver.ImpersonationSessionClaim, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.Amr, "mfa"),
            new Claim(OidcConstants.Claims.Acr, OidcConstants.AcrValues.Mfa)
        ], CookieAuthenticationDefaults.AuthenticationScheme));

        var devicePage = h.CreateDeviceModel(overlayPrincipal, "ABCD1234");
        await devicePage.OnPostAsync("approve");
        Assert.IsFalse(devicePage.ShowSuccess);
        Assert.AreEqual(DeviceCodeStatus.Pending, (await h.Db.DeviceCodes.SingleAsync(d => d.Id == device.Id)).Status);

        var cibaPage = h.CreateCibaModel(overlayPrincipal, rawAuthReqId);
        await cibaPage.OnPostAsync("approve");
        Assert.IsFalse(cibaPage.ShowSuccess);
        Assert.AreEqual(CibaRequestStatus.Pending, (await h.Db.CibaAuthenticationRequests.SingleAsync(r => r.Id == ciba.Id)).Status);
    }

    [TestMethod]
    public async Task OIDC4_TokenExchange_RejectsOpaqueWithActJsonOrOverlaySession_AndStoreRevokesByFamilyId()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var client = new ClientEntity { TenantId = tenantId, ClientId = "caller", OboMaxDelegationDepth = 2 };
        var user = new User { TenantId = tenantId, Username = "alice" };
        var overlaySessionId = Guid.NewGuid();
        var familyId = Guid.NewGuid();
        var rawWithAct = "opaque-with-act";
        var rawWithOverlaySid = "opaque-with-overlay-sid";
        db.Clients.Add(client);
        db.Users.Add(user);
        db.UserAssistanceSessions.Add(new UserAssistanceSession
        {
            TenantId = tenantId,
            RequesterUserId = user.Id,
            RequesterUserAccountId = Guid.NewGuid(),
            HelperUserId = Guid.NewGuid(),
            HelperUserAccountId = Guid.NewGuid(),
            TargetOpSessionId = overlaySessionId,
            Status = UserAssistanceStatus.Active,
            SessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        db.Tokens.AddRange(
            new Token
            {
                TenantId = tenantId, Type = "access", TokenHash = CryptoHelper.ComputeSha256Base64(rawWithAct),
                UserId = user.Id, ClientId = client.ClientId, Audience = "api", ScopesJson = "[\"read\"]",
                ActJson = "{\"sub\":\"helper\"}", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
            },
            new Token
            {
                TenantId = tenantId, Type = "access", TokenHash = CryptoHelper.ComputeSha256Base64(rawWithOverlaySid),
                UserId = user.Id, ClientId = client.ClientId, Audience = "api", ScopesJson = "[\"read\"]",
                SessionId = overlaySessionId, FamilyId = familyId, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
            },
            new Token
            {
                TenantId = tenantId, Type = "access", TokenHash = "family-sibling-null-sid",
                UserId = user.Id, ClientId = client.ClientId, Audience = "api", ScopesJson = "[\"read\"]",
                SessionId = null, FamilyId = familyId, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
            });
        await db.SaveChangesAsync();

        var authOpts = Options.Create(new AuthOptions { ApiAudiences = ["api"] });
        var exchange = new TokenExchangeService(
            db, Mock.Of<IJwtService>(), authOpts, Mock.Of<ITokenValidator>(),
            new MockTenantSettingsService(), new MockScopeResolver(), new OpaqueTokenPolicy(authOpts),
            NullLogger<TokenExchangeService>.Instance);

        var r1 = await exchange.ExchangeTokenAsync(rawWithAct, null, null, "api", ["read"], client.ClientId, Issuer, null);
        Assert.IsFalse(r1.ok);
        StringAssert.Contains(JsonSerializer.Serialize(r1.payload), "single_hop_only");

        var r2 = await exchange.ExchangeTokenAsync(rawWithOverlaySid, null, null, "api", ["read"], client.ClientId, Issuer, null);
        Assert.IsFalse(r2.ok);
        StringAssert.Contains(JsonSerializer.Serialize(r2.payload), "single_hop_only");

        // PRIV-4: revoking the assistance session must also revoke the null-SessionId sibling sharing FamilyId.
        var store = new UserAssistanceStore(db);
        await store.RevokeTargetSessionAsync(overlaySessionId, "ended");
        db.ChangeTracker.Clear();
        Assert.IsNotNull((await db.Tokens.IgnoreQueryFilters().SingleAsync(t => t.TokenHash == "family-sibling-null-sid")).RevokedAt);
    }

    [TestMethod]
    public async Task PRIV5_UserInfoHandler_IntersectsEffectiveRoles_FiltersInactive_AndEmitsOverlayMarkers()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var realm = new Realm { TenantId = tenantId, Name = "default" };
        var client = new ClientEntity { TenantId = tenantId, RealmId = realm.Id, ClientId = "app" };
        var activeShared = new Role { TenantId = tenantId, RealmId = realm.Id, Name = "shared", IsActive = true };
        var inactiveShared = new Role { TenantId = tenantId, RealmId = realm.Id, Name = "inactive", IsActive = false };
        var targetOnly = new Role { TenantId = tenantId, RealmId = realm.Id, Name = "secret-admin", IsActive = true };
        var user = new User { TenantId = tenantId, Username = "alice", Name = "Alice" };
        db.Realms.Add(realm);
        db.Clients.Add(client);
        db.Roles.AddRange(activeShared, inactiveShared, targetOnly);
        db.Users.Add(user);
        db.UserClientRoleAssignments.AddRange(
            new UserClientRoleAssignment { UserId = user.Id, ClientId = client.Id, RoleId = activeShared.Id, IsActive = true },
            new UserClientRoleAssignment { UserId = user.Id, ClientId = client.Id, RoleId = inactiveShared.Id, IsActive = true },
            new UserClientRoleAssignment { UserId = user.Id, ClientId = client.Id, RoleId = targetOnly.Id, IsActive = true });
        await db.SaveChangesAsync();

        var jwtToken = CreateUnsignedTestJwt("at+jwt", new Dictionary<string, object> { ["sub"] = user.Id.ToString() });
        var assistanceId = Guid.NewGuid().ToString();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", user.Id.ToString()),
            new Claim("scope", "openid roles"),
            new Claim("aud", "api"),
            new Claim("azp", "app"),
            new Claim("act", "{\"sub\":\"helper-1\"}"),
            new Claim(UserAssistanceConstants.AssistanceId, assistanceId),
            new Claim(UserAssistanceConstants.AssistanceMode, UserAssistanceClaimTypes.ReadOnlyMode),
            new Claim(UserAssistanceClaimTypes.EffectiveRoleIds, UserAssistanceRoleResolver.SerializeRoleIds([activeShared.Id, inactiveShared.Id])),
            new Claim("mrwho_userinfo_claims", "[\"sub\",\"roles\"]")
        ], "Bearer"));

        var validator = new Mock<ITokenValidator>();
        validator.Setup(v => v.ValidateAsync(jwtToken, Issuer, It.IsAny<CancellationToken>(), null, true))
            .ReturnsAsync((true, principal, (string?)null));

        var handler = new UserInfoHandler(
            new OidcOptions { Issuer = Issuer },
            Options.Create(new AuthOptions { ApiAudiences = ["api"] }),
            validator.Object,
            Mock.Of<IJwtService>(),
            new OidcEndpointMetrics(),
            Mock.Of<IDPoPValidator>(),
            Mock.Of<IDPoPReplayCache>(),
            Mock.Of<IDPoPNonceStore>(),
            NullLogger<UserInfoHandler>.Instance,
            db);

        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Request.Headers.Authorization = "Bearer " + jwtToken;
        http.Response.Body = new MemoryStream();
        var res = await handler.HandleAsync(http);
        await res.ExecuteAsync(http);
        http.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(http.Response.Body);
        var roles = doc.RootElement.GetProperty("roles").EnumerateArray().Select(e => e.GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "shared" }, roles);
        Assert.AreEqual(assistanceId, doc.RootElement.GetProperty(UserAssistanceConstants.AssistanceId).GetString());
        Assert.AreEqual(UserAssistanceClaimTypes.ReadOnlyMode, doc.RootElement.GetProperty(UserAssistanceConstants.AssistanceMode).GetString());
        Assert.AreEqual("helper-1", doc.RootElement.GetProperty("act").GetProperty("sub").GetString());
    }

    [TestMethod]
    public async Task OIDC12_And_OIDC15_Introspectors_ValidateTypAndOpSession()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var client = new ClientEntity { TenantId = tenantId, ClientId = "app" };
        db.Clients.Add(client);
        var sessionId = Guid.NewGuid();
        var rawRefresh = "rt-revoked-session";
        db.Tokens.Add(new Token
        {
            TenantId = tenantId, Type = "refresh", TokenHash = CryptoHelper.ComputeSha256Base64(rawRefresh),
            UserId = Guid.NewGuid(), ClientId = "app", ScopesJson = "[\"openid\"]",
            SessionId = sessionId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        await db.SaveChangesAsync();

        var validator = new Mock<ITokenValidator>();
        var jwtIntrospector = new JwtTokenIntrospector(
            validator.Object,
            new MrWhoOidc.WebAuth.Handlers.Introspection.DPoPValidator(Mock.Of<IDPoPValidator>(), Mock.Of<IDPoPReplayCache>(), Mock.Of<IDPoPNonceStore>()),
            new AudiencePolicy(Options.Create(new AuthOptions())),
            new ResponseShaper(Options.Create(new AuthOptions())),
            db,
            NullLogger<JwtTokenIntrospector>.Instance);

        var idToken = CreateUnsignedTestJwt("JWT", new Dictionary<string, object> { ["sub"] = "alice", ["aud"] = "app" });
        var (jwtResp, _) = await jwtIntrospector.IntrospectAsync(new IntrospectionContext
        {
            HttpContext = new DefaultHttpContext(),
            Request = new IntrospectionRequest(idToken, null, "app", null, null, null),
            Client = client,
            Issuer = Issuer,
            Endpoint = Issuer + "/introspect",
            ClientBucket = "app",
            MetricTags = []
        });
        Assert.IsNotNull(jwtResp);
        Assert.AreEqual(false, jwtResp["active"]);

        var opSessions = new Mock<IOpSessionService>();
        opSessions.Setup(s => s.CheckAsync(sessionId, It.IsAny<CancellationToken>())).ReturnsAsync(OpSessionStatus.Revoked);
        opSessions.Setup(s => s.AllowsRefreshAfterLogoutAsync(sessionId, "app", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("app")).ReturnsAsync(client);
        var refreshIntrospector = new RefreshTokenIntrospector(
            db, clientStore.Object, new ResponseShaper(Options.Create(new AuthOptions())),
            Options.Create(new AuthOptions { AllowRefreshTokenIntrospection = true }),
            NullLogger<RefreshTokenIntrospector>.Instance,
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance),
            opSessions.Object);

        var (rtResp, _) = await refreshIntrospector.IntrospectAsync(new IntrospectionContext
        {
            HttpContext = new DefaultHttpContext(),
            Request = new IntrospectionRequest(rawRefresh, null, "app", null, null, null),
            Client = client,
            Issuer = Issuer,
            Endpoint = Issuer + "/introspect",
            ClientBucket = "app",
            MetricTags = []
        });
        Assert.IsNotNull(rtResp);
        Assert.AreEqual(false, rtResp["active"]);
    }

    [TestMethod]
    public async Task PRIV6_PRIV7_PRIV9_PRIV11_PRIV12_CrossCuttingGuards()
    {
        // PRIV-7: UserAssistanceMiddleware must not overlay when tenant is null.
        var called = false;
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Cookies"));
        var mwCtx = new DefaultHttpContext { User = user };
        mwCtx.Request.Path = "/account/profile";
        var assistanceSvc = new Mock<IUserAssistanceService>();
        assistanceSvc.Setup(s => s.ResolveOverlayAsync(It.IsAny<HttpContext>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserAssistanceOverlay
            {
                Session = new UserAssistanceSession { TenantId = Guid.NewGuid(), Mode = UserAssistanceMode.ReadOnly },
                RequesterUser = new User(), RequesterAccount = new UserAccount(),
                Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "assistance")),
                EffectiveRoleIds = []
            });
        var mw = new UserAssistanceMiddleware(_ => { called = true; return Task.CompletedTask; }, NullLogger<UserAssistanceMiddleware>.Instance);
        await mw.InvokeAsync(mwCtx, new TenantAccessor(), assistanceSvc.Object);
        Assert.IsTrue(called);
        Assert.AreSame(user, mwCtx.User);

        // PRIV-7: LocalLogoutHandler stops active assistance session.
        var stopAssist = new Mock<IUserAssistanceService>();
        await new LocalLogoutHandler(userAssistanceService: stopAssist.Object).ExecuteAsync(new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddSingleton(Mock.Of<IAuthenticationService>()).BuildServiceProvider()
        }, "/");
        stopAssist.Verify(s => s.StopAsync(It.IsAny<HttpContext>(), It.IsAny<CancellationToken>()), Times.Once);

        // PRIV-9: Admin handlers reject impersonation_id.
        await using var db = CreateDb();
        var impBearer = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(TargetSessionOverlayResolver.ImpersonationIdClaim, Guid.NewGuid().ToString())
        ], "Bearer"));

        var paReq = new PlatformAdminRequirement();
        var paCtx = new AuthorizationHandlerContext([paReq], impBearer, null);
        await new PlatformAdminAuthorizationHandler(db, Options.Create(new PlatformAdminAuthOptions()), Mock.Of<IDefaultTenantContext>()).HandleAsync(paCtx);
        Assert.IsFalse(paCtx.HasSucceeded);

        var adminReq = new AdminRequirement();
        var adminCtx = new AuthorizationHandlerContext([adminReq], impBearer, null);
        await new AdminAuthorizationHandler(db, Options.Create(new AdminAuthOptions())).HandleAsync(adminCtx);
        Assert.IsFalse(adminCtx.HasSucceeded);

        var taReq = new TenantAdminRequirement();
        var taCtx = new AuthorizationHandlerContext([taReq], impBearer, null);
        await new TenantAdminAuthorizationHandler(
            db, new TenantAccessor(), Mock.Of<ITenantSwitchingService>(),
            Options.Create(new TenantAdminAuthOptions()), Options.Create(new PlatformAdminAuthOptions()),
            new HttpContextAccessor(), NullLogger<TenantAdminAuthorizationHandler>.Instance,
            Mock.Of<IDefaultTenantContext>(), Mock.Of<MrWhoOidc.Auth.Services.SupportAccess.ITenantSupportAccessStore>(),
            new NoopAuditSink(), new TenantSupportAccessMetrics()).HandleAsync(taCtx);
        Assert.IsFalse(taCtx.HasSucceeded);

        // PRIV-11: SupportAccessHistory CSV export neutralizes formula prefixes.
        db.TenantSupportAccessSessions.Add(new TenantSupportAccessSession
        {
            TenantId = Guid.NewGuid(),
            PlatformAdminUserAccountId = Guid.NewGuid(),
            Reason = "=SUM(1,2)",
            TicketReference = "+cmd|' /C calc'!A0",
            Status = SupportAccessStatus.Ended,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        await db.SaveChangesAsync();
        var historyPage = new MrWhoOidc.WebAuth.Pages.PlatformAdmin.SupportAccessHistory.IndexModel(db, Mock.Of<ITenantSupportAccessService>());
        var file = Assert.IsInstanceOfType<FileContentResult>(await historyPage.OnPostExportCsvAsync());
        var csv = Encoding.UTF8.GetString(file.FileContents);
        StringAssert.Contains(csv, "\"'=SUM(1,2)\"");
        StringAssert.Contains(csv, "\"'+cmd|' /C calc'!A0\"");

        // PRIV-8 & PRIV-11: verify partial unique indexes and TenantAuditLog query filter in EF model.
        Assert.IsNotNull(db.Model.FindEntityType(typeof(TenantAuditLog))?.GetQueryFilter());
        var impEntity = db.Model.FindEntityType(typeof(UserImpersonationSession))!;
        Assert.IsTrue(impEntity.GetIndexes().Any(i => i.IsUnique && i.GetDatabaseName() == "UX_UserImpersonationSessions_Active_Actor"));
        var assistEntity = db.Model.FindEntityType(typeof(UserAssistanceSession))!;
        Assert.IsTrue(assistEntity.GetIndexes().Any(i => i.IsUnique && i.GetDatabaseName() == "UX_UserAssistanceSessions_Open_Requester"));
        Assert.IsTrue(assistEntity.GetIndexes().Any(i => i.IsUnique && i.GetDatabaseName() == "UX_UserAssistanceSessions_Active_Helper"));
        var supportEntity = db.Model.FindEntityType(typeof(TenantSupportAccessSession))!;
        Assert.IsTrue(supportEntity.GetIndexes().Any(i => i.IsUnique && i.GetDatabaseName() == "UX_TenantSupportAccessSessions_Active_PlatformAdmin"));

        // PRIV-12: OpSessionCookieValidator must NOT skip tenant-bound check when impersonation row is missing.
        var opSvc = new Mock<IOpSessionService>();
        var adminSid = Guid.NewGuid();
        opSvc.Setup(s => s.CheckAsync(adminSid, It.IsAny<CancellationToken>())).ReturnsAsync(OpSessionStatus.NotFound);
        opSvc.Setup(s => s.CheckGlobalAsync(adminSid, It.IsAny<CancellationToken>())).ReturnsAsync(OpSessionStatus.Valid);
        var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(opSvc.Object)
            .AddSingleton(Options.Create(new OpSessionOptions { Enabled = true }))
            .AddSingleton(Mock.Of<IAuthenticationService>())
            .BuildServiceProvider();
        var cookieHttp = new DefaultHttpContext { RequestServices = services, Session = new TestSession() };
        cookieHttp.Session.SetString(UserImpersonationService.SessionKeyName, Guid.NewGuid().ToString());
        var cookiePrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(OidcConstants.Claims.Sid, adminSid.ToString("N"))
        ], CookieAuthenticationDefaults.AuthenticationScheme));
        var validateCtx = new CookieValidatePrincipalContext(
            cookieHttp,
            new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler)),
            new CookieAuthenticationOptions(),
            new AuthenticationTicket(cookiePrincipal, CookieAuthenticationDefaults.AuthenticationScheme));
        await OpSessionCookieValidator.ValidateAsync(validateCtx);
        Assert.IsNull(validateCtx.Principal);
        opSvc.Verify(s => s.CheckGlobalAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        // PRIV-6: Support access keyed by User.Id blocks assistance creation even when UserAccount.Id differs.
        var tenant = new Tenant { Id = Guid.NewGuid(), Name = "T", Slug = "t", Status = TenantStatus.Active };
        var realm = new Realm { TenantId = tenant.Id, Name = "default" };
        var adminRole = new Role { TenantId = tenant.Id, RealmId = realm.Id, Name = "tenant-admin" };
        var reqUser = new User { TenantId = tenant.Id, Username = "req", Status = UserStatus.Active };
        var reqAccount = new UserAccount { Id = Guid.NewGuid(), Username = "req" };
        reqUser.UserAccountId = reqAccount.Id;
        var helpUser = new User { TenantId = tenant.Id, Username = "help", Status = UserStatus.Active };
        var helpAccount = new UserAccount { Id = Guid.NewGuid(), Username = "help" };
        helpUser.UserAccountId = helpAccount.Id;
        db.Tenants.Add(tenant);
        db.Realms.Add(realm);
        db.Roles.Add(adminRole);
        db.Users.AddRange(reqUser, helpUser);
        db.UserAccounts.AddRange(reqAccount, helpAccount);
        db.UserRealmRoleAssignments.Add(new UserRealmRoleAssignment { UserId = helpUser.Id, RealmId = realm.Id, RoleId = adminRole.Id, IsActive = true });
        db.TenantSupportAccessSessions.Add(new TenantSupportAccessSession
        {
            TenantId = tenant.Id,
            PlatformAdminUserAccountId = helpUser.Id, // User.Id != helpAccount.Id
            Status = SupportAccessStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        await db.SaveChangesAsync();

        var ta = new TenantAccessor();
        ta.SetTenant(new TenantContext { TenantId = tenant.Id, Slug = tenant.Slug, Name = tenant.Name });
        var settingsSvc = new Mock<ITenantSettingsService>();
        settingsSvc.Setup(s => s.GetTenantSettingsAsync(tenant.Id)).ReturnsAsync(new TenantSettings
        {
            Assistance = new AssistanceTenantSettings { Enabled = true, ReadOnlyHelperRoles = ["tenant-admin"] }
        });
        var uaSvc = new UserAssistanceService(
            db, new UserAssistanceStore(db), new UserAssistanceRoleResolver(db), settingsSvc.Object,
            Mock.Of<IOpSessionService>(), new UserAccountService(db), Mock.Of<IEmailSender>(),
            Options.Create(new AuthOptions { EnableUserAssistance = true }), Options.Create(new OidcOptions()),
            new MultiTenancyOptions(), ta, new NoopAuditSink(), new UserAssistanceMetrics(),
            NullLogger<UserAssistanceService>.Instance);
        var reqPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, reqUser.Id.ToString()), new Claim(UserClaimTypes.UserAccountId, reqAccount.Id.ToString())], "Cookies"));
        var blocked = await uaSvc.CreateRequestAsync(new DefaultHttpContext { Session = new TestSession() }, reqPrincipal, helpUser.Id, UserAssistanceMode.ReadOnly, "help", 10, null);
        Assert.IsFalse(blocked.Success);
    }

    [TestMethod]
    public async Task OIDC14_AuthorizationCodeExchanger_GatesMappedAmrOnTrustUpstreamAuthenticationContext()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var realm = new Realm { TenantId = tenantId, Name = "default" };
        var client = new ClientEntity { TenantId = tenantId, RealmId = realm.Id, ClientId = "app" };
        var user = new User { TenantId = tenantId, Username = "alice", Status = UserStatus.Active };
        db.Realms.Add(realm);
        db.Clients.Add(client);
        db.Users.Add(user);
        db.IdentityProviders.AddRange(
            new IdentityProvider { TenantId = tenantId, Name = "untrusted-idp", ConfigJson = JsonSerializer.Serialize(new OidcProviderConfig { TrustUpstreamAuthenticationContext = false }) },
            new IdentityProvider { TenantId = tenantId, Name = "trusted-idp", ConfigJson = JsonSerializer.Serialize(new OidcProviderConfig { TrustUpstreamAuthenticationContext = true }) });
        db.AuthorizationCodes.AddRange(
            new AuthorizationCode
            {
                TenantId = tenantId, Code = AuthorizationCodeHasher.Hash("code-untrusted"),
                ClientId = "app", RedirectUri = "https://app.example/cb", UserId = user.Id,
                ScopesJson = "[\"openid\"]", Resource = "api", UpstreamIdp = "untrusted-idp",
                MappedClaimsJson = "{\"amr\":\"mfa\"}", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            },
            new AuthorizationCode
            {
                TenantId = tenantId, Code = AuthorizationCodeHasher.Hash("code-trusted"),
                ClientId = "app", RedirectUri = "https://app.example/cb", UserId = user.Id,
                ScopesJson = "[\"openid\"]", Resource = "api", UpstreamIdp = "trusted-idp",
                MappedClaimsJson = "{\"amr\":\"mfa\"}", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            });
        await db.SaveChangesAsync();

        var lastAccessClaims = new List<Claim>();
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.CreateJwtAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Claim>>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IEnumerable<Claim>, DateTimeOffset, string?, string?, DateTimeOffset?, string, CancellationToken>(
                (_, _, claims, _, _, _, _, tokenType, _) =>
                {
                    if (tokenType == SecurityConstants.JwtTokenTypes.AtJwt) lastAccessClaims = claims.ToList();
                })
            .ReturnsAsync("tok");

        var keyProvider = new Mock<ICachedKeyProvider>();
        keyProvider.Setup(k => k.GetActiveSigningKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JsonWebKey(JsonSerializer.Serialize(new { kty = "RSA", alg = "RS256" })));
        var authOpts = Options.Create(new AuthOptions { ApiAudiences = ["api"], EmitAmrInAccessToken = true });
        var exchanger = new AuthorizationCodeExchanger(
            db, jwt.Object, keyProvider.Object,
            new RefreshTokenService(db, MockTenantAccessor.CreateWithTenant(tenantId, "acme"), new MockTenantSettingsService()),
            Mock.Of<IRevocationService>(), authOpts, new MockTenantSettingsService(),
            Mock.Of<IEntitlementsProvider>(), Mock.Of<ITenantsClaimService>(),
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance),
            new AccessTokenClaimBuilder(new MockScopeResolver(), new RoleClaimBuilder(), authOpts),
            new TokenLifetimeResolver(), new OpaqueTokenPolicy(authOpts),
            NullLogger<AuthorizationCodeExchanger>.Instance);

        var untrusted = await exchanger.ExchangeAsync(new AuthorizationCodeExchangeRequest(
            Code: "code-untrusted", RedirectUri: "https://app.example/cb", ClientId: "app", CodeVerifier: "", Issuer: Issuer, TenantId: tenantId));
        Assert.IsTrue(untrusted.ok, untrusted.error);
        Assert.IsFalse(lastAccessClaims.Any(c => c.Type == OidcConstants.Claims.Amr && c.Value == "mfa"));

        var trusted = await exchanger.ExchangeAsync(new AuthorizationCodeExchangeRequest(
            Code: "code-trusted", RedirectUri: "https://app.example/cb", ClientId: "app", CodeVerifier: "", Issuer: Issuer, TenantId: tenantId));
        Assert.IsTrue(trusted.ok, trusted.error);
        Assert.IsTrue(lastAccessClaims.Any(c => c.Type == OidcConstants.Claims.Amr && c.Value == "mfa"));
    }

    [TestMethod]
    public async Task PRIV9_UserImpersonationService_RejectsPeerPlatformAdmin()
    {
        await using var db = CreateDb();
        var platformTenant = new Tenant { Id = Guid.NewGuid(), Name = "Platform", Slug = "default", Status = TenantStatus.Active };
        var platformRealm = new Realm { TenantId = platformTenant.Id, Name = "platform" };
        var platformAdminRole = new Role { TenantId = platformTenant.Id, RealmId = platformRealm.Id, Name = "platform-admin", IsActive = true };
        var actorUser = new User { TenantId = platformTenant.Id, Username = "admin1", Status = UserStatus.Active };
        var actorAccount = new UserAccount { Id = Guid.NewGuid(), Username = "admin1" };
        actorUser.UserAccountId = actorAccount.Id;
        var peerUser = new User { TenantId = platformTenant.Id, Username = "admin2", Status = UserStatus.Active };
        var peerAccount = new UserAccount { Id = Guid.NewGuid(), Username = "admin2" };
        peerUser.UserAccountId = peerAccount.Id;
        db.Tenants.Add(platformTenant);
        db.Realms.Add(platformRealm);
        db.Roles.Add(platformAdminRole);
        db.Users.AddRange(actorUser, peerUser);
        db.UserAccounts.AddRange(actorAccount, peerAccount);
        db.UserRealmRoleAssignments.Add(new UserRealmRoleAssignment { UserId = peerUser.Id, RealmId = platformRealm.Id, RoleId = platformAdminRole.Id, IsActive = true });
        await db.SaveChangesAsync();

        var authService = new Mock<IAuthorizationService>();
        authService.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), "platform-admin"))
            .ReturnsAsync(AuthorizationResult.Success());
        var defaultTenant = new Mock<IDefaultTenantContext>();
        defaultTenant.Setup(d => d.GetDefaultTenantIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(platformTenant.Id);

        var service = new UserImpersonationService(
            db, authService.Object, new UserImpersonationStore(db), Mock.Of<IOpSessionService>(),
            new UserAccountService(db), Options.Create(new AuthOptions { EnableUserImpersonation = true }),
            new NoopAuditSink(), new UserImpersonationMetrics(), NullLogger<UserImpersonationService>.Instance);

        var services = new ServiceCollection()
            .AddSingleton(defaultTenant.Object)
            .AddSingleton(Options.Create(new PlatformAdminAuthOptions()))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services, Session = new TestSession() };
        var actor = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, actorUser.Id.ToString()), new Claim(UserClaimTypes.UserAccountId, actorAccount.Id.ToString())], "Cookies"));

        var result = await service.StartAsync(http, actor, peerUser.Id, "Investigate peer");
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "platform administrator");
    }

    [TestMethod]
    public async Task OIDC4_OpaqueTokenIntrospector_EmitsAssistanceMarkers_AndRejectsExpiredSession()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var client = new ClientEntity { TenantId = tenantId, ClientId = "app", IntrospectionResponseFieldsJson = "[\"active\",\"sub\",\"act\",\"assistance_id\",\"assistance_mode\",\"urn:mrwho:assistance-effective-role-ids\"]" };
        var sessionId = Guid.NewGuid();
        var helperAccountId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var rawToken = "opaque-assistance-tok";
        var assistance = new UserAssistanceSession
        {
            TenantId = tenantId, RequesterUserId = Guid.NewGuid(), RequesterUserAccountId = Guid.NewGuid(),
            HelperUserId = Guid.NewGuid(), HelperUserAccountId = helperAccountId,
            Mode = UserAssistanceMode.ReadOnly, Status = UserAssistanceStatus.Active,
            TargetOpSessionId = sessionId, EffectiveRoleIdsJson = roleId.ToString("N"),
            SessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        db.Clients.Add(client);
        db.UserAssistanceSessions.Add(assistance);
        db.Tokens.Add(new Token
        {
            TenantId = tenantId, Type = "access", TokenHash = CryptoHelper.ComputeSha256Base64(rawToken),
            UserId = assistance.RequesterUserId, ClientId = "app", Audience = "api",
            ScopesJson = "[\"openid\"]", SessionId = sessionId,
            ActJson = JsonSerializer.Serialize(new { sub = helperAccountId.ToString() }),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        await db.SaveChangesAsync();

        var introspector = new OpaqueTokenIntrospector(
            db,
            new MrWhoOidc.WebAuth.Handlers.Introspection.DPoPValidator(Mock.Of<IDPoPValidator>(), Mock.Of<IDPoPReplayCache>(), Mock.Of<IDPoPNonceStore>()),
            new AudiencePolicy(Options.Create(new AuthOptions())),
            new ResponseShaper(Options.Create(new AuthOptions())),
            NullLogger<OpaqueTokenIntrospector>.Instance,
            new PairwiseSubjectService(db, Mock.Of<ISectorIdentifierResolver>(), NullLogger<PairwiseSubjectService>.Instance));

        var ctx = new IntrospectionContext
        {
            HttpContext = new DefaultHttpContext(),
            Request = new IntrospectionRequest(rawToken, null, "app", null, null, null),
            Client = client, Issuer = Issuer, Endpoint = Issuer + "/introspect",
            ClientBucket = "app", MetricTags = []
        };

        var (resp, _) = await introspector.IntrospectAsync(ctx);
        Assert.IsNotNull(resp);
        Assert.AreEqual(true, resp["active"]);
        Assert.AreEqual(assistance.Id.ToString(), resp[UserAssistanceConstants.AssistanceId]);
        Assert.AreEqual(UserAssistanceClaimTypes.ReadOnlyMode, resp[UserAssistanceConstants.AssistanceMode]);
        Assert.AreEqual(roleId.ToString("N"), resp[UserAssistanceClaimTypes.EffectiveRoleIds]);

        assistance.SessionExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
        var (expiredResp, _) = await introspector.IntrospectAsync(ctx);
        Assert.IsNotNull(expiredResp);
        Assert.AreEqual(false, expiredResp["active"]);
    }

    [TestMethod]
    public async Task OIDC12_EndSessionHandler_RejectsAtJwtAsIdTokenHint()
    {
        await using var db = CreateDb();
        var atJwt = CreateUnsignedTestJwt("at+jwt", new Dictionary<string, object> { ["sub"] = "alice", ["azp"] = "app", ["client_id"] = "app" });
        var validator = new Mock<ITokenValidator>();
        validator.Setup(v => v.ValidateAsync(atJwt, Issuer, It.IsAny<CancellationToken>(), null, true))
            .ReturnsAsync((true, new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "alice"), new Claim("azp", "app"), new Claim("client_id", "app")], "Bearer")), (string?)null));

        var metrics = new OidcEndpointMetrics();
        var audit = new NoopAuditSink();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var keyStore = new KeyStore(db, MockTenantAccessor.CreateWithDefaultTenant(), new TestHybridCache(), Options.Create(new KeyRotationOptions()));
        var handler = new EndSessionHandler(
            new FrontChannelLogoutNotifier(),
            new BackChannelLogoutEnqueuer(
                db,
                Mock.Of<ILogoutTokenService>(),
                NullLogger<BackChannelLogoutEnqueuer>.Instance,
                audit,
                metrics,
                Mock.Of<IOptionsMonitor<MrWhoOidc.WebAuth.Background.BackchannelFeatureOptions>>(m => m.CurrentValue == new MrWhoOidc.WebAuth.Background.BackchannelFeatureOptions { Enabled = false }),
                config),
            TestLogoutTargetResolverFactory.Create(db, keyStore),
            new PostLogoutRedirectValidator(db, audit, metrics, NullLogger<PostLogoutRedirectValidator>.Instance),
            validator.Object,
            audit,
            metrics,
            NullLogger<EndSessionHandler>.Instance);

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddSingleton(Mock.Of<IAuthenticationService>()).BuildServiceProvider()
        };
        var result = await handler.ExecuteAsync(http, new LogoutRequest(null, null, null, "https://evil.example/logout", null, atJwt, null), Issuer);
        await result.ExecuteAsync(http);
        // Should return 400 invalid post_logout_redirect_uri because client_id was NOT inferred from an at+jwt.
        Assert.AreEqual(StatusCodes.Status400BadRequest, http.Response.StatusCode);
    }

    private static string CreateUnsignedTestJwt(string typ, Dictionary<string, object> payload)
    {
        var headerJson = JsonSerializer.Serialize(new { alg = "RS256", typ });
        var payloadJson = JsonSerializer.Serialize(payload);
        static string B64(string s) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(s));
        return $"{B64(headerJson)}.{B64(payloadJson)}.sig";
    }

    private static DefaultHttpContext CreateJsonHttpContext(ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext
        {
            User = user,
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
        };
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        http.Response.Body = new MemoryStream();
        return http;
    }

    private static AuthDbContext CreateDb()
        => new(new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private sealed class TestSession : ISession
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public IEnumerable<string> Keys => _values.Keys;
        public void Clear() => _values.Clear();
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Remove(string key) => _values.Remove(key);
        public void Set(string key, byte[] value) => _values[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _values.TryGetValue(key, out value!);
    }
}
