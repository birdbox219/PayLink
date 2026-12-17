using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Events;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresPaymentDispatchStore(
    PayLinkDbContext database,
    IOutboxWriter outboxWriter) : IPaymentDispatchStore
{
    public async Task<Payment?> FindForDispatchAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);

        return row is null
            ? null
            : await PostgresLedgerHelper.RehydratePaymentAsync(database, row, cancellationToken);
    }

    public async Task<bool> TryMarkSentToBillerAsync(
        Payment payment,
        string dispatchReference,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {payment.Reference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || row.State != nameof(PaymentStateKind.FundsHeld))
        {
            return false;
        }

        var existingTransitions = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentReference == payment.Reference, cancellationToken);
        var expectedBeforeVersion = payment.Version - (payment.Transitions.Count - existingTransitions);
        if (row.Version != expectedBeforeVersion)
        {
            return false;
        }

        row.State = payment.StateKind.ToString();
        row.Version = payment.Version;

        await PostgresLedgerHelper.AppendTransitionsAsync(database, payment.Reference, payment.Transitions, cancellationToken);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatcher",
            EntityType = "Payment",
            EntityRef = payment.Reference,
            CorrelationId = dispatchReference,
            AtUtc = atUtc,
            Action = "payment_dispatched",
            Reason = "Claimed FundsHeld payment and sent principal to biller.",
            MaskedBefore = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.FundsHeld) }),
            MaskedAfter = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.SentToBiller), dispatchRef = dispatchReference })
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryApplyCompletionAsync(
        Payment payment,
        string? externalReference,
        string evidenceReference,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {payment.Reference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || (row.State != nameof(PaymentStateKind.SentToBiller) && row.State != nameof(PaymentStateKind.Unknown)))
        {
            return false;
        }

        var existingTransitions = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentReference == payment.Reference, cancellationToken);
        var expectedBeforeVersion = payment.Version - (payment.Transitions.Count - existingTransitions);
        if (row.Version != expectedBeforeVersion)
        {
            return false;
        }

        // Consistent lock order: Payments -> Wallets
        await PostgresLedgerHelper.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var previousState = row.State;
        row.State = payment.StateKind.ToString();
        row.Version = payment.Version;
        row.Commission = payment.Commission;
        if (!string.IsNullOrWhiteSpace(externalReference))
        {
            row.ExternalReference = externalReference.Trim();
        }

        await PostgresLedgerHelper.AppendTransitionsAsync(database, payment.Reference, payment.Transitions, cancellationToken);

        var currency = row.Currency.Trim();
        var (availableAccount, heldAccount) = await PostgresLedgerHelper.EnsureWalletAccountsAsync(
            database, row.FundingWalletId, currency, cancellationToken);
        var billerPayable = await PostgresLedgerHelper.EnsureSystemAccountAsync(
            database, "BillerPayable", $"system:biller-payable:{row.BillerCode}", currency, cancellationToken);
        var feeIncome = await PostgresLedgerHelper.EnsureSystemAccountAsync(
            database, "FeeIncome", "system:fee-income", currency, cancellationToken);

        var lines = new List<PostgresLedgerHelper.JournalPostingLine>
        {
            new(heldAccount.Id, -row.Total),
            new(billerPayable.Id, row.Principal)
        };
        if (row.Fee > 0m)
        {
            lines.Add(new(feeIncome.Id, row.Fee));
        }

        if (row.Commission > 0m)
        {
            var commissionExpense = await PostgresLedgerHelper.EnsureSystemAccountAsync(
                database, "CommissionExpense", "system:commission-expense", currency, cancellationToken);
            lines.Add(new(commissionExpense.Id, -row.Commission));
            lines.Add(new(availableAccount.Id, row.Commission));
            await PostgresRefundPosting.RecoverAsync(database, row.FundingWalletId, row.Commission,
                $"CAP-{row.Reference}", atUtc, cancellationToken);
        }

        PostgresLedgerHelper.StageBalancedJournal(
            database,
            eventReference: $"CAP-{row.Reference}",
            kind: "Capture",
            paymentId: row.Id,
            reversesId: null,
            currency: currency,
            postedAtUtc: atUtc,
            lines: lines);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatcher",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidenceReference,
            AtUtc = atUtc,
            Action = "payment_completed",
            Reason = "Confirmed biller success; captured held funds.",
            MaskedBefore = JsonSerializer.Serialize(new { state = previousState }),
            MaskedAfter = JsonSerializer.Serialize(new
            {
                state = nameof(PaymentStateKind.Completed),
                externalReference = row.ExternalReference,
                commission = row.Commission
            })
        });

        PostgresLedgerHelper.StageCompletedOutboxEvent(database, outboxWriter, row, atUtc, evidenceReference);

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryApplyRefusalAndReleaseAsync(
        Payment payment,
        string reason,
        string evidenceReference,
        string releaseReference,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {payment.Reference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || (row.State != nameof(PaymentStateKind.SentToBiller) && row.State != nameof(PaymentStateKind.Unknown)))
        {
            return false;
        }

        var existingTransitions = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentReference == payment.Reference, cancellationToken);
        var expectedBeforeVersion = payment.Version - (payment.Transitions.Count - existingTransitions);
        if (row.Version != expectedBeforeVersion)
        {
            return false;
        }

        // Consistent lock order: Payments -> Wallets
        await PostgresLedgerHelper.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        var previousState = row.State;
        row.State = payment.StateKind.ToString();
        row.Version = payment.Version;
        row.Commission = 0.00m;
        row.FailureReason = reason.Trim();

        await PostgresLedgerHelper.AppendTransitionsAsync(database, payment.Reference, payment.Transitions, cancellationToken);

        var currency = row.Currency.Trim();
        var (availableAccount, heldAccount) = await PostgresLedgerHelper.EnsureWalletAccountsAsync(
            database, row.FundingWalletId, currency, cancellationToken);

        var holdJournalId = await database.Journals.AsNoTracking()
            .Where(j => j.EventReference == $"HOLD-{row.Reference}")
            .Select(j => (Guid?)j.Id)
            .SingleOrDefaultAsync(cancellationToken);

        PostgresLedgerHelper.StageBalancedJournal(
            database,
            eventReference: releaseReference,
            kind: "Release",
            paymentId: row.Id,
            reversesId: holdJournalId,
            currency: currency,
            postedAtUtc: atUtc,
            lines:
            [
                new(heldAccount.Id, -row.Total),
                new(availableAccount.Id, row.Total)
            ]);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatcher",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidenceReference,
            AtUtc = atUtc,
            Action = "payment_refunded",
            Reason = reason.Trim(),
            MaskedBefore = JsonSerializer.Serialize(new { state = previousState }),
            MaskedAfter = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.Refunded), releaseRef = releaseReference })
        });

        PostgresLedgerHelper.StageFailedOutboxEvent(database, outboxWriter, row, reason.Trim(), atUtc, evidenceReference);

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryMarkUnknownAndScheduleChecksAsync(
        Payment payment,
        string reason,
        string evidenceReference,
        IReadOnlyList<ScheduledStatusCheck> statusChecks,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var row = await database.Payments
            .FromSqlInterpolated($"SELECT * FROM payments WHERE \"Reference\" = {payment.Reference} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null || row.State != nameof(PaymentStateKind.SentToBiller))
        {
            return false;
        }

        var existingTransitions = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentReference == payment.Reference, cancellationToken);
        var expectedBeforeVersion = payment.Version - (payment.Transitions.Count - existingTransitions);
        if (row.Version != expectedBeforeVersion)
        {
            return false;
        }

        row.State = nameof(PaymentStateKind.Unknown);
        row.Version = payment.Version;
        row.FirstUncertainAtUtc ??= payment.FirstUncertainAtUtc ?? atUtc;

        await PostgresLedgerHelper.AppendTransitionsAsync(database, payment.Reference, payment.Transitions, cancellationToken);

        foreach (var check in statusChecks)
        {
            var exists = await database.PaymentRetrySchedules.AsNoTracking()
                .AnyAsync(s => s.PaymentReference == check.PaymentReference && s.AttemptNumber == check.AttemptNumber, cancellationToken);
            if (!exists)
            {
                database.PaymentRetrySchedules.Add(new PaymentRetryScheduleRow
                {
                    PaymentReference = check.PaymentReference,
                    AttemptNumber = check.AttemptNumber,
                    BillerCode = check.BillerCode,
                    DueAtUtc = check.DueAtUtc,
                    Status = "Pending"
                });
            }
        }

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatcher",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = evidenceReference,
            AtUtc = atUtc,
            Action = "payment_unknown",
            Reason = reason.Trim(),
            MaskedBefore = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.SentToBiller) }),
            MaskedAfter = JsonSerializer.Serialize(new { state = nameof(PaymentStateKind.Unknown), scheduledChecks = statusChecks.Count })
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task CompleteStatusCheckAttemptAsync(
        string paymentReference,
        int attemptNumber,
        bool cancelRemaining,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        await database.PaymentRetrySchedules
            .Where(row => row.PaymentReference == paymentReference && row.AttemptNumber == attemptNumber && row.Status == "Pending")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, "Completed")
                .SetProperty(row => row.CompletedAtUtc, now),
                cancellationToken);

        if (cancelRemaining)
        {
            await database.PaymentRetrySchedules
                .Where(row => row.PaymentReference == paymentReference && row.Status == "Pending")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, "Cancelled")
                    .SetProperty(row => row.CompletedAtUtc, now),
                    cancellationToken);
        }
    }

    public async Task<IReadOnlyList<string>> ListPendingDispatchesAsync(int batchSize, CancellationToken cancellationToken = default) =>
        await database.Payments.AsNoTracking()
            .Where(row => row.BillerCode != "netco" && row.State == nameof(PaymentStateKind.FundsHeld))
            .OrderBy(row => row.CreatedAt)
            .Take(batchSize)
            .Select(row => row.Reference)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<(string PaymentReference, int AttemptNumber)>> ListDueStatusChecksAsync(
        DateTimeOffset nowUtc,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        var rows = await database.PaymentRetrySchedules.AsNoTracking()
            .Where(row => row.Status == "Pending" && row.DueAtUtc <= nowUtc)
            .OrderBy(row => row.DueAtUtc)
            .Take(batchSize)
            .Select(row => new { row.PaymentReference, row.AttemptNumber })
            .ToListAsync(cancellationToken);

        return rows.Select(item => (item.PaymentReference, item.AttemptNumber)).ToArray();
    }

    public async Task<IReadOnlyList<string>> ListOverduePendingCallbacksAsync(
        DateTimeOffset cutoffUtc,
        int batchSize,
        CancellationToken cancellationToken = default) =>
        await database.Payments.AsNoTracking()
            .Where(row => row.BillerCode != "netco" && row.State == nameof(PaymentStateKind.SentToBiller) && row.CreatedAt <= cutoffUtc)
            .OrderBy(row => row.CreatedAt)
            .Take(batchSize)
            .Select(row => row.Reference)
            .ToListAsync(cancellationToken);
}
