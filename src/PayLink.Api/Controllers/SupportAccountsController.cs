using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Payments;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Support")]
[Route("api/support/accounts")]
public sealed class SupportAccountsController(IAccountRestrictionStore restrictionStore) : ControllerBase
{
    [HttpGet("{userId:guid}/restrictions")]
    [ProducesResponseType<IReadOnlyList<AccountRestrictionView>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListRestrictions(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await restrictionStore.ListActiveAsync(userId, cancellationToken);
        return Ok(rows);
    }

    [HttpPost("{userId:guid}/block")]
    [ProducesResponseType<AccountRestrictionView>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BlockAccount(
        Guid userId,
        BlockAccountRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var supportActorId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "A non-empty reason is required to block an account.",
                extensions: new Dictionary<string, object?> { ["code"] = "reason_required" });
        }

        var created = await restrictionStore.BlockAsync(
            userId,
            supportActorId,
            request.Reason,
            request.ExpiresAtUtc,
            HttpContext.TraceIdentifier,
            cancellationToken);

        return created is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "User was not found.")
            : Ok(created);
    }

    [HttpPost("{userId:guid}/unblock")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnblockAccount(
        Guid userId,
        UnblockAccountRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var supportActorId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "A non-empty reason is required to unblock an account.",
                extensions: new Dictionary<string, object?> { ["code"] = "reason_required" });
        }

        var revokedCount = await restrictionStore.UnblockManualAsync(
            userId,
            supportActorId,
            request.Reason,
            HttpContext.TraceIdentifier,
            cancellationToken);

        return revokedCount is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "User was not found.")
            : Ok(new { userId, revokedManualBlocks = revokedCount.Value });
    }
}

public sealed record BlockAccountRequest(string Reason, DateTimeOffset? ExpiresAtUtc = null);
public sealed record UnblockAccountRequest(string Reason);
