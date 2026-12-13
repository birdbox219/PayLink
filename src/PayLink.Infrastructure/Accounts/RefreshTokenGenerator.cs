using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using PayLink.Application.Accounts;

namespace PayLink.Infrastructure.Accounts;

/// <summary>
/// Generates 256-bit cryptographically random opaque refresh tokens and SHA-256 hex digests.
/// </summary>
public sealed class RefreshTokenGenerator : IRefreshTokenGenerator
{
    private const int TokenByteLength = 32;

    public GeneratedRefreshToken Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(TokenByteLength);
        var token = Base64Url.EncodeToString(bytes);
        return new GeneratedRefreshToken(token, Hash(token));
    }

    public string Hash(string rawRefreshToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawRefreshToken);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawRefreshToken));
        return Convert.ToHexStringLower(digest);
    }
}
