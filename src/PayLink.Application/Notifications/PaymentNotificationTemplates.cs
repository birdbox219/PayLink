using System.Globalization;
using PayLink.Domain.Notifications;

namespace PayLink.Application.Notifications;

public sealed class PaymentNotificationTemplates : INotificationTemplateRenderer
{
    public const string CompletedTemplateCode = "payment_completed_receipt";
    public const string RefusedTemplateCode = "payment_refused_notice";

    public RenderedNotification Render(PaymentOutcomeNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var principal = notification.Principal.ToString("F2", CultureInfo.InvariantCulture);
        var fee = notification.Fee.ToString("F2", CultureInfo.InvariantCulture);
        var total = notification.Total.ToString("F2", CultureInfo.InvariantCulture);
        var timestamp = notification.PaymentTimestampUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        return notification.Outcome switch
        {
            NotificationOutcomeKind.Completed => new RenderedNotification(
                CompletedTemplateCode,
                $"Payment receipt: {notification.PaymentReference}",
                $"Payment {notification.PaymentReference} for {notification.BillerOrServiceName} is {notification.PaymentStatus}. " +
                $"Principal: {principal} {notification.Currency}, Service fee: {fee} {notification.Currency}, " +
                $"Total paid: {total} {notification.Currency}. Timestamp: {timestamp}."),

            NotificationOutcomeKind.Refused => new RenderedNotification(
                RefusedTemplateCode,
                $"Payment refused: {notification.PaymentReference}",
                $"Payment {notification.PaymentReference} for {notification.BillerOrServiceName} was refused ({notification.PaymentStatus}). " +
                $"No funds were charged (requested amount: {total} {notification.Currency}, principal: {principal} {notification.Currency}, fee: {fee} {notification.Currency}). " +
                $"Reason: {(string.IsNullOrWhiteSpace(notification.RefusalReason) ? "biller_refused" : notification.RefusalReason)}. " +
                $"Timestamp: {timestamp}."),

            _ => throw new ArgumentOutOfRangeException(nameof(notification), "Unsupported payment notification outcome.")
        };
    }
}
