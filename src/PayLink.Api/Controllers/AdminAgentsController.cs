using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/agents")]
public sealed class AdminAgentsController(IAgentProvisioningService agentService) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<ProvisionAgentResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Provision(
        ProvisionAgentRequest request,
        CancellationToken cancellationToken)
    {
        var rawActor = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(rawActor))
        {
            return Forbid();
        }

        _ = Guid.TryParse(rawActor, out var adminActorId);
        var result = await agentService.ProvisionAsync(
            new ProvisionAgentCommand(
                AdminActorId: adminActorId,
                Name: request.Name,
                Email: request.Email,
                Phone: request.Phone,
                Password: request.Password,
                CorrelationId: HttpContext.TraceIdentifier),
            cancellationToken);

        return result.Status switch
        {
            RegisterCustomerStatus.Created => StatusCode(
                StatusCodes.Status201Created,
                ProvisionAgentResponse.From(result.Agent!)),

            RegisterCustomerStatus.DuplicateIdentity => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.ErrorMessage ?? "Account already exists.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "duplicate_identity"
                }),

            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid agent provisioning request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed",
                    ["errors"] = result.FieldErrors
                })
        };
    }
}

/// <summary>Verified synthetic agent provisioning payload.</summary>
public sealed record ProvisionAgentRequest(string Name, string Email, string Phone, string Password);

/// <summary>Provisioned Verified agent account and initial empty EGP float wallet.</summary>
public sealed record ProvisionAgentResponse(
    Guid UserId,
    string Name,
    string Email,
    string Phone,
    string Role,
    string KycTier,
    string Status,
    ProvisionAgentWalletResponse Wallet,
    DateTimeOffset CreatedAt)
{
    internal static ProvisionAgentResponse From(RegisteredCustomer agent) =>
        new(
            agent.UserId,
            agent.Name,
            agent.Email,
            agent.Phone,
            agent.Role,
            agent.KycLevel,
            agent.Status,
            new ProvisionAgentWalletResponse(
                agent.WalletId,
                agent.Currency,
                agent.AvailableBalance.ToString("F2", CultureInfo.InvariantCulture),
                agent.HeldBalance.ToString("F2", CultureInfo.InvariantCulture)),
            agent.CreatedAt);
}

/// <summary>Empty EGP float wallet provisioned for an agent.</summary>
public sealed record ProvisionAgentWalletResponse(
    Guid WalletId,
    string Currency,
    string Available,
    string Held);
