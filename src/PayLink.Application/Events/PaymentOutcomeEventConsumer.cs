using System.Text.Json;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;

namespace PayLink.Application.Events;

public enum EventConsumeOutcome
{
    Ack = 1,
    Retry = 2,
    DeadLetter = 3
}

public sealed record EventConsumeDecision(
    EventConsumeOutcome Outcome,
    string Reason,
    bool Deduplicated = false);

public sealed class PaymentOutcomeEventConsumer(
    IConsumerInbox inbox,
    INotificationService notifications,
    TimeProvider clock,
    int maxConsumerRetries = 3)
{
    public const string ConsumerName = "notifications";

    public async Task<EventConsumeDecision> HandleAsync(
        byte[] body,
        int deliveryAttempt,
        CancellationToken cancellationToken)
    {
        IntegrationEventEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<IntegrationEventEnvelope>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return new EventConsumeDecision(EventConsumeOutcome.DeadLetter, "malformed_envelope");
        }

        if (envelope is null
            || envelope.EventId == Guid.Empty
            || string.IsNullOrWhiteSpace(envelope.Type)
            || string.IsNullOrWhiteSpace(envelope.PayloadJson))
        {
            return new EventConsumeDecision(EventConsumeOutcome.DeadLetter, "invalid_envelope");
        }

        if (envelope.Version != PaymentEventTypes.CurrentVersion)
        {
            return new EventConsumeDecision(EventConsumeOutcome.DeadLetter, $"unsupported_version:{envelope.Version}");
        }

        PaymentOutcomeNotification? notification;
        try
        {
            notification = MapToNotification(envelope);
        }
        catch (JsonException)
        {
            return new EventConsumeDecision(EventConsumeOutcome.DeadLetter, "malformed_payload");
        }

        if (notification is null)
        {
            return new EventConsumeDecision(EventConsumeOutcome.DeadLetter, $"unsupported_or_invalid_event:{envelope.Type}");
        }

        try
        {
            if (await inbox.HasHandledAsync(envelope.EventId, ConsumerName, cancellationToken))
            {
                return new EventConsumeDecision(EventConsumeOutcome.Ack, "already_handled", Deduplicated: true);
            }

            await notifications.NotifyPaymentOutcomeAsync(notification, cancellationToken);
            await inbox.MarkHandledAsync(envelope.EventId, ConsumerName, clock.GetUtcNow(), cancellationToken);
            return new EventConsumeDecision(EventConsumeOutcome.Ack, "processed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (deliveryAttempt >= maxConsumerRetries)
            {
                return new EventConsumeDecision(
                    EventConsumeOutcome.DeadLetter,
                    $"retry_exhausted:{exception.GetType().Name}");
            }

            return new EventConsumeDecision(
                EventConsumeOutcome.Retry,
                $"transient_failure:{exception.GetType().Name}");
        }
    }

    private static PaymentOutcomeNotification? MapToNotification(IntegrationEventEnvelope envelope)
    {
        switch (envelope.Type)
        {
            case PaymentEventTypes.PaymentCompleted:
                {
                    var payload = JsonSerializer.Deserialize<PaymentCompletedEvent>(envelope.PayloadJson, JsonSerializerOptions.Web);
                    if (!IsValidBase(payload?.PaymentId, payload?.PaymentReference, payload?.BillerOrServiceName,
                        payload?.Principal, payload?.Fee, payload?.Total, payload?.Currency, payload?.PayerUserId))
                    {
                        return null;
                    }

                    return new PaymentOutcomeNotification(
                        envelope.EventId,
                        payload!.PaymentId,
                        payload.PaymentReference,
                        NotificationOutcomeKind.Completed,
                        payload.BillerOrServiceName,
                        payload.Principal,
                        payload.Fee,
                        payload.Total,
                        payload.Currency,
                        payload.PaymentStatus,
                        payload.PaymentTimestampUtc,
                        payload.PayerUserId,
                        payload.AgentUserId,
                        payload.SmsDestination);
                }

            case PaymentEventTypes.PaymentFailed:
                {
                    var payload = JsonSerializer.Deserialize<PaymentFailedEvent>(envelope.PayloadJson, JsonSerializerOptions.Web);
                    if (!IsValidBase(payload?.PaymentId, payload?.PaymentReference, payload?.BillerOrServiceName,
                        payload?.Principal, payload?.Fee, payload?.Total, payload?.Currency, payload?.PayerUserId))
                    {
                        return null;
                    }

                    return new PaymentOutcomeNotification(
                        envelope.EventId,
                        payload!.PaymentId,
                        payload.PaymentReference,
                        NotificationOutcomeKind.Refused,
                        payload.BillerOrServiceName,
                        payload.Principal,
                        payload.Fee,
                        payload.Total,
                        payload.Currency,
                        payload.PaymentStatus,
                        payload.PaymentTimestampUtc,
                        payload.PayerUserId,
                        payload.AgentUserId,
                        payload.SmsDestination,
                        RefusalReason: payload.RefusalReason);
                }

            default:
                return null;
        }
    }

    private static bool IsValidBase(
        Guid? paymentId,
        string? reference,
        string? billerName,
        decimal? principal,
        decimal? fee,
        decimal? total,
        string? currency,
        Guid? payerId) =>
        paymentId is { } pid && pid != Guid.Empty
        && !string.IsNullOrWhiteSpace(reference)
        && !string.IsNullOrWhiteSpace(billerName)
        && principal > 0
        && fee >= 0
        && total >= principal
        && currency == "EGP"
        && payerId is { } uid && uid != Guid.Empty;
}
