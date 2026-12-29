using System.Collections.Generic;
using System.Diagnostics;
using Foundatio.Utility;
using Foundatio.Xunit;
using Xunit;

namespace Foundatio.Tests.Utility;

public class TraceContextTests : TestWithLoggingBase
{
    private const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private const string OtherTraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    public TraceContextTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public void Extract_WithBusinessCorrelationId_ReturnsNull()
    {
        // Arrange
        var properties = new Dictionary<string, string>();

        // Act
        var context = TraceContext.Extract(properties, "order-42", _logger, "message-1");

        // Assert
        Assert.Null(context);
    }

    [Fact]
    public void Extract_WithDuplicateKeys_PrefersExactCase()
    {
        // Arrange
        var properties = new List<KeyValuePair<string, string>>
        {
            new("TraceParent", OtherTraceParent),
            new("traceparent", TraceParent),
            new("TRACEPARENT", OtherTraceParent)
        };

        // Act
        var context = TraceContext.Extract(properties, null, _logger, "message-1");

        // Assert
        Assert.NotNull(context);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", context.Value.TraceId.ToHexString());
    }

    [Fact]
    public void Extract_WithEmptyTraceParent_ReturnsNull()
    {
        // Arrange
        var properties = new Dictionary<string, string> { { "traceparent", "" } };

        // Act
        var context = TraceContext.Extract(properties, null, _logger, "message-1");

        // Assert
        Assert.Null(context);
    }

