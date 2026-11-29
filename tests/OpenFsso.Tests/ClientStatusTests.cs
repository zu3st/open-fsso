using OpenFsso.Core;

namespace OpenFsso.Tests;

[TestClass]
public sealed class ClientStatusTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [TestMethod]
    public void StatusNeverTreatsAnAttemptOrReconciliationAsAuthentication()
    {
        var journal = new ClientStatusJournal(["A", "B"]);
        journal.Attempt("A", 1, Now);
        var status = journal.Read(1, "DOMAIN\\Alice", Now);
        Assert.IsTrue(status.Receivers.All(x => x.LastSentUtc == null));
        Assert.AreEqual(ClientIndicator.Working, ClientStatusView.Create(status, Now).Indicator);
    }

    [TestMethod]
    public void StatusFiltersOldOwnerAcknowledgementsAndLateFailures()
    {
        var journal = new ClientStatusJournal(["A", "B"]);
        journal.Sent("A", 1, "192.0.2.1", Now);
        Assert.IsNull(journal.Read(2, "DOMAIN\\Bob", Now).Receivers[0].Ip);
        journal.Sent("A", 2, "192.0.2.2", Now);
        journal.Failed("A", 1, "Old failure");
        var status = journal.Read(2, "DOMAIN\\Bob", Now);
        Assert.AreEqual("192.0.2.2", status.Receivers[0].Ip);
        Assert.IsNull(status.Receivers[0].Error);
        Assert.IsTrue(journal.Read(3, null, Now).Receivers.All(x => x.Ip == null && x.LastSentUtc == null));
    }

    [TestMethod]
    public void StatusDistinguishesHealthyDegradedFailedAndRecoveredReceivers()
    {
        var journal = new ClientStatusJournal(["A", "B"]);
        journal.Sent("A", 1, "192.0.2.1", Now);
        journal.Sent("B", 1, "192.0.2.1", Now);
        ClientStatusView View() => ClientStatusView.Create(journal.Read(1, "DOMAIN\\Alice", Now), Now);
        Assert.AreEqual(ClientIndicator.Connected, View().Indicator);
        journal.Failed("A", 1, "Connection refused");
        Assert.AreEqual(ClientIndicator.Working, View().Indicator);
        journal.Failed("B", 1, "Connection refused");
        Assert.AreEqual(ClientIndicator.Error, View().Indicator);
        Assert.Contains("Connection refused", View().Text);
        Assert.Contains("192.0.2.1", View().Text);
        journal.Sent("A", 1, "192.0.2.2", Now);
        journal.Sent("B", 1, "192.0.2.2", Now);
        Assert.AreEqual(ClientIndicator.Connected, View().Indicator);
        Assert.DoesNotContain("Connection refused", View().Text);
    }

    [TestMethod]
    public void SingleReceiverIsGreenWhenHealthyAndRedWhenFailed()
    {
        var journal = new ClientStatusJournal(["A"]);
        ClientStatusView View() => ClientStatusView.Create(journal.Read(1, "DOMAIN\\Alice", Now), Now);
        journal.Attempt("A", 1, Now);
        Assert.AreEqual("OpenFSSO - Connecting", View().Title);
        journal.Sent("A", 1, "192.0.2.1", Now);
        Assert.AreEqual(ClientIndicator.Connected, View().Indicator);
        journal.Failed("A", 1, "Connection refused");
        Assert.AreEqual(ClientIndicator.Error, View().Indicator);
    }

    [TestMethod]
    public void GreenNeedsEveryConfiguredReceiver()
    {
        var journal = new ClientStatusJournal(["A", "B", "C"]);
        journal.Sent("A", 1, "192.0.2.1", Now);
        journal.Sent("B", 1, "192.0.2.1", Now);
        var view = ClientStatusView.Create(journal.Read(1, "DOMAIN\\Alice", Now), Now);
        Assert.AreEqual(ClientIndicator.Working, view.Indicator);
        Assert.AreEqual("OpenFSSO - Partially connected", view.Title);
        journal.Sent("C", 1, "192.0.2.1", Now);
        Assert.AreEqual(ClientIndicator.Connected, ClientStatusView.Create(journal.Read(1, "DOMAIN\\Alice", Now), Now).Indicator);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(9)]
    public void StatusOutsideTheReceiverRangeIsUnavailable(int receivers)
    {
        var status = new ClientStatus(1, Now, "Alice", [.. Enumerable.Range(0, receivers).Select(i => new ReceiverStatus("R" + i, "192.0.2.1", LastSentUtc: Now))]);
        Assert.AreEqual("OpenFSSO - Service unavailable", ClientStatusView.Create(status, Now).Title);
    }

    [TestMethod]
    public void LargestStatusFitsTheTrayReadLimit()
    {
        string ip = "2001:db8:ffff:ffff:ffff:ffff:ffff:ffff";
        var receivers = Enumerable.Range(0, ClientStatus.MaxReceivers)
            .Select(i => new ReceiverStatus(new string('R', 64), ip, Now, Now, "TLS or Kerberos authentication failed", true)).ToArray();
        var status = new ClientStatus(1, Now, new string('U', 256), receivers, new(FabricState.OnFabric, Now));
        Assert.IsLessThan(16384, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(status, StatusJson.Default.ClientStatus).Length);
    }

    [TestMethod]
    public void UnreachableReceiversAreDescribedFromTheWrappedCause()
    {
        var timeout = new System.Net.WebSockets.WebSocketException("Unable to connect", new HttpRequestException(HttpRequestError.ConnectionError, "connect", new TimeoutException()));
        Assert.AreEqual("Connection timed out", OpenFsso.Client.DeliveryError.Describe(timeout));
        Assert.AreEqual("Connection timed out", OpenFsso.Client.DeliveryError.Describe(new System.Net.WebSockets.WebSocketException("Unable to connect", new OperationCanceledException())));
        var refused = new System.Net.WebSockets.WebSocketException("Unable to connect", new HttpRequestException(HttpRequestError.ConnectionError, "connect"));
        Assert.AreEqual("Could not connect to the receiver", OpenFsso.Client.DeliveryError.Describe(refused));
        var socket = new System.Net.WebSockets.WebSocketException("Unable to connect", new HttpRequestException("connect", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)));
        Assert.AreEqual("Connection refused", OpenFsso.Client.DeliveryError.Describe(socket));
    }

    [TestMethod]
    public void TooltipFitsTheShellLimitByDroppingWholeLines()
    {
        var receivers = Enumerable.Range(1, ClientStatus.MaxReceivers).Select(i => new ReceiverStatus("Receiver-" + i, "192.0.2." + i, Now, Error: "Error " + i)).ToArray();
        var tip = ClientStatusView.Create(new(1, Now, "DOMAIN\\Alice", receivers), Now).Tooltip();
        Assert.IsLessThanOrEqualTo(127, tip.Length);
        Assert.StartsWith("OpenFSSO - Delivery failed\nUser: DOMAIN\\Alice", tip);
        Assert.IsFalse(tip.Split('\n').Any(line => line.Length == 0));
    }

    [TestMethod]
    public void ReceiversWithTheSameProblemShareALine()
    {
        var view = ClientStatusView.Create(new(1, Now, "Alice", [new("A", Error: "Connection timed out"), new("B", Error: "Connection timed out")]), Now);
        Assert.EndsWith("\nA, B: Connection timed out", view.Text);
    }

    [TestMethod]
    public void StatusJsonWritesEnumsAsNames()
    {
        var status = new ClientStatus(1, Now, "Alice", [new("A", "192.0.2.1", LastSentUtc: Now)], new(FabricState.OnFabric, Now));
        string json = System.Text.Json.JsonSerializer.Serialize(new StatusSnapshot(status, ClientStatusView.Create(status, Now)), StatusJson.Default.StatusSnapshot);
        Assert.Contains("\"State\":\"OnFabric\"", json);
        Assert.Contains("\"Indicator\":\"Connected\"", json);
        Assert.AreEqual(FabricState.OnFabric, System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(status, StatusJson.Default.ClientStatus), StatusJson.Default.ClientStatus)!.Fabric!.State);
    }

    [TestMethod]
    public void StaleStatusAndStaleAcknowledgementsCannotStayGreen()
    {
        var journal = new ClientStatusJournal(["A", "B"]);
        journal.Sent("A", 1, "192.0.2.1", Now);
        journal.Sent("B", 1, "192.0.2.1", Now);
        Assert.AreEqual(ClientIndicator.Error, ClientStatusView.Create(journal.Read(1, "Alice", Now), Now.AddSeconds(11)).Indicator);
        Assert.AreEqual(ClientIndicator.Error, ClientStatusView.Create(journal.Read(1, "Alice", Now.AddSeconds(121)), Now.AddSeconds(121)).Indicator);
        Assert.Contains("service", ClientStatusView.Create(null, Now).Text, StringComparison.OrdinalIgnoreCase);
        Assert.AreEqual(ClientIndicator.Idle, ClientStatusView.Create(journal.Read(2, null, Now), Now).Indicator);
    }

    [TestMethod]
    public void AClockSetBackKeepsAHealthyStatusGreen()
    {
        var journal = new ClientStatusJournal(["A"]);
        journal.Fabric(new(FabricState.OnFabric, Now));
        journal.Sent("A", 1, "192.0.2.1", Now);
        var earlier = Now.AddSeconds(-30);
        Assert.AreEqual(ClientIndicator.Connected, ClientStatusView.Create(journal.Read(1, "Alice", earlier), earlier).Indicator);
    }

    [TestMethod]
    public void TooltipSanitizesControlCharactersAndBoundsPresentationStrings()
    {
        var view = ClientStatusView.Create(new(1, Now, "Alice\nInjected", [new("A", Error: new string('x', 500)), new("B")]), Now);
        Assert.Contains("Alice Injected", view.Text);
        Assert.DoesNotContain(new string('x', 161), view.Text);
    }

    [TestMethod]
    public void HealthyTooltipShowsOneRelativeTimeForLatestAcknowledgement()
    {
        var view = ClientStatusView.Create(new(1, Now, "Alice", [new("A", "192.0.2.1", LastSentUtc: Now.AddSeconds(-50)), new("B", "192.0.2.1", LastSentUtc: Now.AddSeconds(-12))]), Now);
        Assert.AreEqual("User: Alice\nIP: 192.0.2.1\nLast sent: under a minute ago", view.Text);
        Assert.AreEqual("OpenFSSO - Connected", view.Title);
    }

    [TestMethod]
    public void TooltipStaysUnchangedWithinAMinuteAndCountsWholeMinutes()
    {
        string Text(int seconds) => ClientStatusView.Create(new(1, Now, "Alice", [new("A", "192.0.2.1", LastSentUtc: Now.AddSeconds(-seconds))]), Now).Text;
        Assert.AreEqual(Text(2), Text(58));
        Assert.EndsWith("Last sent: 3 minutes ago\nA: last acknowledgement is stale", Text(200));
    }
}
