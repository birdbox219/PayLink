using PayLink.Domain.Notifications;

namespace PayLink.Application.Notifications;

public interface INotificationTemplateRenderer
{
    RenderedNotification Render(PaymentOutcomeNotification notification);
}

public interface INotificationProvider
{
    NotificationChannel Channel { get; }

    Task<ProviderDeliveryResult> SendAsync(NotificationDispatchRequest request, CancellationToken cancellationToken);
}

public interface INotificationService
{
    Task<NotificationProcessResult> NotifyPaymentOutcomeAsync(
        PaymentOutcomeNotification notification,
        CancellationToken cancellationToken);

    Task<int> ProcessDueDeliveriesAsync(int batchSize, CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationDeliveryView>> GetDeliveriesByPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken);
}

public interface IDeliveryDestinationService
{
    Task<DeliveryDestinationDto> RegisterAsync(
        Guid userId,
        NotificationChannel channel,
        string addressOrToken,
        CancellationToken cancellationToken);

    Task<bool> RemoveAsync(Guid userId, Guid destinationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeliveryDestinationDto>> ListForUserAsync(
        Guid userId,
        CancellationToken cancellationToken);
}
