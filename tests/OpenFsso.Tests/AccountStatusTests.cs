using OpenFsso.Core;
using OpenFsso.Windows;

namespace OpenFsso.Tests;

[TestClass]
public class AccountStatusTests
{
    // The codes a domain controller gave for each kind of account.
    [TestMethod]
    [DataRow(0u, 0u, AccountState.Valid)]
    [DataRow(0xC000006Eu, 0xC0000072u, AccountState.Revoked, DisplayName = "disabled")]
    [DataRow(0xC0000193u, 0xC0000193u, AccountState.Revoked, DisplayName = "expired")]
    [DataRow(0xC000006Du, 0u, AccountState.Revoked, DisplayName = "deleted")]
    [DataRow(0xC0000234u, 0u, AccountState.Unknown, DisplayName = "locked out")]
    [DataRow(0xC000005Eu, 0u, AccountState.Unknown, DisplayName = "no domain controller")]
    public void TheAnswerOfTheDomainDecidesTheAccountState(uint status, uint sub, AccountState expected) =>
        Assert.AreEqual(expected, LsaAccountStatus.Classify(status, sub));
}
