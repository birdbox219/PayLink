namespace PayLink.Domain.Accounts;

public enum AccountRole
{
    Customer,
    Agent,
    Support,
    Admin,
    Auditor
}

public enum KycTier
{
    Basic,
    Verified
}

public enum AccountStatus
{
    Active,
    Suspended
}

public static class AccountStatusRules
{
    public static bool CanAuthenticate(this AccountStatus status) => status == AccountStatus.Active;
}

public static class CurrencyCodes
{
    public const string Egp = "EGP";
}
