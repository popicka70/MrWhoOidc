using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MrWhoOidc.Cli.Commands;
using MrWhoOidc.Cli.Configuration;
using MrWhoOidc.Cli.Mcp;
using MrWhoOidc.Cli.Services;

namespace MrWhoOidc.UnitTests.Security;

[TestClass]
[DoNotParallelize]
public sealed class SecurityReviewCliFixesTests
{
    private string? _originalConfigDir;
    private string _tempConfigDir = string.Empty;

    [TestInitialize]
    public void TestInitialize()
    {
        _originalConfigDir = Environment.GetEnvironmentVariable("MRWHOOIDC_CONFIG_DIR");
        _tempConfigDir = Path.Combine(Path.GetTempPath(), $"mrwho-cli-sec-tests-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("MRWHOOIDC_CONFIG_DIR", _tempConfigDir);
    }

    [TestCleanup]
    public void TestCleanup()
    {
        Environment.SetEnvironmentVariable("MRWHOOIDC_CONFIG_DIR", _originalConfigDir);
        if (Directory.Exists(_tempConfigDir))
        {
            Directory.Delete(_tempConfigDir, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("../../users")]
    [DataRow("not-a-guid")]
    [DataRow("00000000-0000-0000-0000-000000000001/secrets")]
    [DataRow("00000000-0000-0000-0000-000000000001?mode=full")]
    public async Task ClientGet_RejectsNonGuidId_BeforeNetworkCall(string badId)
    {
        var registry = new McpToolRegistry();
        var args = new Dictionary<string, JsonElement>
        {
            ["id"] = JsonSerializer.SerializeToElement(badId)
        };

        var result = await registry.ExecuteToolAsync("client_get", args, CancellationToken.None);
        var text = JsonSerializer.Serialize(result);

        StringAssert.Contains(text, "ERROR");
        StringAssert.Contains(text, "GUID");
    }

    [TestMethod]
    public async Task RedactSecretsToFile_RedactsClientSecretHashesAndSecrets()
    {
        var response = JsonSerializer.SerializeToElement(new
        {
            id = "client-1",
            clientSecret = "plain-secret",
            clientSecretHash = "$argon2id$fakehash",
            nested = new { secretHash = "$argon2id$nestedhash" }
        });

        var (redacted, secretFile) = await McpToolRegistry.RedactSecretsToFileAsync(
            response,
            ["initialSecret", "secret", "secretValue", "clientSecret", "clientSecretHash", "secretHash"],
            "client-test",
            CancellationToken.None);

        var redactedJson = redacted!.ToJsonString();
        Assert.IsFalse(redactedJson.Contains("plain-secret", StringComparison.Ordinal));
        Assert.IsFalse(redactedJson.Contains("$argon2id$fakehash", StringComparison.Ordinal));
        Assert.IsFalse(redactedJson.Contains("$argon2id$nestedhash", StringComparison.Ordinal));
        Assert.IsNotNull(secretFile);
    }

    [TestMethod]
    public void CreateAuthenticatedHttpClient_RefusesPlainNonLoopbackHttp()
    {
        var profile = new ProfileConfig
        {
            ServerUrl = "http://internal.example.com/t/default",
            AccessToken = "token-123"
        };
        var connection = new AuthenticatedConnection("insecure", profile.ServerUrl, profile);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => CliServerConnection.CreateAuthenticatedHttpClient(connection, "token-123"));
    }

    [TestMethod]
    public void CreateHttpHandler_DisablesAutoRedirect()
    {
        using var handler = CliServerConnection.CreateHttpHandler("https://idp.example.com/t/default");

        Assert.IsFalse(handler.AllowAutoRedirect);
    }

    [TestMethod]
    public async Task FetchDiscoveryAsync_RefusesCrossOriginRevocationEndpoint()
    {
        var json = """
            {
              "issuer": "https://idp.example.com/t/a",
              "token_endpoint": "https://idp.example.com/t/a/token",
              "device_authorization_endpoint": "https://idp.example.com/t/a/device/authorize",
              "revocation_endpoint": "https://attacker.example/revoke"
            }
            """;
        using var http = new HttpClient(new StaticJsonHandler(json));

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => CliServerConnection.FetchDiscoveryAsync(http, "https://idp.example.com/t/a"));

        StringAssert.Contains(ex.Message, "revocation_endpoint");
    }

    [TestMethod]
    public async Task ServerDiscovery_RefusesUnsavedHttpsOrigin()
    {
        var registry = new McpToolRegistry();
        var args = new Dictionary<string, JsonElement>
        {
            ["server"] = JsonSerializer.SerializeToElement("https://internal.example.com/t/default")
        };

        var result = await registry.ExecuteToolAsync("server_discovery", args, CancellationToken.None);
        var text = JsonSerializer.Serialize(result);

        StringAssert.Contains(text, "ERROR");
        StringAssert.Contains(text, "saved CLI profile");
    }

    [TestMethod]
    [DataRow("https://idp.example.com/api/secret#")]
    [DataRow("https://idp.example.com/api/secret#frag")]
    [DataRow("https://idp.example.com/t/default?foo=bar")]
    [DataRow("https://user:pass@idp.example.com/t/default")]
    public void BuildDiscoveryUri_RejectsFragmentQueryAndUserInfo(string url)
    {
        Assert.ThrowsExactly<InvalidOperationException>(
            () => CliServerConnection.BuildDiscoveryUri(url, ["https://idp.example.com/t/default"]));
    }

    [TestMethod]
    public void BuildDiscoveryUri_AllowsSavedOrigin_AndAppendsWellKnownPath()
    {
        var uri = CliServerConnection.BuildDiscoveryUri(
            "https://idp.example.com/t/other/",
            ["https://idp.example.com/t/default"]);

        Assert.AreEqual("https://idp.example.com/t/other/.well-known/openid-configuration", uri.ToString());
    }

    [TestMethod]
    [DataRow("https://idp.example.com/t/default", "https://idp.example.com/device?user_code=ABCD", true)]
    [DataRow("http://localhost:5000/t/default", "http://localhost:5000/device?user_code=ABCD", true)]
    [DataRow("https://idp.example.com/t/default", "http://idp.example.com/device?user_code=ABCD", false)]
    [DataRow("https://idp.example.com/t/default", "https://evil.example/device?user_code=ABCD", false)]
    [DataRow("https://idp.example.com/t/default", "javascript:alert(1)", false)]
    [DataRow("https://idp.example.com/t/default", "file:///etc/passwd", false)]
    [DataRow("https://idp.example.com/t/default", "https://user:pass@idp.example.com/device", false)]
    public void IsSafeVerificationUri_ValidatesSchemeOriginAndUserInfo(string server, string candidate, bool expected)
    {
        Assert.AreEqual(expected, LoginCommand.IsSafeVerificationUri(server, candidate));
    }

    [TestMethod]
    public void SetupGuide_DoesNotRecommendCurlInsecureFlag()
    {
        var guide = SetupCommand.GetGuideText();

        Assert.IsFalse(guide.Contains("curl -k", StringComparison.OrdinalIgnoreCase), "Setup guide must not include 'curl -k'.");
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
