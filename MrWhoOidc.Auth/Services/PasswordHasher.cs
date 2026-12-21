using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.Extensions.Logging;
using Isopoh.Cryptography.Argon2;

namespace MrWhoOidc.Auth.Services;

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string password, string hash);
}

internal sealed class Argon2PasswordHasher(ILogger<Argon2PasswordHasher>? logger = null) : IPasswordHasher
{
    private const int SaltSize = 128 / 8; // 16 bytes
    private const int HashSize = 256 / 8; // 32 bytes

    public string Hash(string password)
        => Argon2VerificationGate.Hash(logger, "password_hash", memory => HashCore(password, memory));

    private static string HashCore(string password, Argon2Memory memory)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var config = new Argon2Config
            {
                Type = Argon2Type.HybridAddressing,
                Version = Argon2Version.Nineteen,
                TimeCost = 4,
                MemoryCost = 131072,
                Lanes = 4,
                Threads = 1,
                Password = passwordBytes,
                Salt = RandomNumberGenerator.GetBytes(SaltSize),
                HashLength = HashSize,
                ClearPassword = true,
                ClearSecret = true
            };

            // Reuses the rented buffer (reset with this request's inputs) instead of
            // allocating a fresh 128 MiB working area per hash.
            memory.Reset(config);
            return $"v2:{Argon2.Hash(memory)}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    public bool Verify(string password, string hash)
    {
        if (string.IsNullOrEmpty(hash)) return false;

        var idx = hash.IndexOf(':');
        if (idx < 0) return false;

        var version = hash[..idx];
        var rest = hash[(idx + 1)..];

        if (version == "v1")
        {
            // Legacy PBKDF2 does not use Argon2Memory; avoid holding a 128 MiB Argon2 pool slot.
            return VerifyV1(password, rest);
        }

        if (version == "v2")
        {
            return Argon2VerificationGate.TryVerify(
                logger,
                "password_verify",
                memory => VerifyV2(password, rest, memory));
        }

        return false;
    }

    private static bool VerifyV2(string password, string encodedHash, Argon2Memory memory)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        byte[]? expectedHash = null;
        try
        {
            // Load the stored hash's parameters and the candidate password into the rented
            // buffer once (avoiding Argon2.Verify's duplicate Reset), then hash and compare in fixed time.
            memory.Reset(encodedHash, new Argon2Password(passwordBytes));
            expectedHash = memory.Hash.ToArray();
            using var hasher = new Argon2(memory);
            var actualHash = hasher.Hash();
            return Argon2.FixedTimeEquals(expectedHash, actualHash);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            // Malformed/unparseable stored hash -> treat as non-matching.
            // Unexpected exceptions (e.g. OutOfMemoryException) are allowed to propagate.
            return false;
        }
        finally
        {
            if (expectedHash is not null)
            {
                CryptographicOperations.ZeroMemory(expectedHash);
            }
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>
    /// Upper bound for the iteration count of a legacy PBKDF2 hash. The stored value used to be trusted
    /// verbatim, so a corrupted or tampered row could turn a login into a CPU bomb.
    /// </summary>
    private const int MaxLegacyIterations = 1_000_000;

    /// <summary>Upper bound for the salt of a legacy PBKDF2 hash (16 bytes is what was used).</summary>
    private const int MaxLegacySaltBytes = 64;

    private static bool VerifyV1(string password, string rest)
    {
        var parts = rest.Split(':');
        if (parts.Length != 3) return false;

        if (!int.TryParse(parts[0], out var iterations)) return false;
        if (iterations < 1 || iterations > MaxLegacyIterations) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            if (salt.Length == 0 || salt.Length > MaxLegacySaltBytes) return false;

            var storedSubkey = Convert.FromBase64String(parts[2]);
            if (storedSubkey.Length != HashSize) return false;

            var actualSubkey = KeyDerivation.Pbkdf2(
                password,
                salt,
                KeyDerivationPrf.HMACSHA256,
                iterations,
                HashSize);

            return CryptographicOperations.FixedTimeEquals(actualSubkey, storedSubkey);
        }
        catch (FormatException)
        {
            // Stored salt/subkey was not valid Base64 -> treat as non-matching.
            return false;
        }
    }
}
