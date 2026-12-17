using System.Globalization;
using PayLink.Application.Accounts;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;

namespace PayLink.Infrastructure.Accounts;

/// <summary>
/// Delivers single-use expiring password reset credentials via the registered mock SMS notification provider.
/// </summary>
public sealed class NotificationProviderPasswordResetNotifier(
    IEnumerable<INotificationProvider> providers) : IPasswordResetNotifier
{
    private readonly INotificationProvider? smsProvider =
        providers.FirstOrDefault(provider => provider.Channel == NotificationChannel.Sms);

    public async Task SendResetTokenAsync(
        UserAccountRecord user,
        string rawResetToken,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken)
    {
        if (smsProvider is null)
        {
            return;
        }

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var request = new NotificationDispatchRequest(
            DeliveryId: deliveryId,
            EventId: eventId,
            PaymentId: user.Id,
            PaymentReference: $"PWD-{deliveryId:N}"[..16],
            Channel: NotificationChannel.Sms,
            Destination: user.Phone.Value,
            TemplateCode: "password_reset",
            Title: "PayLink Password Reset",
            Body: string.Create(
                CultureInfo.InvariantCulture,
                $"Use code {rawResetToken} to reset your PayLink password. Expires at {expiresAtUtc:O}."),
            AttemptNumber: 1);

        try
        {
            await smsProvider.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Keep the public password-reset request endpoint enumeration-safe.
        }
    }
}
