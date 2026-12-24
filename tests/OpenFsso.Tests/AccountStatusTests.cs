using OpenFsso.Core;
using OpenFsso.Windows;
using Answer = OpenFsso.Windows.LsaAccountStatus.Answer;

namespace OpenFsso.Tests;

[TestClass]
public class AccountStatusTests
{
    private static readonly AuthenticatedUser Alice = new("S-1-5-21-1", @"DOMAIN\alice");
    private static readonly Answer Accepted = new(0, 0);
    // The codes a domain controller gave for each kind of account.
    private static readonly Answer Disabled = new(0xC000006E, 0xC0000072), Expired = new(0xC0000193, 0xC0000193), NotFound = new(0xC000006D, 0);
    private static readonly Answer NoDomainController = new(0xC000005E, 0), PasswordExpired = new(0xC000006E, 0xC0000071);

    private static AccountState Decide(Answer answer, string? currentName, Answer renamed = default) =>
        LsaAccountStatus.Decide(Alice, name => name == Alice.Name ? answer : renamed, _ => currentName).State;

    [TestMethod]
    public void AnAccountUnderItsOwnNameIsJudgedByTheAnswer()
    {
        Assert.AreEqual(AccountState.Valid, Decide(Accepted, Alice.Name));
        Assert.AreEqual(AccountState.Revoked, Decide(Disabled, Alice.Name));
        Assert.AreEqual(AccountState.Revoked, Decide(Expired, @"DOMAIN\ALICE"));
        Assert.AreEqual(AccountState.Unknown, Decide(NotFound, Alice.Name));
    }

    [TestMethod]
    public void AMissingAccountIsRevoked()
    {
        Assert.AreEqual(AccountState.Revoked, Decide(NotFound, ""));
        // Its name may belong to a new account by now.
        Assert.AreEqual(AccountState.Revoked, Decide(Accepted, ""));
    }

    [TestMethod]
    public void ARenamedAccountIsJudgedUnderItsNewName()
    {
        // The old name may be free, or belong to a disabled or an active account by now.
        foreach (var old in new[] { NotFound, Disabled, Accepted })
        {
            Assert.AreEqual(AccountState.Valid, Decide(old, @"DOMAIN\smith", Accepted));
            Assert.AreEqual(AccountState.Revoked, Decide(old, @"DOMAIN\smith", Disabled));
            Assert.AreEqual(AccountState.Unknown, Decide(old, @"DOMAIN\smith", NoDomainController));
        }
    }

    [TestMethod]
    public void AFailedLookupLeavesTheAnswer()
    {
        Assert.AreEqual(AccountState.Valid, Decide(Accepted, null));
        Assert.AreEqual(AccountState.Revoked, Decide(Disabled, null));
        Assert.AreEqual(AccountState.Unknown, Decide(NotFound, null));
    }

    [TestMethod]
    public void NoLookupFollowsAFailedCheck()
    {
        static string? Lookup(AuthenticatedUser user) => throw new AssertFailedException("The name was looked up.");
        Assert.AreEqual(AccountState.Unknown, LsaAccountStatus.Decide(Alice, _ => NoDomainController, Lookup).State);
        Assert.AreEqual(AccountState.Unknown, LsaAccountStatus.Decide(Alice, _ => PasswordExpired, Lookup).State);
    }
}
