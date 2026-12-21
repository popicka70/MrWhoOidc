using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MrWhoOidc.KeyGen.Domain.Services;
using MrWhoOidc.KeyGen.Middleware;
using MrWhoOidc.KeyGen.Pages.KeyGeneration;
using MrWhoOidc.KeyGen.Persistence;

namespace MrWhoOidc.KeyGen.Tests;

[TestClass]
public sealed class SecurityReviewKeyGenFixesTests
{
    [TestMethod]
    public async Task RevokeKeyAsync_RecordsRevokedBy()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<KeyGenDbContext>().UseSqlite(conn).Options;
        await using var db = new KeyGenDbContext(options);
        await db.Database.MigrateAsync();

        var service = new KeyGenerationService(db);
        var (kid, _, _) = await service.GenerateKeyPairAsync("ES256", "EC", null, "P-256", createdBy: "creator");

        var revoked = await service.RevokeKeyAsync(kid, revokedBy: "admin@example.com (sub: 42)");
        Assert.IsTrue(revoked);

        var row = await db.KeyPairMetadata.SingleAsync(k => k.Kid == kid);
        Assert.AreEqual("Revoked", row.Status);
        Assert.IsNotNull(row.RevokedAt);
        Assert.AreEqual("admin@example.com (sub: 42)", row.RevokedBy);
    }

    [TestMethod]
    public async Task KeyDownloadEndpoints_PublicKeyError_ReturnsGenericMessageWithoutExceptionDetails()
    {
        using var factory = KeyGenAppFactory.ProductionWithOidc(useTestUserScheme: true);
        using var client = factory.CreateNonRedirectingClient();
        client.DefaultRequestHeaders.Add("X-Test-Sub", "admin-1");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "platform-admin");

        await using (var db = new KeyGenDbContext(new DbContextOptionsBuilder<KeyGenDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = factory.DatabasePath }.ToString())
            .Options))
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE KeyPairMetadata;");
        }

        using var response = await client.GetAsync("/api/keys/some-kid/public");
        Assert.AreEqual(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("no such table", StringComparison.OrdinalIgnoreCase), $"Raw exception leaked in response: {body}");
        Assert.IsFalse(body.Contains("SQLite Error", StringComparison.OrdinalIgnoreCase), $"Raw SQLite error leaked in response: {body}");
    }

    [TestMethod]
    public async Task ListModel_ClampsPageSizeAndPaginatesInDatabase()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<KeyGenDbContext>().UseSqlite(conn).Options;
        await using var db = new KeyGenDbContext(options);
        await db.Database.MigrateAsync();

        var service = new KeyGenerationService(db);
        for (var i = 0; i < 3; i++)
        {
            await service.GenerateKeyPairAsync("ES256", "EC", null, "P-256", createdBy: "creator");
        }

        var model = new ListModel(db, service, NullLogger<ListModel>.Instance);

        await model.OnGetAsync(page: 0, pageSize: 0);
        Assert.AreEqual(1, model.PageSize);
        Assert.AreEqual(1, model.CurrentPage);
        Assert.AreEqual(3, model.TotalPages);
        Assert.HasCount(1, model.Keys);

        await model.OnGetAsync(page: -2, pageSize: 10000);
        Assert.AreEqual(100, model.PageSize);
        Assert.AreEqual(1, model.CurrentPage);
        Assert.HasCount(3, model.Keys);
    }

    [TestMethod]
    public async Task GenerateModel_ReturnsGenericErrorMessageOnException()
    {
        var model = new GenerateModel(new ThrowingKeyGenerationService(), NullLogger<GenerateModel>.Instance)
        {
            Algorithm = "ES256",
            Curve = "P-256",
            PageContext = new PageContext(new ActionContext(
                new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "admin-1")], "test")) },
                new RouteData(),
                new PageActionDescriptor(),
                new ModelStateDictionary()))
        };

        await model.OnPostAsync();

        Assert.IsNotNull(model.ErrorMessage);
        Assert.IsFalse(model.ErrorMessage!.Contains("sensitive-internal-path", StringComparison.Ordinal));
        Assert.IsFalse(model.ErrorMessage.Contains("/secrets/key.pem", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CorrelationIdMiddleware_ValidatesIncomingHeader()
    {
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask, NullLogger<CorrelationIdMiddleware>.Instance);

        var validCtx = new DefaultHttpContext();
        validCtx.Request.Headers["X-Correlation-ID"] = "trace-123.abc_456";
        await middleware.InvokeAsync(validCtx);
        Assert.AreEqual("trace-123.abc_456", validCtx.Response.Headers["X-Correlation-ID"].ToString());

        var invalidValues = new[]
        {
            "bad value with spaces",
            "bad\r\ninjected",
            new string('a', 65),
            "../../etc/passwd"
        };

        foreach (var bad in invalidValues)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers["X-Correlation-ID"] = bad;
            await middleware.InvokeAsync(ctx);
            var echoed = ctx.Response.Headers["X-Correlation-ID"].ToString();
            Assert.IsTrue(Guid.TryParse(echoed, out _), $"Expected invalid correlation ID to be replaced with a GUID, got '{echoed}'.");
        }
    }

    [TestMethod]
    public void AppSettings_DoesNotUseWildcardAllowedHosts()
    {
        var appSettingsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MrWhoOidc.KeyGen", "appsettings.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(appSettingsPath));
        var allowedHosts = doc.RootElement.GetProperty("AllowedHosts").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(allowedHosts));
        Assert.AreNotEqual("*", allowedHosts);
    }

    private sealed class ThrowingKeyGenerationService : IKeyGenerationService
    {
        public Task<(string Kid, string PrivateKeyJwk, string PublicKeyJwks)> GenerateKeyPairAsync(
            string algorithm,
            string keyType,
            int? keySize,
            string? curve,
            string? createdBy = null)
            => throw new InvalidOperationException("sensitive-internal-path:/secrets/key.pem");

        public Task<bool> RevokeKeyAsync(string kid, string? revokedBy = null)
            => Task.FromResult(false);
    }
}
