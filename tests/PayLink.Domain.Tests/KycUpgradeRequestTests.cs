using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class KycUpgradeRequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SubmitCreatesPendingRequestOnlyForActiveBasicCustomerWithoutPendingCase()
    {
        var userId = Guid.NewGuid();
        var result = KycUpgradeRequest.Submit(
            Guid.NewGuid(),
            userId,
            KycTier.Basic,
            AccountStatus.Active,
            hasPendingRequest: false,
            "SYN-NID-001",
            Now);

        Assert.Equal(KycSubmissionStatus.Created, result.Status);
        Assert.NotNull(result.Request);
        Assert.Equal(KycDecisionStatus.Pending, result.Request.Decision);
        Assert.Equal("SYN-NID-001", result.Request.EvidenceReference);
    }

    [Fact]
    public void SubmitRejectsDuplicatePendingAlreadyVerifiedAndBlankEvidence()
    {
        var userId = Guid.NewGuid();

        Assert.Equal(KycSubmissionStatus.PendingRequestAlreadyExists,
            KycUpgradeRequest.Submit(Guid.NewGuid(), userId, KycTier.Basic, AccountStatus.Active, true, "SYN-1", Now).Status);

        Assert.Equal(KycSubmissionStatus.AlreadyVerified,
            KycUpgradeRequest.Submit(Guid.NewGuid(), userId, KycTier.Verified, AccountStatus.Active, false, "SYN-1", Now).Status);

        Assert.Equal(KycSubmissionStatus.InvalidEvidence,
            KycUpgradeRequest.Submit(Guid.NewGuid(), userId, KycTier.Basic, AccountStatus.Active, false, "   ", Now).Status);

        Assert.Equal(KycSubmissionStatus.AccountNotActive,
            KycUpgradeRequest.Submit(Guid.NewGuid(), userId, KycTier.Basic, AccountStatus.Suspended, false, "SYN-1", Now).Status);
    }

    [Fact]
    public void ApproveUpgradesToVerifiedAndPreventsSecondDecision()
    {
        var subjectId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var request = KycUpgradeRequest.Submit(
            Guid.NewGuid(), subjectId, KycTier.Basic, AccountStatus.Active, false, "SYN-NID-002", Now).Request!;

        var approved = request.Approve(reviewerId, "Verified", Now.AddMinutes(5));
        Assert.Equal(KycDecisionOutcome.Applied, approved.Outcome);
        Assert.Equal(KycTier.Verified, approved.ResultingTier);
        Assert.Equal(KycDecisionStatus.Approved, request.Decision);
        Assert.Equal(reviewerId, request.ReviewerUserId);

        var secondDecision = request.Decline(reviewerId, "Too late", Now.AddMinutes(6));
        Assert.Equal(KycDecisionOutcome.AlreadyDecided, secondDecision.Outcome);
    }

    [Fact]
    public void DeclineRequiresReasonAndKeepsBasicTier()
    {
        var subjectId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var request = KycUpgradeRequest.Submit(
            Guid.NewGuid(), subjectId, KycTier.Basic, AccountStatus.Active, false, "SYN-NID-003", Now).Request!;

        var missingReason = request.Decline(reviewerId, "  ", Now.AddMinutes(5));
        Assert.Equal(KycDecisionOutcome.InvalidReason, missingReason.Outcome);
        Assert.Equal(KycDecisionStatus.Pending, request.Decision);

        var declined = request.Decline(reviewerId, "Blurry synthetic ID", Now.AddMinutes(6));
        Assert.Equal(KycDecisionOutcome.Applied, declined.Outcome);
        Assert.Equal(KycTier.Basic, declined.ResultingTier);
        Assert.Equal(KycDecisionStatus.Declined, request.Decision);
        Assert.Equal("Blurry synthetic ID", request.Reason);
        Assert.Equal(reviewerId, request.ReviewerUserId);
    }
}
