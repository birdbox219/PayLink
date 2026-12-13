using System.Collections.Concurrent;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;

namespace PayLink.Infrastructure.Notifications;

public sealed record MockSentNotification(
    Guid DeliveryId,
    Guid EventId,
    string PaymentReference,
    NotificationChannel Channel,
    string Destination,
    string TemplateCode,
    string Title,
    string Body,
    int AttemptNumber,
    string ProviderReference,
    DateTimeOffset SentAtUtc);

public sealed class MockSmsProvider(NotificationOptions options, TimeProvider clock) : INotificationProvider
{
    private readonly ConcurrentQueue<MockSentNotification> sent = new();

    public NotificationChannel Channel => NotificationChannel.Sms;

    public IReadOnlyCollection<MockSentNotification> SentMessages => sent.ToArray();

    public Task<ProviderDeliveryResult> SendAsync(
        NotificationDispatchRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (options.MockSms.ThrowException)
        {
            throw new InvalidOperationException("Simulated SMS provider exception.");
        }

        if (options.MockSms.FailAll)
        {
            return Task.FromResult(ProviderDeliveryResult.Failure(options.MockSms.FailureReason));
        }

        var providerRef = $"SMS-{request.PaymentReference}-{request.AttemptNumber}";
        sent.Enqueue(new MockSentNotification(
            request.DeliveryId,
            request.EventId,
            request.PaymentReference,
            NotificationChannel.Sms,
            request.Destination,
            request.TemplateCode,
            request.Title,
            request.Body,
            request.AttemptNumber,
            providerRef,
            clock.GetUtcNow()));

        return Task.FromResult(ProviderDeliveryResult.Success(providerRef));
    }
}

public sealed class MockPushProvider(NotificationOptions options, TimeProvider clock) : INotificationProvider
{
    private readonly ConcurrentQueue<MockSentNotification> sent = new();

    public NotificationChannel Channel => NotificationChannel.Push;

    public IReadOnlyCollection<MockSentNotification> SentMessages => sent.ToArray();

    public Task<ProviderDeliveryResult> SendAsync(
        NotificationDispatchRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (options.MockPush.ThrowException)
        {
            throw new InvalidOperationException("Simulated push provider exception.");
        }

        if (options.MockPush.FailAll)
        {
            return Task.FromResult(ProviderDeliveryResult.Failure(options.MockPush.FailureReason));
        }

        var providerRef = $"PUSH-{request.PaymentReference}-{request.AttemptNumber}";
        sent.Enqueue(new MockSentNotification(
            request.DeliveryId,
            request.EventId,
            request.PaymentReference,
            NotificationChannel.Push,
            request.Destination,
            request.TemplateCode,
            request.Title,
            request.Body,
            request.AttemptNumber,
            providerRef,
            clock.GetUtcNow()));

        return Task.FromResult(ProviderDeliveryResult.Success(providerRef));
    }
}
