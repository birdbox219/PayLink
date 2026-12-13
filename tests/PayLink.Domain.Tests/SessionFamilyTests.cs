using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class SessionFamilyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KycTierAndAccountStatusReflectDomainRules()
    {
        Assert.Equal([KycTier.Basic, KycTier.Verified], Enum.GetValues<KycTier>());
        Assert.True(AccountStatus.Active.CanAuthenticate());
        Assert.False(AccountStatus.Suspended.CanAuthenticate());
    }

    [Fact]
    public void RotateRetiresCurrentSessionAndIssuesSuccessor()
    {
        var familyId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var family = SessionFamily.CreateInitial(familyId, s1, userId, "hash-1", Now, Now.AddDays(7));
        var result = family.Rotate(s1, s2, "hash-2", Now.AddDays(7), Now.AddMinutes(5));

        Assert.Equal(SessionRotationStatus.Rotated, result.Status);
        Assert.NotNull(result.RetiredSession);
        Assert.NotNull(result.IssuedSession);
        Assert.True(result.RetiredSession.IsRetired);
        Assert.Equal(s2, result.RetiredSession.ReplacedBySessionId);
        Assert.False(result.IssuedSession.IsRetired);
        Assert.False(result.IssuedSession.IsRevoked);
        Assert.False(family.IsRevoked);
    }

    [Fact]
    public void ReplayingRetiredRefreshSessionRevokesEntireSessionFamily()
    {
        var familyId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var s4 = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var family = SessionFamily.CreateInitial(familyId, s1, userId, "hash-1", Now, Now.AddDays(7));
        Assert.Equal(SessionRotationStatus.Rotated,
            family.Rotate(s1, s2, "hash-2", Now.AddDays(7), Now.AddMinutes(1)).Status);

        // Replay retired s1
        var replay = family.Rotate(s1, s3, "hash-3", Now.AddDays(7), Now.AddMinutes(2));

        Assert.Equal(SessionRotationStatus.ReuseDetectedRevokedFamily, replay.Status);
        Assert.True(family.IsRevoked);
        Assert.Equal("refresh_token_reuse", family.RevocationReason);
        Assert.All(family.Sessions, session => Assert.True(session.IsRevoked));

        // Active successor s2 can no longer be used
        var successorAttempt = family.Rotate(s2, s4, "hash-4", Now.AddDays(7), Now.AddMinutes(3));
        Assert.Equal(SessionRotationStatus.SessionRevoked, successorAttempt.Status);
    }

    [Fact]
    public void LogoutInvalidatesSessionAndPreventsSubsequentRefresh()
    {
        var family = SessionFamily.CreateInitial(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "hash-1",
            Now,
            Now.AddDays(7));
        var sessionId = family.Sessions[0].Id;

        Assert.Equal(SessionLogoutResult.Revoked, family.Logout(sessionId, Now.AddMinutes(1)));
        Assert.Equal(SessionLogoutResult.AlreadyRevoked, family.Logout(sessionId, Now.AddMinutes(2)));

        var rotateAfterLogout = family.Rotate(sessionId, Guid.NewGuid(), "hash-2", Now.AddDays(7), Now.AddMinutes(3));
        Assert.Equal(SessionRotationStatus.SessionRevoked, rotateAfterLogout.Status);
    }

    [Fact]
    public void ExpiredSessionCannotRotate()
    {
        var sessionId = Guid.NewGuid();
        var family = SessionFamily.CreateInitial(
            Guid.NewGuid(),
            sessionId,
            Guid.NewGuid(),
            "hash-1",
            Now,
            Now.AddHours(1));

        var result = family.Rotate(sessionId, Guid.NewGuid(), "hash-2", Now.AddDays(7), Now.AddHours(1));

        Assert.Equal(SessionRotationStatus.SessionExpired, result.Status);
        Assert.False(family.IsRevoked);
    }
}
