using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class ResourceOwnershipPolicyTests
{
    [Fact]
    public void AllowsMatchingNonEmptyOwner()
    {
        var ownerId = Guid.NewGuid();

        Assert.Equal(ResourceAccessDecision.Allowed, ResourceOwnershipPolicy.AuthorizeOwner(ownerId, ownerId));
    }

    [Fact]
    public void ForbidsDifferentOwnerOrEmptyIdentifiers()
    {
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();

        Assert.Equal(ResourceAccessDecision.Forbidden, ResourceOwnershipPolicy.AuthorizeOwner(ownerA, ownerB));
        Assert.Equal(ResourceAccessDecision.Forbidden, ResourceOwnershipPolicy.AuthorizeOwner(Guid.Empty, ownerA));
        Assert.Equal(ResourceAccessDecision.Forbidden, ResourceOwnershipPolicy.AuthorizeOwner(ownerA, Guid.Empty));
        Assert.Equal(ResourceAccessDecision.Forbidden, ResourceOwnershipPolicy.AuthorizeOwner(Guid.Empty, Guid.Empty));
    }
}
