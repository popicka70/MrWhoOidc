using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Isopoh.Cryptography.Argon2;
using Isopoh.Cryptography.SecureArray;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using MrWhoOidc.Auth.Crypto;
using MrWhoOidc.Auth.Entitlements;
using MrWhoOidc.Auth.Entitlements.Contracts;
using MrWhoOidc.Auth.Entitlements.Options;
using MrWhoOidc.Auth.Licensing.Entities;
using MrWhoOidc.Auth.Licensing.Models;
using MrWhoOidc.Auth.Licensing.Options;
using MrWhoOidc.Auth.Licensing.Repositories;
using MrWhoOidc.Auth.Licensing.Services;
using MrWhoOidc.Auth.Licensing.Validators;
using MrWhoOidc.Auth.MultiTenancy;
using MrWhoOidc.Auth.Persistence;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Services.KeyManagement;
using MrWhoOidc.Auth.Services.Token;
using MrWhoOidc.Auth.Settings;
using MrWhoOidc.Security;

namespace MrWhoOidc.UnitTests.Security;

[TestClass]
[DoNotParallelize]
public sealed class SecurityReviewCryptoFixesTests
{
    [TestMethod]
    public void SecureArray_ZeroSpan_ClearsEntireBufferSafely()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        var sentinel = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };

        SecureArray.Zero(bytes.AsSpan());
        CollectionAssert.AreEqual(new byte[bytes.Length], bytes);
        CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, sentinel);

        var ulongs = new ulong[] { 1UL, 0xDEADBEEFCAFEBABEUL, ulong.MaxValue };
        SecureArray.Zero(ulongs.AsSpan());
        CollectionAssert.AreEqual(new ulong[ulongs.Length], ulongs);

        SecureArray.Zero(Span<byte>.Empty);
    }

    [TestMethod]
    public void Argon2Memory_ClearPasswordAndTailZeroing_ClearSensitiveBuffers()
    {
        var longSecret = Encoding.UTF8.GetBytes("a-very-long-password-secret-that-must-not-linger");
        var shortSecret = Encoding.UTF8.GetBytes("short");
        var salt = Enumerable.Repeat((byte)0x11, 16).ToArray();

        var longConfig = new Argon2Config
        {
            Type = Argon2Type.HybridAddressing,
            Version = Argon2Version.Nineteen,
            TimeCost = 1,
            MemoryCost = 32,
            Lanes = 2,
            Threads = 1,
            Password = longSecret,
            Secret = Encoding.UTF8.GetBytes("long-pepper-secret-value"),
            Salt = salt,
            HashLength = 32,
            ClearPassword = true,
            ClearSecret = true
        };

        using var memory = new Argon2Memory(longConfig, Argon2MemoryPolicy.NoShrink, LockMemoryPolicy.None);
        var encoded = Argon2.Hash(memory);
        Assert.IsTrue(memory.Password.ToArray().All(b => b == 0), "Password must be zeroed after Hash when ClearPassword=true.");
        Assert.IsTrue(memory.Secret.ToArray().All(b => b == 0), "Secret must be zeroed after Hash when ClearSecret=true.");

        var shortConfig = new Argon2Config
        {
            Type = Argon2Type.HybridAddressing,
            Version = Argon2Version.Nineteen,
            TimeCost = 1,
            MemoryCost = 32,
            Lanes = 2,
            Threads = 1,
            Password = shortSecret,
            Salt = salt,
            HashLength = 32,
            ClearPassword = true,
            ClearSecret = true
        };

        memory.Reset(shortConfig);
        Assert.IsTrue(memory.ClearPassword);
        Assert.IsTrue(memory.ClearSecret);

        // Reset with string hash preserves ClearPassword/ClearSecret and forces Threads=1.
        memory.Reset(encoded, new Argon2Password(longSecret));
        Assert.AreEqual(1, memory.Threads);
        Assert.IsTrue(memory.ClearPassword);
        Assert.IsTrue(memory.ClearSecret);

        memory.ClearSensitiveData();
        Assert.IsTrue(memory.Password.ToArray().All(b => b == 0));
        Assert.IsTrue(memory.Salt.ToArray().All(b => b == 0));
        Assert.IsTrue(memory.Hash.ToArray().All(b => b == 0));
    }

    [TestMethod]
    public void Argon2_DecodeString_EnforcesBoundsAndForcesSingleThread()
    {
        var config = new Argon2Config
        {
            Type = Argon2Type.HybridAddressing,
            Version = Argon2Version.Nineteen,
            TimeCost = 1,
            MemoryCost = 32,
            Lanes = 4,
            Threads = 1,
            Password = Encoding.UTF8.GetBytes("pw"),
            Salt = Enumerable.Repeat((byte)0x22, 16).ToArray(),
            HashLength = 32
        };

        using var memory = new Argon2Memory(config, Argon2MemoryPolicy.NoShrink, LockMemoryPolicy.None);
        var encoded = Argon2.Hash(memory);

        memory.DecodeString(encoded);
        Assert.AreEqual(4, memory.Lanes);
        Assert.AreEqual(1, memory.Threads, "DecodeString must force Threads=1 to avoid thread spawning and buffer resizing.");

        Assert.Throws<ArgumentException>(() => memory.DecodeString("$argon2id$v=19$m=99999999999999999999,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Throws<ArgumentException>(() => memory.DecodeString("$argon2id$v=19$m=524288,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Throws<ArgumentException>(() => memory.DecodeString("$argon2id$v=19$m=32,t=999,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Throws<ArgumentException>(() => memory.DecodeString("$argon2id$v=19$m=32,t=1,p=999$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));

        var decodeConfig = new Argon2Config();
        Assert.IsFalse(decodeConfig.DecodeString("$argon2id$v=19$m=524288,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", out _));
        Assert.IsTrue(decodeConfig.DecodeString(encoded, out var decodedHash));
        decodedHash?.Dispose();
        Assert.AreEqual(1, decodeConfig.Threads);

        var hasher = new Argon2PasswordHasher();
        Assert.IsFalse(hasher.Verify("pw", "v2:$argon2id$v=19$m=99999999999999999999,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.IsFalse(hasher.Verify("pw", "v2:$argon2id$v=19$m=524288,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
    }

    [TestMethod]
    public void Argon2_DisposeIsIdempotent_AndMultiThreadedMatchesSingleThreaded()
    {
        var salt = Enumerable.Repeat((byte)0x33, 16).ToArray();
        var password = Encoding.UTF8.GetBytes("mt-test-password");

        var singleCfg = new Argon2Config
        {
            Type = Argon2Type.HybridAddressing,
            Version = Argon2Version.Nineteen,
            TimeCost = 2,
            MemoryCost = 64,
            Lanes = 4,
            Threads = 1,
            Password = password,
            Salt = salt,
            HashLength = 32
        };

        var multiCfg = (Argon2Config)singleCfg.Clone();
        multiCfg.Threads = 2;

        var singleHash = Argon2.Hash(singleCfg);
        var multiHash = Argon2.Hash(multiCfg);
        Assert.AreEqual(singleHash, multiHash);

        using var memory = new Argon2Memory(singleCfg, Argon2MemoryPolicy.NoShrink, LockMemoryPolicy.BestEffort);
        memory.Dispose();
        Assert.IsTrue(memory.IsDisposed);
        memory.Dispose();
        Assert.Throws<ObjectDisposedException>(() => memory.Reset(singleCfg));
    }

    [TestMethod]
    public void Argon2_VerifyV1_RunsWithoutHoldingArgon2GateSlot()
    {
        var salt = Enumerable.Repeat((byte)0x44, 16).ToArray();
        var subkey = KeyDerivation.Pbkdf2("legacy-pass", salt, KeyDerivationPrf.HMACSHA256, 1000, 32);
        var v1Hash = $"v1:1000:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(subkey)}";

        var before = Argon2VerificationGate.AllocatedBufferCount;
        var hasher = new Argon2PasswordHasher();

        Assert.IsTrue(hasher.Verify("legacy-pass", v1Hash));
        Assert.IsFalse(hasher.Verify("wrong-pass", v1Hash));
        Assert.AreEqual(before, Argon2VerificationGate.AllocatedBufferCount, "v1 PBKDF2 verification must not rent an Argon2 buffer.");
    }

    [TestMethod]
    public void Argon2_FixedTimeEquals_HandlesEqualUnequalAndDifferentLength()
    {
        Assert.IsTrue(Argon2.FixedTimeEquals([1, 2, 3], [1, 2, 3]));
        Assert.IsFalse(Argon2.FixedTimeEquals([1, 2, 3], [1, 2, 4]));
        Assert.IsFalse(Argon2.FixedTimeEquals([1, 2], [1, 2, 3]));
    }

    [TestMethod]
    public async Task KeyRotationService_EncryptionKeyRotationWithEs256_UsesRsaOaepAndInvalidatesCachedProvider()
    {
        using var db = TestDataSeeder.CreateInMemoryDb();
        var tenantId = Guid.NewGuid();
        using var rsa = RSA.Create(2048);
        var encJwk = RsaJwk.FromRSA(rsa, Guid.NewGuid().ToString("N"), alg: "RSA-OAEP", includePrivate: true, use: "enc");
        db.SigningKeys.Add(new SigningKey
        {
            Kid = encJwk.Kid,
            Use = "enc",
            Alg = "RSA-OAEP",
            JwkJson = encJwk.ToJson(includePrivate: true),
            CreatedAt = DateTimeOffset.UtcNow - TimeSpan.FromDays(30),
            TenantId = tenantId
        });
        await db.SaveChangesAsync();

        var keyStore = new Mock<IKeyStore>();
        var cachedProvider = new Mock<ICachedKeyProvider>();
        var tenantSettings = new Mock<ITenantSettingsService>();
        tenantSettings.Setup(s => s.GetCurrentTenantSettingsAsync()).ReturnsAsync(new TenantSettings());
        var tenantAccessor = new Mock<ITenantAccessor>();
        tenantAccessor.Setup(a => a.CurrentTenant).Returns(new MrWhoOidc.Auth.MultiTenancy.TenantContext
        {
            TenantId = tenantId,
            Slug = "t1",
            Name = "Tenant 1",
            IssuerUri = "https://idp.example.com/t/t1"
        });

        var svc = new KeyRotationService(
            db,
            Options.Create(new KeyRotationOptions
            {
                Enabled = true,
                SigningAlgorithm = "ES256",
                RsaKeySizeBits = 2048,
                RotationInterval = TimeSpan.FromDays(7),
                Overlap = TimeSpan.FromDays(1)
            }),
            Options.Create(new AuthOptions()),
            tenantSettings.Object,
            new TokenLifetimeResolver(),
            keyStore.Object,
            tenantAccessor.Object,
            NullLogger<KeyRotationService>.Instance,
            cachedKeyProvider: cachedProvider.Object);

        await svc.EnsureInitializedAsync();

        var newest = db.SigningKeys.Where(k => k.Use == "enc").OrderByDescending(k => k.CreatedAt).First();
        Assert.AreEqual("RSA-OAEP", newest.Alg);
        var jwk = new JsonWebKey(newest.JwkJson);
        Assert.AreEqual("enc", jwk.Use);
        Assert.AreEqual("RSA-OAEP", jwk.Alg);
        Assert.AreEqual("RSA", jwk.Kty);
        cachedProvider.Verify(p => p.InvalidateCache(), Times.AtLeastOnce);
    }

    [TestMethod]
    public async Task JwtService_UnknownAlgorithm_ThrowsNotSupportedException()
    {
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk.FromRSA(rsa, "bad-alg-kid", alg: "none", includePrivate: true, use: "sig");
        var badKey = new JsonWebKey(jwk.ToJson(includePrivate: true));
        var provider = new Mock<ICachedKeyProvider>();
        provider.Setup(p => p.GetActiveSigningKeyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(badKey);
        var svc = new JwtService(provider.Object);

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() =>
            svc.CreateJwtAsync("https://idp.example.com", "api", [new Claim("sub", "u1")], DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [TestMethod]
    public async Task CachingEntitlementsProvider_EscapesDelimiterToAvoidCacheCollisions()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new Mock<ILicensingEntitlementsClient>();
        client.Setup(c => c.ResolveEffectiveEntitlementsAsync(It.IsAny<EffectiveEntitlementsRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EffectiveEntitlementsRequest req, string _, CancellationToken _) => new EffectiveEntitlementsResponse
            {
                Entitlements = req.Products.ToDictionary(
                    p => p,
                    _ => new Entitlement
                    {
                        Tier = req.Subject.Id == "a:b" ? 2 : 0,
                        Source = req.Subject.Id == "a:b" ? "tenant" : "none",
                        LicenseId = req.Subject.Id == "a:b" ? "lic-1" : "lic-2",
                        Status = req.Subject.Id == "a:b" ? "active" : "inactive"
                    })
            });

        var options = Options.Create(new LicensingIntegrationOptions { Enabled = true, CacheTtlMinutes = 5 });
        var provider = new CachingEntitlementsProvider(cache, client.Object, options, NullLogger<CachingEntitlementsProvider>.Instance);

        var r1 = await provider.GetEffectiveEntitlementsAsync("a:b", "c", ["prod"], "https://idp.example.com");
        var r2 = await provider.GetEffectiveEntitlementsAsync("a", "b:c", ["prod"], "https://idp.example.com");

        Assert.AreEqual("active", r1["prod"].Status);
        Assert.AreEqual("inactive", r2["prod"].Status);
        client.Verify(c => c.ResolveEffectiveEntitlementsAsync(It.IsAny<EffectiveEntitlementsRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    public async Task LicenseService_InvalidatesEffectiveCacheAndRechecksExpiryOnCacheHit()
    {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var timeProvider = new MutableTimeProvider(now);
        var tenantId = Guid.NewGuid();
        var repo = new FakeLicenseRepository();
        var validator = new FakeLicenseValidator();

        var platformLicense = MakeLicense("enterprise", LicenseScope.Platform, null, now.AddHours(-1), now.AddMinutes(30));
        repo.SetActive(new License { Id = Guid.NewGuid(), LicenseKey = "plat-1", Tier = "enterprise", ValidFrom = platformLicense.ValidFrom, ValidUntil = platformLicense.ValidUntil, IsActive = true }, null);
        validator.Parsed["plat-1"] = platformLicense;
        validator.Business = LicenseValidationResult.Success(platformLicense);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var multiTenancy = new Mock<IMultiTenancyStateProvider>();
        multiTenancy.SetupGet(m => m.IsEnabled).Returns(true);
        var modeProvider = new Mock<ITenantLicenseModeProvider>();
        modeProvider.Setup(m => m.GetLicenseModeAsync(tenantId, It.IsAny<CancellationToken>())).ReturnsAsync(TenantLicenseMode.InheritPlatform);

        var svc = new LicenseService(
            repo,
            validator,
            cache,
            Options.Create(new LicensingOptions { DefaultTier = "", CacheExpirationMinutes = 60, StrictValidation = true }),
            NullLogger<LicenseService>.Instance,
            timeProvider,
            multiTenancy.Object,
            tenantLicenseModeProvider: modeProvider.Object);

        var first = await svc.GetEffectiveLicenseAsync(tenantId);
        Assert.IsNotNull(first);
        Assert.IsTrue(cache.TryGetValue($"effective-license:{tenantId}", out _));

        // Revoking platform license invalidates effective-license:{tenantId}.
        Assert.IsTrue(await svc.RevokeLicenseAsync("test", null));
        Assert.IsFalse(cache.TryGetValue($"effective-license:{tenantId}", out _));

        // Re-install and advance clock past ValidUntil: cached entry must not be returned.
        var install = await svc.InstallLicenseAsync("plat-1", null);
        Assert.IsTrue(install.IsValid);
        var second = await svc.GetEffectiveLicenseAsync(tenantId);
        Assert.IsNotNull(second);
        timeProvider.UtcNow = now.AddMinutes(31);
        validator.Business = LicenseValidationResult.Expired();
        var afterExpiry = await svc.GetEffectiveLicenseAsync(tenantId);
        Assert.IsNull(afterExpiry);
    }

    [TestMethod]
    public async Task LicenseService_RejectsUnboundTenantLicense()
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new FakeLicenseRepository();
        var validator = new FakeLicenseValidator();
        var unbound = MakeLicense("professional", LicenseScope.Tenant, licensedTenantId: null, now.AddHours(-1), now.AddDays(30));
        validator.Signature = LicenseValidationResult.Success(unbound);
        validator.Business = LicenseValidationResult.Success(unbound);

        var svc = new LicenseService(
            repo,
            validator,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new LicensingOptions()),
            NullLogger<LicenseService>.Instance);

        var result = await svc.InstallLicenseAsync("unbound-key", Guid.NewGuid());
        Assert.IsFalse(result.IsValid);
        Assert.AreEqual("tenant_mismatch", result.ErrorCode);
    }

    [TestMethod]
    public async Task LicenseValidator_EnforcesSublicenseTierDefaultLimitsAndIssuerMatching()
    {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var timeProvider = new MutableTimeProvider(now);

        var validator = new LicenseValidator(
            Options.Create(new LicensingOptions { PlatformIssuer = "https://idp.example.com:8443/t/a" }),
            NullLogger<LicenseValidator>.Instance,
            timeProvider);

        // Empty AllowedIssuers rejected for non-community when PlatformIssuer configured.
        var noIssuers = MakeLicense("enterprise", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), allowedIssuers: new HashSet<string>());
        Assert.AreEqual("invalid_issuer", (await validator.ValidateBusinessRulesAsync(noIssuers)).ErrorCode);

        // Port mismatch rejected.
        var wrongPort = MakeLicense("enterprise", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), allowedIssuers: new HashSet<string> { "https://idp.example.com/t/a" });
        Assert.AreEqual("invalid_issuer", (await validator.ValidateBusinessRulesAsync(wrongPort)).ErrorCode);

        // Path mismatch rejected.
        var wrongPath = MakeLicense("enterprise", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), allowedIssuers: new HashSet<string> { "https://idp.example.com:8443/t/b" });
        Assert.AreEqual("invalid_issuer", (await validator.ValidateBusinessRulesAsync(wrongPath)).ErrorCode);

        // Exact scheme/host/port/path match (ignoring trailing slash) accepted.
        var matching = MakeLicense("enterprise", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), allowedIssuers: new HashSet<string> { "https://idp.example.com:8443/t/a/" });
        Assert.IsTrue((await validator.ValidateBusinessRulesAsync(matching)).IsValid);

        // Tier cap enforced on sublicenses.
        var proPlatform = MakeLicense("professional", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), limits: new Dictionary<string, long> { ["users"] = 100 });
        var entSub = MakeLicense("enterprise", LicenseScope.Tenant, Guid.NewGuid(), now.AddHours(-1), now.AddDays(10), limits: new Dictionary<string, long> { ["users"] = 50 });
        Assert.AreEqual("sublicense_tier_exceeds_platform", (await validator.ValidateSublicenseAsync(entSub, proPlatform)).ErrorCode);

        // Omitted limit whose tier default (10,000) exceeds platform explicit limit (100) rejected.
        var proSubOmitted = MakeLicense("professional", LicenseScope.Tenant, Guid.NewGuid(), now.AddHours(-1), now.AddDays(10), limits: new Dictionary<string, long>());
        Assert.AreEqual("sublicense_limit_exceeds_platform", (await validator.ValidateSublicenseAsync(proSubOmitted, proPlatform)).ErrorCode);

        // Explicit limit exceeding platform's finite default (community default users=100) rejected.
        var commPlatform = MakeLicense("community", LicenseScope.Platform, null, now.AddHours(-1), now.AddDays(30), limits: new Dictionary<string, long>());
        var commSubOver = MakeLicense("community", LicenseScope.Tenant, Guid.NewGuid(), now.AddHours(-1), now.AddDays(10), limits: new Dictionary<string, long> { ["users"] = 500 });
        Assert.AreEqual("sublicense_limit_exceeds_platform", (await validator.ValidateSublicenseAsync(commSubOver, commPlatform)).ErrorCode);

        // Repeated signature validation with the same PEM public key must not fail due to disposed cached SignatureProviders.
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pemValidator = new LicenseValidator(
            Options.Create(new LicensingOptions { PublicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem(), UseEmbeddedPublicKeyFallback = false }),
            NullLogger<LicenseValidator>.Instance);
        var creds = new SigningCredentials(new ECDsaSecurityKey(ecdsa) { KeyId = "licensing-key" }, SecurityAlgorithms.EcdsaSha256);
        var token = new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
        {
            Issuer = "MrWhoOidc-KeyGen",
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = creds,
            Claims = new Dictionary<string, object> { ["tier"] = "community", ["license_scope"] = "platform", ["jti"] = Guid.NewGuid().ToString() }
        });
        Assert.IsTrue((await pemValidator.ValidateSignatureAsync(token)).IsValid);
        Assert.IsTrue((await pemValidator.ValidateSignatureAsync(token)).IsValid);
        Assert.IsNotNull(await pemValidator.ParseLicenseAsync(token));
    }

    [TestMethod]
    public async Task DPoPProofGenerator_EmitsPublicOnlyValidJsonAndRejectsPrivateJwk()
    {
        using var store = new EphemeralDpopKeyStore(TimeSpan.FromMinutes(10));
        var material = await store.GetCurrentKeyAsync();

        using (var doc = JsonDocument.Parse(material.JwkJson))
        {
            Assert.IsFalse(doc.RootElement.TryGetProperty("d", out _), "DPoP JWK JSON must not include private member 'd'.");
            Assert.AreEqual("EC", doc.RootElement.GetProperty("kty").GetString());
        }

        var generator = new JwtDpopProofGenerator(store);
        var endpoint = "https://op.example.com/token";
        var proof = await generator.CreateProofAsync(new DPoPProofRequest("POST", new Uri(endpoint)));

        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Headers["DPoP"] = proof;
        var validated = await new DPoPValidator(NullLogger<DPoPValidator>.Instance).ValidateForEndpointAsync(http, endpoint);
        Assert.IsTrue(validated.Ok, validated.Error);

        // Custom keystore returning private member 'd' must be rejected by generator.
        var leakyStore = new Mock<IDPoPKeyStore>();
        leakyStore.Setup(s => s.GetCurrentKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(material with { JwkJson = "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"AA\",\"y\":\"AA\",\"d\":\"AA\"}" });
        var leakyGenerator = new JwtDpopProofGenerator(leakyStore.Object);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await leakyGenerator.CreateProofAsync(new DPoPProofRequest("POST", new Uri(endpoint))));
    }

    [TestMethod]
    public async Task DPoPValidator_RejectsNonCanonicalBase64UrlAndAcceptsStringJwk()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(false);
        var x = Base64UrlEncoder.Encode(p.Q.X);
        var y = Base64UrlEncoder.Encode(p.Q.Y);
        var endpoint = "https://op.example.com/token";

        // Non-canonical base64url (padding '=' or standard base64 chars) rejected.
        var badJwk = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = x + "=", ["y"] = y };
        var badResult = await ValidateDPoPAsync(new ECDsaSecurityKey(ec), badJwk, endpoint);
        Assert.IsFalse(badResult.Ok);

        // String-serialized jwk header parsed and disposed cleanly.
        var goodJwkJson = JsonSerializer.Serialize(new { kty = "EC", crv = "P-256", x, y });
        var header = new JwtHeader(new SigningCredentials(new ECDsaSecurityKey(ec), SecurityAlgorithms.EcdsaSha256))
        {
            ["typ"] = "dpop+jwt",
            ["jwk"] = goodJwkJson
        };
        var payload = new JwtPayload(null, null,
        [
            new Claim("jti", Guid.NewGuid().ToString()),
            new Claim("htm", "POST"),
            new Claim("htu", endpoint),
            new Claim(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
        ], null, null);
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Headers["DPoP"] = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload));
        var okResult = await new DPoPValidator(NullLogger<DPoPValidator>.Instance).ValidateForEndpointAsync(http, endpoint);
        Assert.IsTrue(okResult.Ok, okResult.Error);
    }

    private static async Task<DPoPValidationResult> ValidateDPoPAsync(SecurityKey key, Dictionary<string, object> jwk, string endpoint)
    {
        var header = new JwtHeader(new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256))
        {
            ["typ"] = "dpop+jwt",
            ["jwk"] = jwk
        };
        var payload = new JwtPayload(null, null,
        [
            new Claim("jti", Guid.NewGuid().ToString()),
            new Claim("htm", "POST"),
            new Claim("htu", endpoint),
            new Claim(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
        ], null, null);
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Headers["DPoP"] = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload));
        return await new DPoPValidator(NullLogger<DPoPValidator>.Instance).ValidateForEndpointAsync(http, endpoint);
    }

    private static LicenseInfo MakeLicense(
        string tier,
        LicenseScope scope,
        Guid? licensedTenantId,
        DateTimeOffset validFrom,
        DateTimeOffset validUntil,
        IReadOnlyDictionary<string, long>? limits = null,
        IReadOnlySet<string>? allowedIssuers = null) => new(
            Tier: tier,
            OrganizationName: "Test Org",
            ValidFrom: validFrom,
            ValidUntil: validUntil,
            EnabledFeatures: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Limits: limits ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
            IsExpired: false,
            IsValid: true,
            Scope: scope,
            IssuedTo: "test",
            LicensedTenantId: licensedTenantId,
            LicensedTenantSlug: null,
            DefaultTenantFeatures: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasExplicitScopeClaim: true,
            AllowedIssuers: allowedIssuers ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class FakeLicenseRepository : ILicenseRepository
    {
        private License? _platform;
        private readonly Dictionary<Guid, License?> _tenants = new();

        public void SetActive(License? license, Guid? tenantId)
        {
            if (tenantId is null) _platform = license;
            else _tenants[tenantId.Value] = license;
        }

        public Task<License?> GetActiveLicenseAsync(Guid? tenantId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(tenantId is null ? _platform : _tenants.GetValueOrDefault(tenantId.Value));

        public Task<License> CreateLicenseAsync(License license, CancellationToken cancellationToken = default)
        {
            SetActive(license, license.TenantId);
            return Task.FromResult(license);
        }

        public Task<License> UpdateLicenseAsync(License license, CancellationToken cancellationToken = default)
        {
            SetActive(license, license.TenantId);
            return Task.FromResult(license);
        }

        public Task<bool> DeactivateLicenseAsync(Guid? tenantId, string reason, Guid? deactivatedBy = null, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<PagedResult<LicenseHistoryEntry>> GetLicenseHistoryAsync(Guid? tenantId = null, int page = 1, int pageSize = 20, string? actionFilter = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new PagedResult<LicenseHistoryEntry>([], 0, page, pageSize));

        public Task<LicenseHistoryEntry> AddHistoryEntryAsync(LicenseHistoryEntry historyEntry, CancellationToken cancellationToken = default)
            => Task.FromResult(historyEntry);
    }

    private sealed class FakeLicenseValidator : ILicenseValidator
    {
        public Dictionary<string, LicenseInfo> Parsed { get; } = new();
        public LicenseValidationResult? Signature { get; set; }
        public LicenseValidationResult? Business { get; set; }

        public Task<LicenseValidationResult> ValidateSignatureAsync(string licenseKey, CancellationToken cancellationToken = default)
            => Task.FromResult(Signature ?? (Parsed.TryGetValue(licenseKey, out var info) ? LicenseValidationResult.Success(info) : LicenseValidationResult.InvalidFormat()));

        public Task<LicenseInfo?> ParseLicenseAsync(string licenseKey, CancellationToken cancellationToken = default)
            => Task.FromResult(Parsed.GetValueOrDefault(licenseKey));

        public Task<LicenseValidationResult> ValidateBusinessRulesAsync(LicenseInfo licenseInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(Business ?? LicenseValidationResult.Success(licenseInfo));

        public Task<LicenseValidationResult> ValidateSublicenseAsync(LicenseInfo sublicense, LicenseInfo parentLicense, CancellationToken cancellationToken = default)
            => Task.FromResult(LicenseValidationResult.Success(sublicense));
    }
}
