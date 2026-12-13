using PayLink.Domain.Notifications;

namespace PayLink.Application.Notifications;

public sealed record ResolvedDestination(Guid? DestinationId, string AddressOrToken);

public sealed record NewNotificationDelivery(
    Guid Id,
    Guid EventId,
    Guid PaymentId,
    string PaymentReference,
    Guid? DestinationId,
    NotificationChannel Channel,
    string DestinationKey,
    string? DestinationAddress,
    string TemplateCode,
    string Title,
    string Body,
    DateTimeOffset CreatedAtUtc);

public sealed record StoredNotificationDelivery(
    Guid Id,
    Guid EventId,
    Guid PaymentId,
    string PaymentReference,
    Guid? DestinationId,
    NotificationChannel Channel,
    string DestinationKey,
    string? DestinationAddress,
    string TemplateCode,
    string Title,
    string Body,
    NotificationDeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset? NextRetryAtUtc,
    DateTimeOffset CreatedAtUtc);

public sealed record DeliveryCreationResult(
    StoredNotificationDelivery Delivery,
    bool AlreadyExisted);

public interface INotificationStore
{
    Task<ResolvedDestination?> FindActiveDestinationAsync(
        Guid userId,
        NotificationChannel channel,
        CancellationToken cancellationToken);

    Task<DeliveryCreationResult> CreateDeliveryIfAbsentAsync(
        NewNotificationDelivery delivery,
        CancellationToken cancellationToken);

    Task<bool> TryBeginAttemptAsync(
        Guid deliveryId,
        int expectedAttemptCount,
        DateTimeOffset nowUtc,
        DateTimeOffset staleSendingCutoffUtc,
        CancellationToken cancellationToken);

    Task RecordAttemptResultAsync(
        Guid deliveryId,
        int attemptNumber,
        DateTimeOffset attemptedAtUtc,
        bool succeeded,
        string? providerReference,
        string? failureReason,
        NotificationDeliveryStatus nextStatus,
        DateTimeOffset? nextRetryAtUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredNotificationDelivery>> GetDueDeliveriesAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleSendingCutoffUtc,
        int batchSize,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationDeliveryView>> GetByPaymentIdAsync(
        Guid paymentId,
        CancellationToken cancellationToken);
}
