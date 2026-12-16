using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Events;
using PayLink.Application.Payments;
using PayLink.Domain.Accounts;
using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PendingIdempotencyContext
{
    internal (Guid ActorId, string Operation, string Key, string IntentHash)? Current { get; set; }
}

public sealed class PostgresPaymentIdempotencyStore(
    PayLinkDbContext database,
    PendingIdempotencyContext pendingContext) : IPaymentIdempotencyStore
{
    public async Task<PaymentCreationResponse> GetOrCreateAsync(
        IdempotencyScope scope,
        string intentFingerprint,
        Func<Task<PaymentCreationResponse>> create,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(scope.ActorId, out var actorId))
        {
            throw new ArgumentException("ActorId must be a valid user GUID.", nameof(scope));
        }

        var existing = await FindExistingAsync(actorId, scope.Operation, scope.Key, cancellationToken);
        if (existing is not null)
        {
            return MapExisting(existing, intentFingerprint);
        }

        pendingContext.Current = (actorId, scope.Operation, scope.Key, intentFingerprint);
        try
        {
            return await create();
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            database.ChangeTracker.Clear();
            var raced = await FindExistingAsync(actorId, scope.Operation, scope.Key, cancellationToken);
            if (raced is not null)
            {
                return MapExisting(raced, intentFingerprint);
            }

            throw new IdempotencyConflictException();
        }
        finally
        {
            pendingContext.Current = null;
        }
    }

    private Task<IdempotencyRecordRow?> FindExistingAsync(
        Guid actorId,
        string operation,
        string key,
        CancellationToken cancellationToken) =>
        database.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.ActorId == actorId && row.Operation == operation && row.Key == key,
                cancellationToken);

    private static PaymentCreationResponse MapExisting(IdempotencyRecordRow existing, string intentFingerprint)
    {
        if (!string.Equals(existing.IntentHash, intentFingerprint, StringComparison.Ordinal))
        {
            throw new IdempotencyConflictException();
        }

        var location = string.IsNullOrWhiteSpace(existing.ResourceRef)
            ? string.Empty
            : $"/api/payments/{existing.ResourceRef}";
        return new PaymentCreationResponse(
            existing.ResponseStatus,
            existing.ResourceRef ?? string.Empty,
            location,
            existing.ResponseBody);
    }
}

public sealed class PostgresQuoteStore(PayLinkDbContext database) : IQuoteStore
{
    public async Task SaveAsync(Quote quote, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(quote.PayerId, out var payerId))
        {
            throw new ArgumentException("Quote PayerId must be a valid GUID.", nameof(quote));
        }

        database.Quotes.Add(new QuoteRow
        {
            Id = quote.QuoteId,
            PayerId = payerId,
            Channel = quote.Channel.ToString(),
            BillerCode = quote.BillerCode,
            ServiceCode = quote.ServiceCode,
            AccountReference = quote.AccountReference,
            InvoiceId = quote.InvoiceId,
            BillingPeriod = quote.BillingPeriod,
            Principal = quote.Principal,
            Fee = quote.Fee,
            Total = quote.Total,
            Commission = quote.Commission,
            Currency = quote.Currency,
            PricingVersion = quote.PricingVersion,
            RuleVersion = quote.RuleVersion,
            CreatedAt = quote.CreatedAtUtc,
            ExpiresAt = quote.ExpiresAtUtc,
            ConsumedAt = quote.ConsumedAtUtc
        });

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task<Quote?> FindAsync(string quoteId, CancellationToken cancellationToken = default)
    {
        var row = await database.Quotes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == quoteId, cancellationToken);

        return row is null ? null : MapQuote(row);
    }

    internal static Quote MapQuote(QuoteRow row) =>
        Quote.Rehydrate(
            row.Id,
            row.PayerId.ToString("D"),
            Enum.Parse<PaymentChannel>(row.Channel),
            row.BillerCode,
            row.ServiceCode,
            row.AccountReference,
            row.InvoiceId,
            row.BillingPeriod,
            row.Principal,
            row.Fee,
            row.Total,
            row.Commission,
            row.Currency,
            row.PricingVersion,
            row.RuleVersion,
            row.CreatedAt,
            row.ExpiresAt,
            row.ConsumedAt);
}

