using System.Buffers.Binary;
using System.Formats.Cbor;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using MrWhoOidc.Auth.IdentityProviders;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Protocols;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.Authentication;
using MrWhoOidc.Auth.Services.Authorization;
using MrWhoOidc.Auth.Services.Webauthn;
using MrWhoOidc.Auth.Settings;
using MrWhoOidc.Auth.Utils;
using MrWhoOidc.UnitTests.Helpers;
using MrWhoOidc.UnitTests.TestDoubles;
using MrWhoOidc.WebAuth.Handlers;
using MrWhoOidc.WebAuth.Handlers.External;
using MrWhoOidc.WebAuth.Handlers.Logout;
using MrWhoOidc.WebAuth.Observability;
using MrWhoOidc.WebAuth.Pages.Auth;
using MrWhoOidc.WebAuth.Services;
using MrWhoOidc.WebAuth.TokenEndpoint.Grants;
using MfaIndexModel = MrWhoOidc.WebAuth.Pages.Mfa.IndexModel;

namespace MrWhoOidc.UnitTests.Security;

/// <summary>
/// Regression tests covering the OIDC/OAuth, External IdP, JAR/PAR, CIBA, QR, DCR, logout, MFA,
/// and WebAuthn security review fixes (OIDC-1, OIDC-5..10, OIDC-13, OIDC-16..18).
/// </summary>
[TestClass]
public sealed class SecurityReviewOidcFixesTests
{
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000001");

    // ── OIDC-1 ────────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("victim@example.com", "victim", DisplayName = "existing user matched by email")]
    [DataRow("other@example.com", "victim@example.com", DisplayName = "existing user matched by username")]
    public async Task OIDC1_AutoProvision_WithEmailLinkingDisabled_RefusesExistingLocalUser(string existingEmail, string existingUsername)
    {
        var client = new ClientEntity
        {
            TenantId = TenantId,
            ClientId = "web",
            ClientName = "Web",
            RealmId = Guid.NewGuid(),
            AllowExternalIdp = true,
            AllowExternalEmailLinking = false,
            AllowExternalAutoProvision = true,
            AutoApprovalMode = AutoApprovalMode.No
        };
        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("web", It.IsAny<CancellationToken>())).ReturnsAsync(client);

        var (scope, _, ctx) = ExternalOidcTestHost.Create(
            configureServices: services =>
            {
                services.AddSingleton<IOptions<OidcOptions>>(Options.Create(new OidcOptions { Issuer = "https://idp.example.com" }));
                services.AddSingleton(clientStore.Object);
            },
            useEphemeralDataProtectionProvider: true);

