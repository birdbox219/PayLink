using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(
    ICustomerRegistrationService registrationService,
    IAuthSessionService sessionService) : ControllerBase
{
    [HttpPost("register")]
    [AllowAnonymous]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        var result = await registrationService.RegisterAsync(
            new RegisterCustomerCommand(request.Name, request.Email, request.Phone, request.Password),
            cancellationToken);

        return result.Status switch
        {
            RegisterCustomerStatus.Created => StatusCode(
                StatusCodes.Status201Created,
                RegisterResponse.From(result.Customer!)),

            RegisterCustomerStatus.DuplicateIdentity => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.ErrorMessage ?? "Account already exists.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "duplicate_identity"
                }),

            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid registration request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed",
                    ["errors"] = result.FieldErrors
                })
        };
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [ProducesResponseType<AuthTokenResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await sessionService.LoginAsync(
            new LoginCommand(request.Identifier, request.Email, request.Phone, request.Password),
            cancellationToken);

        return MapAuthResult(result);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [ProducesResponseType<AuthTokenResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Refresh(RefreshRequest request, CancellationToken cancellationToken)
    {
        var result = await sessionService.RefreshAsync(
            new RefreshSessionCommand(request.RefreshToken),
            cancellationToken);

        return MapAuthResult(result);
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Logout(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] LogoutRequest? request,
        CancellationToken cancellationToken)
    {
        Guid? sessionFamilyId = null;
        var sidClaim = User.FindFirst(JwtRegisteredClaimNames.Sid)?.Value ?? User.FindFirst("sid")?.Value;
        if (Guid.TryParse(sidClaim, out var parsedFamilyId))
        {
            sessionFamilyId = parsedFamilyId;
        }

        var result = await sessionService.LogoutAsync(
            new LogoutSessionCommand(request?.RefreshToken, sessionFamilyId),
            cancellationToken);

        return result.Status switch
        {
            LogoutStatus.LoggedOut => NoContent(),
            LogoutStatus.Unauthorized => Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: result.ErrorMessage ?? "Invalid session.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "invalid_refresh_token"
                }),
            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid logout request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed"
                })
        };
    }

    private IActionResult MapAuthResult(AuthResult result) =>
        result.Status switch
        {
            AuthStatus.Authenticated => Ok(AuthTokenResponse.From(result.Session!)),

            AuthStatus.Unauthorized => Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: result.ErrorMessage ?? "Authentication failed.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "unauthorized"
                }),

            AuthStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Account is not active.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "account_suspended"
                }),

            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid authentication request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed",
                    ["errors"] = result.FieldErrors
                })
        };
}

/// <summary>Public customer registration payload.</summary>
public sealed record RegisterRequest(string Name, string Email, string Phone, string Password);

/// <summary>Login payload accepting either identifier (email or phone) or explicit email/phone with password.</summary>
public sealed record LoginRequest(
    string? Identifier = null,
    string? Email = null,
    string? Phone = null,
    string? Password = null);

/// <summary>Refresh token exchange payload.</summary>
public sealed record RefreshRequest(string RefreshToken);

/// <summary>Logout payload identifying the session via refresh token.</summary>
public sealed record LogoutRequest(string? RefreshToken = null);

/// <summary>Short-lived access token and rotating refresh credential issued on login or refresh.</summary>
public sealed record AuthTokenResponse(
    string AccessToken,
    string TokenType,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    Guid UserId,
    string Role,
    string KycTier,
    string Status)
{
    internal static AuthTokenResponse From(AuthenticatedSession session) =>
        new(
            session.AccessToken,
            "Bearer",
            session.AccessTokenExpiresAt,
            session.RefreshToken,
            session.RefreshTokenExpiresAt,
            session.UserId,
            session.Role,
            session.KycTier,
            session.AccountStatus);
}

/// <summary>Registered Active Basic customer and initial empty EGP wallet.</summary>
public sealed record RegisterResponse(
    Guid UserId,
    string Name,
    string Email,
    string Phone,
    string Role,
    string KycLevel,
    string Status,
    RegisterWalletResponse Wallet,
    DateTimeOffset CreatedAt)
{
    internal static RegisterResponse From(RegisteredCustomer customer) =>
        new(
            customer.UserId,
            customer.Name,
            customer.Email,
            customer.Phone,
            customer.Role,
            customer.KycLevel,
            customer.Status,
            new RegisterWalletResponse(
                customer.WalletId,
                customer.Currency,
                customer.AvailableBalance.ToString("F2", CultureInfo.InvariantCulture),
                customer.HeldBalance.ToString("F2", CultureInfo.InvariantCulture)),
            customer.CreatedAt);
}

/// <summary>Empty EGP wallet provisioned on registration.</summary>
public sealed record RegisterWalletResponse(
    Guid WalletId,
    string Currency,
    string AvailableBalance,
    string HeldBalance);
