using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;

namespace MrWhoOidc.Security;

public sealed record DPoPProofRequest(string HttpMethod, Uri Uri, string? AccessToken = null, string? Nonce = null);

public interface IDPoPProofGenerator
{
    ValueTask<string> CreateProofAsync(DPoPProofRequest request, CancellationToken cancellationToken = default);
}

public interface IDPoPKeyStore
{
    ValueTask<DPoPKeyMaterial> GetCurrentKeyAsync(CancellationToken cancellationToken = default);
}

public sealed record DPoPKeyMaterial(SecurityKey Key, JsonWebKey JsonWebKey, string JwkJson, DateTimeOffset ExpiresAt);

public sealed class EphemeralDpopKeyStore : IDPoPKeyStore, IDisposable
{
    private readonly TimeSpan _rotationInterval;
    private DPoPKeyMaterial? _current;
    private readonly object _lock = new();

    public EphemeralDpopKeyStore() : this(TimeSpan.FromHours(1)) { }

    public EphemeralDpopKeyStore(TimeSpan rotationInterval)
    {
        if (rotationInterval < TimeSpan.FromMinutes(5))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationInterval), "Rotation interval must be at least five minutes.");
        }
        _rotationInterval = rotationInterval;
    }

    public ValueTask<DPoPKeyMaterial> GetCurrentKeyAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_current is null || _current.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                var previous = _current;
                _current = CreateKey();
                DisposeKeyMaterial(previous);
            }
            return ValueTask.FromResult(_current!);
        }
    }

    private DPoPKeyMaterial CreateKey()
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var kid = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));
            var securityKey = new ECDsaSecurityKey(ecdsa)
            {
                KeyId = kid
            };

            // Export public-only parameters so private key material ('d') is never serialized into the JWK header.
            var publicParameters = ecdsa.ExportParameters(includePrivateParameters: false);
            var x = Base64UrlEncoder.Encode(publicParameters.Q.X);
            var y = Base64UrlEncoder.Encode(publicParameters.Q.Y);
            var jwk = new JsonWebKey
            {
                Kty = JsonWebAlgorithmsKeyTypes.EllipticCurve,
                Crv = JsonWebKeyECTypes.P256,
                X = x,
                Y = y,
                KeyId = kid,
                Alg = SecurityAlgorithms.EcdsaSha256,
                Use = JsonWebKeyUseNames.Sig
            };

            var jwkJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["kty"] = jwk.Kty,
                ["crv"] = jwk.Crv,
                ["x"] = x,
                ["y"] = y,
                ["kid"] = kid,
                ["alg"] = jwk.Alg,
                ["use"] = jwk.Use
            });

            return new DPoPKeyMaterial(securityKey, jwk, jwkJson, DateTimeOffset.UtcNow.Add(_rotationInterval));
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            DisposeKeyMaterial(_current);
            _current = null;
        }
    }

    private static void DisposeKeyMaterial(DPoPKeyMaterial? material)
    {
        if (material?.Key is ECDsaSecurityKey ecdsaKey)
        {
            ecdsaKey.ECDsa?.Dispose();
        }
        else if (material?.Key is RsaSecurityKey rsaKey)
        {
            rsaKey.Rsa?.Dispose();
        }
    }
}

public sealed class JwtDpopProofGenerator : IDPoPProofGenerator
{
    private readonly IDPoPKeyStore _keyStore;

    public JwtDpopProofGenerator(IDPoPKeyStore keyStore)
    {
        _keyStore = keyStore;
    }

    public async ValueTask<string> CreateProofAsync(DPoPProofRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Uri);

        var keyMaterial = await _keyStore.GetCurrentKeyAsync(cancellationToken).ConfigureAwait(false);
        var credentials = new SigningCredentials(keyMaterial.Key, keyMaterial.Key is ECDsaSecurityKey ? SecurityAlgorithms.EcdsaSha256 : SecurityAlgorithms.RsaSha256);

        var now = DateTimeOffset.UtcNow;
        var payload = new JwtPayload
        {
            {"htm", request.HttpMethod.ToUpperInvariant()},
            {"htu", request.Uri.ToString()},
            {"iat", now.ToUnixTimeSeconds()},
            {"jti", Guid.NewGuid().ToString("N")}
        };

        if (!string.IsNullOrEmpty(request.AccessToken))
        {
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(request.AccessToken));
            payload["ath"] = Base64UrlEncoder.Encode(hash);
        }

        if (!string.IsNullOrEmpty(request.Nonce))
        {
            payload["nonce"] = request.Nonce;
        }

        using var jwkDocument = JsonDocument.Parse(keyMaterial.JwkJson);
        foreach (var privateMember in new[] { "d", "p", "q", "dp", "dq", "qi", "oth", "k" })
        {
            if (jwkDocument.RootElement.TryGetProperty(privateMember, out _))
            {
                throw new InvalidOperationException($"DPoP JWK must not contain private member '{privateMember}'.");
            }
        }
        var header = new JwtHeader(credentials);
        header["typ"] = "dpop+jwt";
        header["jwk"] = jwkDocument.RootElement.Clone();

        var token = new JwtSecurityToken(header, payload);
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(token);
    }
}