        using (scope)
        {
            var db = ctx.RequestServices.GetRequiredService<AuthDbContext>();
            db.Users.Add(new User
            {
                TenantId = TenantId,
                Username = existingUsername,
                Email = existingEmail,
                NormalizedEmail = EmailNormalizer.NormalizeForLookup(existingEmail)
            });
            await db.SaveChangesAsync();

            var provisioner = ctx.RequestServices.GetRequiredService<IExternalOidcUserProvisioner>();
            var result = await provisioner.ProvisionOrLinkUserAsync(
                provider: "evil-idp",
                issuer: "https://evil.example.com",
                subject: "attacker-sub",
                email: "victim@example.com",
                name: "Victim",
                returnUrl: "/authorize?client_id=web",
                clientId: "web",
                correlationId: "corr-1",
                correlationHandle: null,
                mappedClaims: new Dictionary<string, string> { ["email_verified"] = "true" });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("account_exists", result.ErrorCode);
            Assert.AreEqual(0, await db.ExternalIdentities.CountAsync(), "no ExternalIdentity may be attached without confirmation");
        }
    }

    [TestMethod]
    public async Task OIDC1_AutoApprovalException_FailsClosed_WithoutFallingThrough()
    {
        var client = new ClientEntity
        {
            TenantId = TenantId,
            ClientId = "web",
            ClientName = "Web",
            RealmId = Guid.NewGuid(),
            AllowExternalIdp = true,
            AllowExternalEmailLinking = false,
            AllowExternalAutoProvision = true,
            AutoApprovalMode = AutoApprovalMode.OnlyExternalIdp
        };
        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("web", It.IsAny<CancellationToken>())).ReturnsAsync(client);

        var regService = new Mock<IRegistrationWorkflowService>();
        regService.Setup(r => r.CreateAndMaybeApproveRegistrationAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<Guid?>(), It.IsAny<bool>()))
            .ThrowsAsync(new InvalidOperationException("registration boom"));

        var (scope, _, ctx) = ExternalOidcTestHost.Create(
            configureServices: services =>
            {
                services.AddSingleton<IOptions<OidcOptions>>(Options.Create(new OidcOptions { Issuer = "https://idp.example.com" }));
                services.AddSingleton(clientStore.Object);
                services.AddSingleton(regService.Object);
            },
            useEphemeralDataProtectionProvider: true);

        using (scope)
        {
            var db = ctx.RequestServices.GetRequiredService<AuthDbContext>();
            var provisioner = ctx.RequestServices.GetRequiredService<IExternalOidcUserProvisioner>();
            var result = await provisioner.ProvisionOrLinkUserAsync(
                provider: "idp1",
                issuer: "https://idp1.example.com",
                subject: "new-sub",
                email: "newuser@example.com",
                name: "New User",
                returnUrl: "/authorize?client_id=web",
                clientId: "web",
                correlationId: "corr-2",
                correlationHandle: null,
                mappedClaims: new Dictionary<string, string> { ["email_verified"] = "true" });

            Assert.IsFalse(result.Success);
            Assert.AreEqual("auto_approval_failed", result.ErrorCode);
            Assert.AreEqual(0, await db.Users.CountAsync(), "exception must not fall through to direct user creation");
            Assert.AreEqual(0, await db.ExternalIdentities.CountAsync());
        }
    }

    // ── OIDC-5 ────────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("signed-state", "outer-evil", false, DisplayName = "conflicting outer state rejected")]
    [DataRow(null, "outer-injected", false, DisplayName = "injected outer state when JAR omits state rejected")]
    [DataRow("signed-state", "signed-state", true, DisplayName = "matching outer state accepted")]
    [DataRow("signed-state", null, true, DisplayName = "omitted outer state uses JAR state")]
    public async Task OIDC5_AuthorizeRequestResolver_EnforcesSignedJarState(string? jarState, string? outerState, bool expectValid)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var jarReq = new AuthorizeRequest(
            response_type: "code",
            client_id: "c1",
            redirect_uri: "https://app.example/cb",
            scope: "openid",
            state: jarState);
        var validator = new Mock<IRequestObjectValidator>();
        validator.Setup(v => v.ValidateAsync("fake.jwt.sig", "https://op.example/authorize", It.IsAny<RequestObjectValidationOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RequestObjectValidationResult { IsValid = true, ClientId = "c1", Request = jarReq });

        var resolver = new AuthorizeRequestResolver(
            validator.Object,
            new InMemoryPushedAuthorizationRequestStore(),
            db,
            Options.Create(new AuthOptions()),
            NullLogger<AuthorizeRequestResolver>.Instance);

        var query = new List<KeyValuePair<string, string>> { new("client_id", "c1") };
        if (outerState is not null) query.Add(new("state", outerState));

        var res = await resolver.ResolveAsync(query, null, "fake.jwt.sig", "https://op.example");
        Assert.AreEqual(expectValid, res.IsValid, res.ErrorDescription);
        if (expectValid)
        {
            Assert.AreEqual(jarState, res.Request!.state);
        }
    }

    [TestMethod]
    public async Task OIDC5_ParHandler_RejectsConflictingOuterState_ForJar()
    {
        var client = new ClientEntity { ClientId = "c1", TenantId = TenantId };
        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("c1", It.IsAny<CancellationToken>())).ReturnsAsync(client);
        clientStore.Setup(s => s.ValidateClientSecretAsync("c1", "s1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var jarReq = new AuthorizeRequest(response_type: "code", client_id: "c1", redirect_uri: "https://app.example/cb", scope: "openid", state: "signed-state");
        var roValidator = new Mock<IRequestObjectValidator>();
        roValidator.Setup(v => v.ValidateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RequestObjectValidationResult { IsValid = true, ClientId = "c1", Request = jarReq });

        var authValidator = new Mock<IAuthorizeRequestValidator>();
        authValidator.Setup(a => a.ValidateAsync(It.IsAny<AuthorizeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthorizeValidationResult(true, ClientId: "c1", RedirectUri: "https://app.example/cb", Scopes: ["openid"]));

        var handler = new ParHandler(
            new OidcOptions { Issuer = "https://op.example" },
            clientStore.Object,
            Mock.Of<IClientAssertionValidator>(),
            authValidator.Object,
            new InMemoryPushedAuthorizationRequestStore(),
            roValidator.Object,
            Options.Create(new AuthOptions()),
            new OidcEndpointMetrics(),
            NullLogger<ParHandler>.Instance);

        var http = CreateBasicHttpContext("https://op.example", "/par");
        http.Request.Method = "POST";
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["client_id"] = "c1",
            ["client_secret"] = "s1",
            ["request"] = "a.b.c",
            ["state"] = "evil-override"
        });

        var result = await handler.HandleAsync(http);
        await result.ExecuteAsync(http);
        Assert.AreEqual(400, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
        StringAssert.Contains(body, "invalid_request");
        StringAssert.Contains(body, "state");
    }

    // ── OIDC-6 ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task OIDC6_RequestObjectValidator_ReplaysRejected_WhenJtiAndNonceOmitted()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        using var rsa = RSA.Create(2048);
        var p = rsa.ExportParameters(true);
        var jwkJson = JsonSerializer.Serialize(new
        {
            kty = "RSA", alg = "RS256", kid = "k1",
            n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent),
            d = Base64UrlEncoder.Encode(p.D), p = Base64UrlEncoder.Encode(p.P), q = Base64UrlEncoder.Encode(p.Q),
            dp = Base64UrlEncoder.Encode(p.DP), dq = Base64UrlEncoder.Encode(p.DQ), qi = Base64UrlEncoder.Encode(p.InverseQ)
        });
        db.Clients.Add(new ClientEntity { ClientId = "c1", PublicJwksJson = jwkJson });
        await db.SaveChangesAsync();

        var creds = new SigningCredentials(new JsonWebKey(jwkJson), SecurityAlgorithms.RsaSha256);
        var jwt = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "c1",
            audience: "https://as/authorize",
            claims: [new Claim("client_id", "c1"), new Claim("response_type", "code"), new Claim("redirect_uri", "https://cb")],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: creds));

        var validator = new RequestObjectValidator(
            db,
            NullLogger<RequestObjectValidator>.Instance,
            Options.Create(new AuthOptions()),
            new InMemoryJarReplayCache(),
            Mock.Of<IRequestObjectDecryptor>());

        var first = await validator.ValidateAsync(jwt, "https://as/authorize");
        var second = await validator.ValidateAsync(jwt, "https://as/authorize");
        Assert.IsTrue(first.IsValid, first.ErrorDescription);
        Assert.IsFalse(second.IsValid, "identical JWS without jti/nonce must be blocked on replay");
        Assert.AreEqual("invalid_request_object", second.Error);
    }

    // ── OIDC-7 ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task OIDC7_Discovery_RejectsHttpOutsideDevAndIssuerMismatchAndCrossHostTemplate()
    {
        var config = new ConfigurationBuilder().Build();
        var prodDiscovery = new ExternalOidcDiscoveryService(
            Mock.Of<IHttpClientFactory>(),
            config,
            NullLogger<ExternalOidcDiscoveryService>.Instance);

        var httpRes = await prodDiscovery.DiscoverAsync("http://idp.example.com", null, CancellationToken.None);
        Assert.IsFalse(httpRes.Success);
        Assert.AreEqual("invalid_discovery_url", httpRes.ErrorCode);

        var testingConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:AllowLocalExternalOidcHttp"] = "true",
            ["Environment"] = "Testing"
        }).Build();

        // Path-based mismatch
        var mismatchFactory = StaticJsonFactory(JsonSerializer.Serialize(new
        {
            issuer = "https://idp.example.com/tenant-b",
            authorization_endpoint = "https://idp.example.com/authorize",
            token_endpoint = "https://idp.example.com/token",
            jwks_uri = "https://idp.example.com/jwks"
        }));
        var mismatchSvc = new ExternalOidcDiscoveryService(mismatchFactory, testingConfig, NullLogger<ExternalOidcDiscoveryService>.Instance);
        var mismatchRes = await mismatchSvc.DiscoverAsync("https://idp.example.com/tenant-a", null, CancellationToken.None);
        Assert.IsFalse(mismatchRes.Success);
        Assert.AreEqual("invalid_discovery_issuer", mismatchRes.ErrorCode);

        // Cross-host {tenantid} template spoofing
        var spoofFactory = StaticJsonFactory(JsonSerializer.Serialize(new
        {
            issuer = "https://login.microsoftonline.com/{tenantid}/v2.0",
            authorization_endpoint = "https://evil.example.com/authorize",
            token_endpoint = "https://evil.example.com/token",
            jwks_uri = "https://evil.example.com/jwks"
        }));
        var spoofSvc = new ExternalOidcDiscoveryService(spoofFactory, testingConfig, NullLogger<ExternalOidcDiscoveryService>.Instance);
        var spoofRes = await spoofSvc.DiscoverAsync("https://evil.example.com/common/v2.0", null, CancellationToken.None);
        Assert.IsFalse(spoofRes.Success);
        Assert.AreEqual("invalid_discovery_issuer", spoofRes.ErrorCode);

        // Valid same-origin Entra {tenantid} template
        var validEntraFactory = StaticJsonFactory(JsonSerializer.Serialize(new
        {
            issuer = "https://login.microsoftonline.com/{tenantid}/v2.0",
            authorization_endpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
            token_endpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token",
            jwks_uri = "https://login.microsoftonline.com/common/discovery/v2.0/keys"
        }));
        var validEntraSvc = new ExternalOidcDiscoveryService(validEntraFactory, testingConfig, NullLogger<ExternalOidcDiscoveryService>.Instance);
        var validEntraRes = await validEntraSvc.DiscoverAsync("https://login.microsoftonline.com/common/v2.0", null, CancellationToken.None);
        Assert.IsTrue(validEntraRes.Success, validEntraRes.ErrorMessage);

        // OidcProviderConfig.TryParse(..., allowHttp: false) rejects http://
        var httpCfg = "{\"Authority\":\"http://idp.example.com\",\"ClientId\":\"c1\"}";
        Assert.IsFalse(OidcProviderConfig.TryParse(httpCfg, out _, allowHttp: false).ok);
        Assert.IsTrue(OidcProviderConfig.TryParse("{\"Authority\":\"https://idp.example.com\",\"ClientId\":\"c1\"}", out _, allowHttp: false).ok);
    }

    [TestMethod]
    public async Task OIDC7_TokenExchange_DoesNotExtractSubFromUnverifiedAccessToken_AndRejectsHttp()
    {
        var prodConfig = new ConfigurationBuilder().Build();
        var prodSvc = new ExternalOidcTokenExchangeService(Mock.Of<IHttpClientFactory>(), prodConfig, NullLogger<ExternalOidcTokenExchangeService>.Instance);
        var httpTokRes = await prodSvc.ExchangeCodeForTokensAsync("code", "http://idp.example.com/token", "https://rp/cb", "c1", "s1", "v", CancellationToken.None);
        Assert.IsFalse(httpTokRes.Success);
        Assert.AreEqual("invalid_token_endpoint", httpTokRes.ErrorCode);

        var testingConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Testing:AllowLocalExternalOidcHttp"] = "true",
            ["Environment"] = "Testing"
        }).Build();
        var emptyUserInfoFactory = StaticJsonFactory("{}");
        var svc = new ExternalOidcTokenExchangeService(emptyUserInfoFactory, testingConfig, NullLogger<ExternalOidcTokenExchangeService>.Instance);

        var header = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"));
        var payload = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"sub\":\"forged-sub\"}"));
        var unsignedJwt = $"{header}.{payload}.";

        var enriched = await svc.EnrichUserInfoAsync(new UserInfo(), unsignedJwt, "http://up.example/userinfo", CancellationToken.None);
        Assert.IsNull(enriched.Subject, "must never extract sub from unverified JWT access_token");
    }

    [TestMethod]
    public async Task OIDC7_ExternalCallback_RejectsMissingIdToken()
    {
        var discovery = new Mock<IExternalOidcDiscoveryService>();
        discovery.Setup(d => d.DiscoverAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DiscoveryResult
            {
                Success = true,
                Response = new DiscoveryResponse
                {
                    Issuer = "https://idp.example.com",
                    AuthorizationEndpoint = "https://idp.example.com/authorize",
                    TokenEndpoint = "https://idp.example.com/token",
                    JwksUri = "https://idp.example.com/jwks"
                }
            });

        var tokenEx = new Mock<IExternalOidcTokenExchangeService>();
        tokenEx.Setup(t => t.ExchangeCodeForTokensAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TokenExchangeResult { Success = true, IdToken = null, AccessToken = "opaque-at" });

        var (scope, _, ctx) = ExternalOidcTestHost.Create(
            configureContext: h =>
            {
                h.Request.Scheme = "https";
                h.Request.Host = new HostString("test.example.com");
            },
            useEphemeralDataProtectionProvider: true);

        using (scope)
        {
            var sp = ctx.RequestServices;
            var handler = new ExternalOidcHandler(
                sp.GetRequiredService<AuthDbContext>(),
                sp.GetRequiredService<IClaimMappingService>(),
                sp.GetRequiredService<ITenantAccessor>(),
                sp.GetRequiredService<IExternalOidcStateManager>(),
                sp.GetRequiredService<IExternalOidcCorrelationManager>(),
                discovery.Object,
                sp.GetRequiredService<IExternalOidcRequestBuilder>(),
                tokenEx.Object,
                sp.GetRequiredService<IExternalOidcTokenValidator>(),
                sp.GetRequiredService<IExternalOidcUserProvisioner>(),
                sp.GetRequiredService<IExternalOidcSessionManager>(),
                sp.GetRequiredService<IExternalOidcErrorHandler>(),
                sp.GetRequiredService<IExternalOidcMetricsRecorder>(),
                NullLogger<ExternalOidcHandler>.Instance);

            var db = sp.GetRequiredService<AuthDbContext>();
            db.IdentityProviders.Add(new IdentityProvider
            {
                TenantId = TenantId,
                Name = "up1",
                Enabled = true,
                ConfigJson = JsonSerializer.Serialize(new { Authority = "https://idp.example.com", ClientId = "c1" })
            });
            await db.SaveChangesAsync();

            var stateMgr = ctx.RequestServices.GetRequiredService<IExternalOidcStateManager>();
            var stateToken = stateMgr.IssueBrowserBoundState(ctx, new StateModel
            {
                Provider = "up1",
                TenantId = TenantId,
                CodeVerifier = "verifier",
                ReturnUrl = "/",
                Nonce = "n1",
                Version = 3
            });
            // Feed the browser-binding cookie emitted by IssueBrowserBoundState back into the callback request.
            var setCookie = ctx.Response.Headers.SetCookie.ToString();
            var cookiePair = setCookie.Split(';')[0];
            ctx.Request.Headers.Cookie = cookiePair;
            ctx.Request.QueryString = new QueryString($"?state={Uri.EscapeDataString(stateToken)}&code=abc");

            var result = await handler.CallbackAsync(ctx);
            await result.ExecuteAsync(ctx);
            StringAssert.Contains(ctx.Response.Headers.Location.ToString(), "code=missing_id_token");
        }
    }

    // ── OIDC-8 & OIDC-13 ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task OIDC8_Ciba_HashesAuthReqId_DropsUserCode_AndTokenizesLogs()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        db.Clients.Add(new ClientEntity { TenantId = TenantId, ClientId = "ciba-client", AllowCiba = true, GrantTypesJson = "[\"urn:openid:params:grant-type:ciba\"]" });
        db.Users.Add(new User { TenantId = TenantId, Username = "alice", Email = "alice@example.com" });
        await db.SaveChangesAsync();

        var logger = new CapturingLogger<CibaAuthenticationHandler>();
        var notifLogger = new CapturingLogger<DefaultCibaNotificationService>();
        var realNotif = new DefaultCibaNotificationService(notifLogger);
        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("ciba-client", It.IsAny<CancellationToken>()))
            .ReturnsAsync(db.Clients.Single());
        clientStore.Setup(s => s.ValidateClientSecretAsync("ciba-client", "s1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var handler = new CibaAuthenticationHandler(
            new OidcOptions { Issuer = "https://op.example" },
            Options.Create(new AuthOptions { EnableCiba = true, CibaUserCodeParameterSupported = true }),
            db,
            clientStore.Object,
            Mock.Of<IClientAssertionValidator>(),
            Mock.Of<ITokenValidator>(),
            MockTenantAccessor.CreateWithTenant(TenantId, "test"),
            realNotif,
            logger);

        var http = CreateBasicHttpContext("https://op.example", "/bc-authorize");
        http.Request.Method = "POST";
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["client_id"] = "ciba-client",
            ["client_secret"] = "s1",
            ["login_hint"] = "alice@example.com",
            ["user_code"] = "12345678",
            ["scope"] = "openid"
        });

        var result = await handler.HandleAsync(http);
        await result.ExecuteAsync(http);
        Assert.AreEqual(200, http.Response.StatusCode);

        http.Response.Body.Position = 0;
        var rawAuthReqId = JsonDocument.Parse(await new StreamReader(http.Response.Body).ReadToEndAsync())
            .RootElement.GetProperty("auth_req_id").GetString()!;

        var stored = await db.CibaAuthenticationRequests.AsNoTracking().SingleAsync();
        Assert.AreEqual(CryptoHelper.ComputeSha256Hex(rawAuthReqId), stored.AuthReqId);
        Assert.AreNotEqual(rawAuthReqId, stored.AuthReqId);
        Assert.IsNull(stored.UserCode, "user_code must never be stored in plaintext");

        var allLogs = string.Join("\n", logger.Messages.Concat(notifLogger.Messages));
        Assert.IsFalse(allLogs.Contains(rawAuthReqId, StringComparison.Ordinal), "raw auth_req_id must not appear in logs");
        Assert.IsFalse(allLogs.Contains("alice@example.com", StringComparison.Ordinal), "raw login_hint must not appear in logs");
        Assert.IsFalse(allLogs.Contains("12345678", StringComparison.Ordinal), "raw user_code must not appear in logs");
    }

    [TestMethod]
    [DataRow("other-client", null, false, DisplayName = "aud mismatch rejected")]
    [DataRow("ciba-client", "other-client", false, DisplayName = "azp mismatch rejected")]
    [DataRow("ciba-client", "ciba-client", true, DisplayName = "matching azp accepted")]
    [DataRow("ciba-client", null, true, DisplayName = "matching aud accepted")]
    public async Task OIDC13_Ciba_IdTokenHint_RequiresCallerClientBinding(string aud, string? azp, bool expectAccepted)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        db.Clients.Add(new ClientEntity { TenantId = TenantId, ClientId = "ciba-client", AllowCiba = true, GrantTypesJson = "[\"urn:openid:params:grant-type:ciba\"]" });
        var alice = new User { TenantId = TenantId, Username = "alice", Email = "alice@example.com" };
        db.Users.Add(alice);
        await db.SaveChangesAsync();

        var claims = new List<Claim> { new("sub", alice.Id.ToString()), new("aud", aud) };
        if (azp is not null) claims.Add(new("azp", azp));
        var tokenValidator = new Mock<ITokenValidator>();
        tokenValidator.Setup(v => v.ValidateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IEnumerable<string>?>(), true))
            .ReturnsAsync((true, new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), null));

        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("ciba-client", It.IsAny<CancellationToken>())).ReturnsAsync(db.Clients.Single());
        clientStore.Setup(s => s.ValidateClientSecretAsync("ciba-client", "s1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var handler = new CibaAuthenticationHandler(
            new OidcOptions { Issuer = "https://op.example" },
            Options.Create(new AuthOptions { EnableCiba = true }),
            db, clientStore.Object, Mock.Of<IClientAssertionValidator>(), tokenValidator.Object,
            MockTenantAccessor.CreateWithTenant(TenantId, "test"), Mock.Of<ICibaNotificationService>(),
            NullLogger<CibaAuthenticationHandler>.Instance);

        var header = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
        var payload = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes($"{{\"sub\":\"{alice.Id}\"}}"));
        var http = CreateBasicHttpContext("https://op.example", "/bc-authorize");
        http.Request.Method = "POST";
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["client_id"] = "ciba-client",
            ["client_secret"] = "s1",
            ["id_token_hint"] = $"{header}.{payload}.sig",
            ["scope"] = "openid"
        });

        var result = await handler.HandleAsync(http);
        await result.ExecuteAsync(http);
        Assert.AreEqual(expectAccepted ? 200 : 400, http.Response.StatusCode);
    }

    [TestMethod]
    public async Task OIDC13_Ciba_PairwiseSubjectLookup_ScopedToClientSector()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var clientA = new ClientEntity
        {
            TenantId = TenantId, ClientId = "client-a", AllowCiba = true,
            SubjectType = "pairwise",
            AllowedLoginRedirectUrisJson = "[\"https://sector-a.example/cb\"]",
            GrantTypesJson = "[\"urn:openid:params:grant-type:ciba\"]"
        };
        var clientB = new ClientEntity
        {
            TenantId = TenantId, ClientId = "client-b", AllowCiba = true,
            SubjectType = "pairwise",
            AllowedLoginRedirectUrisJson = "[\"https://sector-b.example/cb\"]",
            GrantTypesJson = "[\"urn:openid:params:grant-type:ciba\"]"
        };
        var alice = new User { TenantId = TenantId, Username = "alice", Email = "alice@example.com" };
        db.Clients.AddRange(clientA, clientB);
        db.Users.Add(alice);
        db.PairwiseSubjectIdentifiers.Add(new PairwiseSubjectIdentifier
        {
            TenantId = TenantId, UserId = alice.Id, SectorIdentifier = "sector-a.example", Subject = "pairwise-sub-a"
        });
        await db.SaveChangesAsync();

        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("client-a", It.IsAny<CancellationToken>())).ReturnsAsync(clientA);
        clientStore.Setup(s => s.FindByClientIdAsync("client-b", It.IsAny<CancellationToken>())).ReturnsAsync(clientB);
        clientStore.Setup(s => s.ValidateClientSecretAsync(It.IsAny<string>(), "s1", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var handler = new CibaAuthenticationHandler(
            new OidcOptions { Issuer = "https://op.example" },
            Options.Create(new AuthOptions { EnableCiba = true }),
            db, clientStore.Object, Mock.Of<IClientAssertionValidator>(), Mock.Of<ITokenValidator>(),
            MockTenantAccessor.CreateWithTenant(TenantId, "test"), Mock.Of<ICibaNotificationService>(),
            NullLogger<CibaAuthenticationHandler>.Instance);

        async Task<int> SendAsync(string clientId)
        {
            var http = CreateBasicHttpContext("https://op.example", "/bc-authorize");
            http.Request.Method = "POST";
            http.Request.ContentType = "application/x-www-form-urlencoded";
            http.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["client_id"] = clientId,
                ["client_secret"] = "s1",
                ["login_hint"] = "pairwise-sub-a",
                ["scope"] = "openid"
            });
            var res = await handler.HandleAsync(http);
            await res.ExecuteAsync(http);
            return http.Response.StatusCode;
        }

        Assert.AreEqual(400, await SendAsync("client-b"), "client in different sector must not resolve sector-a pairwise sub");
        Assert.AreEqual(200, await SendAsync("client-a"), "client in matching sector should resolve its pairwise sub");
    }

    // ── OIDC-9 ────────────────────────────────────────────────────────────────

    [TestMethod]
    public void OIDC9_WebAuthnCrypto_VerifyRegistration_RejectsWhenVerifiedAttestationRequired()
    {
        var (clientData, attestationObj, challenge) = BuildMinimalRegistration("example.com", "https://example.com");
        Assert.ThrowsExactly<WebAuthnVerificationException>(() =>
            WebAuthnCrypto.VerifyRegistration(
                clientData, attestationObj, null, challenge, "example.com", ["https://example.com"],
                requireUserVerification: false, requireVerifiedAttestation: true));

        // Default (false) continues to work.
        var ok = WebAuthnCrypto.VerifyRegistration(
            clientData, attestationObj, null, challenge, "example.com", ["https://example.com"]);
        Assert.IsNotNull(ok.CredentialId);
    }

    [TestMethod]
    public async Task OIDC9_WebAuthnService_CompleteRegistration_FailsClosedWhenAaguidConfigured()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var cacheServices = new ServiceCollection();
        cacheServices.AddHybridCache();
        var cache = cacheServices.BuildServiceProvider().GetRequiredService<HybridCache>();
        var user = new User { Id = Guid.NewGuid(), TenantId = TenantId, Username = "alice" };
        var tenantAccessor = MockTenantAccessor.CreateWithTenant(TenantId, "test");

        var svc = new WebAuthnService(
            db,
            cache,
            tenantAccessor,
            Options.Create(new WebAuthnOptions
            {
                Enabled = true,
                ValidateAaguid = true,
                RelyingPartyId = "example.com",
                AllowedOrigins = ["https://example.com"]
            }),
            NullLogger<WebAuthnService>.Instance);

        var (_, sessionId) = await svc.CreateRegistrationChallengeAsync(user);
        var (clientData, attestationObj, _) = BuildMinimalRegistration("example.com", "https://example.com");
        var resp = new WebAuthnAttestationResponse
        {
            Id = "cred",
            RawId = [1, 2, 3],
            Response = new WebAuthnAttestationResponseData
            {
                ClientDataJSON = clientData,
                AttestationObject = attestationObj
            }
        };

        var (success, _, error) = await svc.CompleteRegistrationAsync(user, resp, sessionId);
        Assert.IsFalse(success);
        Assert.AreEqual(WebAuthnService.UnsupportedAaguidPolicyError, error);
    }

    // ── OIDC-10 & OIDC-18 (SQLite atomic transitions) ─────────────────────────

    [TestMethod]
    public async Task OIDC10_Sqlite_QrLoginService_And_CibaGrant_And_LogoutRedirect_ExecuteAtomically()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<AuthDbContext>().UseSqlite(conn).Options;
        await using var db = new AuthDbContext(opts);
        await db.Database.EnsureCreatedAsync();

        db.Tenants.Add(new Tenant { Id = TenantId, Slug = "test", Name = "Test" });
        await db.SaveChangesAsync();

        // QrLoginService state machine transitions over SQLite ExecuteUpdateAsync
        var tenants = MockTenantAccessor.CreateWithTenant(TenantId, "test");
        var qrSvc = new QrLoginService(db, Options.Create(new QrLoginOptions { BaseUrl = "https://op.example" }), tenants);
        var created = await qrSvc.CreateSessionAsync("app", "/", "ch", "S256", "st", null, "openid", new QrInitiatorInfo("127.0.0.1", "ua"));

        Assert.IsFalse(await qrSvc.UpdateStatusAsync(created.SessionToken, QrSessionStatus.Consumed), "cannot consume pending session");
        Assert.IsTrue(await qrSvc.MarkScannedAsync(created.SessionToken, "127.0.0.2", "mobile"));
        Assert.IsFalse(await qrSvc.MarkScannedAsync(created.SessionToken, "127.0.0.3", "mobile2"), "double scan rejected by default");
        Assert.IsTrue(await qrSvc.UpdateStatusAsync(created.SessionToken, QrSessionStatus.Authenticated, Guid.NewGuid(), "code-1"));
        Assert.IsFalse(await qrSvc.UpdateStatusAsync(created.SessionToken, QrSessionStatus.Authenticated, Guid.NewGuid(), "code-2"), "cannot re-authenticate");
        Assert.IsTrue(await qrSvc.UpdateStatusAsync(created.SessionToken, QrSessionStatus.Consumed));
        Assert.IsFalse(await qrSvc.UpdateStatusAsync(created.SessionToken, QrSessionStatus.Consumed), "cannot consume twice");

        // CibaGrantHandler atomic ExecuteDeleteAsync on Authorized row
        var rawAuthReqId = "raw-ciba-handle";
        var client = new ClientEntity { TenantId = TenantId, ClientId = "ciba-c", AllowCiba = true, RealmId = Guid.NewGuid() };
        db.Realms.Add(new Realm { Id = client.RealmId, TenantId = TenantId, Name = "default" });
        db.Clients.Add(client);
        db.CibaAuthenticationRequests.Add(new CibaAuthenticationRequest
        {
            TenantId = TenantId,
            AuthReqId = CryptoHelper.ComputeSha256Hex(rawAuthReqId),
            ClientId = "ciba-c",
            Status = CibaRequestStatus.Authorized,
            UserId = Guid.NewGuid(),
            ScopesJson = "[\"openid\"]",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        });
        await db.SaveChangesAsync();

        var tokenSvc = new Mock<ITokenService>();
        tokenSvc.Setup(t => t.CreateDeviceCodeTokenAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string[]>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<Guid?>()))
            .ReturnsAsync((true, (object?)new { access_token = "ok" }, null, 200));

        var cibaGrant = new CibaGrantHandler(db, tokenSvc.Object, Options.Create(new AuthOptions { EnableCiba = true }), NullLogger<CibaGrantHandler>.Instance);
        var form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["grant_type"] = OAuthConstants.GrantTypes.Ciba,
            ["auth_req_id"] = rawAuthReqId
        });
        var tokenHttp = CreateBasicHttpContext("https://op.example", "/token");
        tokenHttp.Features.Set<IFormFeature>(new FormFeature(form));
        var ctx = new TokenRequestContext(tokenHttp, OAuthConstants.GrantTypes.Ciba, "ciba-c", TenantId, form, new OidcOptions { Issuer = "https://op.example" }, tokenSvc.Object, null!, null, client, false);

        var firstGrant = await cibaGrant.TryHandleAsync(ctx);
        var secondGrant = await cibaGrant.TryHandleAsync(ctx);
        Assert.IsTrue(firstGrant.Success);
        Assert.IsFalse(secondGrant.Success);

        // LogoutRedirectResolver atomic ExecuteUpdateAsync
        db.LogoutRedirectReferences.Add(new LogoutRedirectReference
        {
            Id = "ref-1", ClientId = "ciba-c", RedirectUri = "https://app.example/logout",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), Used = false
        });
        await db.SaveChangesAsync();
        var resolver = new LogoutRedirectResolver(db, new NoopAuditSink());
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Http.HttpResults.RedirectHttpResult>(await resolver.ResolveAndRedirectAsync("ref-1"));
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Http.HttpResults.BadRequest>(await resolver.ResolveAndRedirectAsync("ref-1"));
    }

    // ── OIDC-16 ───────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task OIDC16_OpbsCookie_IsHttpOnly()
    {
        var http = CreateBasicHttpContext("https://test.example.com", "/authorize");
        var gen = new AuthorizeResponseGenerator(Mock.Of<IJarmService>(), new EphemeralDataProtectionProvider());
        var validation = new AuthorizeValidationResult(true, ClientId: "c1", ResponseMode: "query", State: "s1", RedirectUri: "https://app/cb");

        var res = gen.CreateSuccessResponse(http, validation, "code-1", "https://app/cb?code=code-1");
        await res.ExecuteAsync(http);

        var setCookie = http.Response.Headers.SetCookie.ToString();
        StringAssert.Contains(setCookie, "__Host-mrwho-opbs=");
        Assert.IsTrue(setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase), $"Expected HttpOnly on __Host-mrwho-opbs; got '{setCookie}'");
    }

    [TestMethod]
    public async Task OIDC16_QrConfirm_PopulatesAuthorizationCodeMetadata()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var user = new User { Id = Guid.NewGuid(), TenantId = TenantId, Username = "alice" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var qr = new Mock<IQrLoginService>();
        qr.Setup(q => q.GetSessionAsync("tok")).ReturnsAsync(new QrLoginSession
        {
            SessionTokenHash = CryptoHelper.ComputeSha256Hex("tok"),
            ClientId = "app", ReturnUrl = "https://rp.example/cb", CodeChallenge = "ch", Scope = "openid",
            Status = QrSessionStatus.Scanned, MatchCode = "42", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
        });
        qr.Setup(q => q.UpdateStatusAsync("tok", QrSessionStatus.Authenticated, user.Id, "issued-qr-code")).ReturnsAsync(true);

        var assignments = new Mock<IUserClientAssignmentService>();
        assignments.Setup(a => a.EnsureAssignedAsync(user.Id, "app", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, null));
        var consent = new Mock<IConsentProcessor>();
        consent.Setup(c => c.EvaluateAsync(user.Id, "app", It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConsentDecision(false, true));
        var codes = new Mock<IAuthorizationCodeService>();
        codes.Setup(c => c.IssueAsync(It.IsAny<AuthorizeValidationResult>(), user.Id, It.IsAny<CancellationToken>(), It.IsAny<DateTimeOffset?>()))
            .ReturnsAsync((true, null, null, "issued-qr-code"));
        var metadata = new Mock<IAuthorizationMetadataService>();

        var handler = new QrLoginHandler(
            qr.Object, Mock.Of<IQrCodeGenerator>(), codes.Object, db, NullLogger<QrLoginHandler>.Instance,
            new NoopAuditSink(), Options.Create(new QrLoginOptions()), Mock.Of<ILoginContinuationStore>(),
            assignments.Object, consent.Object, metadata.Object);

        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["sessionToken"] = "tok",
            ["matchCode"] = "42"
        });
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "Cookies"));
        http.RequestServices = new ServiceCollection().AddLogging().AddAntiforgery().BuildServiceProvider();
        TestAntiforgeryHelper.ProtectPost(http);

        var res = await handler.ConfirmAsync(http);
        Assert.AreEqual(200, (res as IStatusCodeHttpResult)?.StatusCode ?? 200);
        metadata.Verify(m => m.PopulateMetadataAsync(http, "issued-qr-code", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── OIDC-17 ───────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("fragment.jwt")]
    [DataRow("form_post.jwt")]
    public async Task OIDC17_AuthorizeRequestValidator_RejectsUnsupportedImplicitJwtModes(string mode)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var client = new ClientEntity
        {
            TenantId = TenantId, ClientId = "imp",
            AllowedLoginRedirectUrisJson = "[\"https://app.example/cb\"]"
        };
        var clients = new Mock<IClientStore>();
        clients.Setup(c => c.FindByClientIdAsync("imp", It.IsAny<CancellationToken>())).ReturnsAsync(client);

        var validator = new AuthorizeRequestValidator(db, clients.Object, NullLogger<AuthorizeRequestValidator>.Instance);
        var res = await validator.ValidateAsync(new AuthorizeRequest(
            response_type: "id_token", client_id: "imp", redirect_uri: "https://app.example/cb",
            scope: "openid", nonce: "n1", response_mode: mode));

        Assert.IsFalse(res.IsValid);
        Assert.AreEqual(OAuthConstants.ErrorCodes.UnsupportedResponseMode, res.Error);
    }

    [TestMethod]
    public async Task OIDC17_ClientAuthenticationService_EnforcesMtlsForUsageOther()
    {
        var client = new ClientEntity
        {
            ClientId = "mtls-other",
            M2MMtlsThumbprintsJson = "[\"thumb-ok\"]"
        };
        var clientStore = new Mock<IClientStore>();
        clientStore.Setup(s => s.FindByClientIdAsync("mtls-other", It.IsAny<CancellationToken>())).ReturnsAsync(client);
        clientStore.Setup(s => s.ValidateClientSecretAsync("mtls-other", "secret", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var svc = new ClientAuthenticationService(
            clientStore.Object, Mock.Of<IClientAssertionValidator>(),
            Options.Create(new AuthOptions()), NullLogger<ClientAuthenticationService>.Instance);

        var missing = await svc.AuthenticateAsync(new ClientCredentialInput("mtls-other", ClientAuthenticationUsage.Other, ClientSecret: "secret"));
        Assert.IsFalse(missing.IsSuccess);
        Assert.AreEqual("mtls_required", missing.ErrorDescription);

        var valid = await svc.AuthenticateAsync(new ClientCredentialInput("mtls-other", ClientAuthenticationUsage.Other, ClientSecret: "secret", MtlsThumbprint: "thumb-ok"));
        Assert.IsTrue(valid.IsSuccess);
    }

    [TestMethod]
    [DataRow("none", null)]
    [DataRow("ES256", null)]
    [DataRow(null, "none")]
    [DataRow(null, "ES256")]
    public async Task OIDC17_ClientConfigurationHandler_Put_RejectsInvalidSignedResponseAlgs(string? idTokenAlg, string? userinfoAlg)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var realm = new Realm { Id = Guid.NewGuid(), TenantId = TenantId, Name = "default" };
        db.Realms.Add(realm);
        db.Tenants.Add(new Tenant
        {
            Id = TenantId, Slug = "test", Name = "Test",
            SettingsJson = JsonSerializer.Serialize(new TenantSettings { Auth = new AuthTenantSettings { DynamicClientRegistrationRealmId = realm.Id } })
        });
        db.SigningKeys.Add(new SigningKey { TenantId = TenantId, Kid = "k1", Use = "sig", Alg = "RS256", JwkJson = "{}", CreatedAt = DateTimeOffset.UtcNow });
        db.Clients.Add(new ClientEntity { TenantId = TenantId, RealmId = realm.Id, ClientId = "dcr-1", AllowedLoginRedirectUrisJson = "[\"https://app.example/cb\"]" });
        var rawToken = "reg-token";
        var tokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        db.DynamicRegistrationTokens.Add(new DynamicRegistrationToken { Id = "t1", ClientId = "dcr-1", TokenHash = tokenHash, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var platformSettings = new Mock<IPlatformSettingsService>();
        platformSettings.Setup(p => p.GetSettingsAsync()).ReturnsAsync(new PlatformSettings { DynamicClientRegistrationEnabled = true });

        var handler = new ClientConfigurationHandler(
            db, MockTenantAccessor.CreateWithTenant(TenantId, "test"),
            Options.Create(new AuthOptions { EnableDynamicClientRegistration = true, EnableClientConfigurationEndpoint = true }),
            platformSettings.Object, Mock.Of<IHttpClientFactory>(), Mock.Of<IClientStore>(),
            NullLogger<ClientConfigurationHandler>.Instance);

        var http = CreateBasicHttpContext("https://op.example", "/register/dcr-1");
        http.Request.Method = "PUT";
        http.Request.Headers.Authorization = $"Bearer {rawToken}";
        http.Request.ContentType = "application/json";
        var body = JsonSerializer.Serialize(new
        {
            redirect_uris = new[] { "https://app.example/cb" },
            id_token_signed_response_alg = idTokenAlg,
            userinfo_signed_response_alg = userinfoAlg
        });
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Request.ContentLength = body.Length;

        var res = await handler.UpdateClientAsync(http, "dcr-1");
        await res.ExecuteAsync(http);
        Assert.AreEqual(400, http.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("RS256", "RS256", 200)]
    [DataRow("RSA-OAEP", null, 400)]
    [DataRow("ES256", null, 400)]
    public async Task OIDC17_ClientConfigurationHandler_Put_IgnoresNewerEncryptionAndRetiredKeys(string idTokenAlg, string? userinfoAlg, int expectedStatus)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var realm = new Realm { Id = Guid.NewGuid(), TenantId = TenantId, Name = "default" };
        db.Realms.Add(realm);
        db.Tenants.Add(new Tenant
        {
            Id = TenantId, Slug = "test", Name = "Test",
            SettingsJson = JsonSerializer.Serialize(new TenantSettings { Auth = new AuthTenantSettings { DynamicClientRegistrationRealmId = realm.Id } })
        });
        var now = DateTimeOffset.UtcNow;
        db.SigningKeys.Add(new SigningKey { TenantId = TenantId, Kid = "k-sig", Use = "sig", Alg = "RS256", JwkJson = "{}", CreatedAt = now.AddMinutes(-5) });
        db.SigningKeys.Add(new SigningKey { TenantId = TenantId, Kid = "k-enc", Use = "enc", Alg = "RSA-OAEP", JwkJson = "{}", CreatedAt = now.AddMinutes(-1) });
        db.SigningKeys.Add(new SigningKey { TenantId = TenantId, Kid = "k-ret", Use = "sig", Alg = "ES256", JwkJson = "{}", CreatedAt = now, RetiredAt = now });
        db.Clients.Add(new ClientEntity { TenantId = TenantId, RealmId = realm.Id, ClientId = "dcr-1", AllowedLoginRedirectUrisJson = "[\"https://app.example/cb\"]" });
        var rawToken = "reg-token";
        var tokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        db.DynamicRegistrationTokens.Add(new DynamicRegistrationToken { Id = "t1", ClientId = "dcr-1", TokenHash = tokenHash, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var platformSettings = new Mock<IPlatformSettingsService>();
        platformSettings.Setup(p => p.GetSettingsAsync()).ReturnsAsync(new PlatformSettings { DynamicClientRegistrationEnabled = true });

        var handler = new ClientConfigurationHandler(
            db, MockTenantAccessor.CreateWithTenant(TenantId, "test"),
            Options.Create(new AuthOptions { EnableDynamicClientRegistration = true, EnableClientConfigurationEndpoint = true }),
            platformSettings.Object, Mock.Of<IHttpClientFactory>(), Mock.Of<IClientStore>(),
            NullLogger<ClientConfigurationHandler>.Instance);

        var http = CreateBasicHttpContext("https://op.example", "/register/dcr-1");
        http.Request.Method = "PUT";
        http.Request.Headers.Authorization = $"Bearer {rawToken}";
        http.Request.ContentType = "application/json";
        var body = JsonSerializer.Serialize(new
        {
            redirect_uris = new[] { "https://app.example/cb" },
            id_token_signed_response_alg = idTokenAlg,
            userinfo_signed_response_alg = userinfoAlg
        });
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Request.ContentLength = body.Length;

        var res = await handler.UpdateClientAsync(http, "dcr-1");
        await res.ExecuteAsync(http);
        Assert.AreEqual(expectedStatus, http.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("http://idp.example.com/logout")]
    [DataRow("javascript:alert(1)")]
    public async Task OIDC17_FederatedLogout_RejectsNonHttpsEndSessionEndpoint(string badEndpoint)
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        db.IdentityProviders.Add(new IdentityProvider
        {
            Name = "ext", Enabled = true,
            ConfigJson = JsonSerializer.Serialize(new { Authority = "https://idp.example.com", ClientId = "abc" })
        });
        await db.SaveChangesAsync();

        var svc = new UpstreamLogoutService(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new FederatedLogoutOptions { Enabled = true }),
            new EphemeralDataProtectionProvider(),
            NullLogger<UpstreamLogoutService>.Instance,
            db,
            StaticJsonFactory(JsonSerializer.Serialize(new { end_session_endpoint = badEndpoint })),
            new NoopAuditSink());

        var res = await svc.BuildFederatedRedirectAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("idp", "ext")], "cookie")),
            null, null, "https://local.example", "/", null, null, CancellationToken.None);

        Assert.IsFalse(res.Success);
        Assert.AreEqual("invalid_end_session_endpoint", res.FailureReason);
    }

    // ── OIDC-18 ───────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task OIDC18_QrConfirm_HidesInitiatorMetadataWhenAnonymous()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        db.Clients.Add(new ClientEntity { TenantId = TenantId, ClientId = "app", ClientName = "App" });
        await db.SaveChangesAsync();

        var qr = new Mock<IQrLoginService>();
        qr.Setup(q => q.GetSessionAsync("tok")).ReturnsAsync(new QrLoginSession
        {
            ClientId = "app",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            InitiatorIpAddress = "203.0.113.99",
            InitiatorUserAgent = "Mozilla/5.0 (Windows NT 10.0) Chrome/130.0"
        });

        var anonCtx = new DefaultHttpContext();
        var anonModel = new QrConfirmModel(qr.Object, db, NullLogger<QrConfirmModel>.Instance)
        {
            Session = "tok",
            PageContext = new PageContext { HttpContext = anonCtx }
        };
        await anonModel.OnGet();
        Assert.IsNull(anonModel.InitiatorIp);
        Assert.IsNull(anonModel.InitiatorDevice);

        var authCtx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Cookies"))
        };
        var authModel = new QrConfirmModel(qr.Object, db, NullLogger<QrConfirmModel>.Instance)
        {
            Session = "tok",
            PageContext = new PageContext { HttpContext = authCtx }
        };
        await authModel.OnGet();
        Assert.AreEqual("203.0.113.99", authModel.InitiatorIp);
        Assert.IsNotNull(authModel.InitiatorDevice);
    }

    [TestMethod]
    public async Task OIDC18_WebAuthnPage_TokenizesLoggedUsernameAndReturnUrl()
    {
        var logger = new CapturingLogger<WebAuthnModel>();
        var model = new WebAuthnModel(
            MockTenantAccessor.CreateWithTenant(TenantId, "test"),
            Mock.Of<ITenantBrandingService>(),
            logger)
        {
            Username = "secret-alice@example.com",
            ReturnUrl = "/authorize?login_hint=secret-alice@example.com"
        };

        await model.OnGetAsync();
        var logs = string.Join("\n", logger.Messages);
        Assert.IsFalse(logs.Contains("secret-alice@example.com", StringComparison.Ordinal));
        Assert.IsFalse(logs.Contains("login_hint", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OIDC18_MfaIndex_RequiresRecentAuthOnEnable_AndRateLimitsConfirm()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var user = new User { Id = userId, TenantId = TenantId, Username = "alice", UserAccountId = accountId };
        var account = new UserAccount { Id = accountId, Username = "alice", Email = "alice@example.com", TotpEnabled = false, TotpSecret = "JBSWY3DPEHPK3PXP" };
        db.Users.Add(user);
        db.UserAccounts.Add(account);
        await db.SaveChangesAsync();

        var accounts = new Mock<IUserAccountService>();
        accounts.Setup(a => a.FindForUserAsync(It.IsAny<User>(), It.IsAny<CancellationToken>())).ReturnsAsync(account);
        accounts.Setup(a => a.GetMfaStatusAsync(accountId, It.IsAny<CancellationToken>())).ReturnsAsync((false, "JBSWY3DPEHPK3PXP"));

        var limiter = new Mock<ILoginRateLimiter>();
        limiter.SetupSequence(l => l.IsLockedOutAsync(It.IsAny<HttpContext>(), "alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)
            .ReturnsAsync(true);

        var mfaCodes = new Mock<IMfaCodeVerifier>();
        mfaCodes.Setup(m => m.VerifyTotpAsync(accountId, "000000", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var totp = new Mock<ITotpService>();
        totp.Setup(t => t.GetProvisioningUri(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>())).Returns("otpauth://totp/x");

        var qr = new Mock<IQrCodeGenerator>();
        qr.Setup(q => q.GenerateQrCodeDataUri(It.IsAny<string>())).Returns("data:image/png;base64,AA==");

        MfaIndexModel BuildModel(ClaimsPrincipal principal, string action)
        {
            var http = CreateBasicHttpContext("https://op.example", "/Mfa/Index");
            http.User = principal;
            return new MfaIndexModel(
                db, totp.Object, mfaCodes.Object, qr.Object,
                Mock.Of<ITenantSettingsService>(), accounts.Object, limiter.Object,
                Mock.Of<IOpSessionService>(), NullLogger<MfaIndexModel>.Instance)
            {
                Action = action,
                VerificationCode = "000000",
                PageContext = new PageContext { HttpContext = http }
            };
        }

        // Stale auth_time -> voluntary enable redirects to /Login
        var staleTime = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds().ToString();
        var staleUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim("auth_time", staleTime)], "Cookies"));
        var enableResult = await BuildModel(staleUser, "enable").OnPostAsync();
        Assert.IsInstanceOfType<RedirectToPageResult>(enableResult);
        Assert.AreEqual("/Login", ((RedirectToPageResult)enableResult).PageName);

        // First bad confirm registers failed attempt; second hits lockout without calling VerifyTotpAsync again.
        var recentUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim("auth_time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())], "Cookies"));
        await BuildModel(recentUser, "confirm").OnPostAsync();
        limiter.Verify(l => l.RegisterFailedAttemptAsync(It.IsAny<HttpContext>(), "alice", It.IsAny<CancellationToken>()), Times.Once);

        var lockedModel = BuildModel(recentUser, "confirm");
        await lockedModel.OnPostAsync();
        StringAssert.Contains(lockedModel.Message, "Too many failed attempts");
        mfaCodes.Verify(m => m.VerifyTotpAsync(accountId, "000000", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static DefaultHttpContext CreateBasicHttpContext(string issuer, string path)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddSingleton(new OidcOptions { Issuer = issuer });
        services.AddScoped<ITenantAccessor>(_ => MockTenantAccessor.CreateWithTenant(TenantId, "test"));
        services.AddSingleton<IMultiTenancyOptions>(new MultiTenancyOptions());
        services.AddScoped<IIssuerBuilder, IssuerBuilder>();
        var sp = services.BuildServiceProvider();

        var uri = new Uri(issuer);
        var http = new DefaultHttpContext { RequestServices = sp };
        http.Request.Scheme = uri.Scheme;
        http.Request.Host = new HostString(uri.Authority);
        http.Request.Path = path;
        http.Response.Body = new MemoryStream();
        return http;
    }

    private static IHttpClientFactory StaticJsonFactory(string json)
        => Mock.Of<IHttpClientFactory>(f => f.CreateClient(It.IsAny<string>()) == new HttpClient(new StaticJsonHandler(json)));

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static (byte[] ClientData, byte[] AttestationObject, byte[] Challenge) BuildMinimalRegistration(string rpId, string origin)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);
        var cose = new CborWriter();
        cose.WriteStartMap(5);
        cose.WriteInt32(1); cose.WriteInt32(2);
        cose.WriteInt32(3); cose.WriteInt32(-7);
        cose.WriteInt32(-1); cose.WriteInt32(1);
        cose.WriteInt32(-2); cose.WriteByteString(p.Q.X!);
        cose.WriteInt32(-3); cose.WriteByteString(p.Q.Y!);
        cose.WriteEndMap();
        var coseBytes = cose.Encode();

        var credId = RandomNumberGenerator.GetBytes(16);
        var aaguid = Guid.NewGuid().ToByteArray();
        var authData = new byte[37 + 16 + 2 + credId.Length + coseBytes.Length];
        SHA256.HashData(Encoding.UTF8.GetBytes(rpId)).CopyTo(authData, 0);
        authData[32] = 0x41; // UP + AT
        aaguid.CopyTo(authData, 37);
        BinaryPrimitives.WriteUInt16BigEndian(authData.AsSpan(53), (ushort)credId.Length);
        credId.CopyTo(authData, 55);
        coseBytes.CopyTo(authData, 55 + credId.Length);

        var attWriter = new CborWriter();
        attWriter.WriteStartMap(3);
        attWriter.WriteTextString("fmt"); attWriter.WriteTextString("none");
        attWriter.WriteTextString("attStmt"); attWriter.WriteStartMap(0); attWriter.WriteEndMap();
        attWriter.WriteTextString("authData"); attWriter.WriteByteString(authData);
        attWriter.WriteEndMap();

        var challenge = RandomNumberGenerator.GetBytes(32);
        var clientData = Encoding.UTF8.GetBytes(
            $"{{\"type\":\"webauthn.create\",\"challenge\":\"{Base64UrlEncoder.Encode(challenge)}\",\"origin\":\"{origin}\"}}");
        return (clientData, attWriter.Encode(), challenge);
    }
}
