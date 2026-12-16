using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Reconciliation;
using PayLink.Domain.FraudChecks;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Reconciliation;

public sealed record PricingRuleConfigSummary(
    Guid Id,
    string Scope,
    string RuleKey,
    long Version,
    string ConfigJson,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveUntil);

public sealed record DailyOperationsSummary(
    DateOnly BusinessDate,
    int TotalCount,
    int CompletedCount,
    int FailedOrRefundedCount,
    int UnknownOrInFlightCount,
    decimal CompletedPrincipal,
    decimal CompletedFees,
    decimal CompletedCommission,
    int OpenDiscrepancies);

public sealed record LedgerIntegritySummary(
    DateTimeOffset CheckedAtUtc,
    bool IsBalanced,
    int UnbalancedJournalCount,
    int NegativeWalletBucketCount);

public sealed class PostgresAdminOperationsStore(PayLinkDbContext database, TimeProvider clock)
{
    public async Task<IReadOnlyList<PricingRuleConfigSummary>> ListConfigsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await database.FeeAndLimitConfigs.AsNoTracking()
            .OrderBy(row => row.Scope)
            .ThenBy(row => row.RuleKey)
            .ThenByDescending(row => row.Version)
            .ToListAsync(cancellationToken);

        return rows.Select(row => new PricingRuleConfigSummary(
            row.Id,
            row.Scope,
            row.RuleKey,
            row.Version,
            row.ConfigJson,
            row.EffectiveFrom,
            row.EffectiveUntil)).ToArray();
    }

    public async Task<PricingRuleConfigSummary> UpsertConfigAsync(
        string scope,
        string ruleKey,
        string configJson,
        string reason,
        Guid? actorUserId,
        string correlationId,
        DateTimeOffset? effectiveFrom = null,
        DateTimeOffset? effectiveUntil = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedKey = ruleKey.Trim();
        var trimmedScope = scope.Trim();
        var now = clock.GetUtcNow();

        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        var currentMaxVersion = await database.FeeAndLimitConfigs
            .Where(row => row.Scope == trimmedScope && row.RuleKey == trimmedKey)
            .Select(row => (long?)row.Version)
            .MaxAsync(cancellationToken) ?? 0L;

        var effectiveStart = effectiveFrom ?? now;
        var activeRows = await database.FeeAndLimitConfigs
            .Where(row => row.Scope == trimmedScope && row.RuleKey == trimmedKey && row.EffectiveUntil == null)
            .ToListAsync(cancellationToken);
        foreach (var active in activeRows)
        {
            active.EffectiveUntil = effectiveStart;
        }

        var row = new FeeAndLimitConfigRow
        {
            Id = Guid.NewGuid(),
            Scope = trimmedScope,
            RuleKey = trimmedKey,
            Version = currentMaxVersion + 1,
            ConfigJson = configJson,
            EffectiveFrom = effectiveStart,
            EffectiveUntil = effectiveUntil
        };
        database.FeeAndLimitConfigs.Add(row);

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            ActorJob = actorUserId is null ? "Admin" : null,
            EntityType = "FeeAndLimitConfig",
            EntityRef = $"{trimmedScope}:{trimmedKey}:v{row.Version}",
            CorrelationId = correlationId,
            AtUtc = now,
            Action = "pricing_config_published",
            Reason = reason,
            MaskedBefore = null,
            MaskedAfter = configJson
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new PricingRuleConfigSummary(
            row.Id,
            row.Scope,
            row.RuleKey,
            row.Version,
            row.ConfigJson,
            row.EffectiveFrom,
            row.EffectiveUntil);
    }

    public async Task<DailyOperationsSummary> GetDailyReportAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var rows = await database.Payments.AsNoTracking()
            .Where(row => row.BusinessDate == date)
            .ToListAsync(cancellationToken);

        var openDiscrepancies = await database.ReconciliationDiscrepancies.AsNoTracking()
            .CountAsync(row => row.Status == nameof(DiscrepancyResolutionDisposition.Open), cancellationToken);

        return new DailyOperationsSummary(
            date,
            TotalCount: rows.Count,
            CompletedCount: rows.Count(row => row.State == "Completed"),
            FailedOrRefundedCount: rows.Count(row => row.State is "Failed" or "Refunded" or "Rejected"),
            UnknownOrInFlightCount: rows.Count(row => row.State is "FundsHeld" or "SentToBiller" or "Unknown"),
            CompletedPrincipal: rows.Where(row => row.State == "Completed").Sum(row => row.Principal),
            CompletedFees: rows.Where(row => row.State == "Completed").Sum(row => row.Fee),
            CompletedCommission: rows.Where(row => row.State == "Completed").Sum(row => row.Commission),
            OpenDiscrepancies: openDiscrepancies);
    }

    public async Task<LedgerIntegritySummary> GetLedgerIntegrityAsync(CancellationToken cancellationToken = default)
    {
        var unbalancedJournals = await database.LedgerEntries.AsNoTracking()
            .GroupBy(row => row.JournalId)
            .Where(group => group.Sum(item => item.SignedAmount) != 0m)
            .CountAsync(cancellationToken);

        var negativeWallets = await (
            from entry in database.LedgerEntries.AsNoTracking()
            join account in database.PostingAccounts.AsNoTracking() on entry.PostingAccountId equals account.Id
            where account.Kind == "Available" || account.Kind == "Held"
            group entry by new { account.Id, account.Kind } into g
            where g.Sum(item => item.SignedAmount) < 0m
            select g.Key.Id)
            .CountAsync(cancellationToken);

        return new LedgerIntegritySummary(
            CheckedAtUtc: clock.GetUtcNow(),
            IsBalanced: unbalancedJournals == 0 && negativeWallets == 0,
            UnbalancedJournalCount: unbalancedJournals,
            NegativeWalletBucketCount: negativeWallets);
    }

    public async Task<bool> BlockUserAccountAsync(
        Guid userId,
        string reason,
        DateTimeOffset? endAtUtc,
        Guid? actorUserId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var exists = await database.Users.AsNoTracking().AnyAsync(row => row.Id == userId, cancellationToken);
        if (!exists)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        database.AccountRestrictions.Add(new AccountRestrictionRow
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Type = AccountRestrictionKind.ManualBlock.ToString(),
            Reason = reason.Trim(),
            StartAt = now,
            EndAt = endAtUtc,
            ClearedAt = null
        });

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            ActorJob = actorUserId is null ? "Support" : null,
            EntityType = "User",
            EntityRef = userId.ToString("D"),
            CorrelationId = correlationId,
            AtUtc = now,
            Action = "account_manual_blocked",
            Reason = reason.Trim(),
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { userId, endAtUtc })
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<int> UnblockUserAccountAsync(
        Guid userId,
        string reason,
        Guid? actorUserId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var active = await database.AccountRestrictions
            .Where(row => row.UserId == userId && row.ClearedAt == null)
            .ToListAsync(cancellationToken);
        if (active.Count == 0)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        foreach (var item in active)
        {
            item.ClearedAt = now;
        }

        database.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            ActorJob = actorUserId is null ? "Support" : null,
            EntityType = "User",
            EntityRef = userId.ToString("D"),
            CorrelationId = correlationId,
            AtUtc = now,
            Action = "account_unblocked",
            Reason = reason,
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new { userId, clearedCount = active.Count })
        });

        await database.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return active.Count;
    }
}