    [Fact]
    public void Extract_WithInvalidTraceParentAndValidCorrelationId_UsesCorrelationIdWithoutTraceState()
    {
        // Arrange
        var properties = new Dictionary<string, string> { { "traceparent", "not-a-trace-parent" }, { "tracestate", "vendor=value" } };

        // Act
        var context = TraceContext.Extract(properties, OtherTraceParent, _logger, "message-1");

        // Assert
        Assert.NotNull(context);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context.Value.TraceId.ToHexString());
        Assert.Null(context.Value.TraceState);
    }

    [Fact]
    public void Extract_WithNoProperties_ReturnsNull()
    {
        // Arrange & Act
        var context = TraceContext.Extract(null, "order-42", _logger, "message-1");

        // Assert
        Assert.Null(context);
    }

    [Fact]
    public void Extract_WithOnlyMixedCaseDuplicateKeys_UsesLastValue()
    {
        // Arrange
        var properties = new List<KeyValuePair<string, string>>
        {
            new("TraceParent", TraceParent),
            new("TRACEPARENT", OtherTraceParent)
        };

        // Act
        var context = TraceContext.Extract(properties, null, _logger, "message-1");

        // Assert
        Assert.NotNull(context);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context.Value.TraceId.ToHexString());
    }

    [Fact]
    public void Extract_WithValidTraceParent_ReturnsRemoteContext()
    {
        // Arrange
        var properties = new Dictionary<string, string> { { "traceparent", TraceParent }, { "tracestate", "vendor=value" } };

        // Act
        var context = TraceContext.Extract(properties, null, _logger, "message-1");

        // Assert
        Assert.NotNull(context);
        Assert.True(context.Value.IsRemote);
        Assert.Equal("b7ad6b7169203331", context.Value.SpanId.ToHexString());
        Assert.Equal("vendor=value", context.Value.TraceState);
    }

    [Fact]
    public void Inject_WithActivity_WritesTraceParentAndTraceState()
    {
        // Arrange
        using var activity = new Activity("producer").Start();
        activity.TraceStateString = "vendor=value";
        var properties = new Dictionary<string, string>();

        // Act
        TraceContext.Inject(activity, properties);

        // Assert
        Assert.Equal(activity.Id, properties["traceparent"]);
        Assert.Equal("vendor=value", properties["tracestate"]);
    }

    [Fact]
    public void Inject_WithExistingKeyDifferentCase_DoesNotOverwrite()
    {
        // Arrange
        using var activity = new Activity("producer").Start();
        var properties = new Dictionary<string, string> { { "TraceParent", OtherTraceParent } };

        // Act
        TraceContext.Inject(activity, properties);

        // Assert
        Assert.Equal(OtherTraceParent, properties["TraceParent"]);
        Assert.DoesNotContain("traceparent", properties.Keys);
    }

    [Fact]
    public void Inject_WithExistingTraceParent_WritesBaggageButNotTraceState()
    {
        // Arrange
        using var activity = new Activity("producer").Start();
        activity.TraceStateString = "ambient=1";
        activity.AddBaggage("key1", "value1");
        var properties = new Dictionary<string, string> { { "TraceParent", OtherTraceParent } };

        // Act
        TraceContext.Inject(activity, properties);

        // Assert
        Assert.Equal(2, properties.Count);
        Assert.Equal(OtherTraceParent, properties["TraceParent"]);
        Assert.Contains("key1", properties["baggage"]);
    }

    [Fact]
    public void Inject_WithHierarchicalActivity_WritesNothing()
    {
        // Arrange
        using var activity = new Activity("producer").SetIdFormat(ActivityIdFormat.Hierarchical).Start();
        var properties = new Dictionary<string, string>();

        // Act
        TraceContext.Inject(activity, properties);

        // Assert
        Assert.Empty(properties);
    }

    [Fact]
    public void Inject_WithoutActivity_WritesNothing()
    {
        // Arrange
        var properties = new Dictionary<string, string>();

        // Act
        TraceContext.Inject(null, properties);

        // Assert
        Assert.Empty(properties);
    }

    [Fact]
    public void Inject_WithPreW3CPropagator_WritesOnlyTraceContextKeys()
    {
        // Arrange
        using var activity = new Activity("producer").Start();
        activity.TraceStateString = "vendor=value";
        activity.AddBaggage("key1", "value1");
        var properties = new Dictionary<string, string>();

        // Act
        TraceContext.Inject(activity, properties, DistributedContextPropagator.CreatePreW3CPropagator());

        // Assert
        Assert.Equal(activity.Id, properties["traceparent"]);
        Assert.Contains("key1", properties["Correlation-Context"]);
        Assert.All(properties.Keys, key => Assert.True(TraceContext.IsTraceContextKey(key), key));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("correlationId")]
    [InlineData("Request-Id")]
    public void IsTraceContextKey_WithOtherKey_ReturnsFalse(string key)
    {
        // Arrange & Act
        bool isTraceContextKey = TraceContext.IsTraceContextKey(key);

        // Assert
        Assert.False(isTraceContextKey);
    }

    [Theory]
    [InlineData("traceparent")]
    [InlineData("TraceParent")]
    [InlineData("tracestate")]
    [InlineData("TraceState")]
    [InlineData("baggage")]
    [InlineData("BAGGAGE")]
    [InlineData("Correlation-Context")]
    [InlineData("correlation-context")]
    public void IsTraceContextKey_WithTraceKey_ReturnsTrue(string key)
    {
        // Arrange & Act
        bool isTraceContextKey = TraceContext.IsTraceContextKey(key);

        // Assert
        Assert.True(isTraceContextKey);
    }

    [Fact]
    public void StartConsumerActivity_WithInvalidTraceParentAndCurrentActivity_UsesCurrentActivityAsParent()
    {
        // Arrange
        using var collector = new ActivityCollector();
        using var dequeue = collector.ProducerSource.StartActivity("DequeueQueueEntry");
        Assert.NotNull(dequeue);
        var properties = new Dictionary<string, string> { { "traceparent", "not-a-trace-parent" } };

        // Act
        using var activity = TraceContext.StartConsumerActivity("ProcessQueueEntry", properties, "order-42", _logger, "message-1");

        // Assert
        Assert.NotNull(activity);
        Assert.Equal(dequeue.TraceId, activity.TraceId);
        Assert.Equal(dequeue.SpanId, activity.ParentSpanId);
        Assert.False(activity.HasRemoteParent);
        Assert.Empty(activity.Links);
    }

    [Fact]
    public void StartProducerActivity_WithoutActivityAndCallerTraceParent_JoinsCallerTrace()
    {
        // Arrange
        using var collector = new ActivityCollector();
        Assert.Null(Activity.Current);
        Assert.True(ActivityContext.TryParse(TraceParent, null, out var caller));

        // Act
        using var activity = TraceContext.StartProducerActivity("Publish", null, TraceParent, _logger);

        // Assert
        Assert.NotNull(activity);
        Assert.Equal(ActivityKind.Producer, activity.Kind);
        Assert.Equal(caller.TraceId, activity.TraceId);
        Assert.Equal(caller.SpanId, activity.ParentSpanId);
    }
}
