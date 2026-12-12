namespace PayLink.Domain.Accounts;

public enum ResourceAccessDecision
{
    Allowed,
    Forbidden
}

/// <summary>
/// Enforces resource-ownership checks so account holders can only access their own wallets, ledgers, and payments.
/// </summary>
public static class ResourceOwnershipPolicy
{
    public static ResourceAccessDecision AuthorizeOwner(Guid actorUserId, Guid resourceOwnerId)
    {
        if (actorUserId == Guid.Empty || resourceOwnerId == Guid.Empty)
        {
            return ResourceAccessDecision.Forbidden;
        }

        return actorUserId == resourceOwnerId
            ? ResourceAccessDecision.Allowed
            : ResourceAccessDecision.Forbidden;
    }
}
