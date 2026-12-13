using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

public sealed class PostgresAccountRegistrationStore(PayLinkDbContext database) : IAccountRegistrationStore
{
    public async Task<AccountRegistrationOutcome> CreateCustomerWithWalletAsync(
        NewCustomerAccount account,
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

        database.Users.Add(user);
        database.Wallets.Add(wallet);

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

            return pgException.ConstraintName switch
            {
                "IX_users_NormalizedPhone" => AccountRegistrationOutcome.DuplicatePhone,
                "IX_users_NormalizedEmail" => AccountRegistrationOutcome.DuplicateEmail,
                _ => AccountRegistrationOutcome.DuplicateIdentity
            };
        }
    }
}
