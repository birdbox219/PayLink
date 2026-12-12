using System.Globalization;
using System.Security.Cryptography;
using PayLink.Application.Accounts;

namespace PayLink.Infrastructure.Accounts;

/// <summary>
/// Salted adaptive PBKDF2-HMAC-SHA256 password hasher.
/// </summary>
public sealed class PasswordHasher : IPasswordHasher
{
    public const int DefaultIterations = 210_000;
    public const int MinimumIterations = 100_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const string AlgorithmId = "pbkdf2-sha256";

    private readonly int iterations;

    public PasswordHasher() : this(DefaultIterations)
    {
    }

    public PasswordHasher(int iterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinimumIterations);
        this.iterations = iterations;
    }

    public string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashSize);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"${AlgorithmId}$i={iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public bool Verify(string password, string passwordHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(passwordHash))
        {
            return false;
        }

        // Format: $pbkdf2-sha256$i=<iterations>$<base64-salt>$<base64-hash>
        var parts = passwordHash.Split('$');
        if (parts.Length != 5
            || parts[0].Length != 0
            || !string.Equals(parts[1], AlgorithmId, StringComparison.Ordinal)
            || !parts[2].StartsWith("i=", StringComparison.Ordinal)
            || !int.TryParse(parts[2].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedIterations)
            || parsedIterations < MinimumIterations)
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[3]);
            expectedHash = Convert.FromBase64String(parts[4]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length < SaltSize || expectedHash.Length != HashSize)
        {
            return false;
        }

        var actualHash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            parsedIterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }
}
