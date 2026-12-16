using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresAgentProvisioningStore(PayLinkDbContext database) : IAgentProvisioningStore
{
    public async Task<AccountRegistrationOutcome> CreateAgentWithFloatAsync(
        NewAgentAccount agent,
        CancellationToken cancellationToken)
    {
        var user = new UserRow
        {
            Id = agent.UserId,
            Name = agent.Name,
            NormalizedPhone = agent.Phone.Value,
            NormalizedEmail = agent.Email.Value,
            PasswordHash = agent.PasswordHash,
            Role = AccountRole.Agent.ToString(),
            KycLevel = KycTier.Verified.ToString(),
            Status = AccountStatus.Active.ToString(),
            CreatedAt = agent.CreatedAt
        };

        var wallet = new WalletRow
        {
            Id = agent.WalletId,
            OwnerId = agent.UserId,
            Currency = agent.Currency,
            CreatedAt = agent.CreatedAt
        };

        var adminExistsInUsers = agent.AdminActorId != Guid.Empty
            && await database.Users.AsNoTracking().AnyAsync(u => u.Id == agent.AdminActorId, cancellationToken);

        var audit = new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = adminExistsInUsers ? agent.AdminActorId : null,
            ActorJob = adminExistsInUsers ? null : $"admin:{agent.AdminActorId:N}",
            EntityType = "User",
            EntityRef = agent.UserId.ToString(),
            CorrelationId = agent.CorrelationId,
            AtUtc = agent.CreatedAt,
            Action = "agent_provisioned",
            Reason = "Admin provisioned verified retail agent and empty EGP float wallet.",
            MaskedBefore = null,
            MaskedAfter = JsonSerializer.Serialize(new
            {
                userId = agent.UserId,
                walletId = agent.WalletId,
                role = AccountRole.Agent.ToString(),
                kycTier = KycTier.Verified.ToString(),
                status = AccountStatus.Active.ToString(),
                currency = agent.Currency
            })
        };

        database.Users.Add(user);
        database.Wallets.Add(wallet);
        database.AuditLogs.Add(audit);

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
            database.Entry(audit).State = EntityState.Detached;

            return pgException.ConstraintName switch
            {
                "IX_users_NormalizedPhone" => AccountRegistrationOutcome.DuplicatePhone,
                "IX_users_NormalizedEmail" => AccountRegistrationOutcome.DuplicateEmail,
                _ => AccountRegistrationOutcome.DuplicateIdentity
            };
        }
    }
}
