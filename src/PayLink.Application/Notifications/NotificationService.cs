using System.Security.Cryptography;
using System.Text;
using PayLink.Domain.Notifications;

namespace PayLink.Application.Notifications;

public sealed class NotificationService(
    INotificationStore store,
    INotificationTemplateRenderer templates,
    IEnumerable<INotificationProvider> providers,
    NotificationRetryPolicy retryPolicy,
    TimeProvider clock,
    TimeSpan? staleSendingTimeout = null) : INotificationService
{
    private readonly Dictionary<NotificationChannel, INotificationProvider> providersByChannel =
        providers.ToDictionary(provider => provider.Channel);

    private readonly TimeSpan sendingTimeout = staleSendingTimeout ?? TimeSpan.FromMinutes(1);

    public async Task<NotificationProcessResult> NotifyPaymentOutcomeAsync(
        PaymentOutcomeNotification notification,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var rendered = templates.Render(notification);
        var now = clock.GetUtcNow();

        var smsTarget = await ResolveChannelTargetAsync(
            NotificationChannel.Sms,
            notification.PayerUserId,
            notification.SmsDestination,
            cancellationToken);

        var pushUserId = notification.AgentUserId ?? notification.PayerUserId;
        var pushTarget = await ResolveChannelTargetAsync(
            NotificationChannel.Push,
            pushUserId,
            notification.PushDeviceToken,
            cancellationToken);

        var summaries = new List<ChannelDeliverySummary>(2);

        foreach (var (channel, targetUserId, resolved) in new[]
        {
            (NotificationChannel.Sms, notification.PayerUserId, smsTarget),
            (NotificationChannel.Push, pushUserId, pushTarget)
        })
        {
            var destinationKey = BuildDestinationKey(channel, targetUserId, resolved);
            var creation = await store.CreateDeliveryIfAbsentAsync(
                new NewNotificationDelivery(
                    Guid.NewGuid(),
                    notification.EventId,
                    notification.PaymentId,
                    notification.PaymentReference,
                    resolved?.DestinationId,
                    channel,
                    destinationKey,
                    resolved?.AddressOrToken,
                    rendered.TemplateCode,
                    rendered.Title,
                    rendered.Body,
                    now),
                cancellationToken);

            if (creation.AlreadyExisted)
            {
                summaries.Add(new ChannelDeliverySummary(
                    creation.Delivery.Id,
                    channel,
                    creation.Delivery.Status,
                    creation.Delivery.AttemptCount,
                    Deduplicated: true));
                continue;
            }

            var updated = await DispatchAttemptAsync(creation.Delivery, cancellationToken);
            summaries.Add(new ChannelDeliverySummary(
                updated.Id,
                channel,
                updated.Status,
                updated.AttemptCount,
                Deduplicated: false));
        }

        return new NotificationProcessResult(notification.EventId, notification.PaymentReference, summaries);
    }

    public async Task<int> ProcessDueDeliveriesAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (batchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be at least 1.");
        }

        var now = clock.GetUtcNow();
        var due = await store.GetDueDeliveriesAsync(now, now.Subtract(sendingTimeout), batchSize, cancellationToken);

        var processed = 0;
        foreach (var delivery in due)
        {
            await DispatchAttemptAsync(delivery, cancellationToken);
            processed++;
        }

        return processed;
    }

    public Task<IReadOnlyList<NotificationDeliveryView>> GetDeliveriesByPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken) =>
        store.GetByPaymentIdAsync(paymentId, cancellationToken);

    private async Task<ResolvedDestination?> ResolveChannelTargetAsync(
        NotificationChannel channel,
        Guid userId,
        string? explicitDestination,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitDestination))
        {
            return new ResolvedDestination(null, explicitDestination.Trim());
        }

        return await store.FindActiveDestinationAsync(userId, channel, cancellationToken);
    }

    private async Task<StoredNotificationDelivery> DispatchAttemptAsync(
        StoredNotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        var state = new NotificationDeliveryState(delivery.Status, delivery.AttemptCount, delivery.NextRetryAtUtc);
        if (state.IsTerminal)
        {
            return delivery;
        }

        var now = clock.GetUtcNow();
        var staleCutoff = now.Subtract(sendingTimeout);
        if (!await store.TryBeginAttemptAsync(delivery.Id, delivery.AttemptCount, now, staleCutoff, cancellationToken))
        {
            return delivery;
        }

        if (state.Status == NotificationDeliveryStatus.Sending)
        {
            state = new NotificationDeliveryState(NotificationDeliveryStatus.Retrying, delivery.AttemptCount, null);
        }

        if (state.AttemptCount >= retryPolicy.MaxAttempts)
        {
            await store.RecordAttemptResultAsync(
                delivery.Id,
                state.AttemptCount,
                now,
                succeeded: false,
                providerReference: null,
                failureReason: "max_attempts_reached",
                NotificationDeliveryStatus.Undelivered,
                nextRetryAtUtc: null,
                cancellationToken);

            return delivery with { Status = NotificationDeliveryStatus.Undelivered, NextRetryAtUtc = null };
        }

        state.BeginAttempt(retryPolicy);
        var attemptNumber = state.AttemptCount + 1;

        var destination = delivery.DestinationAddress;
        ProviderDeliveryResult result;
        if (string.IsNullOrWhiteSpace(destination))
        {
            state.MarkFailed(clock.GetUtcNow(), new NotificationRetryPolicy(1, []));
            await store.RecordAttemptResultAsync(
                delivery.Id,
                state.AttemptCount,
                clock.GetUtcNow(),
                succeeded: false,
                providerReference: null,
                failureReason: "missing_destination",
                NotificationDeliveryStatus.Undelivered,
                nextRetryAtUtc: null,
                cancellationToken);

            return delivery with
            {
                Status = NotificationDeliveryStatus.Undelivered,
                AttemptCount = state.AttemptCount,
                NextRetryAtUtc = null
            };
        }

        if (!providersByChannel.TryGetValue(delivery.Channel, out var provider))
        {
            result = ProviderDeliveryResult.Failure("provider_not_configured");
        }
        else
        {
            result = await SafeSendAsync(provider, delivery, destination, attemptNumber, cancellationToken);
        }

        var completedAt = clock.GetUtcNow();
        if (result.Succeeded)
        {
            state.MarkDelivered();
        }
        else
        {
            state.MarkFailed(completedAt, retryPolicy);
        }

        await store.RecordAttemptResultAsync(
            delivery.Id,
            state.AttemptCount,
            completedAt,
            result.Succeeded,
            result.ProviderReference,
            result.FailureReason,
            state.Status,
            state.NextRetryAt,
            cancellationToken);

        return delivery with
        {
            Status = state.Status,
            AttemptCount = state.AttemptCount,
            NextRetryAtUtc = state.NextRetryAt
        };
    }

    private async Task<ProviderDeliveryResult> SafeSendAsync(
        INotificationProvider provider,
        StoredNotificationDelivery delivery,
        string destination,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = new NotificationDispatchRequest(
                delivery.Id,
                delivery.EventId,
                delivery.PaymentId,
                delivery.PaymentReference,
                delivery.Channel,
                destination,
                delivery.TemplateCode,
                delivery.Title,
                delivery.Body,
                attemptNumber);

            var outcome = await provider.SendAsync(request, cancellationToken);
            if (!outcome.Succeeded && string.IsNullOrWhiteSpace(outcome.FailureReason))
            {
                return ProviderDeliveryResult.Failure("provider_reported_failure");
            }

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ProviderDeliveryResult.Failure("provider_exception");
        }
    }

    private static string BuildDestinationKey(
        NotificationChannel channel,
        Guid targetUserId,
        ResolvedDestination? resolved)
    {
        if (resolved is null)
        {
            return $"{channel.ToString().ToLowerInvariant()}:missing:{targetUserId:N}";
        }

        if (resolved.DestinationId.HasValue)
        {
            return $"{channel.ToString().ToLowerInvariant()}:dest:{resolved.DestinationId.Value:N}";
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resolved.AddressOrToken.Trim())));
        return $"{channel.ToString().ToLowerInvariant()}:addr:{hash[..24]}";
    }
}
