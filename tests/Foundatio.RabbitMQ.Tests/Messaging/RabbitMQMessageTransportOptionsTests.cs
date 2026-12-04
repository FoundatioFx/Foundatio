using System;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Foundatio.Xunit;
using Xunit;

namespace Foundatio.RabbitMQ.Tests.Messaging;

public class RabbitMQMessageTransportOptionsTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    private const string ConnectionString = "amqp://guest:guest@localhost:5672";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://localhost:5672")]
    [InlineData("not a uri")]
    public void Constructor_WithoutAnAmqpConnectionString_Throws(string? connectionString)
    {
        Assert.Throws<ArgumentException>(() => new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = connectionString }));
    }

    [Theory]
    [InlineData("amq")]
    [InlineData("amq.foundatio")]
    [InlineData("AMQ.x")]
    [InlineData("has space")]
    [InlineData("colon:prefix")]
    [InlineData("")]
    public void Constructor_WithAnInvalidPrefix_Throws(string prefix)
    {
        Assert.Throws<ArgumentException>(() => new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = ConnectionString, Prefix = prefix }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Constructor_WithAPublishTimeoutThatIsNotPositive_Throws(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions
        {
            ConnectionString = ConnectionString,
            PublishTimeout = TimeSpan.FromMilliseconds(milliseconds)
        }));
    }

    [Fact]
    public async Task Constructor_WithAnInfinitePublishTimeout_IsAccepted()
    {
        await using var transport = new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = ConnectionString, PublishTimeout = System.Threading.Timeout.InfiniteTimeSpan });
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData(45 * 60, 4)]
    public async Task ConsumerTimeout_WhenSet_StartsThePrefetchAtTheHandlerSlots(int? timeoutSeconds, int expectedPrefetch)
    {
        await using var transport = new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions
        {
            ConnectionString = ConnectionString,
            ConsumerTimeout = timeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null
        });
        var receiver = new RabbitMQMessageReceiver(transport, Foundatio.Messaging.MessageSource.Queue("exports"), "foundatio.queue.exports", null, new ReceiverOptions { PrefetchCount = 4 });

        Assert.Equal(expectedPrefetch, receiver.GetWantedPrefetch());
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(512L * 1024 * 1024 + 1)]
    public void Constructor_WithAMaxMessageSizeOutOfRange_Throws(long maxMessageSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = ConnectionString, MaxMessageSize = maxMessageSize }));
    }

    [Fact]
    public void Capabilities_WithDefaultOptions_DeclareDelaysAndNoLeaseExpiration()
    {
        // Act
        var capabilities = new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = ConnectionString }).Capabilities;

        // Assert
        Assert.Equal(TimeSpan.FromSeconds((1L << 28) - 1), capabilities.MaxDelay);
        Assert.Equal(capabilities.MaxDelay, capabilities.MaxPublishDelay);
        Assert.Equal(capabilities.MaxDelay, capabilities.MaxRetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(1), capabilities.MinRetryDelay);
        Assert.Equal(16 * 1024 * 1024 - 16 * 1024, capabilities.MaxMessageSize);
        Assert.False(capabilities.LeaseExpiration);
        Assert.Null(capabilities.MaxLeaseDuration);
        Assert.False(capabilities.OrderedGroups);
        Assert.False(capabilities.Deduplication);
    }

    [Fact]
    public void Capabilities_WithoutDelayedDelivery_DeclareNoDelays()
    {
        // Act
        var capabilities = new RabbitMQMessageTransport(new RabbitMQMessageTransportOptions { ConnectionString = ConnectionString, DelayedDelivery = false }).Capabilities;

        // Assert
        Assert.Equal(TimeSpan.Zero, capabilities.MaxDelay);
        Assert.Equal(TimeSpan.Zero, capabilities.MaxPublishDelay);
        Assert.Equal(TimeSpan.Zero, capabilities.MaxRetryDelay);
        Assert.Equal(TimeSpan.Zero, capabilities.MinRetryDelay);
    }
}
