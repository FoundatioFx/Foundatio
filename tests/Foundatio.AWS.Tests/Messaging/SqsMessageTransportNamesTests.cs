using System;
using System.Text.RegularExpressions;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Xunit;

namespace Foundatio.AWS.Tests.Messaging;

public class SqsMessageTransportNamesTests
{
    [Fact]
    public void Names_OfLegalNames_AreTheDocumentedOnes()
    {
        // Arrange
        var names = new SqsMessageTransportNames("dev-", fifo: false);
        var subscription = MessageSource.Subscription("order-placed", "billing");

        // Act & Assert
        Assert.Equal("dev-orders", names.Queue("orders"));
        Assert.Equal("dev-order-placed", names.Topic("order-placed"));
        Assert.Matches("^dev-order-placed-billing-[0-9a-f]{12}$", names.Subscription("order-placed", "billing"));
        Assert.Matches("^dev-orders-dlq-[0-9a-f]{12}$", names.DeadLetter(MessageSource.Queue("orders")));
        Assert.Matches("^dev-order-placed-billing-dlq-[0-9a-f]{12}$", names.DeadLetter(subscription));
        Assert.Matches("^dev-orders_placed-[0-9a-f]{12}$", names.Queue("orders.placed"));
    }

    [Theory]
    [InlineData("a-prefix-much-longer-than-thirty-two-characters-")]
    [InlineData("staging.tenant-with-a-long-name.")]
    [InlineData("has spaces")]
    public void Prefix_ThatDoesNotFit_IsShortenedWithAHash(string prefix)
    {
        // Act
        string fitted = new SqsMessageTransportNames(prefix, fifo: false).Prefix;

        // Assert
        Assert.InRange(fitted.Length, 1, SqsMessageTransportNames.MaxNamePrefixLength);
        Assert.Matches("^[A-Za-z0-9_-]+$", fitted);
        Assert.Matches("-[0-9a-f]{12}-?$", fitted);
        Assert.Equal(prefix.EndsWith('-') || prefix.EndsWith('.'), fitted.EndsWith('-'));
        Assert.Equal(fitted, new SqsMessageTransportNames(prefix, fifo: false).Prefix);
        Assert.NotEqual(fitted, new SqsMessageTransportNames(prefix + "x", fifo: false).Prefix);
        Assert.StartsWith(fitted, new SqsMessageTransportNames(prefix, fifo: false).Queue("orders"));
    }

    [Fact]
    public void Prefix_ThatFits_IsKept()
    {
        Assert.Equal("prod-", new SqsMessageTransportNames("prod-", fifo: false).Prefix);
        Assert.Equal(new string('p', 32), new SqsMessageTransportNames(new string('p', 32), fifo: false).Prefix);
    }

    [Fact]
    public void StrictNames_OfLegalNames_AreTheJoinedNamesWithoutHashes()
    {
        // Arrange
        var names = new SqsMessageTransportNames("dev-", fifo: false, fifoWhere: d => d.Name == "ledger", strict: true);

        // Act & Assert
        Assert.Equal("dev-orders", names.Queue("orders"));
        Assert.Equal("dev-orders-dlq", names.DeadLetter(MessageSource.Queue("orders")));
        Assert.Equal("dev-order-placed-billing", names.Subscription("order-placed", "billing"));
        Assert.Equal("dev-order-placed-billing-dlq", names.DeadLetter(MessageSource.Subscription("order-placed", "billing")));
        Assert.Equal("dev-ledger.fifo", names.Queue("ledger"));
        Assert.Equal("dev-ledger-dlq.fifo", names.DeadLetter(MessageSource.Queue("ledger")));
        Assert.Equal("dev-ledger-audit.fifo", names.Subscription("ledger", "audit"));
        Assert.Matches(new Regex("^dev-order-placed-[0-9a-f]{12}-i-$"), names.InstancePrefix("order-placed"));
    }

    [Fact]
    public void StrictNames_OfANameSqsWouldNotTake_Throw()
    {
        // Arrange
        var names = new SqsMessageTransportNames("dev-", fifo: false, strict: true);

        // Act & Assert
        Assert.Contains("StrictNames", Assert.Throws<ArgumentException>(() => names.Queue("orders.placed")).Message);
        Assert.Throws<ArgumentException>(() => names.Queue(new string('q', 77)));
        Assert.Throws<ArgumentException>(() => names.DeadLetter(MessageSource.Queue(new string('q', 73))));
        Assert.Equal("dev-" + new string('q', 72) + "-dlq", names.DeadLetter(MessageSource.Queue(new string('q', 72))));
        Assert.Throws<ArgumentException>(() => new SqsMessageTransportNames(new string('p', 33), fifo: false, strict: true));
    }
}
