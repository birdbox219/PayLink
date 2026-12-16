using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresAgentProvisioningStore(PayLinkDbContext database) : IAgentProvisioningStore
{
    public async Task<AccountRegistrationOutcome> CreateAgentWithFloatAndAuditAsync(
        NewAgentAccount account,
        AgentProvisioningAuditEntry audit,
        CancellationToken cancellationToken)
    {
        var user = new UserRow
        {
            Id = account.UserId,
            Name = account.Name,
            NormalizedPhone = account.Phone.Value,
            NormalizedEmail = account.Email.Value,
            PasswordHash = account.PasswordHash,
            Role = account.Role.ToString(),
            KycLevel = account.KycTier.ToString(),
            Status = account.Status.ToString(),
            CreatedAt = account.CreatedAt
        };

        var wallet = new WalletRow
        {
            Id = account.WalletId,
            OwnerId = account.UserId,
            Currency = account.Currency,
            CreatedAt = account.CreatedAt
        };

        var adminExistsInUsers = audit.ActorUserId != Guid.Empty
            && await database.Users.AsNoTracking().AnyAsync(u => u.Id == audit.ActorUserId, cancellationToken);

        var auditRow = new AuditLogRow
        {
            Id = audit.AuditId,
            ActorUserId = adminExistsInUsers ? audit.ActorUserId : null,
            ActorJob = adminExistsInUsers ? null : $"admin:{audit.ActorUserId:N}",
            EntityType = audit.EntityType,
            EntityRef = audit.EntityRef,
            CorrelationId = audit.CorrelationId,
            AtUtc = audit.OccurredAt,
            Action = audit.Action,
            Reason = "admin_agent_provisioned",
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new
            {
                email = audit.MaskedEmail,
                phone = audit.MaskedPhone,
                walletId = audit.WalletId,
                role = audit.Role.ToString(),
                kycTier = audit.KycTier.ToString()
            })
        };

        database.Users.Add(user);
        database.Wallets.Add(wallet);
        database.AuditLogs.Add(auditRow);

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return AccountRegistrationOutcome.Created;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgException)
        {
            database.Entry(user).State = EntityState.Detached;
            database.Entry(wallet).State = EntityState.Detached;
            database.Entry(auditRow).State = EntityState.Detached;

            return pgException.ConstraintName switch
            {
                "IX_users_NormalizedPhone" => AccountRegistrationOutcome.DuplicatePhone,
                "IX_users_NormalizedEmail" => AccountRegistrationOutcome.DuplicateEmail,
                _ => AccountRegistrationOutcome.DuplicateIdentity
            };
        }
    }
}
