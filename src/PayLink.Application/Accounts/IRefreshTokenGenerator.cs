namespace PayLink.Application.Accounts;

/// <summary>
/// Generates opaque high-entropy refresh tokens and computes their deterministic lookup hashes.
/// </summary>
public interface IRefreshTokenGenerator
{
    GeneratedRefreshToken Generate();
    string Hash(string rawRefreshToken);
}

public sealed record GeneratedRefreshToken(
    string Token,
    string Hash);
