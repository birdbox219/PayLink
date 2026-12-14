namespace PayLink.Domain.Notifications;

public sealed class NotificationDeliveryState
{
    public NotificationDeliveryState(
        NotificationDeliveryStatus status,
        int attemptCount,
        DateTimeOffset? nextRetryAt)
    {
        if (attemptCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptCount), "Attempt count cannot be negative.");
        }

        Status = status;
        AttemptCount = attemptCount;
        NextRetryAt = nextRetryAt;
    }

    public NotificationDeliveryStatus Status { get; private set; }

    public int AttemptCount { get; private set; }

    public DateTimeOffset? NextRetryAt { get; private set; }

    public bool IsTerminal => Status is NotificationDeliveryStatus.Delivered or NotificationDeliveryStatus.Undelivered;

    public void BeginAttempt(NotificationRetryPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (Status is not (NotificationDeliveryStatus.Pending or NotificationDeliveryStatus.Retrying))
        {
            throw new InvalidOperationException($"Cannot start a delivery attempt from status '{Status}'.");
        }

        if (AttemptCount >= policy.MaxAttempts)
        {
            throw new InvalidOperationException("Maximum notification delivery attempts have already been reached.");
        }

        Status = NotificationDeliveryStatus.Sending;
        NextRetryAt = null;
    }

    public void MarkDelivered()
    {
        if (Status != NotificationDeliveryStatus.Sending)
        {
            throw new InvalidOperationException($"Cannot mark delivery as Delivered from status '{Status}'.");
        }

        AttemptCount++;
        Status = NotificationDeliveryStatus.Delivered;
        NextRetryAt = null;
    }

    public void MarkFailed(DateTimeOffset occurredAtUtc, NotificationRetryPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (Status != NotificationDeliveryStatus.Sending)
        {
            throw new InvalidOperationException($"Cannot record failed delivery from status '{Status}'.");
        }

        AttemptCount++;
        var nextRetryAt = policy.CalculateNextRetryAt(AttemptCount, occurredAtUtc);
        if (nextRetryAt.HasValue)
        {
            Status = NotificationDeliveryStatus.Retrying;
            NextRetryAt = nextRetryAt.Value;
        }
        else
        {
            Status = NotificationDeliveryStatus.Undelivered;
            NextRetryAt = null;
        }
    }
}
