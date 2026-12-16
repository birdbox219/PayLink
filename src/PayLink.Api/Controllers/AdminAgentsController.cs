using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/agents")]
public sealed class AdminAgentsController(IAgentProvisioningService agentProvisioning) : ControllerBase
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
        if (!AccountsKycController.TryGetActorId(User, out var adminUserId))
        {
            return Forbid();
        }

        var result = await agentProvisioning.ProvisionAsync(
            new ProvisionAgentCommand(
                AdminUserId: adminUserId,
                Name: request.Name,
                Email: request.Email,
                Phone: request.Phone,
                Password: request.Password,
                CorrelationId: HttpContext.TraceIdentifier),
            cancellationToken);

        return result.Status switch
        {
            ProvisionAgentStatus.Created => StatusCode(
                StatusCodes.Status201Created,
                ProvisionAgentResponse.From(result.Agent!)),

            ProvisionAgentStatus.DuplicateIdentity => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.ErrorMessage ?? "Account already exists.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "duplicate_identity"
                }),

            ProvisionAgentStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Admin authorization is required.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "forbidden"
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

/// <summary>Admin payload for provisioning a verified synthetic shop agent and empty EGP float wallet.</summary>
public sealed record ProvisionAgentRequest(string Name, string Email, string Phone, string Password);

/// <summary>Provisioned Verified Active agent and initial empty EGP float wallet.</summary>
public sealed record ProvisionAgentResponse(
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
    internal static ProvisionAgentResponse From(ProvisionedAgent agent) =>
        new(
            agent.UserId,
            agent.Name,
            agent.Email,
            agent.Phone,
            agent.Role,
            agent.KycLevel,
            agent.Status,
            new RegisterWalletResponse(
                agent.WalletId,
                agent.Currency,
                agent.AvailableBalance.ToString("F2", CultureInfo.InvariantCulture),
                agent.HeldBalance.ToString("F2", CultureInfo.InvariantCulture)),
            agent.CreatedAt);
}
