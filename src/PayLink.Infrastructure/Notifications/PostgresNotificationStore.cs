using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Notifications;

public sealed class PostgresNotificationStore(PayLinkDbContext database, TimeProvider clock)
    : INotificationStore, IDeliveryDestinationService
{
    public async Task<DeliveryDestinationDto> RegisterAsync(
        Guid userId,
        NotificationChannel channel,
        string addressOrToken,
        CancellationToken cancellationToken)
    {
        var normalized = addressOrToken.Trim();
        var channelName = channel.ToString();
        var existing = await database.DeliveryDestinations
            .SingleOrDefaultAsync(row =>
                row.UserId == userId && row.Channel == channelName && row.AddressOrToken == normalized,
                cancellationToken);

        if (existing is not null)
        {
            if (!existing.Enabled)
            {
                existing.Enabled = true;
                await database.SaveChangesAsync(cancellationToken);
            }

            return ToDto(existing);
        }

        var row = new DeliveryDestinationRow
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Channel = channelName,
            AddressOrToken = normalized,
            Enabled = true,
            CreatedAt = clock.GetUtcNow()
        };

        database.DeliveryDestinations.Add(row);
        await database.SaveChangesAsync(cancellationToken);
        return ToDto(row);
    }

    public async Task<bool> RemoveAsync(Guid userId, Guid destinationId, CancellationToken cancellationToken)
    {
        var row = await database.DeliveryDestinations
            .SingleOrDefaultAsync(item => item.Id == destinationId && item.UserId == userId, cancellationToken);

        if (row is null)
        {
            return false;
        }

        row.Enabled = false;
        await database.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DeliveryDestinationDto>> ListForUserAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var rows = await database.DeliveryDestinations
            .AsNoTracking()
            .Where(row => row.UserId == userId && row.Enabled)
            .OrderByDescending(row => row.CreatedAt)
            .ToListAsync(cancellationToken);

        return rows.Select(ToDto).ToArray();
    }

    public async Task<ResolvedDestination?> FindActiveDestinationAsync(
        Guid userId,
        NotificationChannel channel,
        CancellationToken cancellationToken)
    {
        var channelName = channel.ToString();
        var row = await database.DeliveryDestinations
            .AsNoTracking()
            .Where(item => item.UserId == userId && item.Channel == channelName && item.Enabled)
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (row is not null)
        {
            return new ResolvedDestination(row.Id, row.AddressOrToken);
        }

        if (channel == NotificationChannel.Sms)
        {
            var userPhone = await database.Users
                .AsNoTracking()
                .Where(user => user.Id == userId)
                .Select(user => user.NormalizedPhone)
                .SingleOrDefaultAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(userPhone))
            {
                return new ResolvedDestination(null, userPhone);
            }
        }

        return null;
    }

    public async Task<DeliveryCreationResult> CreateDeliveryIfAbsentAsync(
        NewNotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        var channelName = delivery.Channel.ToString();
        var existing = await database.NotificationDeliveries
            .AsNoTracking()
            .SingleOrDefaultAsync(row =>
                row.EventId == delivery.EventId &&
                row.Channel == channelName &&
                row.DestinationKey == delivery.DestinationKey,
                cancellationToken);

        if (existing is not null)
        {
            return new DeliveryCreationResult(ToStored(existing), AlreadyExisted: true);
        }

        var row = new NotificationDeliveryRow
        {
            Id = delivery.Id,
            EventId = delivery.EventId,
            PaymentId = delivery.PaymentId,
            PaymentReference = delivery.PaymentReference,
            DestinationId = delivery.DestinationId,
            Channel = channelName,
            DestinationKey = delivery.DestinationKey,
            DestinationAddress = delivery.DestinationAddress,
            TemplateCode = delivery.TemplateCode,
            Title = delivery.Title,
            Body = delivery.Body,
            Status = nameof(NotificationDeliveryStatus.Pending),
            AttemptCount = 0,
            NextRetryAt = null,
            UpdatedAt = delivery.CreatedAtUtc,
            CreatedAt = delivery.CreatedAtUtc
        };

        database.NotificationDeliveries.Add(row);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            database.Entry(row).State = EntityState.Detached;
            return new DeliveryCreationResult(ToStored(row), AlreadyExisted: false);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            database.Entry(row).State = EntityState.Detached;
            var winner = await database.NotificationDeliveries
                .AsNoTracking()
                .SingleAsync(item =>
                    item.EventId == delivery.EventId &&
                    item.Channel == channelName &&
                    item.DestinationKey == delivery.DestinationKey,
                    cancellationToken);

            return new DeliveryCreationResult(ToStored(winner), AlreadyExisted: true);
        }
    }

    public async Task<bool> TryBeginAttemptAsync(
        Guid deliveryId,
        int expectedAttemptCount,
        DateTimeOffset nowUtc,
        DateTimeOffset staleSendingCutoffUtc,
        CancellationToken cancellationToken)
    {
        var pending = nameof(NotificationDeliveryStatus.Pending);
        var retrying = nameof(NotificationDeliveryStatus.Retrying);
        var sending = nameof(NotificationDeliveryStatus.Sending);

        var updated = await database.NotificationDeliveries
            .Where(row =>
                row.Id == deliveryId &&
                row.AttemptCount == expectedAttemptCount &&
                (row.Status == pending ||
                 row.Status == retrying ||
                 (row.Status == sending && row.UpdatedAt <= staleSendingCutoffUtc)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, sending)
                .SetProperty(row => row.NextRetryAt, (DateTimeOffset?)null)
                .SetProperty(row => row.UpdatedAt, nowUtc),
                cancellationToken);

        return updated == 1;
    }

    public async Task RecordAttemptResultAsync(
        Guid deliveryId,
        int attemptNumber,
        DateTimeOffset attemptedAtUtc,
        bool succeeded,
        string? providerReference,
        string? failureReason,
        NotificationDeliveryStatus nextStatus,
        DateTimeOffset? nextRetryAtUtc,
        CancellationToken cancellationToken)
    {
        var row = await database.NotificationDeliveries
            .SingleAsync(item => item.Id == deliveryId, cancellationToken);

        row.Status = nextStatus.ToString();
        row.AttemptCount = attemptNumber;
        row.NextRetryAt = nextRetryAtUtc;
        row.UpdatedAt = attemptedAtUtc;

        database.DeliveryAttempts.Add(new DeliveryAttemptRow
        {
            DeliveryId = deliveryId,
            AttemptNo = attemptNumber,
            AttemptedAt = attemptedAtUtc,
            ProviderRef = providerReference,
            Result = succeeded ? "Delivered" : $"Failed: {failureReason ?? "unknown"}"
        });

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredNotificationDelivery>> GetDueDeliveriesAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleSendingCutoffUtc,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var pending = nameof(NotificationDeliveryStatus.Pending);
        var retrying = nameof(NotificationDeliveryStatus.Retrying);
        var sending = nameof(NotificationDeliveryStatus.Sending);

        var rows = await database.NotificationDeliveries
            .AsNoTracking()
            .Where(row =>
                row.Status == pending ||
                (row.Status == retrying && row.NextRetryAt <= nowUtc) ||
                (row.Status == sending && row.UpdatedAt <= staleSendingCutoffUtc))
            .OrderBy(row => row.CreatedAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        return rows.Select(ToStored).ToArray();
    }

    public async Task<IReadOnlyList<NotificationDeliveryView>> GetByPaymentIdAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        var deliveries = await database.NotificationDeliveries
            .AsNoTracking()
            .Where(row => row.PaymentId == paymentId)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync(cancellationToken);

        if (deliveries.Count == 0)
        {
            return [];
        }

        var ids = deliveries.Select(row => row.Id).ToArray();
        var attempts = await database.DeliveryAttempts
            .AsNoTracking()
            .Where(attempt => ids.Contains(attempt.DeliveryId))
            .OrderBy(attempt => attempt.AttemptNo)
            .ToListAsync(cancellationToken);

        var attemptsByDelivery = attempts.ToLookup(attempt => attempt.DeliveryId);

        return deliveries.Select(row => new NotificationDeliveryView(
            row.Id,
            row.EventId,
            row.PaymentId,
            row.PaymentReference,
            Enum.Parse<NotificationChannel>(row.Channel),
            row.DestinationKey,
            row.TemplateCode,
            Enum.Parse<NotificationDeliveryStatus>(row.Status),
            row.AttemptCount,
            row.NextRetryAt,
            row.CreatedAt,
            attemptsByDelivery[row.Id]
                .Select(attempt => new DeliveryAttemptDto(
                    attempt.AttemptNo,
                    attempt.AttemptedAt,
                    attempt.ProviderRef,
                    attempt.Result))
                .ToArray()))
            .ToArray();
    }

    private static DeliveryDestinationDto ToDto(DeliveryDestinationRow row) =>
        new(
            row.Id,
            row.UserId,
            Enum.Parse<NotificationChannel>(row.Channel),
            row.AddressOrToken,
            row.Enabled,
            row.CreatedAt);

    private static StoredNotificationDelivery ToStored(NotificationDeliveryRow row) =>
        new(
            row.Id,
            row.EventId,
            row.PaymentId,
            row.PaymentReference,
            row.DestinationId,
            Enum.Parse<NotificationChannel>(row.Channel),
            row.DestinationKey,
            row.DestinationAddress,
            row.TemplateCode,
            row.Title,
            row.Body,
            Enum.Parse<NotificationDeliveryStatus>(row.Status),
            row.AttemptCount,
            row.NextRetryAt,
            row.CreatedAt);

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
