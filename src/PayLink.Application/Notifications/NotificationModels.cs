using PayLink.Domain.Notifications;

namespace PayLink.Application.Notifications;

public sealed record PaymentOutcomeNotification(
    Guid EventId,
    Guid PaymentId,
    string PaymentReference,
    NotificationOutcomeKind Outcome,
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
    string? PushDeviceToken = null,
    string? RefusalReason = null);

public sealed record RenderedNotification(
    string TemplateCode,
    string Title,
    string Body);

public sealed record NotificationDispatchRequest(
    Guid DeliveryId,
    Guid EventId,
    Guid PaymentId,
    string PaymentReference,
    NotificationChannel Channel,
    string Destination,
    string TemplateCode,
    string Title,
    string Body,
    int AttemptNumber);

public sealed record ProviderDeliveryResult(
    bool Succeeded,
    string? ProviderReference = null,
    string? FailureReason = null)
{
    public static ProviderDeliveryResult Success(string? providerReference = null) =>
        new(true, providerReference, null);

    public static ProviderDeliveryResult Failure(string failureReason) =>
        new(false, null, failureReason);
}

public sealed record ChannelDeliverySummary(
    Guid DeliveryId,
    NotificationChannel Channel,
    NotificationDeliveryStatus Status,
    int AttemptCount,
    bool Deduplicated);

public sealed record NotificationProcessResult(
    Guid EventId,
    string PaymentReference,
    IReadOnlyList<ChannelDeliverySummary> Deliveries);

public sealed record DeliveryDestinationDto(
    Guid Id,
    Guid UserId,
    NotificationChannel Channel,
    string AddressOrToken,
    bool Enabled,
    DateTimeOffset CreatedAtUtc);

public sealed record DeliveryAttemptDto(
    int AttemptNumber,
    DateTimeOffset AttemptedAtUtc,
    string? ProviderReference,
    string Result);

public sealed record NotificationDeliveryView(
    Guid Id,
    Guid EventId,
    Guid PaymentId,
    string PaymentReference,
    NotificationChannel Channel,
    string DestinationKey,
    string TemplateCode,
    NotificationDeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset? NextRetryAtUtc,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<DeliveryAttemptDto> Attempts);
