using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Accounts;

// Invoked by an operator from the API process command line only.
public sealed class StaffProvisioning(PayLinkDbContext db, IPasswordHasher hasher, TimeProvider clock)
{
    public async Task<Guid> CreateAsync(string? role, string? name, string? email, string? phone, string? password,
        CancellationToken ct = default)
    {
        if (role is not ("Admin" or "Auditor" or "Support") || string.IsNullOrWhiteSpace(name) ||
            name.Length > CustomerRegistrationService.MaxNameLength || !EmailAddress.TryParse(email, out var address) ||
            !PhoneNumber.TryParse(phone, out var number) || string.IsNullOrWhiteSpace(password) ||
            password.Length is < 12 or > CustomerRegistrationService.MaxPasswordLength)
            throw new ArgumentException("Supply a staff role, name, email, Egyptian phone and a 12–128 character password.");

        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        // Insert only. The identity indexes also reject concurrent duplicates.
        db.Users.Add(new UserRow
        {
            Id = id,
            Role = role,
            Name = name.Trim(),
            NormalizedEmail = address.Value,
            NormalizedPhone = number.Value,
            PasswordHash = hasher.Hash(password),
            Status = "Active",
            KycLevel = "Verified",
            CreatedAt = now
        });
        db.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorJob = "staff-provisioning",
            EntityType = "Staff",
            EntityRef = id.ToString(),
            Action = "staff_provisioned",
            AtUtc = now,
            MaskedAfter = System.Text.Json.JsonSerializer.Serialize(new { role })
        });
        await db.SaveChangesAsync(ct);
        return id;
    }
}
