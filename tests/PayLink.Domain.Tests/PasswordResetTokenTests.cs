using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PasswordResetTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreateProducesUnusedExpiringTokenAndConsumeSucceedsOnce()
    {
        var userId = Guid.NewGuid();
        var token = PasswordResetToken.Create("hash-abc", userId, Now, TimeSpan.FromMinutes(15));

        Assert.False(token.IsUsed);
        Assert.False(token.IsExpiredAt(Now.AddMinutes(14)));
        Assert.True(token.IsExpiredAt(Now.AddMinutes(15)));

        Assert.Equal(PasswordResetConsumeStatus.Consumed, token.Consume(Now.AddMinutes(5)));
        Assert.True(token.IsUsed);
        Assert.Equal(Now.AddMinutes(5), token.UsedAt);

        Assert.Equal(PasswordResetConsumeStatus.AlreadyUsed, token.Consume(Now.AddMinutes(6)));
    }

    [Fact]
    public void ExpiredTokenCannotBeConsumed()
    {
        var token = PasswordResetToken.Create("hash-expired", Guid.NewGuid(), Now, TimeSpan.FromMinutes(15));

        Assert.Equal(PasswordResetConsumeStatus.Expired, token.Consume(Now.AddMinutes(15)));
        Assert.False(token.IsUsed);
    }
}
