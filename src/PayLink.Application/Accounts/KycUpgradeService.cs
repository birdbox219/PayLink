using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IKycUpgradeService
{
    Task<SubmitKycResult> SubmitUpgradeAsync(SubmitKycUpgradeCommand command, CancellationToken cancellationToken);
    Task<CustomerKycSummary?> GetMyKycAsync(Guid userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken);
    Task<DecideKycResult> DecideAsync(DecideKycRequestCommand command, CancellationToken cancellationToken);
}

public sealed record SubmitKycUpgradeCommand(Guid SubjectUserId, string? EvidenceReference);

public sealed record DecideKycRequestCommand(
    Guid RequestId,
    Guid ReviewerUserId,
    string? Decision,
    string? Reason,
    string? CorrelationId);

public sealed record SubmitKycResult(
    KycOperationStatus Status,
    KycCaseDetails? Case = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public sealed record DecideKycResult(
    KycOperationStatus Status,
    KycDecisionDetails? Decision = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum KycOperationStatus
{
    Succeeded,
    ValidationFailed,
    Conflict,
    Forbidden,
    NotFound
}

public sealed record CustomerKycSummary(
    Guid UserId,
    string KycTier,
    KycCaseDetails? LatestRequest);

public sealed record KycCaseDetails(
    Guid Id,
    Guid SubjectUserId,
    Guid? ReviewerId,
    string EvidenceReference,
    string Decision,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReviewedAt);

public sealed record KycDecisionDetails(
    Guid Id,
    Guid SubjectUserId,
    Guid ReviewerId,
    string ResultingKycTier,
    string EvidenceReference,
    string Decision,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset ReviewedAt);

/// <summary>
/// Orchestrates customer KYC upgrade requests and Support staff approval/rejection decisions with audit logging.
/// </summary>
public sealed class KycUpgradeService(IKycUpgradeStore store, TimeProvider clock) : IKycUpgradeService
{
    public async Task<SubmitKycResult> SubmitUpgradeAsync(
        SubmitKycUpgradeCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var state = await store.GetCustomerKycStateAsync(command.SubjectUserId, cancellationToken);
        if (state is null)
        {
            return new SubmitKycResult(KycOperationStatus.NotFound, ErrorCode: "account_not_found",
                ErrorMessage: "Account was not found.");
        }

        var hasPending = state.LatestRequest is { Decision: KycDecisionStatus.Pending };
        var submission = KycUpgradeRequest.Submit(
            requestId: Guid.NewGuid(),
            subjectUserId: state.UserId,
            currentTier: state.KycTier,
            accountStatus: state.AccountStatus,
            hasPendingRequest: hasPending,
            evidenceReference: command.EvidenceReference,
            now: clock.GetUtcNow());

        switch (submission.Status)
        {
            case KycSubmissionStatus.AccountNotActive:
                return new SubmitKycResult(KycOperationStatus.Forbidden, ErrorCode: "account_suspended",
                    ErrorMessage: "Account is not active.");

            case KycSubmissionStatus.AlreadyVerified:
                return new SubmitKycResult(KycOperationStatus.Conflict, ErrorCode: "already_verified",
                    ErrorMessage: "Account already has Verified KYC tier.");

            case KycSubmissionStatus.PendingRequestAlreadyExists:
                return new SubmitKycResult(KycOperationStatus.Conflict, ErrorCode: "pending_kyc_request_exists",
                    ErrorMessage: "A pending KYC upgrade request already exists.");

            case KycSubmissionStatus.InvalidEvidence:
                return new SubmitKycResult(
                    KycOperationStatus.ValidationFailed,
                    ErrorCode: "validation_failed",
                    ErrorMessage: "Synthetic identity evidence reference is invalid.",
                    FieldErrors: new Dictionary<string, string[]>
                    {
                        ["evidenceReference"] =
                            [$"Evidence reference is required and must be at most {KycUpgradeRequest.MaxEvidenceLength} characters."]
                    });
        }

        var created = await store.CreateRequestAsync(submission.Request!, cancellationToken);
        if (created == KycRequestCreationOutcome.PendingAlreadyExists)
        {
            return new SubmitKycResult(KycOperationStatus.Conflict, ErrorCode: "pending_kyc_request_exists",
                ErrorMessage: "A pending KYC upgrade request already exists.");
        }

        return new SubmitKycResult(KycOperationStatus.Succeeded, Case: MapCase(submission.Request!));
    }

    public async Task<CustomerKycSummary?> GetMyKycAsync(Guid userId, CancellationToken cancellationToken)
    {
        var state = await store.GetCustomerKycStateAsync(userId, cancellationToken);
        if (state is null)
        {
            return null;
        }

        return new CustomerKycSummary(
            UserId: state.UserId,
            KycTier: state.KycTier.ToString(),
            LatestRequest: state.LatestRequest is null ? null : MapCase(state.LatestRequest));
    }

    public Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken) =>
        store.ListPendingRequestsAsync(cancellationToken);

    public async Task<DecideKycResult> DecideAsync(
        DecideKycRequestCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!TryParseDecisionAction(command.Decision, out var approve))
        {
            return new DecideKycResult(
                KycOperationStatus.ValidationFailed,
                ErrorCode: "invalid_decision",
                ErrorMessage: "Decision must be 'Approve' or 'Decline'.",
                FieldErrors: new Dictionary<string, string[]>
                {
                    ["decision"] = ["Decision must be 'Approve' or 'Decline'."]
                });
        }

        var target = await store.FindRequestByIdAsync(command.RequestId, cancellationToken);
        if (target is null)
        {
            return new DecideKycResult(KycOperationStatus.NotFound, ErrorCode: "kyc_request_not_found",
                ErrorMessage: "KYC upgrade request was not found.");
        }

        var now = clock.GetUtcNow();
        var request = target.Request;
        var decisionResult = approve
            ? request.Approve(command.ReviewerUserId, command.Reason, now)
            : request.Decline(command.ReviewerUserId, command.Reason, now);

        switch (decisionResult.Outcome)
        {
            case KycDecisionOutcome.AlreadyDecided:
                return new DecideKycResult(KycOperationStatus.Conflict, ErrorCode: "kyc_request_already_decided",
                    ErrorMessage: "This KYC upgrade request has already been decided.");

            case KycDecisionOutcome.SelfReviewNotAllowed:
                return new DecideKycResult(KycOperationStatus.Forbidden, ErrorCode: "self_review_not_allowed",
                    ErrorMessage: "A user cannot review their own KYC upgrade request.");

            case KycDecisionOutcome.InvalidReason:
                return new DecideKycResult(
                    KycOperationStatus.ValidationFailed,
                    ErrorCode: "reason_required",
                    ErrorMessage: "A valid decision reason is required when declining a KYC upgrade request.",
                    FieldErrors: new Dictionary<string, string[]>
                    {
                        ["reason"] =
                            [$"A reason (at most {KycUpgradeRequest.MaxReasonLength} characters) is required when declining."]
                    });
        }

        var audit = new KycAuditEntry(
            AuditId: Guid.NewGuid(),
            ActorUserId: command.ReviewerUserId,
            EntityType: "KycRequest",
            EntityRef: request.Id.ToString(),
            Action: approve ? "kyc_approved" : "kyc_declined",
            Reason: request.Reason,
            CorrelationId: command.CorrelationId,
            PreviousTier: target.SubjectCurrentTier,
            NewTier: decisionResult.ResultingTier!.Value,
            OccurredAt: now);

        var saveOutcome = await store.SaveDecisionAsync(
            request,
            decisionResult.ResultingTier!.Value,
            audit,
            cancellationToken);

        if (saveOutcome == KycDecisionSaveOutcome.ConcurrencyConflict)
        {
            return new DecideKycResult(KycOperationStatus.Conflict, ErrorCode: "kyc_request_already_decided",
                ErrorMessage: "This KYC upgrade request has already been decided.");
        }

        return new DecideKycResult(
            KycOperationStatus.Succeeded,
            Decision: new KycDecisionDetails(
                Id: request.Id,
                SubjectUserId: request.SubjectUserId,
                ReviewerId: request.ReviewerUserId!.Value,
                ResultingKycTier: decisionResult.ResultingTier!.Value.ToString(),
                EvidenceReference: request.EvidenceReference,
                Decision: request.Decision.ToString(),
                Reason: request.Reason,
                CreatedAt: request.CreatedAt,
                ReviewedAt: request.ReviewedAt!.Value));
    }

    private static bool TryParseDecisionAction(string? value, out bool approve)
    {
        approve = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "approve":
            case "approved":
                approve = true;
                return true;
            case "decline":
            case "declined":
            case "reject":
            case "rejected":
                approve = false;
                return true;
            default:
                return false;
        }
    }

    private static KycCaseDetails MapCase(KycUpgradeRequest request) =>
        new(
            Id: request.Id,
            SubjectUserId: request.SubjectUserId,
            ReviewerId: request.ReviewerUserId,
            EvidenceReference: request.EvidenceReference,
            Decision: request.Decision.ToString(),
            Reason: request.Reason,
            CreatedAt: request.CreatedAt,
            ReviewedAt: request.ReviewedAt);
}
