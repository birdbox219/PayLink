using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresLedgerJournalStore(PayLinkDbContext database) : ILedgerJournalStore
{
    public Task<JournalAppendOutcome> AppendAtomicAsync(
        LedgerJournal journal,
        JournalAuditRecord? audit,
        CancellationToken cancellationToken) =>
        AppendAtomicWithHookAsync(journal, audit, beforeCommitAsync: null, cancellationToken);

    internal async Task<JournalAppendOutcome> AppendAtomicWithHookAsync(
        LedgerJournal journal,
        JournalAuditRecord? audit,
        Func<Task>? beforeCommitAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);

        var referencedWalletIds = journal.Lines
            .Where(line => line.WalletId is not null)
            .Select(line => line.WalletId!.Value)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        foreach (var walletId in referencedWalletIds)
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT pg_advisory_xact_lock(hashtextextended({walletId.ToString("D")}, 0))""",
                cancellationToken);

            var walletExists = await database.Wallets.AsNoTracking()
                .AnyAsync(row => row.Id == walletId, cancellationToken);

            if (!walletExists)
            {
                await tx.RollbackAsync(cancellationToken);
                return new JournalAppendOutcome(
                    JournalAppendStatus.WalletNotFound,
                    ErrorMessage: $"Wallet '{walletId}' was not found.");
            }
        }

        var duplicateExists = await database.Journals.AsNoTracking()
            .AnyAsync(row => row.EventReference == journal.EventReference, cancellationToken);
        if (duplicateExists)
        {
            await tx.RollbackAsync(cancellationToken);
            return new JournalAppendOutcome(
                JournalAppendStatus.DuplicateEventReference,
                ErrorMessage: $"Journal event reference '{journal.EventReference}' already exists.");
        }

        var accountIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var line in journal.Lines)
        {
            if (accountIds.ContainsKey(line.AccountCode))
            {
                continue;
            }

            var existingAccount = await database.PostingAccounts.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Code == line.AccountCode, cancellationToken);

            if (existingAccount is not null)
            {
                accountIds[line.AccountCode] = existingAccount.Id;
                continue;
            }

            var newAccountId = Guid.NewGuid();
            database.PostingAccounts.Add(new PostingAccountRow
            {
                Id = newAccountId,
                WalletId = line.WalletId,
                Kind = line.AccountKind.ToString(),
                Code = line.AccountCode,
                Currency = line.Currency
            });
            accountIds[line.AccountCode] = newAccountId;
        }

        // Verify wallet bucket balances remain non-negative after applying this journal's postings.
        var walletDeltas = journal.Lines
            .Where(line => line.WalletId is not null)
            .GroupBy(line => new { line.AccountCode, WalletId = line.WalletId!.Value, line.AccountKind })
            .Select(group => new
            {
                group.Key.AccountCode,
                group.Key.WalletId,
                group.Key.AccountKind,
                Delta = group.Sum(item => item.SignedAmount)
            });

        foreach (var bucket in walletDeltas)
        {
            var postingAccountId = accountIds[bucket.AccountCode];
            var currentBalance = await database.LedgerEntries.AsNoTracking()
                .Where(entry => entry.PostingAccountId == postingAccountId)
                .Select(entry => (decimal?)entry.SignedAmount)
                .SumAsync(cancellationToken) ?? 0.00m;

            if (currentBalance + bucket.Delta < 0.00m)
            {
                await tx.RollbackAsync(cancellationToken);
                database.ChangeTracker.Clear();
                return new JournalAppendOutcome(
                    JournalAppendStatus.NegativeBucketBalance,
                    ErrorMessage: $"Wallet '{bucket.WalletId}' bucket '{bucket.AccountKind}' cannot become negative.");
            }
        }

        database.Journals.Add(new JournalRow
        {
            Id = journal.Id,
            EventReference = journal.EventReference,
            Kind = journal.Kind,
            PaymentId = journal.PaymentId,
            ReversesId = journal.ReversesId,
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

        if (audit is not null)
        {
            database.AuditLogs.Add(new AuditLogRow
            {
                Id = audit.AuditId,
                ActorUserId = audit.ActorUserId,
                ActorJob = audit.ActorJob,
                EntityType = "Journal",
                EntityRef = journal.EventReference,
                CorrelationId = audit.CorrelationId,
                AtUtc = journal.PostedAtUtc,
                Action = audit.Action,
                Reason = audit.Reason,
                MaskedBefore = null,
                MaskedAfter = JsonSerializer.Serialize(new
                {
                    journalId = journal.Id,
                    kind = journal.Kind,
                    currency = journal.Currency,
                    lineCount = journal.Lines.Count
                })
            });
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken);

            if (beforeCommitAsync is not null)
            {
                await beforeCommitAsync();
            }

            await tx.CommitAsync(cancellationToken);
            return new JournalAppendOutcome(JournalAppendStatus.Committed, journal.Id);
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await tx.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();
            return new JournalAppendOutcome(
                JournalAppendStatus.DuplicateEventReference,
                ErrorMessage: $"Journal event reference '{journal.EventReference}' already exists.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<PostedJournalView?> GetByEventReferenceAsync(
        string eventReference,
        CancellationToken cancellationToken)
    {
        var journal = await database.Journals.AsNoTracking()
            .SingleOrDefaultAsync(row => row.EventReference == eventReference, cancellationToken);
        if (journal is null)
        {
            return null;
        }

        var lines = await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where entry.JournalId == journal.Id
            orderby entry.LineNo
            select new PostedJournalLineView(
                entry.LineNo,
                account.Id,
                account.Code,
                account.Kind,
                account.WalletId,
                entry.SignedAmount,
                account.Currency))
            .ToListAsync(cancellationToken);

        return new PostedJournalView(
            journal.Id,
            journal.EventReference,
            journal.Kind,
            journal.PaymentId,
            journal.ReversesId,
            journal.Currency,
            journal.PostedAt,
            lines);
    }

    public async Task<ReconstructedAccountLedger?> ReconstructWalletLedgerAsync(
        Guid walletId,
        CancellationToken cancellationToken)
    {
        var wallet = await database.Wallets.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == walletId, cancellationToken);
        if (wallet is null)
        {
            return null;
        }

        var entries = await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            join journal in database.Journals.AsNoTracking() on entry.JournalId equals journal.Id
            where account.WalletId == walletId
            orderby journal.PostedAt, journal.Id, entry.LineNo
            select new LedgerEntryView(
                journal.Id,
                entry.LineNo,
                journal.EventReference,
                journal.Kind,
                account.Kind,
                entry.SignedAmount,
                journal.Currency,
                journal.PaymentId,
                journal.PostedAt))
            .ToListAsync(cancellationToken);

        var lines = entries.Select(item => new LedgerPostingLine(
            item.AccountBucket == nameof(PostingAccountKind.Held)
                ? LedgerPostingLine.WalletHeldCode(walletId)
                : LedgerPostingLine.WalletAvailableCode(walletId),
            Enum.Parse<PostingAccountKind>(item.AccountBucket),
            walletId,
            item.SignedAmount,
            item.Currency));

        var reconstructed = LedgerBalanceReconstructor.ReconstructWallet(walletId, lines, wallet.Currency);

        return new ReconstructedAccountLedger(
            walletId,
            reconstructed.Currency,
            reconstructed.Available,
            reconstructed.Held,
            entries);
    }
}
