using System.Text.Json;

namespace PayLink.Application.Events;

public static class PaymentEventTypes
{
    public const string ResourceTypePayment = "Payment";
    public const string PaymentCompleted = "PaymentCompleted";
    public const string PaymentFailed = "PaymentFailed";
    public const int CurrentVersion = 1;
}

public sealed record IntegrationEventEnvelope(
    Guid EventId,
    string Type,
    int Version,
    string ResourceType,
    string ResourceRef,
    string CorrelationId,
    DateTimeOffset OccurredAtUtc,
    string PayloadJson);

public sealed record PaymentCompletedEvent(
    Guid PaymentId,
    string PaymentReference,
    string BillerOrServiceName,
    decimal Principal,
    decimal Fee,
    decimal Total,
    string Currency,
    string PaymentStatus,
    DateTimeOffset PaymentTimestampUtc,
    Guid PayerUserId,
    Guid? AgentUserId = null,
    string? SmsDestination = null);

public sealed record PaymentFailedEvent(
    Guid PaymentId,
    string PaymentReference,
    string BillerOrServiceName,
    decimal Principal,
    decimal Fee,
    decimal Total,
    string Currency,
    string PaymentStatus,
    DateTimeOffset PaymentTimestampUtc,
    Guid PayerUserId,
    Guid? AgentUserId = null,
    string? SmsDestination = null,
    string RefusalReason = "biller_refused");

public static class OutboxEventFactory
{
    public static IntegrationEventEnvelope CreateCompleted(
        Guid eventId,
        string correlationId,
        PaymentCompletedEvent payload,
        DateTimeOffset occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new IntegrationEventEnvelope(
            eventId,
            PaymentEventTypes.PaymentCompleted,
            PaymentEventTypes.CurrentVersion,
            PaymentEventTypes.ResourceTypePayment,
            payload.PaymentReference,
            correlationId,
            occurredAtUtc,
            JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
    }

    public static IntegrationEventEnvelope CreateFailed(
        Guid eventId,
        string correlationId,
        PaymentFailedEvent payload,
        DateTimeOffset occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new IntegrationEventEnvelope(
            eventId,
            PaymentEventTypes.PaymentFailed,
            PaymentEventTypes.CurrentVersion,
            PaymentEventTypes.ResourceTypePayment,
            payload.PaymentReference,
            correlationId,
            occurredAtUtc,
            JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
    }
}
