using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

/// <summary>
/// Issues short-lived signed access tokens for authenticated sessions.
/// </summary>
public interface IAccessTokenIssuer
{
    IssuedAccessToken Issue(AccessTokenDescriptor descriptor);
}

public sealed record AccessTokenDescriptor(
    Guid UserId,
    Guid SessionFamilyId,
    AccountRole Role,
    KycTier KycTier,
    DateTimeOffset IssuedAt);

public sealed record IssuedAccessToken(
    string Token,
    DateTimeOffset ExpiresAt);
