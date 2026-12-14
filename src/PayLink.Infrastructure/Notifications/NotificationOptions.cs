using PayLink.Domain.Notifications;

namespace PayLink.Infrastructure.Notifications;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    public int MaxAttempts { get; set; } = 4;

    public int[] RetryDelaysSeconds { get; set; } = [60, 300, 900];

    public int PollIntervalSeconds { get; set; } = 5;

    public int BatchSize { get; set; } = 50;

    public int StaleSendingTimeoutSeconds { get; set; } = 60;

    public bool EnableBackgroundWorker { get; set; } = true;

    public MockProviderBehavior MockSms { get; set; } = new() { FailureReason = "sms_provider_unavailable" };

    public MockProviderBehavior MockPush { get; set; } = new() { FailureReason = "push_provider_unavailable" };

    public NotificationRetryPolicy ToRetryPolicy() =>
        new(MaxAttempts, RetryDelaysSeconds.Select(seconds => TimeSpan.FromSeconds(seconds)).ToArray());
}

public sealed class MockProviderBehavior
{
    public bool FailAll { get; set; }

    public bool ThrowException { get; set; }

    public string FailureReason { get; set; } = "provider_unavailable";
}
