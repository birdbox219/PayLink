using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Payments;
using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresPaymentAuthorizationStore(
    PayLinkDbContext database,
    TimeProvider clock)
    : IPaymentIdempotencyStore, IPaymentAuthorizationUnitOfWork, IPaymentAuthorizationTransaction
{
    private Guid? _lockedWalletId;
    private Guid? _lockedActorId;

    public async Task<PaymentCreationResponse> GetOrCreateAsync(
        IdempotencyScope scope,
        string intentFingerprint,
        Func<Task<PaymentCreationResponse>> create,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(intentFingerprint);
        ArgumentNullException.ThrowIfNull(create);

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        // Hash the structured tuple locally; PostgreSQL text cannot carry NUL delimiters.
        var scopeBytes = JsonSerializer.SerializeToUtf8Bytes(new[] { scope.ActorId, scope.Operation, scope.Key });
        var scopeLockId = BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(scopeBytes));
        await database.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({scopeLockId});",
            cancellationToken);

        var existing = await database.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(row =>
                row.ActorId == scope.ActorId &&
                row.Operation == scope.Operation &&
                row.IdempotencyKey == scope.Key,
                cancellationToken);

        if (existing is not null)
        {
            if (!string.Equals(existing.IntentFingerprint, intentFingerprint, StringComparison.Ordinal))
            {
                throw new IdempotencyConflictException();
            }

            return new PaymentCreationResponse(
                existing.StatusCode,
                existing.PaymentReference,
                existing.Location,
                existing.ResponseBody);
        }

        PaymentCreationResponse response;
        try
        {
            response = await create();
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_payments_FixedInvoice_Active" })
        {
            await tx.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();
            var conflictBody = JsonSerializer.Serialize(new
            {
                code = "duplicate_fixed_invoice",
                message = "This fixed bill already has an active or completed payment."
            });
            return new PaymentCreationResponse(409, string.Empty, string.Empty, conflictBody);
        }

        database.IdempotencyRecords.Add(new IdempotencyRecordRow
        {
            ActorId = scope.ActorId,
            Operation = scope.Operation,
            IdempotencyKey = scope.Key,
            IntentFingerprint = intentFingerprint,
            StatusCode = response.StatusCode,
            PaymentReference = response.PaymentReference,
            Location = response.Location,
            ResponseBody = response.ResponseBody,
            CreatedAtUtc = clock.GetUtcNow()
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<T> ExecuteInWalletTransactionAsync<T>(
        string payerId,
        Func<IPaymentAuthorizationTransaction, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        if (database.Database.CurrentTransaction is not null)
        {
            return await work(this);
        }

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var result = await work(this);
        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    public async Task LockWalletAsync(string payerId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(payerId, out var userGuid))
        {
            throw new InvalidOperationException("Authenticated actor identifier must be a valid UUID.");
        }

        var wallet = await database.Wallets.AsNoTracking()
            .Where(row => row.OwnerId == userGuid)
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"No wallet was found for user '{payerId}'.");

        await PostgresLedgerHelper.LockWalletAsync(database, wallet.Id, cancellationToken);

        _lockedWalletId = wallet.Id;
        _lockedActorId = userGuid;

        await PostgresLedgerHelper.EnsureWalletAccountsAsync(database, wallet.Id, wallet.Currency.Trim(), cancellationToken);

    }

    public async Task<WalletRiskSnapshot> ReadSnapshotAsync(
        DateOnly cairoDate, DateTimeOffset nowUtc, int windowSeconds, CancellationToken cancellationToken)
    {
        var walletId = _lockedWalletId ?? throw new InvalidOperationException("Lock the funding wallet first.");
        var userGuid = _lockedActorId ?? throw new InvalidOperationException("Missing funding actor.");
        var user = await database.Users.AsNoTracking()
            .Where(row => row.Id == userGuid)
            .Select(row => new { row.KycLevel, row.Status, row.Role })
            .SingleAsync(cancellationToken);

        var restrictions = await database.AccountRestrictions.AsNoTracking()
            .Where(row => row.UserId == userGuid && row.RevokedAtUtc == null && (row.ExpiresAtUtc == null || nowUtc < row.ExpiresAtUtc))
            .Select(row => new AccountRestriction(
                Enum.Parse<AccountRestrictionKind>(row.Kind),
                row.Reason,
                row.ExpiresAtUtc))
            .ToListAsync(cancellationToken);

        if (!string.Equals(user.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            restrictions.Insert(0, new AccountRestriction(AccountRestrictionKind.ManualBlock, "Account is not active."));
        }

        var windowStart = nowUtc.AddSeconds(-windowSeconds);
        var recentAttempts = await database.PaymentAttempts.AsNoTracking()
            .CountAsync(row => row.FundingWalletId == walletId && row.AttemptedAtUtc > windowStart && row.AttemptedAtUtc <= nowUtc,
                cancellationToken);

        var dailyExposure = await database.Payments.AsNoTracking()
            .Where(row => row.FundingWalletId == walletId
                && row.BusinessDate == cairoDate
                && (row.State == "FundsHeld" || row.State == "SentToBiller" || row.State == "Unknown" || row.State == "Completed"))
            .SumAsync(row => (decimal?)row.Total, cancellationToken) ?? 0.00m;

        var (availableBalance, _) = await PostgresLedgerHelper.ReadWalletBalancesAsync(database, walletId, cancellationToken);
        var kycTier = Enum.TryParse<KycTier>(user.KycLevel, ignoreCase: true, out var parsedTier)
            ? parsedTier
            : KycTier.Basic;

        return new WalletRiskSnapshot(
            WalletId: walletId.ToString("D"),
            KycTier: kycTier,
            AvailableBalance: availableBalance,
            ActiveRestrictions: restrictions,
            RecentDistinctAttemptCount: recentAttempts,
            DailyExposureUsed: dailyExposure, IsAgent: user.Role == "Agent");
    }

    public async Task<Quote?> FindQuoteForUpdateAsync(string quoteId, CancellationToken cancellationToken = default)
    {
        var row = await database.Quotes
            .FromSqlInterpolated($"SELECT * FROM quotes WHERE \"QuoteId\" = {quoteId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        return row is null ? null : PostgresQuoteStore.MapQuote(row);
    }

    public Task<bool> HasActiveOrCompletedFixedInvoiceAsync(
        string billerCode,
        string invoiceId,
        string billingPeriod,
        CancellationToken cancellationToken = default) =>
        database.Payments.AsNoTracking().AnyAsync(row =>
            row.BillerCode == billerCode &&
            row.InvoiceId == invoiceId &&
            row.BillingPeriod == billingPeriod &&
            (row.State == "FundsHeld" || row.State == "SentToBiller" || row.State == "Unknown" || row.State == "Completed"),
            cancellationToken);

    public async Task CommitAuthorizationAsync(PaymentAuthorizationCommit commit, CancellationToken cancellationToken = default)
    {
        var walletId = _lockedWalletId ?? Guid.Parse(commit.Payment.FundingWalletId);
        var payerId = _lockedActorId ?? Guid.Parse(commit.Payment.PayerId);

        var quoteRow = await database.Quotes.SingleAsync(row => row.QuoteId == commit.ConsumedQuote.QuoteId, cancellationToken);
        quoteRow.ConsumedAtUtc = commit.ConsumedQuote.ConsumedAtUtc;

        var paymentId = Guid.NewGuid();
        var paymentRow = new PaymentRow
        {
            Id = paymentId,
            Reference = commit.Payment.Reference,
            PayerId = payerId,
            AgentId = commit.Payment.Channel == PaymentChannel.RetailAgent ? payerId : null,
            FundingWalletId = walletId,
            Channel = commit.Payment.Channel.ToString(),
            State = commit.Payment.StateKind.ToString(),
            Version = commit.Payment.Version,
            BusinessDate = commit.Payment.BusinessDate,
            CreatedAt = commit.Payment.CreatedAtUtc,
            Principal = commit.Payment.Principal,
            Fee = commit.Payment.Fee,
            Total = commit.Payment.Total,
            Commission = commit.Payment.Commission,
            BillerCode = commit.Payment.BillerCode,
            ServiceCode = commit.Payment.ServiceCode,
            AccountReference = commit.Payment.AccountReference,
            InvoiceId = commit.Payment.InvoiceId,
            BillingPeriod = commit.Payment.BillingPeriod,
            QuoteId = commit.Payment.QuoteId,
            RecipientPhone = commit.Payment.RecipientPhone,
            Currency = commit.Payment.Currency,
            PricingVersion = commit.Payment.PricingVersion,
            RuleVersion = commit.Payment.RuleVersion,
            ExternalReference = commit.Payment.ExternalReference,
            FailureReason = commit.Payment.FailureReason,
            FirstUncertainAtUtc = commit.Payment.FirstUncertainAtUtc
        };
        database.Payments.Add(paymentRow);

        database.PaymentAttempts.Add(new PaymentAttemptRow
        {
            Id = Guid.NewGuid(),
            FundingWalletId = walletId,
            ActorId = payerId,
            PaymentReference = commit.Payment.Reference,
            AttemptedAtUtc = commit.OccurredAtUtc
        });

        await PostgresLedgerHelper.AppendTransitionsAsync(
            database, commit.Payment.Reference, commit.Payment.Transitions, cancellationToken);

        var (availableAccount, heldAccount) = await PostgresLedgerHelper.EnsureWalletAccountsAsync(
            database, walletId, commit.Payment.Currency, cancellationToken);

        PostgresLedgerHelper.StageBalancedJournal(
            database,
            eventReference: commit.HoldReference,
            kind: "Hold",
            paymentId: paymentId,
            reversesId: null,
            currency: commit.Payment.Currency,
            postedAtUtc: commit.OccurredAtUtc,
            lines:
            [
                new(availableAccount.Id, -commit.Payment.Total),
                new(heldAccount.Id, commit.Payment.Total)
            ]);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = payerId,
            ActorJob = null,
            EntityType = "Payment",
            EntityRef = commit.Payment.Reference,
            CorrelationId = commit.CorrelationId,
            AtUtc = commit.OccurredAtUtc,
            Action = "payment_authorized",
            Reason = "Quote validated and funds held.",
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new
            {
                state = commit.Payment.StateKind.ToString(),
                billerCode = commit.Payment.BillerCode,
                serviceCode = commit.Payment.ServiceCode,
                principal = commit.Payment.Principal,
                fee = commit.Payment.Fee,
                total = commit.Payment.Total,
                holdRef = commit.HoldReference
            })
        });

        await database.SaveChangesAsync(cancellationToken);
    }

    public async Task RecordRejectionAttemptAsync(PaymentRejectionRecord rejection, CancellationToken cancellationToken = default)
    {
        var walletId = _lockedWalletId ?? Guid.Parse(rejection.WalletId);
        var actorId = _lockedActorId ?? Guid.Parse(rejection.ActorId);

        database.PaymentAttempts.Add(new PaymentAttemptRow
        {
            Id = Guid.NewGuid(),
            FundingWalletId = walletId,
            ActorId = actorId,
            PaymentReference = rejection.RejectedPayment?.Reference ?? $"REJ-{Guid.NewGuid():N}"[..16],
            AttemptedAtUtc = rejection.OccurredAtUtc
        });

        if (rejection.TriggerVelocityBlock)
        {
            database.AccountRestrictions.Add(new AccountRestrictionRow
            {
                Id = Guid.NewGuid(),
                UserId = actorId,
                Kind = AccountRestrictionKind.VelocityBlock.ToString(),
                Reason = rejection.Reason,
                CreatedAtUtc = rejection.OccurredAtUtc,
                ExpiresAtUtc = rejection.VelocityBlockExpiresAtUtc,
                CreatedByActorId = null
            });
        }

        if (rejection.RejectedPayment is { } rejected)
        {
            database.Payments.Add(new PaymentRow
            {
                Id = Guid.NewGuid(),
                Reference = rejected.Reference,
                PayerId = actorId,
                AgentId = rejected.Channel == PaymentChannel.RetailAgent ? actorId : null,
                FundingWalletId = walletId,
                Channel = rejected.Channel.ToString(),
                State = rejected.StateKind.ToString(),
                Version = rejected.Version,
                BusinessDate = rejected.BusinessDate,
                CreatedAt = rejected.CreatedAtUtc,
                Principal = rejected.Principal,
                Fee = rejected.Fee,
                Total = rejected.Total,
                Commission = 0.00m,
                BillerCode = rejected.BillerCode,
                ServiceCode = rejected.ServiceCode,
                AccountReference = rejected.AccountReference,
                InvoiceId = rejected.InvoiceId,
                BillingPeriod = rejected.BillingPeriod,
                QuoteId = rejected.QuoteId,
                RecipientPhone = rejected.RecipientPhone,
                Currency = rejected.Currency,
                PricingVersion = rejected.PricingVersion,
                RuleVersion = rejected.RuleVersion,
                FailureReason = rejected.FailureReason
            });

            await PostgresLedgerHelper.AppendTransitionsAsync(
                database, rejected.Reference, rejected.Transitions, cancellationToken);

            database.AuditLogs.Add(new AuditLogRow
            {
                Id = Guid.NewGuid(),
                ActorUserId = actorId,
                ActorJob = null,
                EntityType = "Payment",
                EntityRef = rejected.Reference,
                CorrelationId = rejection.CorrelationId,
                AtUtc = rejection.OccurredAtUtc,
                Action = "payment_rejected",
                Reason = $"{rejection.RejectionCode}: {rejection.Reason}",
                MaskedBefore = null,
                MaskedAfter = JsonSerializer.Serialize(new
                {
                    state = "Rejected",
                    code = rejection.RejectionCode
                })
            });
        }

        await database.SaveChangesAsync(cancellationToken);
    }
}
