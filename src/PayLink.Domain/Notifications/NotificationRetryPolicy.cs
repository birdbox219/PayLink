namespace PayLink.Domain.Notifications;

public sealed record NotificationRetryPolicy
{
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15)
    ];

    public NotificationRetryPolicy(int maxAttempts, IReadOnlyList<TimeSpan> retryDelays)
    {
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Max attempts must be at least 1.");
        }

        ArgumentNullException.ThrowIfNull(retryDelays);
        foreach (var delay in retryDelays)
        {
            if (delay < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(retryDelays), "Retry delays cannot be negative.");
            }
        }

        if (maxAttempts > 1 && retryDelays.Count == 0)
        {
            throw new ArgumentException("At least one retry delay is required when maxAttempts > 1.", nameof(retryDelays));
        }

        MaxAttempts = maxAttempts;
        RetryDelays = retryDelays.ToArray();
    }

    public static NotificationRetryPolicy Default { get; } = new(4, DefaultRetryDelays);

    public int MaxAttempts { get; }

    public IReadOnlyList<TimeSpan> RetryDelays { get; }

    public TimeSpan? GetRetryDelayAfterFailure(int completedAttempts)
    {
        if (completedAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(completedAttempts), "Completed attempts must be at least 1.");
        }

        if (completedAttempts >= MaxAttempts)
        {
            return null;
        }

        var index = Math.Min(completedAttempts - 1, RetryDelays.Count - 1);
        return RetryDelays[index];
    }

    public DateTimeOffset? CalculateNextRetryAt(int completedAttempts, DateTimeOffset nowUtc)
    {
        var delay = GetRetryDelayAfterFailure(completedAttempts);
        return delay.HasValue ? nowUtc.Add(delay.Value) : null;
    }
}
