using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PayLink.Application.Accounts;

namespace PayLink.Api.Controllers;

[ApiController]
[Authorize(Roles = "Customer")]
[Route("api/accounts")]
public sealed class AccountsKycController(IKycUpgradeService kycService) : ControllerBase
{
    [HttpPost("kyc/upgrade")]
    [ProducesResponseType<KycCaseResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SubmitUpgrade(SubmitKycUpgradeRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var evidence = request.EvidenceReference ?? request.EvidenceRef ?? request.Evidence;
        var result = await kycService.SubmitUpgradeAsync(
            new SubmitKycUpgradeCommand(userId, evidence),
            cancellationToken);

        return result.Status switch
        {
            KycOperationStatus.Succeeded => StatusCode(
                StatusCodes.Status201Created,
                KycCaseResponse.From(result.Case!)),

            KycOperationStatus.Conflict => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.ErrorMessage ?? "KYC upgrade request conflict.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "kyc_conflict"
                }),

            KycOperationStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Account is not eligible.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "forbidden"
                }),

            KycOperationStatus.NotFound => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "Account was not found.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "account_not_found"
                }),

            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid KYC upgrade request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed",
                    ["errors"] = result.FieldErrors
                })
        };
    }

    [HttpGet("me/kyc")]
    [ProducesResponseType<MyKycResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMyKyc(CancellationToken cancellationToken)
    {
        if (!TryGetActorId(User, out var userId))
        {
            return Forbid();
        }

        var summary = await kycService.GetMyKycAsync(userId, cancellationToken);
        return summary is null ? NotFound() : Ok(MyKycResponse.From(summary));
    }

    internal static bool TryGetActorId(ClaimsPrincipal principal, out Guid actorId)
    {
        var raw = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value;
        return Guid.TryParse(raw, out actorId) && actorId != Guid.Empty;
    }
}

[ApiController]
[Authorize(Roles = "Support")]
[Route("api/support/kyc-requests")]
public sealed class SupportKycController(IKycUpgradeService kycService) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PendingKycRequestResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PendingKycRequestResponse>>> ListPending(
        CancellationToken cancellationToken)
    {
        var items = await kycService.ListPendingRequestsAsync(cancellationToken);
        return Ok(items.Select(PendingKycRequestResponse.From).ToArray());
    }

    [HttpPost("{id:guid}/decision")]
    [ProducesResponseType<KycDecisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Decide(
        Guid id,
        DecideKycRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountsKycController.TryGetActorId(User, out var reviewerId))
        {
            return Forbid();
        }

        var result = await kycService.DecideAsync(
            new DecideKycRequestCommand(
                RequestId: id,
                ReviewerUserId: reviewerId,
                Decision: request.Decision,
                Reason: request.Reason,
                CorrelationId: HttpContext.TraceIdentifier),
            cancellationToken);

        return result.Status switch
        {
            KycOperationStatus.Succeeded => Ok(KycDecisionResponse.From(result.Decision!)),

            KycOperationStatus.NotFound => Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: result.ErrorMessage ?? "KYC upgrade request was not found.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "kyc_request_not_found"
                }),

            KycOperationStatus.Conflict => Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.ErrorMessage ?? "KYC upgrade request has already been decided.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "kyc_request_already_decided"
                }),

            KycOperationStatus.Forbidden => Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: result.ErrorMessage ?? "Decision is not permitted.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "forbidden"
                }),

            _ => Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.ErrorMessage ?? "Invalid KYC decision request.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = result.ErrorCode ?? "validation_failed",
                    ["errors"] = result.FieldErrors
                })
        };
    }
}

/// <summary>Synthetic identity evidence submission for Basic to Verified KYC upgrade.</summary>
public sealed record SubmitKycUpgradeRequest(
    string? EvidenceReference = null,
    string? EvidenceRef = null,
    string? Evidence = null);

/// <summary>Support staff decision payload for a pending KYC upgrade request.</summary>
public sealed record DecideKycRequest(string Decision, string? Reason = null);

/// <summary>Customer KYC tier and latest upgrade case summary.</summary>
public sealed record MyKycResponse(Guid UserId, string KycTier, KycCaseResponse? LatestRequest)
{
    internal static MyKycResponse From(CustomerKycSummary summary) =>
        new(
            summary.UserId,
            summary.KycTier,
            summary.LatestRequest is null ? null : KycCaseResponse.From(summary.LatestRequest));
}

/// <summary>KYC upgrade case record.</summary>
public sealed record KycCaseResponse(
    Guid Id,
    Guid SubjectUserId,
    Guid? ReviewerId,
    string EvidenceReference,
    string Decision,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReviewedAt)
{
    internal static KycCaseResponse From(KycCaseDetails details) =>
        new(
            details.Id,
            details.SubjectUserId,
            details.ReviewerId,
            details.EvidenceReference,
            details.Decision,
            details.Reason,
            details.CreatedAt,
            details.ReviewedAt);
}

/// <summary>Pending KYC upgrade case shown in the Support review queue.</summary>
public sealed record PendingKycRequestResponse(
    Guid Id,
    Guid SubjectUserId,
    string SubjectName,
    string CurrentKycTier,
    string EvidenceReference,
    string Decision,
    DateTimeOffset CreatedAt)
{
    internal static PendingKycRequestResponse From(PendingKycRequestItem item) =>
        new(
            item.Id,
            item.SubjectUserId,
            item.SubjectName,
            item.CurrentKycTier.ToString(),
            item.EvidenceReference,
            item.Decision.ToString(),
            item.CreatedAt);
}

/// <summary>Recorded Support decision for a KYC upgrade case.</summary>
public sealed record KycDecisionResponse(
    Guid Id,
    Guid SubjectUserId,
    Guid ReviewerId,
    string ResultingKycTier,
    string EvidenceReference,
    string Decision,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset ReviewedAt)
{
    internal static KycDecisionResponse From(KycDecisionDetails decision) =>
        new(
            decision.Id,
            decision.SubjectUserId,
            decision.ReviewerId,
            decision.ResultingKycTier,
            decision.EvidenceReference,
            decision.Decision,
            decision.Reason,
            decision.CreatedAt,
            decision.ReviewedAt);
}
