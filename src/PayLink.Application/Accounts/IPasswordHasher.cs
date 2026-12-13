namespace PayLink.Application.Accounts;

/// <summary>
/// Produces and verifies salted adaptive password hashes.
/// </summary>
public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string password, string passwordHash);
}
