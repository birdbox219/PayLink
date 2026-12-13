using PayLink.Domain.Notifications;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class NotificationDeliveryStateTests
{
    [Fact]
    public void DefaultRetryPolicyUsesFourAttemptsAndConfiguredOffsets()
    {
        var start = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(4, NotificationRetryPolicy.Default.MaxAttempts);
        Assert.Equal(start.AddMinutes(1), NotificationRetryPolicy.Default.CalculateNextRetryAt(1, start));
        Assert.Equal(start.AddMinutes(5), NotificationRetryPolicy.Default.CalculateNextRetryAt(2, start));
        Assert.Equal(start.AddMinutes(15), NotificationRetryPolicy.Default.CalculateNextRetryAt(3, start));
        Assert.Null(NotificationRetryPolicy.Default.CalculateNextRetryAt(4, start));
    }

    [Fact]
    public void StateTransitionsToUndeliveredAfterFourFailedAttempts()
    {
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var state = new NotificationDeliveryState(NotificationDeliveryStatus.Pending, 0, null);

        state.BeginAttempt(NotificationRetryPolicy.Default);
        Assert.Equal(NotificationDeliveryStatus.Sending, state.Status);
        state.MarkFailed(t0, NotificationRetryPolicy.Default);
        Assert.Equal(NotificationDeliveryStatus.Retrying, state.Status);
        Assert.Equal(1, state.AttemptCount);
        Assert.Equal(t0.AddMinutes(1), state.NextRetryAt);

        state.BeginAttempt(NotificationRetryPolicy.Default);
        state.MarkFailed(t0.AddMinutes(1), NotificationRetryPolicy.Default);
        Assert.Equal(NotificationDeliveryStatus.Retrying, state.Status);
        Assert.Equal(2, state.AttemptCount);
        Assert.Equal(t0.AddMinutes(6), state.NextRetryAt);

        state.BeginAttempt(NotificationRetryPolicy.Default);
        state.MarkFailed(t0.AddMinutes(6), NotificationRetryPolicy.Default);
        Assert.Equal(NotificationDeliveryStatus.Retrying, state.Status);
        Assert.Equal(3, state.AttemptCount);
        Assert.Equal(t0.AddMinutes(21), state.NextRetryAt);

        state.BeginAttempt(NotificationRetryPolicy.Default);
        state.MarkFailed(t0.AddMinutes(21), NotificationRetryPolicy.Default);
        Assert.Equal(NotificationDeliveryStatus.Undelivered, state.Status);
        Assert.Equal(4, state.AttemptCount);
        Assert.Null(state.NextRetryAt);
        Assert.True(state.IsTerminal);

        Assert.Throws<InvalidOperationException>(() => state.BeginAttempt(NotificationRetryPolicy.Default));
    }

    [Fact]
    public void DeliveredStateIsTerminalAndRequiresSendingState()
    {
        var state = new NotificationDeliveryState(NotificationDeliveryStatus.Pending, 0, null);

        Assert.Throws<InvalidOperationException>(() => state.MarkDelivered());

        state.BeginAttempt(NotificationRetryPolicy.Default);
        state.MarkDelivered();

        Assert.Equal(NotificationDeliveryStatus.Delivered, state.Status);
        Assert.Equal(1, state.AttemptCount);
        Assert.Null(state.NextRetryAt);
        Assert.True(state.IsTerminal);
        Assert.Throws<InvalidOperationException>(() => state.BeginAttempt(NotificationRetryPolicy.Default));
    }
}
