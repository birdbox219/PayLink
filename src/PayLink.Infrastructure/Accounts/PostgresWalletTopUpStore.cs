using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresWalletTopUpStore(PayLinkDbContext database) : IWalletTopUpStore
{
    public async Task<TopUpIdempotencyRecord?> FindIdempotencyAsync(
        Guid actorId,
        string operation,
        string key,
        CancellationToken cancellationToken)
    {
        var actorIdText = actorId.ToString("D");
        var row = await database.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ActorId == actorIdText && item.Operation == operation && item.IdempotencyKey == key,
                cancellationToken);

        return row is null
            ? null
            : new TopUpIdempotencyRecord(
                row.IntentFingerprint,
                row.StatusCode,
                row.ResponseBody,
                string.IsNullOrEmpty(row.PaymentReference) ? null : row.PaymentReference);
    }

    public async Task<TopUpInitiatorState?> GetInitiatorStateAsync(
        Guid userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var user = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var wallet = await database.Wallets.AsNoTracking()
            .Where(row => row.OwnerId == userId && row.Currency == CurrencyCodes.Egp)
            .FirstOrDefaultAsync(cancellationToken);
        if (wallet is null)
        {
            return null;
        }

        var restricted = await HasActiveRestrictionAsync(userId, nowUtc, cancellationToken);
        return new TopUpInitiatorState(
            UserId: user.Id,
            WalletId: wallet.Id,
            AccountStatus: Enum.Parse<AccountStatus>(user.Status),
            HasActiveRestriction: restricted);
    }

    public async Task<TopUpCommitOutcome> ExecuteCardTopUpCommitAsync(
        CardTopUpCommitRequest request,
        CancellationToken cancellationToken)
    {
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);

        await LockWalletsInOrderAsync([request.TargetWalletId], cancellationToken);

        var existingIdempotency = await FindIdempotencyAsync(
            request.ActorUserId,
            WalletTopUpService.CardTopUpOperation,
            request.IdempotencyKey,
            cancellationToken);
        if (existingIdempotency is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return MapExistingIdempotency(existingIdempotency, request.IntentHash);
        }

        var initiator = await GetInitiatorStateAsync(request.ActorUserId, request.OccurredAtUtc, cancellationToken);
        if (initiator is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.WalletNotFound);
        }

        if (!WalletTopUpPolicy.CanInitiateFunding(initiator.AccountStatus, initiator.HasActiveRestriction))
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.InitiatorBlocked);
        }

        if (request.Status == TopUpStatus.Confirmed && request.GatewayReference is not null)
        {
            var duplicateGateway = await database.TopUps.AsNoTracking()
                .AnyAsync(row => row.GatewayRef == request.GatewayReference, cancellationToken);
            if (duplicateGateway)
            {
                await tx.RollbackAsync(cancellationToken);
                return new TopUpCommitOutcome(TopUpCommitStatus.DuplicateGatewayConfirmation);
            }
        }

        decimal availableAfter;
        Guid? journalId = null;

        if (request.Status == TopUpStatus.Confirmed && request.Journal is { } journal)
        {
            await PersistBalancedJournalAsync(journal, cancellationToken);
            journalId = journal.Id;
            availableAfter = await ComputeAvailableBalanceAsync(request.TargetWalletId, cancellationToken)
                + request.Amount;
        }
        else
        {
            availableAfter = await ComputeAvailableBalanceAsync(request.TargetWalletId, cancellationToken);
        }

        var responseBody = request.BuildResponseJson(availableAfter);

        database.TopUps.Add(new TopUpRow
        {
            Id = request.TopUpId,
            Reference = request.Reference,
            TargetWalletId = request.TargetWalletId,
            SourceFloatId = null,
            Method = TopUpMethod.Card.ToString(),
            Amount = request.Amount,
            Currency = request.Currency,
            Status = request.Status.ToString(),
            GatewayRef = request.GatewayReference,
            JournalId = journalId,
            CreatedAt = request.OccurredAtUtc
        });

        database.IdempotencyRecords.Add(BuildIdempotencyRow(
            request.ActorUserId,
            WalletTopUpService.CardTopUpOperation,
            request.IdempotencyKey,
            request.IntentHash,
            request.ResponseStatus,
            request.Status == TopUpStatus.Confirmed ? request.Reference : null,
            responseBody,
            request.OccurredAtUtc));

        if (request.Status == TopUpStatus.Confirmed)
        {
            database.AuditLogs.Add(new AuditLogRow
            {
                Id = Guid.NewGuid(),
                ActorUserId = request.ActorUserId,
                ActorJob = null,
                EntityType = "TopUp",
                EntityRef = request.Reference,
                CorrelationId = request.CorrelationId,
                AtUtc = request.OccurredAtUtc,
                Action = "card_topup_confirmed",
                Reason = request.GatewayReference,
                MaskedBefore = null,
                MaskedAfter = JsonSerializer.Serialize(new
                {
                    walletId = request.TargetWalletId,
                    amount = request.Amount,
                    currency = request.Currency,
                    journalId
                })
            });
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new TopUpCommitOutcome(
                TopUpCommitStatus.Committed,
                request.ResponseStatus,
                responseBody,
                request.Reference);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgEx)
        {
            await tx.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();

            if (pgEx.ConstraintName == "IX_top_ups_GatewayRef")
            {
                return new TopUpCommitOutcome(TopUpCommitStatus.DuplicateGatewayConfirmation);
            }

            var raced = await FindIdempotencyAsync(
                request.ActorUserId,
                WalletTopUpService.CardTopUpOperation,
                request.IdempotencyKey,
                cancellationToken);
            return raced is not null
                ? MapExistingIdempotency(raced, request.IntentHash)
                : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict);
        }
    }

    public async Task<TopUpCommitOutcome> ExecuteAgentCashInCommitAsync(
        AgentCashInCommitRequest request,
        CancellationToken cancellationToken)
    {
        var agentUser = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == request.AgentUserId, cancellationToken);
        var agentWallet = agentUser is null
            ? null
            : await database.Wallets.AsNoTracking()
                .FirstOrDefaultAsync(row => row.OwnerId == agentUser.Id && row.Currency == CurrencyCodes.Egp, cancellationToken);
        if (agentWallet is null)
        {
            return new TopUpCommitOutcome(TopUpCommitStatus.WalletNotFound);
        }

        var customerUser = await database.Users.AsNoTracking()
            .SingleOrDefaultAsync(row => row.NormalizedPhone == request.CustomerPhone.Value, cancellationToken);
        var customerWallet = customerUser is null
            ? null
            : await database.Wallets.AsNoTracking()
                .FirstOrDefaultAsync(row => row.OwnerId == customerUser.Id && row.Currency == CurrencyCodes.Egp, cancellationToken);
        if (customerWallet is null)
        {
            return new TopUpCommitOutcome(TopUpCommitStatus.CustomerNotFound);
        }

        if (agentWallet.Id == customerWallet.Id)
        {
            return new TopUpCommitOutcome(TopUpCommitStatus.SameWalletNotAllowed);
        }

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);

        // Lock both wallets in deterministic ascending ID order per SRS §3.3.
        await LockWalletsInOrderAsync([agentWallet.Id, customerWallet.Id], cancellationToken);

        var existingIdempotency = await FindIdempotencyAsync(
            request.AgentUserId,
            WalletTopUpService.AgentCashInOperation,
            request.IdempotencyKey,
            cancellationToken);
        if (existingIdempotency is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return MapExistingIdempotency(existingIdempotency, request.IntentHash);
        }

        var initiatorBlocked = !Enum.Parse<AccountStatus>(agentUser!.Status).CanAuthenticate()
            || await HasActiveRestrictionAsync(agentUser.Id, request.OccurredAtUtc, cancellationToken);
        if (initiatorBlocked)
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.InitiatorBlocked);
        }

        var customerBlocked = !Enum.Parse<AccountStatus>(customerUser!.Status).CanAuthenticate()
            || await HasActiveRestrictionAsync(customerUser.Id, request.OccurredAtUtc, cancellationToken);
        if (customerBlocked)
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.InitiatorBlocked);
        }

        var agentAvailable = await ComputeAvailableBalanceAsync(agentWallet.Id, cancellationToken);
        var plan = WalletTopUpPolicy.CreateAgentCashInJournal(
            journalId: Guid.NewGuid(),
            agentWalletId: agentWallet.Id,
            agentAvailableBalance: agentAvailable,
            customerWalletId: customerWallet.Id,
            amount: request.Amount,
            eventReference: request.Reference,
            nowUtc: request.OccurredAtUtc);

        if (plan.Status == AgentCashInPlanStatus.InsufficientFloat)
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.InsufficientFloat);
        }

        if (plan.Status == AgentCashInPlanStatus.SameWalletNotAllowed || plan.Journal is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.SameWalletNotAllowed);
        }

        await PersistBalancedJournalAsync(plan.Journal, cancellationToken);
        var responseBody = request.BuildResponseJson(agentWallet.Id, customerWallet.Id, plan.Journal.Id);

        database.TopUps.Add(new TopUpRow
        {
            Id = request.TopUpId,
            Reference = request.Reference,
            TargetWalletId = customerWallet.Id,
            SourceFloatId = agentWallet.Id,
            Method = TopUpMethod.AgentCashIn.ToString(),
            Amount = request.Amount,
            Currency = request.Currency,
            Status = TopUpStatus.Confirmed.ToString(),
            GatewayRef = null,
            JournalId = plan.Journal.Id,
            CreatedAt = request.OccurredAtUtc
        });

        database.IdempotencyRecords.Add(BuildIdempotencyRow(
            request.AgentUserId,
            WalletTopUpService.AgentCashInOperation,
            request.IdempotencyKey,
            request.IntentHash,
            statusCode: 201,
            request.Reference,
            responseBody,
            request.OccurredAtUtc));

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = request.AgentUserId,
            ActorJob = null,
            EntityType = "TopUp",
            EntityRef = request.Reference,
            CorrelationId = request.CorrelationId,
            AtUtc = request.OccurredAtUtc,
            Action = "agent_cash_in_completed",
            Reason = null,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new
            {
                sourceFloatWalletId = agentWallet.Id,
                targetWalletId = customerWallet.Id,
                amount = request.Amount,
                currency = request.Currency,
                journalId = plan.Journal.Id
            })
        });

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new TopUpCommitOutcome(TopUpCommitStatus.Committed, 201, responseBody, request.Reference);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await tx.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();

            var raced = await FindIdempotencyAsync(
                request.AgentUserId,
                WalletTopUpService.AgentCashInOperation,
                request.IdempotencyKey,
                cancellationToken);
            return raced is not null
                ? MapExistingIdempotency(raced, request.IntentHash)
                : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict);
        }
    }

    public async Task<TopUpRecordView?> GetTopUpByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        return await (
            from topUp in database.TopUps.AsNoTracking()
            join wallet in database.Wallets.AsNoTracking() on topUp.TargetWalletId equals wallet.Id
            where topUp.Reference == reference
            select new TopUpRecordView(
                topUp.Id,
                topUp.Reference,
                wallet.OwnerId,
                topUp.TargetWalletId,
                topUp.SourceFloatId,
                topUp.Method,
                topUp.Amount,
                topUp.Currency,
                topUp.Status,
                topUp.GatewayRef,
                topUp.JournalId,
                topUp.CreatedAt))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<bool> HasActiveRestrictionAsync(
        Guid userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        await database.AccountRestrictions.AsNoTracking()
            .AnyAsync(
                row => row.UserId == userId
                    && row.RevokedAtUtc == null
                    && row.CreatedAtUtc <= nowUtc
                    && (row.ExpiresAtUtc == null || nowUtc < row.ExpiresAtUtc.Value),
                cancellationToken);

    private async Task LockWalletsInOrderAsync(IReadOnlyList<Guid> walletIds, CancellationToken cancellationToken)
    {
        foreach (var walletId in walletIds.Distinct().OrderBy(id => id))
        {
            await PostgresLedgerHelper.LockWalletAsync(database, walletId, cancellationToken);
        }
    }

    private static IdempotencyRecordRow BuildIdempotencyRow(
        Guid actorId,
        string operation,
        string key,
        string intentHash,
        int statusCode,
        string? topUpReference,
        string responseBody,
        DateTimeOffset createdAtUtc) =>
        new()
        {
            ActorId = actorId.ToString("D"),
            Operation = operation,
            IdempotencyKey = key,
            IntentFingerprint = intentHash,
            StatusCode = statusCode,
            PaymentReference = topUpReference ?? string.Empty,
            Location = statusCode == 201 && !string.IsNullOrWhiteSpace(topUpReference)
                ? $"/api/wallets/me/topups/{topUpReference}"
                : string.Empty,
            ResponseBody = responseBody,
            CreatedAtUtc = createdAtUtc
        };

    private async Task<decimal> ComputeAvailableBalanceAsync(Guid walletId, CancellationToken cancellationToken)
    {
        return await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where account.WalletId == walletId && account.Kind == WalletTopUpPolicy.AvailableKind
            select (decimal?)entry.SignedAmount)
            .SumAsync(cancellationToken) ?? 0.00m;
    }

    private async Task PersistBalancedJournalAsync(BalancedJournal journal, CancellationToken cancellationToken)
    {
        var accountIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var line in journal.Lines)
        {
            if (accountIds.ContainsKey(line.AccountCode))
            {
                continue;
            }

            var existing = await database.PostingAccounts.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Code == line.AccountCode, cancellationToken);
            if (existing is not null)
            {
                accountIds[line.AccountCode] = existing.Id;
                continue;
            }

            var createdId = Guid.NewGuid();
            database.PostingAccounts.Add(new PostingAccountRow
            {
                Id = createdId,
                WalletId = line.WalletId,
                Kind = line.AccountKind,
                Code = line.AccountCode,
                Currency = line.Currency
            });
            accountIds[line.AccountCode] = createdId;
        }

        database.Journals.Add(new JournalRow
        {
            Id = journal.Id,
            EventReference = journal.EventReference,
            Kind = journal.Kind,
            PaymentId = null,
            ReversesId = null,
            Currency = journal.Currency,
            PostedAt = journal.PostedAtUtc
        });

        for (var i = 0; i < journal.Lines.Count; i++)
        {
            var line = journal.Lines[i];
            database.LedgerEntries.Add(new LedgerEntryRow
            {
                JournalId = journal.Id,
                LineNo = i + 1,
                PostingAccountId = accountIds[line.AccountCode],
                SignedAmount = line.SignedAmount
            });
        }
    }

    private static TopUpCommitOutcome MapExistingIdempotency(TopUpIdempotencyRecord existing, string intentHash) =>
        string.Equals(existing.IntentHash, intentHash, StringComparison.Ordinal)
            ? new TopUpCommitOutcome(
                TopUpCommitStatus.Replayed,
                existing.ResponseStatus,
                existing.ResponseBody,
                existing.TopUpReference)
            : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict);
}