public sealed class PostgresPaymentAuthorizationUnitOfWork(
    PayLinkDbContext database,
    PendingIdempotencyContext pendingIdempotency) : IPaymentAuthorizationUnitOfWork
{
    public async Task<T> ExecuteInWalletTransactionAsync<T>(
        string payerId,
        Func<IPaymentAuthorizationTransaction, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var tx = new TransactionScope(database, pendingIdempotency);
        try
        {
            var result = await work(tx);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private sealed class TransactionScope(
        PayLinkDbContext database,
        PendingIdempotencyContext pendingIdempotency) : IPaymentAuthorizationTransaction
    {
        public async Task<WalletRiskSnapshot> LockWalletAndReadSnapshotAsync(
            string payerId,
            PaymentChannel channel,
            DateOnly cairoDate,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
        {
            var userId = Guid.Parse(payerId);
            var user = await database.Users.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == userId, cancellationToken)
                ?? throw new InvalidOperationException("Funding owner user was not found.");

            var wallet = await database.Wallets.AsNoTracking()
                .FirstOrDefaultAsync(row => row.OwnerId == userId && row.Currency == CurrencyCodes.Egp, cancellationToken)
                ?? throw new InvalidOperationException("Funding EGP wallet was not found.");

            await PostgresPaymentLedgerHelpers.LockWalletAsync(database, wallet.Id, cancellationToken);

            var available = await PostgresPaymentLedgerHelpers.ComputeBucketBalanceAsync(
                database, wallet.Id, WalletTopUpPolicy.AvailableKind, cancellationToken);

            var kycTier = string.Equals(user.KycLevel, nameof(PayLink.Domain.Accounts.KycTier.Verified), StringComparison.OrdinalIgnoreCase)
                ? PayLink.Domain.FraudChecks.KycTier.Verified
                : PayLink.Domain.FraudChecks.KycTier.Basic;

            var restrictionRows = await database.AccountRestrictions.AsNoTracking()
                .Where(row => row.UserId == userId && row.ClearedAt == null)
                .ToListAsync(cancellationToken);

            var restrictions = restrictionRows
                .Where(row => row.EndAt is null || row.EndAt.Value > nowUtc)
                .Select(row => new AccountRestriction(
                    Enum.TryParse<AccountRestrictionKind>(row.Type, true, out var rType) ? rType : AccountRestrictionKind.ManualBlock,
                    row.Reason ?? "Account restricted",
                    row.EndAt))
                .ToArray();

            var windowStart = nowUtc - TimeSpan.FromSeconds(60);
            var recentAttempts = await database.Payments.AsNoTracking()
                .CountAsync(
                    row => row.FundingWalletId == wallet.Id && row.CreatedAt > windowStart && row.CreatedAt <= nowUtc,
                    cancellationToken);

            var bucket = await database.DailyExposureBuckets.AsNoTracking()
                .SingleOrDefaultAsync(row => row.UserId == userId && row.BusinessDate == cairoDate, cancellationToken);
            var dailyExposureUsed = bucket is null ? 0.00m : bucket.ReservedAmount + bucket.ConsumedAmount;

            return new WalletRiskSnapshot(
                wallet.Id.ToString("D"),
                kycTier,
                available,
                restrictions,
                recentAttempts,
                dailyExposureUsed);
        }

        public async Task<Quote?> FindQuoteForUpdateAsync(string quoteId, CancellationToken cancellationToken = default)
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM quotes WHERE "Id" = {quoteId} FOR UPDATE""",
                cancellationToken);

            var row = await database.Quotes.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == quoteId, cancellationToken);
            return row is null ? null : PostgresQuoteStore.MapQuote(row);
        }

        public async Task<bool> HasActiveOrCompletedFixedInvoiceAsync(
            string billerCode,
            string invoiceId,
            string billingPeriod,
            CancellationToken cancellationToken = default) =>
            await database.Payments.AsNoTracking()
                .AnyAsync(row =>
                    row.BillerCode == billerCode &&
                    row.InvoiceId == invoiceId &&
                    row.BillingPeriod == billingPeriod &&
                    (row.State == nameof(PaymentStateKind.FundsHeld) ||
                     row.State == nameof(PaymentStateKind.SentToBiller) ||
                     row.State == nameof(PaymentStateKind.Unknown) ||
                     row.State == nameof(PaymentStateKind.Completed)),
                    cancellationToken);

        public async Task CommitAuthorizationAsync(
            PaymentAuthorizationCommit commit,
            CancellationToken cancellationToken = default)
        {
            var payment = commit.Payment;
            var payerId = Guid.Parse(payment.PayerId);
            var walletId = Guid.Parse(payment.FundingWalletId);
            var paymentId = Guid.NewGuid();

            var quoteRow = await database.Quotes.SingleAsync(item => item.Id == commit.ConsumedQuote.QuoteId, cancellationToken);
            quoteRow.ConsumedAt = commit.ConsumedQuote.ConsumedAtUtc;

            database.Payments.Add(new PaymentRow
            {
                Id = paymentId,
                Reference = payment.Reference,
                PayerId = payerId,
                AgentId = payment.Channel == PaymentChannel.RetailAgent ? payerId : null,
                FundingWalletId = walletId,
                Channel = payment.Channel.ToString(),
                State = payment.StateKind.ToString(),
                Version = payment.Version,
                BusinessDate = payment.BusinessDate,
                CreatedAt = payment.CreatedAtUtc,
                Principal = payment.Principal,
                Fee = payment.Fee,
                Total = payment.Total,
                Commission = payment.Commission,
                BillerCode = payment.BillerCode,
                ServiceCode = payment.ServiceCode,
                AccountReference = payment.AccountReference,
                InvoiceId = payment.InvoiceId,
                BillingPeriod = payment.BillingPeriod,
                QuoteId = payment.QuoteId,
                RecipientPhone = payment.RecipientPhone,
                PricingVersion = payment.PricingVersion,
                RuleVersion = payment.RuleVersion
            });

            AddTransitions(paymentId, payment.Transitions, 1);

            database.Holds.Add(new HoldRow
            {
                PaymentId = paymentId,
                QuoteId = payment.QuoteId,
                WalletId = walletId,
                Total = payment.Total,
                Status = "Outstanding",
                AuthorizationDate = commit.OccurredAtUtc
            });

            database.DispatchWork.Add(new DispatchWorkRow
            {
                PaymentId = paymentId,
                PaymentReference = payment.Reference,
                Status = "Pending",
                AttemptCount = 0,
                CreatedAt = commit.OccurredAtUtc
            });

            var bucket = await database.DailyExposureBuckets
                .SingleOrDefaultAsync(row => row.UserId == payerId && row.BusinessDate == payment.BusinessDate, cancellationToken);
            if (bucket is null)
            {
                database.DailyExposureBuckets.Add(new DailyExposureBucketRow
                {
                    UserId = payerId,
                    BusinessDate = payment.BusinessDate,
                    ReservedAmount = payment.Total,
                    ConsumedAmount = 0.00m,
                    UpdatedAt = commit.OccurredAtUtc
                });
            }
            else
            {
                bucket.ReservedAmount += payment.Total;
                bucket.UpdatedAt = commit.OccurredAtUtc;
            }

            database.DailyExposureReservations.Add(new DailyExposureReservationRow
            {
                PaymentId = paymentId,
                UserId = payerId,
                BusinessDate = payment.BusinessDate,
                Amount = payment.Total,
                Status = "Reserved",
                CreatedAt = commit.OccurredAtUtc
            });

            await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
                database,
                commit.HoldReference,
                "PaymentHold",
                paymentId,
                reversesId: null,
                commit.OccurredAtUtc,
                [
                    (walletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(walletId), -payment.Total),
                    (walletId, WalletTopUpPolicy.HeldKind, PostgresPaymentLedgerHelpers.HeldCode(walletId), payment.Total)
                ],
                cancellationToken);

            database.AuditLogs.Add(new AuditLogRow
            {
                Id = Guid.NewGuid(),
                ActorUserId = payerId,
                ActorJob = null,
                EntityType = "Payment",
                EntityRef = payment.Reference,
                CorrelationId = commit.CorrelationId,
                AtUtc = commit.OccurredAtUtc,
                Action = "payment_authorized_hold",
                Reason = "Funds reserved for bill payment.",
                MaskedBefore = null,
                MaskedAfter = JsonSerializer.Serialize(new
                {
                    reference = payment.Reference,
                    state = payment.StateKind.ToString(),
                    principal = payment.Principal,
                    fee = payment.Fee,
                    total = payment.Total
                })
            });

            StageIdempotencyIfPending(payment.Reference, commit.Response, commit.OccurredAtUtc);
            await database.SaveChangesAsync(cancellationToken);
        }

        public async Task RecordRejectionAttemptAsync(
            PaymentRejectionRecord rejection,
            CancellationToken cancellationToken = default)
        {
            var actorId = Guid.Parse(rejection.ActorId);
            var walletId = Guid.Parse(rejection.WalletId);

            if (rejection.RejectedPayment is { } payment)
            {
                var paymentId = Guid.NewGuid();
                database.Payments.Add(new PaymentRow
                {
                    Id = paymentId,
                    Reference = payment.Reference,
                    PayerId = actorId,
                    AgentId = payment.Channel == PaymentChannel.RetailAgent ? actorId : null,
                    FundingWalletId = walletId,
                    Channel = payment.Channel.ToString(),
                    State = payment.StateKind.ToString(),
                    Version = payment.Version,
                    BusinessDate = payment.BusinessDate,
                    CreatedAt = payment.CreatedAtUtc,
                    Principal = payment.Principal,
                    Fee = payment.Fee,
                    Total = payment.Total,
                    Commission = payment.Commission,
                    BillerCode = payment.BillerCode,
                    ServiceCode = payment.ServiceCode,
                    AccountReference = payment.AccountReference,
                    InvoiceId = payment.InvoiceId,
                    BillingPeriod = payment.BillingPeriod,
                    QuoteId = payment.QuoteId,
                    RecipientPhone = payment.RecipientPhone,
                    PricingVersion = payment.PricingVersion,
                    RuleVersion = payment.RuleVersion,
                    FailureReason = rejection.Reason
                });

                AddTransitions(paymentId, payment.Transitions, 1);
            }

            if (rejection.TriggerVelocityBlock && rejection.VelocityBlockExpiresAtUtc is { } expiresAt)
            {
                database.AccountRestrictions.Add(new AccountRestrictionRow
                {
                    Id = Guid.NewGuid(),
                    UserId = actorId,
                    Type = AccountRestrictionKind.VelocityBlock.ToString(),
                    Reason = rejection.Reason,
                    StartAt = rejection.OccurredAtUtc,
                    EndAt = expiresAt,
                    ClearedAt = null
                });
            }

            database.AuditLogs.Add(new AuditLogRow
            {
                Id = Guid.NewGuid(),
                ActorUserId = actorId,
                ActorJob = null,
                EntityType = "Payment",
                EntityRef = rejection.RejectedPayment?.Reference ?? actorId.ToString("D"),
                CorrelationId = rejection.CorrelationId,
                AtUtc = rejection.OccurredAtUtc,
                Action = "payment_rejected",
                Reason = rejection.Reason,
                MaskedBefore = null,
                MaskedAfter = JsonSerializer.Serialize(new { code = rejection.RejectionCode })
            });

            var status = string.Equals(rejection.RejectionCode, nameof(FraudRejectionCode.VelocityLimitExceeded), StringComparison.Ordinal)
                ? 429
                : 422;
            var body = JsonSerializer.Serialize(new
            {
                reference = rejection.RejectedPayment?.Reference ?? string.Empty,
                state = "Rejected",
                code = rejection.RejectionCode,
                message = rejection.Reason
            });
            StageIdempotencyIfPending(
                rejection.RejectedPayment?.Reference,
                new PaymentCreationResponse(status, rejection.RejectedPayment?.Reference ?? string.Empty, string.Empty, body),
                rejection.OccurredAtUtc);

            await database.SaveChangesAsync(cancellationToken);
        }

        private void AddTransitions(Guid paymentId, IReadOnlyList<PaymentTransition> transitions, int startSeq)
        {
            for (var i = 0; i < transitions.Count; i++)
            {
                var transition = transitions[i];
                database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
                {
                    PaymentId = paymentId,
                    Sequence = startSeq + i,
                    FromState = transition.From.ToString(),
                    ToState = transition.To.ToString(),
                    EvidenceRef = transition.EvidenceReference,
                    Reason = transition.Reason,
                    AtUtc = transition.OccurredAtUtc
                });
            }
        }

        private void StageIdempotencyIfPending(
            string? resourceRef,
            PaymentCreationResponse response,
            DateTimeOffset createdAt)
        {
            if (pendingIdempotency.Current is not { } pending)
            {
                return;
            }

            database.IdempotencyRecords.Add(new IdempotencyRecordRow
            {
                Id = Guid.NewGuid(),
                ActorId = pending.ActorId,
                Operation = pending.Operation,
                Key = pending.Key,
                IntentHash = pending.IntentHash,
                ResourceRef = string.IsNullOrWhiteSpace(resourceRef) ? null : resourceRef,
                ResponseStatus = response.StatusCode,
                ResponseBody = response.ResponseBody,
                CreatedAt = createdAt
            });
            pendingIdempotency.Current = null;
        }
    }
}

public sealed class PostgresPaymentDispatchStore(
    PayLinkDbContext database,
    IOutboxWriter outbox) : IPaymentDispatchStore
{
    public async Task<Payment?> FindForDispatchAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var row = await database.Payments.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Reference == paymentReference, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var transitions = await database.PaymentStateTransitions.AsNoTracking()
            .Where(item => item.PaymentId == row.Id)
            .OrderBy(item => item.Sequence)
            .Select(item => new PaymentTransition(
                Enum.Parse<PaymentStateKind>(item.FromState),
                Enum.Parse<PaymentStateKind>(item.ToState),
                item.EvidenceRef ?? string.Empty,
                item.Reason,
                item.AtUtc))
            .ToListAsync(cancellationToken);

        return Payment.Rehydrate(
            row.Reference,
            row.Version,
            row.BusinessDate,
            Enum.Parse<PaymentChannel>(row.Channel),
            row.PayerId.ToString("D"),
            row.FundingWalletId.ToString("D"),
            row.BillerCode,
            row.ServiceCode,
            row.AccountReference,
            row.InvoiceId,
            row.BillingPeriod,
            row.QuoteId,
            row.RecipientPhone,
            row.Principal,
            row.Fee,
            row.Total,
            row.Commission,
            CurrencyCodes.Egp,
            row.PricingVersion,
            row.RuleVersion,
            row.ExternalReference,
            row.FailureReason,
            row.CreatedAt,
            row.FirstUncertainAtUtc,
            Enum.Parse<PaymentStateKind>(row.State),
            transitions);
    }

    public async Task<bool> TryMarkSentToBillerAsync(
        Payment payment,
        string dispatchReference,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, payment.Reference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == payment.Reference, cancellationToken);
        if (row is null || row.State != nameof(PaymentStateKind.FundsHeld))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        row.State = nameof(PaymentStateKind.SentToBiller);
        row.Version = payment.Version;

        var dispatch = await database.DispatchWork.SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (dispatch is not null)
        {
            dispatch.Status = "Sent";
            dispatch.AttemptCount++;
            dispatch.LastAttemptAt = atUtc;
            dispatch.LeaseUntil = null;
        }

        await AppendLatestTransitionsAsync(row.Id, payment, 1, cancellationToken);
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
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, payment.Reference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == payment.Reference, cancellationToken);
        if (row is null || row.State is not (nameof(PaymentStateKind.SentToBiller) or nameof(PaymentStateKind.Unknown)))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        await PostgresPaymentLedgerHelpers.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        row.State = nameof(PaymentStateKind.Completed);
        row.Version = payment.Version;
        row.ExternalReference = externalReference ?? row.ExternalReference;
        row.Commission = payment.Commission;

        var hold = await database.Holds.SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (hold is not null)
        {
            hold.Status = "Captured";
            hold.CapturedAt = atUtc;
        }

        var exposureRes = await database.DailyExposureReservations
            .SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (exposureRes is not null && exposureRes.Status == "Reserved")
        {
            exposureRes.Status = "Consumed";
            var bucket = await database.DailyExposureBuckets
                .SingleOrDefaultAsync(item => item.UserId == row.PayerId && item.BusinessDate == row.BusinessDate, cancellationToken);
            if (bucket is not null)
            {
                bucket.ReservedAmount = Math.Max(0m, bucket.ReservedAmount - row.Total);
                bucket.ConsumedAmount += row.Total;
                bucket.UpdatedAt = atUtc;
            }
        }

        var lines = new List<(Guid?, string, string, decimal)>
        {
            (row.FundingWalletId, WalletTopUpPolicy.HeldKind, PostgresPaymentLedgerHelpers.HeldCode(row.FundingWalletId), -row.Total),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.BillerPayableCode(row.BillerCode), row.Principal),
            (null, "SystemAccount", PostgresPaymentLedgerHelpers.FeeIncomeCode, row.Fee)
        };
        if (row.Commission > 0m)
        {
            lines.Add((null, "SystemAccount", PostgresPaymentLedgerHelpers.CommissionExpenseCode, -row.Commission));
            lines.Add((row.FundingWalletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(row.FundingWalletId), row.Commission));
        }

        await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
            database,
            $"CAP-{row.Reference}",
            "PaymentCapture",
            row.Id,
            reversesId: null,
            atUtc,
            lines,
            cancellationToken);

        await AppendLatestTransitionsAsync(row.Id, payment, 1, cancellationToken);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatch",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = row.Reference,
            AtUtc = atUtc,
            Action = "payment_completed",
            Reason = evidenceReference,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new
            {
                state = row.State,
                externalReference = row.ExternalReference,
                commission = row.Commission
            })
        });

        var billerDisplay = await PostgresPaymentLedgerHelpers.ResolveBillerDisplayNameAsync(
            database, row.BillerCode, row.ServiceCode, cancellationToken);
        PostgresPaymentLedgerHelpers.StageCompletedOutbox(outbox, row, billerDisplay, atUtc);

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
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, payment.Reference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == payment.Reference, cancellationToken);
        if (row is null || row.State is not (nameof(PaymentStateKind.SentToBiller) or nameof(PaymentStateKind.Unknown)))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        await PostgresPaymentLedgerHelpers.LockWalletAsync(database, row.FundingWalletId, cancellationToken);

        row.State = nameof(PaymentStateKind.Refunded);
        row.Version = payment.Version;
        row.FailureReason = reason;
        row.Commission = 0.00m;

        var hold = await database.Holds.SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (hold is not null)
        {
            hold.Status = "Released";
            hold.ReleasedAt = atUtc;
        }

        var exposureRes = await database.DailyExposureReservations
            .SingleOrDefaultAsync(item => item.PaymentId == row.Id, cancellationToken);
        if (exposureRes is not null && exposureRes.Status == "Reserved")
        {
            exposureRes.Status = "Released";
            exposureRes.ReleasedAt = atUtc;
            var bucket = await database.DailyExposureBuckets
                .SingleOrDefaultAsync(item => item.UserId == row.PayerId && item.BusinessDate == row.BusinessDate, cancellationToken);
            if (bucket is not null)
            {
                bucket.ReservedAmount = Math.Max(0m, bucket.ReservedAmount - row.Total);
                bucket.UpdatedAt = atUtc;
            }
        }

        await PostgresPaymentLedgerHelpers.AppendBalancedJournalAsync(
            database,
            releaseReference,
            "PaymentHoldRelease",
            row.Id,
            reversesId: null,
            atUtc,
            [
                (row.FundingWalletId, WalletTopUpPolicy.HeldKind, PostgresPaymentLedgerHelpers.HeldCode(row.FundingWalletId), -row.Total),
                (row.FundingWalletId, WalletTopUpPolicy.AvailableKind, PostgresPaymentLedgerHelpers.AvailableCode(row.FundingWalletId), row.Total)
            ],
            cancellationToken);

        await AppendLatestTransitionsAsync(row.Id, payment, 2, cancellationToken);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            ActorJob = "payment-dispatch",
            EntityType = "Payment",
            EntityRef = row.Reference,
            CorrelationId = row.Reference,
            AtUtc = atUtc,
            Action = "payment_refused_released",
            Reason = reason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { state = row.State, evidenceReference, releaseReference })
        });

        var billerDisplay = await PostgresPaymentLedgerHelpers.ResolveBillerDisplayNameAsync(
            database, row.BillerCode, row.ServiceCode, cancellationToken);
        PostgresPaymentLedgerHelpers.StageFailedOutbox(outbox, row, billerDisplay, reason, atUtc);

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
        await PostgresPaymentLedgerHelpers.LockPaymentAsync(database, payment.Reference, cancellationToken);

        var row = await database.Payments.SingleOrDefaultAsync(item => item.Reference == payment.Reference, cancellationToken);
        if (row is null || row.State != nameof(PaymentStateKind.SentToBiller))
        {
            await tx.RollbackAsync(cancellationToken);
            return false;
        }

        row.State = nameof(PaymentStateKind.Unknown);
        row.Version = payment.Version;
        row.FirstUncertainAtUtc ??= atUtc;
        row.FailureReason = reason;

        await AppendLatestTransitionsAsync(row.Id, payment, 1, cancellationToken);

        foreach (var check in statusChecks)
        {
            var exists = await database.PaymentRetrySchedules.AsNoTracking()
                .AnyAsync(item => item.PaymentReference == check.PaymentReference && item.AttemptNumber == check.AttemptNumber, cancellationToken);
            if (!exists)
            {
                database.PaymentRetrySchedules.Add(new PaymentRetryScheduleRow
                {
                    PaymentReference = check.PaymentReference,
                    BillerCode = check.BillerCode,
                    AttemptNumber = check.AttemptNumber,
                    DueAtUtc = check.DueAtUtc,
                    Status = "Pending"
                });
            }
        }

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
        await database.PaymentRetrySchedules
            .Where(item => item.PaymentReference == paymentReference && item.AttemptNumber == attemptNumber)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "Completed"), cancellationToken);

        if (cancelRemaining)
        {
            await database.PaymentRetrySchedules
                .Where(item => item.PaymentReference == paymentReference && item.Status == "Pending")
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "Cancelled"), cancellationToken);
        }
    }

    public async Task<IReadOnlyList<string>> ClaimPendingDispatchesAsync(
        int batchSize,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var leaseUntil = nowUtc.Add(leaseDuration);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var rows = await database.DispatchWork
            .FromSqlInterpolated($"""
                SELECT * FROM dispatch_work
                WHERE "Status" = 'Pending'
                  AND ("LeaseUntil" IS NULL OR "LeaseUntil" <= {nowUtc})
                ORDER BY "CreatedAt"
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            row.LeaseUntil = leaseUntil;
        }

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return rows.Select(row => row.PaymentReference).ToArray();
    }

    public async Task<IReadOnlyList<(string PaymentReference, int AttemptNumber)>> GetDueStatusChecksAsync(
        int batchSize,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var rows = await database.PaymentRetrySchedules.AsNoTracking()
            .Where(row => row.Status == "Pending" && row.DueAtUtc <= nowUtc)
            .OrderBy(row => row.DueAtUtc)
            .Take(batchSize)
            .Select(row => new { row.PaymentReference, row.AttemptNumber })
            .ToListAsync(cancellationToken);

        return rows.Select(row => (row.PaymentReference, row.AttemptNumber)).ToArray();
    }

    private async Task AppendLatestTransitionsAsync(
        Guid paymentId,
        Payment payment,
        int expectedNewCount,
        CancellationToken cancellationToken)
    {
        var existingCount = await database.PaymentStateTransitions.AsNoTracking()
            .CountAsync(item => item.PaymentId == paymentId, cancellationToken);

        var startIndex = Math.Max(0, payment.Transitions.Count - expectedNewCount);
        for (var i = startIndex; i < payment.Transitions.Count; i++)
        {
            var transition = payment.Transitions[i];
            database.PaymentStateTransitions.Add(new PaymentStateTransitionRow
            {
                PaymentId = paymentId,
                Sequence = existingCount + (i - startIndex) + 1,
                FromState = transition.From.ToString(),
                ToState = transition.To.ToString(),
                EvidenceRef = transition.EvidenceReference,
                Reason = transition.Reason,
                AtUtc = transition.OccurredAtUtc
            });
        }
    }
}
