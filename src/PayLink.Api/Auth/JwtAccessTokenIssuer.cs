using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using PayLink.Application.Accounts;

namespace PayLink.Api.Auth;

/// <summary>
/// Issues short-lived HS256 JWT access tokens aligned with the API's JwtBearer configuration.
/// </summary>
public sealed class JwtAccessTokenIssuer(IConfiguration configuration) : IAccessTokenIssuer
{
    public const int DefaultAccessTokenMinutes = 15;
    private static readonly JwtSecurityTokenHandler TokenHandler = new();

    public IssuedAccessToken Issue(AccessTokenDescriptor descriptor)
    {
        var authentication = configuration.GetSection("Authentication");
        var issuer = authentication["Issuer"];
        var audience = authentication["Audience"];
        var signingKey = authentication["SigningKey"];

        if (string.IsNullOrWhiteSpace(issuer)
            || string.IsNullOrWhiteSpace(audience)
            || string.IsNullOrWhiteSpace(signingKey))
        {
            throw new InvalidOperationException(
                "Authentication:Issuer, Authentication:Audience, and Authentication:SigningKey are required to issue access tokens.");
        }

        var keyBytes = Encoding.UTF8.GetBytes(signingKey);
        if (keyBytes.Length < 32)
        {
            throw new InvalidOperationException("Authentication:SigningKey must be at least 32 bytes.");
        }

        var lifetimeMinutes = configuration.GetValue("Authentication:AccessTokenMinutes", DefaultAccessTokenMinutes);
        if (lifetimeMinutes is < 1 or > 60)
        {
            throw new InvalidOperationException("Authentication:AccessTokenMinutes must be between 1 and 60.");
        }

        var issuedAt = descriptor.IssuedAt;
        var expiresAt = issuedAt.AddMinutes(lifetimeMinutes);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, descriptor.UserId.ToString()),
            new Claim("role", descriptor.Role.ToString()),
            new Claim("kyc_tier", descriptor.KycTier.ToString()),
            new Claim(JwtRegisteredClaimNames.Sid, descriptor.SessionFamilyId.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };

        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(keyBytes),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: issuedAt.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: credentials);

        return new IssuedAccessToken(TokenHandler.WriteToken(token), expiresAt);
    }
}
