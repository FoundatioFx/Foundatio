using System.Collections.Generic;
using System.Diagnostics;
using Foundatio.Utility;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Foundatio.Tests.Utility;

public class TraceContextTests
{
    private const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private const string OtherTraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    [Fact]
    public void Extract_WithEmptyTraceParent_ReturnsNull()
    {
        var properties = new Dictionary<string, string> { { "traceparent", "" } };

        var context = TraceContext.Extract(properties, null, NullLogger.Instance, "message-1");

        Assert.Null(context);
    }

    [Fact]
    public void Extract_WithNoProperties_ReturnsNull()
    {
        var context = TraceContext.Extract(null, "order-42", NullLogger.Instance, "message-1");

        Assert.Null(context);
    }

    [Fact]
    public void Extract_WithDuplicateKeys_PrefersExactCase()
    {
        var properties = new List<KeyValuePair<string, string>>
        {
            new("TraceParent", OtherTraceParent),
            new("traceparent", TraceParent),
            new("TRACEPARENT", OtherTraceParent)
        };

        var context = TraceContext.Extract(properties, null, NullLogger.Instance, "message-1");

        Assert.NotNull(context);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", context.Value.TraceId.ToHexString());
    }

    [Fact]
    public void Extract_WithOnlyMixedCaseDuplicateKeys_UsesLastValue()
    {
        var properties = new List<KeyValuePair<string, string>>
        {
            new("TraceParent", TraceParent),
            new("TRACEPARENT", OtherTraceParent)
        };

        var context = TraceContext.Extract(properties, null, NullLogger.Instance, "message-1");

        Assert.NotNull(context);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context.Value.TraceId.ToHexString());
    }

    [Fact]
    public void Extract_WithValidTraceParent_ReturnsRemoteContext()
    {
        var properties = new Dictionary<string, string> { { "traceparent", TraceParent }, { "tracestate", "vendor=value" } };

        var context = TraceContext.Extract(properties, null, NullLogger.Instance, "message-1");

        Assert.NotNull(context);
        Assert.True(context.Value.IsRemote);
        Assert.Equal("b7ad6b7169203331", context.Value.SpanId.ToHexString());
        Assert.Equal("vendor=value", context.Value.TraceState);
    }

    [Fact]
    public void Extract_WithInvalidTraceParentAndValidCorrelationId_UsesCorrelationId()
    {
        var properties = new Dictionary<string, string> { { "traceparent", "not-a-trace-parent" } };

        var context = TraceContext.Extract(properties, OtherTraceParent, NullLogger.Instance, "message-1");

        Assert.NotNull(context);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context.Value.TraceId.ToHexString());
    }

    [Fact]
    public void Extract_WithBusinessCorrelationId_ReturnsNull()
    {
        var context = TraceContext.Extract(new Dictionary<string, string>(), "order-42", NullLogger.Instance, "message-1");

        Assert.Null(context);
    }

    [Fact]
    public void Inject_WithExistingKeyDifferentCase_DoesNotOverwrite()
    {
        using var activity = new Activity("producer").Start();
        var properties = new Dictionary<string, string> { { "TraceParent", OtherTraceParent } };

        TraceContext.Inject(activity, properties);

        Assert.Equal(OtherTraceParent, properties["TraceParent"]);
        Assert.DoesNotContain("traceparent", properties.Keys);
    }

    [Fact]
    public void Inject_WithActivity_WritesTraceParentAndTraceState()
    {
        using var activity = new Activity("producer").Start();
        activity.TraceStateString = "vendor=value";
        var properties = new Dictionary<string, string>();

        TraceContext.Inject(activity, properties);

        Assert.Equal(activity.Id, properties["traceparent"]);
        Assert.Equal("vendor=value", properties["tracestate"]);
    }

    [Fact]
    public void Inject_WithHierarchicalActivity_WritesNothing()
    {
        using var activity = new Activity("producer").SetIdFormat(ActivityIdFormat.Hierarchical).Start();
        var properties = new Dictionary<string, string>();

        TraceContext.Inject(activity, properties);

        Assert.Empty(properties);
    }

    [Fact]
    public void Inject_WithoutActivity_WritesNothing()
    {
        var properties = new Dictionary<string, string>();

        TraceContext.Inject(null, properties);

        Assert.Empty(properties);
    }

    [Fact]
    public void GetCorrelationId_WithW3CActivity_ReturnsTraceId()
    {
        using var activity = new Activity("producer").SetIdFormat(ActivityIdFormat.W3C).Start();

        string? correlationId = TraceContext.GetCorrelationId(activity);

        Assert.Equal(activity.TraceId.ToHexString(), correlationId);
    }

    [Fact]
    public void GetCorrelationId_WithHierarchicalActivity_ReturnsActivityId()
    {
        using var activity = new Activity("producer").SetIdFormat(ActivityIdFormat.Hierarchical).Start();

        string? correlationId = TraceContext.GetCorrelationId(activity);

        Assert.Equal(activity.Id, correlationId);
    }

    [Fact]
    public void GetCorrelationId_WithoutActivity_ReturnsNull()
    {
        Assert.Null(TraceContext.GetCorrelationId(null));
    }

    [Theory]
    [InlineData("traceparent")]
    [InlineData("TraceParent")]
    [InlineData("tracestate")]
    [InlineData("TraceState")]
    [InlineData("baggage")]
    [InlineData("BAGGAGE")]
    public void IsTraceContextKey_WithTraceKey_ReturnsTrue(string key)
    {
        Assert.True(TraceContext.IsTraceContextKey(key));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("correlationId")]
    public void IsTraceContextKey_WithOtherKey_ReturnsFalse(string key)
    {
        Assert.False(TraceContext.IsTraceContextKey(key));
    }
}
