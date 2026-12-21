using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Options;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Seeding;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.UnitTests.Helpers;
using MrWhoOidc.WebAuth.Infrastructure;
using MrWhoOidc.WebAuth.Infrastructure.DistributedState;
using MrWhoOidc.WebAuth.Infrastructure.Pipeline;
using MrWhoOidc.WebAuth.Pages.Admin;
using MrWhoOidc.WebAuth.Services;

#pragma warning disable CS0618 // Legacy ClientSecretHash tested deliberately for CRYPTO-6

namespace MrWhoOidc.UnitTests.Security;

[TestClass]
public sealed class SecurityReviewWebAdminFixesTests
{
    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "MrWhoOidc.WebAuth";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DummyHasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private static AuthDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AuthDbContext(opts);
    }

    // ── WEB-1: Branding CSS, URLs, and colors ────────────────────────────────

    [TestMethod]
    [DataRow("</style><script>alert(1)</script>")]
    [DataRow("</sty</style>le><form action=https://evil.example>")]
    [DataRow("<!-- comment -->")]
    [DataRow("body > div { color: red; }")]
    [DataRow("@import url('https://evil.example/a.css');")]
    [DataRow("@IMPORT 'https://evil.example/a.css';")]
    [DataRow("body { background: url(https://evil.example/exfil?x=1); }")]
    [DataRow("body { background: url('//evil.example/exfil.png'); }")]
    [DataRow("body { background: url(data:image/svg+xml,<svg/>); }")]
    [DataRow("body { width: expression(alert(1)); }")]
    [DataRow("body { color: \\72 ed; }")]
    [DataRow("body { behavior: url(/x.htc); }")]
    [DataRow("body { background: url(/ok.png; }")]
    [DataRow("/* unclosed comment body { color: red; }")]
    public void SafeCustomCss_RejectsDangerousOrMalformedCss(string css)
    {
        var branding = new TenantBranding { CustomCss = css };
        Assert.IsNotNull(TenantBranding.ValidateCustomCss(css), $"Expected validation error for: {css}");
        Assert.IsNull(branding.SafeCustomCss, $"Expected SafeCustomCss to be null for: {css}");
    }

    [TestMethod]
    public void SafeCustomCss_AllowsBenignCssWithSameOriginRelativeUrls()
    {
        const string css = ".btn-primary { background-color: #123456; background-image: url('/images/bg.png'); } /* ok */";
        Assert.IsNull(TenantBranding.ValidateCustomCss(css));
        Assert.AreEqual(css, new TenantBranding { CustomCss = css }.SafeCustomCss);
    }

    [TestMethod]
    public void BrandingUrlAndColorValidators_EnforceHttpsAndHex()
    {
        Assert.IsTrue(TenantBranding.IsValidBrandingUrl("https://cdn.example.com/logo.png", allowHttp: false));
        Assert.IsFalse(TenantBranding.IsValidBrandingUrl("http://cdn.example.com/logo.png", allowHttp: false));
        Assert.IsTrue(TenantBranding.IsValidBrandingUrl("http://localhost:5000/logo.png", allowHttp: true));
        Assert.IsFalse(TenantBranding.IsValidBrandingUrl("javascript:alert(1)", allowHttp: true));
        Assert.IsFalse(TenantBranding.IsValidBrandingUrl("data:text/html,hi", allowHttp: true));

        Assert.IsTrue(TenantBranding.IsValidHexColor("#fff"));
        Assert.IsTrue(TenantBranding.IsValidHexColor("#007bff"));
        Assert.IsFalse(TenantBranding.IsValidHexColor("red; background:url(https://evil.example)"));
        Assert.AreEqual("#007bff", new TenantBranding { PrimaryColor = "red;x" }.GetPrimaryColorOrDefault());
        Assert.AreEqual("#6c757d", new TenantBranding { AccentColor = "invalid" }.GetAccentColorOrDefault());
    }

    // ── WEB-2: Client-bound secret lifecycle ─────────────────────────────────

    [TestMethod]
    public async Task ClientStore_ClientBoundSecretOperations_RejectCrossClientSecretId()
    {
        using var db = CreateDb();
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        var clientA = new ClientEntity { Id = Guid.NewGuid(), TenantId = tenantId, ClientId = "client-a" };
        var clientB = new ClientEntity { Id = Guid.NewGuid(), TenantId = tenantId, ClientId = "client-b", IsSystemClient = true };
        var bSecret1 = new ClientSecret { Id = Guid.NewGuid(), ClientId = clientB.Id, SecretHash = "b1", ActivatedAtUtc = DateTime.UtcNow.AddDays(-2), IsPrimary = true };
        var bSecret2 = new ClientSecret { Id = Guid.NewGuid(), ClientId = clientB.Id, SecretHash = "b2", ActivatedAtUtc = null };
        db.Clients.AddRange(clientA, clientB);
        db.ClientSecrets.AddRange(bSecret1, bSecret2);
        await db.SaveChangesAsync();

        var store = new ClientStore(db, new DummyHasher(), MockTenantAccessor.CreateWithDefaultTenant(), new TestHybridCache(), NullLogger<ClientStore>.Instance, null!);

        Assert.IsFalse(await store.ActivateSecretAsync(clientA.Id, bSecret2.Id, "attacker"));
        Assert.IsFalse(await store.SetPrimarySecretAsync(clientA.Id, bSecret2.Id, "attacker"));
        Assert.IsFalse(await store.RevokeSecretAsync(clientA.Id, bSecret1.Id, "attacker"));

        var reloaded1 = await db.ClientSecrets.AsNoTracking().SingleAsync(s => s.Id == bSecret1.Id);
        var reloaded2 = await db.ClientSecrets.AsNoTracking().SingleAsync(s => s.Id == bSecret2.Id);
        Assert.IsNull(reloaded1.RevokedAtUtc);
        Assert.IsTrue(reloaded1.IsPrimary);
        Assert.IsNull(reloaded2.ActivatedAtUtc);
        Assert.IsFalse(reloaded2.IsPrimary);

        // Bound calls with the owning clientId succeed; SetPrimary rejects unactivated secrets.
        Assert.IsFalse(await store.SetPrimarySecretAsync(clientB.Id, bSecret2.Id, "owner"));
        Assert.IsTrue(await store.ActivateSecretAsync(clientB.Id, bSecret2.Id, "owner"));
        Assert.IsTrue(await store.SetPrimarySecretAsync(clientB.Id, bSecret2.Id, "owner"));
        Assert.IsTrue(await store.RevokeSecretAsync(clientB.Id, bSecret1.Id, "owner"));
    }

    // ── CRYPTO-6: Legacy ClientSecretHash does not reactivate ────────────────

    [TestMethod]
    [DataRow("revoked")]
    [DataRow("expired")]
    [DataRow("inactive")]
    public async Task ValidateClientSecret_WithAnyClientSecretsRow_NeverFallsBackToLegacyHash(string state)
    {
        using var db = CreateDb();
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        var secret = state switch
        {
            "revoked" => new ClientSecret { SecretHash = "new-secret", ActivatedAtUtc = DateTime.UtcNow.AddDays(-5), RevokedAtUtc = DateTime.UtcNow.AddDays(-1) },
            "expired" => new ClientSecret { SecretHash = "new-secret", ActivatedAtUtc = DateTime.UtcNow.AddDays(-5), ExpiresAtUtc = DateTime.UtcNow.AddDays(-1) },
            _ => new ClientSecret { SecretHash = "new-secret", ActivatedAtUtc = null }
        };
        db.Clients.Add(new ClientEntity
        {
            ClientId = $"legacy-superseded-{state}",
            TenantId = tenantId,
            ClientSecretHash = "legacy-secret",
            ClientSecrets = [secret]
        });
        await db.SaveChangesAsync();

        var store = new ClientStore(db, new DummyHasher(), MockTenantAccessor.CreateWithDefaultTenant(), new TestHybridCache(), NullLogger<ClientStore>.Instance, null!);
        Assert.IsFalse(await store.ValidateClientSecretAsync($"legacy-superseded-{state}", "legacy-secret"));
    }

    // ── WEB-3: ClientProvisioning protected scope enforcement ────────────────

    [TestMethod]
    public async Task AssignScopesAsync_DropsProtectedScopesForNonPlatformAdmin()
    {
        using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        db.Scopes.AddRange(
            new Scope { Name = "tenants", IsGlobal = true, IsExposed = true },
            new Scope { Name = "mrwho:admin", IsGlobal = true, IsExposed = true });
        var client = new ClientEntity { Id = Guid.NewGuid(), TenantId = tenantId, ClientId = "tenant-client" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var assigned = await ClientProvisioning.AssignScopesAsync(db, client, ["openid", "tenants", "mrwho:admin"]);
        await db.SaveChangesAsync();

        CollectionAssert.AreEquivalent(new[] { "openid" }, assigned.ToList());
    }

    // ── WEB-4: ConfigurationImportService system client protection ───────────

    [TestMethod]
    public async Task ConfigurationImport_RefusesToOverwriteOrMergeSystemClient()
    {
        using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var realm = new Realm { Id = Guid.NewGuid(), TenantId = tenantId, Name = "admin", DisplayName = "Admin" };
        var sysClient = new ClientEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RealmId = realm.Id,
            ClientId = "acme-system-cli",
            ClientName = "Original System Client",
            IsSystemClient = true,
            RequirePkce = true
        };
        db.Tenants.Add(new Tenant { Id = tenantId, Slug = "acme", Name = "Acme", Status = TenantStatus.Active });
        db.Realms.Add(realm);
        db.Clients.Add(sysClient);
        await db.SaveChangesAsync();

        var service = new ConfigurationImportService(db, new DummyHasher(), NullLogger<ConfigurationImportService>.Instance, Mock.Of<IUserAccountService>());
        var manifest = new ExportManifest
        {
            Version = 1,
            ExportType = "client",
            Data = new SeedManifest
            {
                Clients =
                [
                    new ClientSeedDefinition
                    {
                        ClientId = "acme-system-cli",
                        ClientName = "Tampered",
                        Realm = "admin",
                        RequirePkce = false
                    }
                ]
            }
        };

        using (TenantFilterScope.BeginCrossTenantScope())
        {
            foreach (var mode in new[] { ConflictResolution.Overwrite, ConflictResolution.Merge })
            {
                var result = await service.ImportClientAsync(manifest, new ImportOptions
                {
                    TargetTenantId = tenantId,
                    DefaultConflictResolution = mode
                });

                Assert.IsTrue(result.Success, result.ErrorMessage);
                Assert.AreEqual(0, result.EntitiesUpdated, $"Mode {mode} must not update system client");
                Assert.AreEqual(1, result.EntitiesSkipped, $"Mode {mode} must skip system client");
                Assert.IsTrue(result.Errors.Any(e => e.Code == "SYSTEM_CLIENT_IMMUTABLE"));
            }
        }

        var reloaded = await db.Clients.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == sysClient.Id);
        Assert.AreEqual("Original System Client", reloaded.ClientName);
        Assert.IsTrue(reloaded.RequirePkce);
    }

    // ── WEB-5: Email confirmation canonical base URL ─────────────────────────

    [TestMethod]
    public async Task EmailConfirmationWorkflow_OutsideDevelopment_IgnoresHostHeaderAndUsesPublicBaseUrl()
    {
        using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenantId, Slug = "acme", Name = "Acme" });
        await db.SaveChangesAsync();

        EmailMessage? sent = null;
        var sender = new Mock<IEmailSender>();
        sender.Setup(s => s.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<CancellationToken>()))
            .Callback<EmailMessage, CancellationToken>((m, _) => sent = m)
            .Returns(Task.CompletedTask);

        var confirmation = new Mock<IEmailConfirmationService>();
        confirmation.Setup(c => c.CreatePrimaryConfirmationAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EmailConfirmationCreateResult(EmailConfirmationCreateStatus.Created, "tok123", DateTimeOffset.UtcNow.AddHours(1)));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Scheme = "https";
        httpCtx.Request.Host = new HostString("evil.example");
        var httpAccessor = new HttpContextAccessor { HttpContext = httpCtx };

        var mt = new Mock<IMultiTenancyOptions>();
        mt.SetupGet(m => m.Enabled).Returns(true);
        var tenantAccessor = new TenantAccessor();
        tenantAccessor.SetTenant(new TenantContext { TenantId = tenantId, Slug = "acme" });

        var workflow = new EmailConfirmationWorkflow(
            confirmation.Object,
            sender.Object,
            Options.Create(new OidcOptions { PublicBaseUrl = "https://auth.example.com" }),
            httpAccessor,
            new StubHostEnvironment(Environments.Production),
            mt.Object,
            tenantAccessor,
            db,
            NullLogger<EmailConfirmationWorkflow>.Instance);

        await workflow.SendPrimaryAsync(new User { Id = Guid.NewGuid(), TenantId = tenantId, Email = "user@example.com", Name = "Alice" });

        Assert.IsNotNull(sent);
        StringAssert.Contains(sent!.TextBody, "https://auth.example.com/t/acme/account/confirm-email?token=tok123");
        Assert.IsFalse(sent.TextBody.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
    }

    // ── WEB-6: Distributed rate limiter trailing slash & Basic partitioning ──

    [TestMethod]
    public async Task DistributedRateLimiter_NormalizesTrailingSlashOnOAuthEndpoints()
    {
        var store = new MemoryDistributedStateStore();
        var middleware = new DistributedRateLimiterMiddleware(_ => Task.CompletedTask, store, NullLogger<DistributedRateLimiterMiddleware>.Instance);

        var services = new ServiceCollection();
        var tenantAccessor = new TenantAccessor();
        tenantAccessor.SetTenant(new TenantContext { TenantId = Guid.NewGuid(), Slug = "acme" });
        services.AddSingleton<ITenantAccessor>(tenantAccessor);
        var sp = services.BuildServiceProvider();

        DefaultHttpContext BuildCtx(string path)
        {
            var ctx = new DefaultHttpContext { RequestServices = sp };
            ctx.Request.Method = HttpMethods.Post;
            ctx.Request.Path = path;
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }

        for (var i = 0; i < 60; i++)
        {
            await middleware.InvokeAsync(BuildCtx("/par"));
        }

        var trailingSlashCtx = BuildCtx("/par/");
        await middleware.InvokeAsync(trailingSlashCtx);
        Assert.AreEqual(StatusCodes.Status429TooManyRequests, trailingSlashCtx.Response.StatusCode);
    }

    [TestMethod]
    public async Task DistributedRateLimiter_DelegatedAccess_IgnoresUnauthenticatedBasicHeader()
    {
        var store = new MemoryDistributedStateStore();
        var middleware = new DistributedRateLimiterMiddleware(_ => Task.CompletedTask, store, NullLogger<DistributedRateLimiterMiddleware>.Instance);

        DefaultHttpContext BuildCtx(int idx)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = HttpMethods.Post;
            ctx.Request.Path = "/account/delegated-access/create";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");
            ctx.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"spoof-{idx}:x"));
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }

        for (var i = 0; i < 5; i++)
        {
            var okCtx = BuildCtx(i);
            await middleware.InvokeAsync(okCtx);
            Assert.AreNotEqual(StatusCodes.Status429TooManyRequests, okCtx.Response.StatusCode);
        }

        var throttledCtx = BuildCtx(99);
        await middleware.InvokeAsync(throttledCtx);
        Assert.AreEqual(StatusCodes.Status429TooManyRequests, throttledCtx.Response.StatusCode);
    }

    // ── WEB-7: Legacy license redirect validation ────────────────────────────

    [TestMethod]
    [DataRow("/admin/license", true, "/admin/clients")]
    [DataRow("/admin/license/", true, "/admin/clients")]
    [DataRow("/t/acme/admin/license", true, "/t/acme/admin/clients")]
    [DataRow("/t/acme/admin/license/platform", true, "/t/acme/platform-admin")]
    [DataRow("/platform-admin/license", true, "/platform-admin")]
    [DataRow("//evil.example/admin/license", false, "")]
    [DataRow("/evil/admin/license", false, "")]
    [DataRow("/t/INVALID_SLUG/admin/license", false, "")]
    [DataRow("/t/acme/admin/license/extra", false, "")]
    public void TryMapLegacyLicensePageRedirect_AcceptsOnlyExactSafeRoutes(string path, bool expectedMatched, string expectedTarget)
    {
        var method = typeof(PipelineExtensions).GetMethod("TryMapLegacyLicensePageRedirect", BindingFlags.NonPublic | BindingFlags.Static)!;
        var args = new object[] { new PathString(path), string.Empty };
        var matched = (bool)method.Invoke(null, args)!;

        Assert.AreEqual(expectedMatched, matched, $"Path: {path}");
        if (expectedMatched)
        {
            Assert.AreEqual(expectedTarget, (string)args[1], $"Path: {path}");
        }
    }

    // ── WEB-10: CSV formula neutralization ───────────────────────────────────

    [TestMethod]
    [DataRow("=CMD|' /C calc'!A0", "\"'=CMD|' /C calc'!A0\"")]
    [DataRow("+1+1", "\"'+1+1\"")]
    [DataRow("-2+3", "\"'-2+3\"")]
    [DataRow("@SUM(A1)", "\"'@SUM(A1)\"")]
    [DataRow("  =1+1", "\"'  =1+1\"")]
    [DataRow("normal-value", "\"normal-value\"")]
    public void ConfigurationAuditCsv_NeutralizesFormulaPrefixes(string raw, string expectedCsvCell)
    {
        var buildCsv = typeof(MrWhoOidc.WebAuth.Pages.Admin.ConfigurationAudit.IndexModel)
            .GetMethod("BuildCsv", BindingFlags.NonPublic | BindingFlags.Static)!;
        var entry = new MrWhoOidc.Auth.Seeding.ConfigurationAuditLog
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Operation = "export",
            EntityType = "Client",
            EntityIdentifier = raw,
            Result = "Success",
            PerformedBy = "admin"
        };

        var csv = (string)buildCsv.Invoke(null, [new List<MrWhoOidc.Auth.Seeding.ConfigurationAuditLog> { entry }])!;
        StringAssert.Contains(csv, expectedCsvCell);
    }

    // ── WEB-11: SmtpEmailSender tokenizes recipient email ────────────────────

    [TestMethod]
    public async Task SmtpEmailSender_DoesNotLogPlaintextRecipientEmail()
    {
        var logs = new List<string>();
        var logger = new CapturingLogger<SmtpEmailSender>(logs);
        var sender = new SmtpEmailSender(Options.Create(new MailOptions { Enabled = false }), logger);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            sender.SendAsync(new EmailMessage
            {
                To = new EmailAddress("secret.user@example.com", "Secret User"),
                Subject = "Test",
                TextBody = "Body"
            }));

        Assert.IsTrue(logs.Count > 0);
        Assert.IsFalse(logs.Any(l => l.Contains("secret.user@example.com", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(logs.Any(l => l.Contains("[sha256:", StringComparison.Ordinal)));
    }

    // ── WEB-5: Fails closed outside Development without canonical base URL ───

    [TestMethod]
    public async Task EmailConfirmationWorkflow_OutsideDevelopment_WithoutConfiguredBaseUrl_Throws()
    {
        using var db = CreateDb();
        var confirmation = new Mock<IEmailConfirmationService>();
        confirmation.Setup(c => c.CreatePrimaryConfirmationAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EmailConfirmationCreateResult(EmailConfirmationCreateStatus.Created, "tok123", DateTimeOffset.UtcNow.AddHours(1)));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Scheme = "https";
        httpCtx.Request.Host = new HostString("evil.example");
        var mt = new Mock<IMultiTenancyOptions>();
        mt.SetupGet(m => m.Enabled).Returns(false);

        var workflow = new EmailConfirmationWorkflow(
            confirmation.Object,
            Mock.Of<IEmailSender>(),
            Options.Create(new OidcOptions { PublicBaseUrl = null, Issuer = null }),
            new HttpContextAccessor { HttpContext = httpCtx },
            new StubHostEnvironment(Environments.Production),
            mt.Object,
            new TenantAccessor(),
            db,
            NullLogger<EmailConfirmationWorkflow>.Instance);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            workflow.SendPrimaryAsync(new User { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Email = "user@example.com" }));
    }

    // ── OIDC-11 & WEB-10: WebAuthn antiforgery & Export/Import rate limit ────

    [TestMethod]
    public void WebAuthnWriteEndpoints_RequireAntiforgery_AndExportImportUsesAdminRateLimit()
    {
        using var factory = MrWhoOidc.UnitTests.Testing.TestWebAppFactory.CreateInMemory();
        var dataSource = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>();
        var routeEndpoints = dataSource.Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();

        var exportImportEndpoints = routeEndpoints
            .Where(e =>
            {
                var raw = e.RoutePattern.RawText ?? string.Empty;
                var isApi = raw.StartsWith("/admin/api/", StringComparison.OrdinalIgnoreCase)
                         || raw.StartsWith("/t/{slug}/admin/api/", StringComparison.OrdinalIgnoreCase);
                return isApi && (raw.Contains("/export", StringComparison.OrdinalIgnoreCase)
                              || raw.Contains("/import", StringComparison.OrdinalIgnoreCase)
                              || raw.Contains("/configuration-audit", StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
        Assert.IsTrue(exportImportEndpoints.Count > 0);
        foreach (var ep in exportImportEndpoints)
        {
            var rl = ep.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>();
            Assert.AreEqual("rl-admin", rl?.PolicyName, $"Expected rl-admin on {ep.RoutePattern.RawText}");
        }

        // Verify POST /providers does not bind directly to the EF IdentityProvider entity (WEB-8).
        var providerPostEndpoints = routeEndpoints
            .Where(e => (e.RoutePattern.RawText ?? string.Empty).EndsWith("/providers", StringComparison.OrdinalIgnoreCase)
                     && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .ToList();
        Assert.IsTrue(providerPostEndpoints.Count >= 2);
        foreach (var ep in providerPostEndpoints)
        {
            var hasEntityParam = ep.Metadata.OfType<MethodInfo>()
                .SelectMany(m => m.GetParameters())
                .Any(p => p.ParameterType == typeof(IdentityProvider));
            Assert.IsFalse(hasEntityParam, $"POST {ep.RoutePattern.RawText} must not bind directly to IdentityProvider entity");
        }
    }

    [TestMethod]
    public async Task WebAuthnAuthenticatedWriteEndpoints_RejectMissingAntiforgeryToken()
    {
        using var factory = ((Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>)MrWhoOidc.UnitTests.Testing.TestWebAppFactory.CreateInMemory())
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ASPNETCORE_ENVIRONMENT", "Development");
                builder.ConfigureServices(services =>
                {
                    services.AddAuthentication("TestWebAuthn")
                        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestUserAuthHandler>("TestWebAuthn", _ => { });
                    services.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(o =>
                    {
                        o.DefaultAuthenticateScheme = "TestWebAuthn";
                        o.DefaultChallengeScheme = "TestWebAuthn";
                    });
                });
            });

        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, "/api/webauthn/registration/challenge"),
            (HttpMethod.Post, "/api/webauthn/registration/complete"),
            (HttpMethod.Patch, $"/api/webauthn/credentials/{Guid.NewGuid()}"),
            (HttpMethod.Delete, $"/api/webauthn/credentials/{Guid.NewGuid()}")
        })
        {
            using var req = new HttpRequestMessage(method, path)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            var resp = await client.SendAsync(req);
            Assert.AreEqual(HttpStatusCode.BadRequest, resp.StatusCode, $"{method} {path} must reject missing antiforgery token");
        }
    }

    private sealed class TestUserAuthHandler(
        IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Name, "alice")],
                Scheme.Name);
            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                new Microsoft.AspNetCore.Authentication.AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    // ── WEB-11: Profile email change rotates linked UserAccount stamp ────────

    [TestMethod]
    public void ProfileModel_UsesUserAccountIdFallbackForSecurityStampLookup()
    {
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "MrWhoOidc.WebAuth", "Pages", "Account", "Profile.cshtml.cs"));
        var source = System.IO.File.ReadAllText(path);
        StringAssert.Contains(source, "user.UserAccountId ?? user.Id");
    }

    // ── WEB-9 & OIDC-11: WebAuthn.cshtml has no innerHTML sinks and emits CSRF ─

    [TestMethod]
    public void WebAuthnPage_HasNoInnerHtmlSinks_AndEmitsAntiforgeryToken()
    {
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "MrWhoOidc.WebAuth", "Pages", "Account", "WebAuthn.cshtml"));
        var source = System.IO.File.ReadAllText(path);
        Assert.IsFalse(source.Contains("innerHTML", StringComparison.OrdinalIgnoreCase), "WebAuthn.cshtml must not use innerHTML sinks");
        StringAssert.Contains(source, "@Html.AntiForgeryToken()");
        StringAssert.Contains(source, "textContent");
    }

    private sealed class CapturingLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => sink.Add(formatter(state, exception));
    }
}
