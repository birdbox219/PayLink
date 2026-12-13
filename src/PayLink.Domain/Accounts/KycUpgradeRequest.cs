namespace PayLink.Domain.Accounts;

public enum KycDecisionStatus
{
    Pending,
    Approved,
    Declined
}

/// <summary>
/// Represents a customer's request to upgrade from Basic to Verified KYC tier.
/// </summary>
public sealed class KycUpgradeRequest
{
    public const int MaxEvidenceLength = 200;
    public const int MaxReasonLength = 500;

    public KycUpgradeRequest(
        Guid id,
        Guid subjectUserId,
        Guid? reviewerUserId,
        string evidenceReference,
        KycDecisionStatus decision,
        string? reason,
        DateTimeOffset createdAt,
        DateTimeOffset? reviewedAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("KYC request id cannot be empty.", nameof(id));
        }

        if (subjectUserId == Guid.Empty)
        {
            throw new ArgumentException("Subject user id cannot be empty.", nameof(subjectUserId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);

        Id = id;
        SubjectUserId = subjectUserId;
        ReviewerUserId = reviewerUserId;
        EvidenceReference = evidenceReference;
        Decision = decision;
        Reason = reason;
        CreatedAt = createdAt;
        ReviewedAt = reviewedAt;
    }

    public Guid Id { get; }
    public Guid SubjectUserId { get; }
    public Guid? ReviewerUserId { get; private set; }
    public string EvidenceReference { get; }
    public KycDecisionStatus Decision { get; private set; }
    public string? Reason { get; private set; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? ReviewedAt { get; private set; }

    public static KycSubmissionResult Submit(
        Guid requestId,
        Guid subjectUserId,
        KycTier currentTier,
        AccountStatus accountStatus,
        bool hasPendingRequest,
        string? evidenceReference,
        DateTimeOffset now)
    {
        if (!accountStatus.CanAuthenticate())
        {
            return new KycSubmissionResult(KycSubmissionStatus.AccountNotActive);
        }

        if (currentTier != KycTier.Basic)
        {
            return new KycSubmissionResult(KycSubmissionStatus.AlreadyVerified);
        }

        if (hasPendingRequest)
        {
            return new KycSubmissionResult(KycSubmissionStatus.PendingRequestAlreadyExists);
        }

        var trimmedEvidence = evidenceReference?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedEvidence) || trimmedEvidence.Length > MaxEvidenceLength)
        {
            return new KycSubmissionResult(KycSubmissionStatus.InvalidEvidence);
        }

        var request = new KycUpgradeRequest(
            id: requestId,
            subjectUserId: subjectUserId,
            reviewerUserId: null,
            evidenceReference: trimmedEvidence,
            decision: KycDecisionStatus.Pending,
            reason: null,
            createdAt: now,
            reviewedAt: null);

        return new KycSubmissionResult(KycSubmissionStatus.Created, request);
    }

    public KycDecisionResult Approve(Guid reviewerUserId, string? reason, DateTimeOffset now)
    {
        if (reviewerUserId == Guid.Empty)
        {
            throw new ArgumentException("Reviewer user id cannot be empty.", nameof(reviewerUserId));
        }

        if (Decision != KycDecisionStatus.Pending)
        {
            return new KycDecisionResult(KycDecisionOutcome.AlreadyDecided);
        }

        if (reviewerUserId == SubjectUserId)
        {
            return new KycDecisionResult(KycDecisionOutcome.SelfReviewNotAllowed);
        }

        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (trimmedReason is { Length: > MaxReasonLength })
        {
            return new KycDecisionResult(KycDecisionOutcome.InvalidReason);
        }

        Decision = KycDecisionStatus.Approved;
        ReviewerUserId = reviewerUserId;
        Reason = trimmedReason;
        ReviewedAt = now;

        return new KycDecisionResult(KycDecisionOutcome.Applied, KycTier.Verified);
    }

    public KycDecisionResult Decline(Guid reviewerUserId, string? reason, DateTimeOffset now)
    {
        if (reviewerUserId == Guid.Empty)
        {
            throw new ArgumentException("Reviewer user id cannot be empty.", nameof(reviewerUserId));
        }

        if (Decision != KycDecisionStatus.Pending)
        {
            return new KycDecisionResult(KycDecisionOutcome.AlreadyDecided);
        }

        if (reviewerUserId == SubjectUserId)
        {
            return new KycDecisionResult(KycDecisionOutcome.SelfReviewNotAllowed);
        }

        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason) || trimmedReason.Length > MaxReasonLength)
        {
            return new KycDecisionResult(KycDecisionOutcome.InvalidReason);
        }

        Decision = KycDecisionStatus.Declined;
        ReviewerUserId = reviewerUserId;
        Reason = trimmedReason;
        ReviewedAt = now;

        return new KycDecisionResult(KycDecisionOutcome.Applied, KycTier.Basic);
    }
}

public enum KycSubmissionStatus
{
    Created,
    InvalidEvidence,
    AlreadyVerified,
    PendingRequestAlreadyExists,
    AccountNotActive
}

public sealed record KycSubmissionResult(
    KycSubmissionStatus Status,
    KycUpgradeRequest? Request = null);

public enum KycDecisionOutcome
{
    Applied,
    AlreadyDecided,
    InvalidReason,
    SelfReviewNotAllowed
}

public sealed record KycDecisionResult(
    KycDecisionOutcome Outcome,
    KycTier? ResultingTier = null);
