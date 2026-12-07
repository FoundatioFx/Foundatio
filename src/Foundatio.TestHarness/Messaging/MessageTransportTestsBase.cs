using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Resilience;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>
/// The conformance suite every <see cref="IMessageTransport"/> must pass. Derive from it, implement
/// <see cref="CreateTransport"/>, and every test runs against your broker. Tests use unique names so they can run
/// in parallel against a shared broker, and delete the queues and subscriptions they create; tests for capabilities a
/// transport does not declare are skipped. Add tests of your own for what only your broker does.
/// </summary>
/// <example>
/// <code>
/// public class RedisMessageTransportTests(ITestOutputHelper output) : MessageTransportTestsBase(output)
/// {
///     protected override IMessageTransport CreateTransport() => new RedisMessageTransport(...);
/// }
/// </code>
/// </example>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public abstract class MessageTransportTestsBase : TestWithLoggingBase
{
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How far a <see cref="IncomingMessage.LeaseExpiresAt"/> may be off, for clocks and round trips.</summary>
    private static readonly TimeSpan LeaseClockTolerance = TimeSpan.FromSeconds(1);

    /// <summary>How far a broker's <see cref="IncomingMessage.EnqueuedAt"/> may be off, for its clock.</summary>
    private static readonly TimeSpan EnqueuedAtTolerance = TimeSpan.FromMinutes(1);

    private readonly List<IMessageTransport> _transports = [];
    private readonly ConcurrentDictionary<string, MessageSource> _createdSources = new();
    private IMessageTransport? _transport;
    private IMessageTransport? _peerTransport;

    /// <summary>Creates the suite, logging to <paramref name="output"/>.</summary>
    protected MessageTransportTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>
    /// Creates a transport connected to the broker under test. Called one or more times per test; each transport it
    /// returns must share the broker with the others, as transports in separate processes would.
    /// </summary>
    protected abstract IMessageTransport CreateTransport();

    /// <summary>
    /// Creates a second transport over the same broker as <see cref="Transport"/>, standing in for another process.
    /// Defaults to <see cref="CreateTransport"/>; override it when separate instances of the transport do not share
    /// state, as with an in-process broker.
    /// </summary>
    protected virtual IMessageTransport CreatePeerTransport() => CreateTransport();

    /// <summary>
    /// Creates a transport like <see cref="CreateTransport"/> that reads the time from <paramref name="timeProvider"/>,
    /// for the test that its receives keep to real time when an app's clock is fake. Returns null by default, which
    /// skips that test: override it for a transport that takes a clock, unless its waits follow the clock on purpose,
    /// as the in-memory transport's do.
    /// </summary>
    protected virtual IMessageTransport? CreateTransportWithClock(TimeProvider timeProvider) => null;

    /// <summary>The longest a test waits for a message the broker should deliver.</summary>
    protected virtual TimeSpan DeliveryTimeout => TimeSpan.FromSeconds(10);

    /// <summary>
    /// The lease used by tests that wait for leases to expire. A transport whose broker decides the lease itself, and
    /// reports it in <see cref="IncomingMessage.LeaseExpiresAt"/>, sets this to the lease its broker grants in the tests.
    /// </summary>
    protected virtual TimeSpan ShortLease => TimeSpan.FromSeconds(2);

    /// <summary>The delay used by delayed-delivery tests.</summary>
    protected virtual TimeSpan ShortDelay => TimeSpan.FromSeconds(2);

    /// <summary>The longest a test waits for <see cref="IMessageTransport.GetStatsAsync"/> to reflect sends and settlements, which it may lag.</summary>
    protected virtual TimeSpan StatsTimeout => TimeSpan.FromSeconds(15);

    /// <summary>
    /// How soon a message sent from another process must reach a receive that is already waiting for one. Raise it only
    /// for a broker that cannot deliver sooner than its own polling interval.
    /// </summary>
    protected virtual TimeSpan WakeUpTimeout => TimeSpan.FromSeconds(3);

    /// <summary>
    /// True when the broker cannot tell a stale receipt from the current one, so a <see cref="IMessageReceiver.CompleteAsync"/>
    /// through a delivery whose lease was lost may remove the message instead of throwing
    /// <see cref="MessageLeaseLostException"/> (an SQS receipt handle). False by default: a stale complete must throw and
    /// leave the newer delivery alone.
    /// </summary>
    protected virtual bool StaleCompleteMayRemoveTheMessage => false;

    /// <summary>
    /// True when <see cref="IncomingMessage.DeliveryCount"/> also counts a delivery whose process crashed while holding
    /// it, so the count keeps growing while a handler that kills its process crash-loops, and Foundatio can dead-letter
    /// the message. False for a broker that tracks progress by offset and restarts the count after a crash (Kafka),
    /// which skips the tests of it. True by default.
    /// </summary>
    protected virtual bool DeliveryCountSurvivesACrash => true;

    /// <summary>
    /// How many times the broker delivers a message before it dead-letters it on its own, as a Service Bus entity's
    /// <c>MaxDeliveryCount</c> does, or null when it never does (the default). Skips the end-to-end crash-loop test when
    /// the broker would dead-letter the message before Foundatio does.
    /// </summary>
    protected virtual int? BrokerMaxDeliveryCount => null;

    /// <summary>The transport under test, created by <see cref="CreateTransport"/> on first use and disposed after the test.</summary>
    protected IMessageTransport Transport => _transport ??= Track(CreateTransport());

    /// <summary>A transport from <see cref="CreatePeerTransport"/>: another process connected to the same broker.</summary>
    protected IMessageTransport PeerTransport => _peerTransport ??= Track(CreatePeerTransport());

    /// <summary>
    /// A sent message is received with the same id, body, headers and group key, a delivery count of 1 and, when the
    /// broker records it, an <see cref="IncomingMessage.EnqueuedAt"/> of when it was sent.
    /// </summary>
    [Fact]
    public async Task SendThenReceive_RoundTripsIdBodyAndHeaders()
    {
        var source = MessageSource.Queue(NewName("roundtrip"));
        await using var receiver = await CreateReceiverAsync(source);
        var headers = new Dictionary<string, string> { ["message-type"] = "conformance.test", ["unicode"] = "héllo wörld ✓", ["empty"] = "", ["X-Tenant"] = "Mixed Case" };
        var sending = DateTimeOffset.UtcNow;

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("payload", "id-1", headers) with { GroupKey = "group-1" }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        Assert.Equal("id-1", message.MessageId);
        Assert.Equal("group-1", message.GroupKey);
        Assert.Equal("payload", Encoding.UTF8.GetString(message.Body.Span));
        Assert.Equal(1, message.DeliveryCount);
        foreach (var (key, value) in headers)
            Assert.True(message.Headers.TryGetValue(key, out string? received) && received == value, $"Header {key} came back as {received ?? "(missing)"}, not {value}.");
        if (message.EnqueuedAt is { } enqueuedAt)
        {
            Assert.True(enqueuedAt >= sending - EnqueuedAtTolerance && enqueuedAt <= DateTimeOffset.UtcNow + EnqueuedAtTolerance,
                $"EnqueuedAt was {enqueuedAt:O}, not when the message was sent ({sending:O}).");
        }

        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Header names are case-sensitive: names that differ only in case are distinct headers, and are looked up by their exact name.</summary>
    [Fact]
    public virtual async Task SendThenReceive_HeaderNamesThatDifferOnlyInCase_StayDistinct()
    {
        var source = MessageSource.Queue(NewName("header-case"));
        await using var receiver = await CreateReceiverAsync(source);
        var headers = new Dictionary<string, string> { ["X-Mixed"] = "upper", ["x-mixed"] = "lower" };

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("cases", "id-cases", headers)], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        foreach (var (key, value) in headers)
            Assert.True(message.Headers.TryGetValue(key, out string? received) && received == value, $"Header {key} came back as {received ?? "(missing)"}, not {value}.");
        Assert.False(message.Headers.ContainsKey("X-MIXED"), "The received headers look names up ignoring case.");
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Ids and group keys of the longest allowed length, with spaces, punctuation and non-ASCII characters, are received unchanged.</summary>
    [Fact]
    public async Task SendThenReceive_IdsAndGroupKeyWithAnyCharacters_RoundTrip()
    {
        string id = PadToMaxIdLength("id with spaces, \"quotes\", slashes/colons: ünïcödé ✓ 😀 ", 'i');
        string groupKey = PadToMaxIdLength("group with spaces ✓ 😀 ", 'g');
        string? deduplicationId = Transport.Capabilities.Deduplication ? PadToMaxIdLength("dedup id ✓ 😀 ", 'd') : null;
        var source = MessageSource.Queue(NewName("odd-ids"));
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            [Message("odd ids", id) with { GroupKey = groupKey, DeduplicationId = deduplicationId }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        Assert.Equal(id, message.MessageId);
        Assert.Equal(groupKey, message.GroupKey);
        Assert.Equal("odd ids", Encoding.UTF8.GetString(message.Body.Span));
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Ids and group keys holding U+0000, which text columns and C strings cannot hold, are received unchanged.</summary>
    [Fact]
    public virtual async Task SendThenReceive_IdsAndGroupKeyWithNul_RoundTrip()
    {
        const string id = "id\0with nul", groupKey = "group\0with nul";
        string? deduplicationId = Transport.Capabilities.Deduplication ? "dedup\0with nul" : null;
        var source = MessageSource.Queue(NewName("nul-ids"));
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            [Message("nul ids", id) with { GroupKey = groupKey, DeduplicationId = deduplicationId }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        Assert.Equal(id, message.MessageId);
        Assert.Equal(groupKey, message.GroupKey);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>A receive from an empty source returns an empty list once its maximum wait has passed.</summary>
    [Fact]
    public async Task Receive_WhenEmpty_ReturnsEmptyWithinMaxWait()
    {
        await using var receiver = await CreateReceiverAsync(MessageSource.Queue(NewName("empty")));
        var stopwatch = Stopwatch.StartNew();

        var messages = await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);

        Assert.Empty(messages);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1) + TimeSpan.FromSeconds(4), $"ReceiveAsync took {stopwatch.Elapsed} with a 1s maxWait.");
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(0.5), $"ReceiveAsync returned empty after {stopwatch.Elapsed} instead of waiting for its 1s maxWait.");
    }

    /// <summary>
    /// On a clock that never advances, as a test's fake clock may be, an empty receive still returns within its maximum
    /// wait, and a waiting receive still gets a message sent from another process: the broker keeps real time, so waits do too.
    /// </summary>
    [Fact]
    public async Task Receive_OnAClockThatDoesNotAdvance_KeepsToRealTime()
    {
        var frozen = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var transport = CreateTransportWithClock(frozen);
        Assert.SkipWhen(transport is null, "The transport does not take a clock, or its waits follow the clock on purpose.");
        Track(transport!);
        var source = MessageSource.Queue(NewName("frozen"));
        DeleteAfterTest(source);
        await using var receiver = await transport!.CreateReceiverAsync(source, new ReceiverOptions { LeaseDuration = TimeSpan.FromSeconds(30) }, TestCancellationToken);

        var stopwatch = Stopwatch.StartNew();
        var empty = receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);
        bool returned = await Task.WhenAny(empty, Task.Delay(TimeSpan.FromSeconds(1) + WakeUpTimeout, TestCancellationToken)) == empty;
        Assert.True(returned, $"An empty receive with a 1s maxWait had not returned after {stopwatch.Elapsed} on a clock that does not advance.");
        Assert.Empty(await empty);

        var waiting = receiver.ReceiveAsync(10, WakeUpTimeout + DeliveryTimeout, TestCancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestCancellationToken);
        await PeerTransport.SendAsync(MessageDestination.Queue(source.Name), [Message("frozen", "id-frozen")], TestCancellationToken);
        var message = Assert.Single(await waiting);
        Assert.Equal("id-frozen", message.MessageId);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>A message sent from another process reaches a receive that is already waiting promptly, not on the next poll.</summary>
    [Fact]
    public async Task Receive_WhileWaiting_GetsAMessageSentFromAnotherProcessPromptly()
    {
        var source = MessageSource.Queue(NewName("wake"));
        await using var receiver = await CreateReceiverAsync(source);

        var waiting = receiver.ReceiveAsync(1, WakeUpTimeout + DeliveryTimeout, TestCancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestCancellationToken);
        var stopwatch = Stopwatch.StartNew();
        await PeerTransport.SendAsync(MessageDestination.Queue(source.Name), [Message("wake up", "id-wake")], TestCancellationToken);

        var message = Assert.Single(await waiting);
        _logger.LogInformation("A waiting receive got a message {Latency} after its send began", stopwatch.Elapsed);
        Assert.Equal("id-wake", message.MessageId);
        Assert.True(stopwatch.Elapsed <= WakeUpTimeout, $"A waiting receive got the message {stopwatch.Elapsed} after its send began, later than WakeUpTimeout ({WakeUpTimeout}).");
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>A cancelled receive throws promptly, and a message sent afterwards is still received.</summary>
    [Fact]
    public async Task Receive_WhenCancelled_ThrowsPromptlyAndLosesNothing()
    {
        var source = MessageSource.Queue(NewName("cancel"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiver.ReceiveAsync(10, TimeSpan.FromSeconds(30), cancellation.Token));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"ReceiveAsync took {stopwatch.Elapsed} to observe a cancellation after 500ms.");
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("after cancel", "id-after-cancel")], TestCancellationToken);
        var message = await ReceiveOneAsync(receiver, ShortLease + DeliveryTimeout);
        Assert.Equal("id-after-cancel", message.MessageId);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>A receive never returns more messages than it asked for.</summary>
    [Fact]
    public async Task Receive_ReturnsAtMostMaxMessages()
    {
        var source = MessageSource.Queue(NewName("max"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), Enumerable.Range(0, 5).Select(i => Message($"m{i}")).ToList(), TestCancellationToken);

        var first = await receiver.ReceiveAsync(2, DeliveryTimeout, TestCancellationToken);
        Assert.InRange(first.Count, 1, 2);

        var all = new List<IncomingMessage>(first);
        all.AddRange(await ReceiveAsync(receiver, 5 - first.Count));
        Assert.Equal(5, all.Select(m => m.MessageId).Distinct().Count());
    }

    /// <summary>A message sent to a queue before any receiver exists is kept until one opens.</summary>
    [Fact]
    public async Task Send_BeforeAnyReceiverExists_KeepsTheMessage()
    {
        var source = MessageSource.Queue(NewName("early"));
        DeleteAfterTest(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("early")], TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        var message = await ReceiveOneAsync(receiver);
        Assert.Equal("early", Encoding.UTF8.GetString(message.Body.Span));
    }

    /// <summary>A completed message is not delivered again.</summary>
    [Fact]
    public async Task Complete_RemovesTheMessage()
    {
        var source = MessageSource.Queue(NewName("complete"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("done")], TestCancellationToken);

        await receiver.CompleteAsync(await ReceiveOneAsync(receiver), TestCancellationToken);

        await AssertNothingReceivedAsync(receiver, ShortLease + TimeSpan.FromSeconds(1));
    }

    /// <summary>An abandoned message is delivered again with a higher delivery count.</summary>
    [Fact]
    public async Task Abandon_RedeliversWithIncrementedDeliveryCount()
    {
        var source = MessageSource.Queue(NewName("abandon"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("again", "id-again")], TestCancellationToken);

        var first = await ReceiveOneAsync(receiver);
        await receiver.AbandonAsync(first, TimeSpan.Zero, TestCancellationToken);
        var second = await ReceiveOneAsync(receiver);

        Assert.Equal("id-again", second.MessageId);
        Assert.Equal(first.DeliveryCount + 1, second.DeliveryCount);
        await receiver.CompleteAsync(second, TestCancellationToken);
    }

    /// <summary>A message abandoned while another receive is waiting reaches that receive.</summary>
    [Fact]
    public async Task Abandon_WhileAReceiveIsWaiting_RedeliversTheMessage()
    {
        var source = MessageSource.Queue(NewName("settle-race"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("raced", "id-raced")], TestCancellationToken);
        var first = await ReceiveOneAsync(receiver);

        var waiting = receiver.ReceiveAsync(10, DeliveryTimeout, TestCancellationToken);
        await receiver.RenewAsync(first, TestCancellationToken);
        await receiver.AbandonAsync(first, TimeSpan.Zero, TestCancellationToken);

        var messages = (await waiting).ToList();
        if (messages.Count == 0)
            messages.AddRange(await ReceiveAsync(receiver, 1));

        var again = Assert.Single(messages);
        Assert.Equal("id-raced", again.MessageId);
        Assert.True(again.DeliveryCount > first.DeliveryCount, $"DeliveryCount stayed at {again.DeliveryCount} after the abandon.");
        await receiver.CompleteAsync(again, TestCancellationToken);
    }

    /// <summary>A message abandoned with a delay is not delivered again before the delay has passed.</summary>
    [Fact]
    public async Task Abandon_WithDelay_WaitsBeforeRedelivering()
    {
        Assert.SkipWhen(Transport.Capabilities.MaxRetryDelay == TimeSpan.Zero, "The transport does not support retry delays.");
        var source = MessageSource.Queue(NewName("abandon-delay"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("later")], TestCancellationToken);

        var first = await ReceiveOneAsync(receiver);
        var stopwatch = Stopwatch.StartNew();
        await receiver.AbandonAsync(first, ShortDelay, TestCancellationToken);
        var second = await ReceiveOneAsync(receiver, ShortDelay + DeliveryTimeout);

        Assert.True(stopwatch.Elapsed >= ShortDelay * 0.75, $"Redelivered after {stopwatch.Elapsed}, expected at least {ShortDelay}.");
        await receiver.CompleteAsync(second, TestCancellationToken);
    }

    /// <summary>
    /// A message that is not settled is delivered again once its lease runs out, and not before. A
    /// <see cref="IncomingMessage.LeaseExpiresAt"/> the transport reports lies within the lease it granted.
    /// </summary>
    [Fact]
    public async Task UnsettledMessage_IsRedeliveredAfterLeaseExpires()
    {
        Assert.SkipUnless(Transport.Capabilities.LeaseExpiration, "The transport does not expire leases.");
        var source = MessageSource.Queue(NewName("lease"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("leased")], TestCancellationToken);

        var receiving = DateTimeOffset.UtcNow;
        var first = await ReceiveOneAsync(receiver);
        var leaseEnd = AssertLeaseExpiresAt(first, receiving, DateTimeOffset.UtcNow);
        var second = await ReceiveOneAsync(receiver, ShortLease + DeliveryTimeout);

        AssertNotRedeliveredBefore(leaseEnd, "its lease ended");
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.True(second.DeliveryCount > first.DeliveryCount);
        await receiver.CompleteAsync(second, TestCancellationToken);
    }

    /// <summary>
    /// Renewing keeps a message from being delivered again past its original lease, and extends the lease by about the
    /// lease duration: once renewals stop, the message is delivered again a lease after the last one, not sooner or much
    /// later.
    /// </summary>
    [Fact]
    public async Task Renew_ExtendsTheLease()
    {
        Assert.SkipUnless(Transport.Capabilities.LeaseExpiration, "The transport does not expire leases.");
        var source = MessageSource.Queue(NewName("renew"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("renewed", "id-renewed")], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        var leaseEnd = DateTimeOffset.MinValue;
        for (int i = 0; i < 4; i++)
        {
            await AssertNothingReceivedAsync(receiver, ShortLease / 2);
            var renewing = DateTimeOffset.UtcNow;
            await receiver.RenewAsync(message, TestCancellationToken);
            leaseEnd = AssertLeaseExpiresAt(message, renewing, DateTimeOffset.UtcNow);
        }

        var again = await ReceiveOneAsync(receiver, ShortLease + DeliveryTimeout);
        AssertNotRedeliveredBefore(leaseEnd, "the lease its last renewal granted ended");
        Assert.Equal("id-renewed", again.MessageId);
        await receiver.CompleteAsync(again, TestCancellationToken);
    }

    /// <summary>A delivery that still holds its lease can be renewed many times in a row.</summary>
    [Fact]
    public async Task Renew_OfAHeldDelivery_SucceedsRepeatedly()
    {
        var source = MessageSource.Queue(NewName("renew-held"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("held")], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        for (int i = 0; i < 3; i++)
            await receiver.RenewAsync(message, TestCancellationToken);

        await receiver.CompleteAsync(message, TestCancellationToken);
        await AssertNothingReceivedAsync(receiver, ShortDelay);
    }

    /// <summary>A renewal after the lease ran out either takes the lease back, keeping the message with this delivery, or throws <see cref="MessageLeaseLostException"/> and the message is delivered again.</summary>
    [Fact]
    public async Task Renew_AfterTheLeaseExpired_TakesItBackOrThrowsLeaseLost()
    {
        Assert.SkipUnless(Transport.Capabilities.LeaseExpiration, "The transport does not expire leases.");
        var source = MessageSource.Queue(NewName("renew-late"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("late", "id-late")], TestCancellationToken);
        var message = await ReceiveOneAsync(receiver);
        await Task.Delay(ShortLease + TimeSpan.FromSeconds(1), TestCancellationToken);

        try
        {
            await receiver.RenewAsync(message, TestCancellationToken);
        }
        catch (MessageLeaseLostException)
        {
            var again = await ReceiveOneAsync(receiver, ShortLease + DeliveryTimeout);
            Assert.Equal("id-late", again.MessageId);
            Assert.True(again.DeliveryCount > message.DeliveryCount, $"DeliveryCount stayed at {again.DeliveryCount} after the lease was lost.");
            await receiver.CompleteAsync(again, TestCancellationToken);
            return;
        }

        // The renew took the lease back, so the message must stay with this delivery.
        await AssertNothingReceivedAsync(receiver, ShortLease * 0.75);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Messages a disposed receiver did not settle are delivered again, with a higher delivery count.</summary>
    [Fact]
    public async Task DisposingAReceiver_ReleasesItsUnsettledMessages()
    {
        var source = MessageSource.Queue(NewName("dispose"));
        var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("orphan")], TestCancellationToken);
        var first = await ReceiveOneAsync(receiver);
        await receiver.DisposeAsync();

        await using var next = await CreateReceiverAsync(source, ShortLease);
        var message = await ReceiveOneAsync(next, ShortLease + DeliveryTimeout);
        Assert.Equal("orphan", Encoding.UTF8.GetString(message.Body.Span));
        Assert.True(message.DeliveryCount > first.DeliveryCount, $"DeliveryCount stayed at {message.DeliveryCount} after redelivery.");
        await next.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Disposing a transport makes its receivers' unsettled messages available to another process.</summary>
    [Fact]
    public async Task DisposingATransport_ReleasesItsUnsettledMessagesToAnotherProcess()
    {
        var source = MessageSource.Queue(NewName("process-stop"));
        var stopped = CreatePeerTransport();
        try
        {
            var receiver = await stopped.CreateReceiverAsync(source, new ReceiverOptions { LeaseDuration = TimeSpan.FromMinutes(5) }, TestCancellationToken);
            DeleteAfterTest(source);
            await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("orphan", "id-orphan")], TestCancellationToken);
            var held = await ReceiveOneAsync(receiver);

            await stopped.DisposeAsync();

            await using var survivor = await CreateReceiverAsync(source);
            var message = await ReceiveOneAsync(survivor);
            Assert.Equal("id-orphan", message.MessageId);
            Assert.Equal("orphan", Encoding.UTF8.GetString(message.Body.Span));
            await AssertLeaseLostAsync(() => receiver.RenewAsync(held, TestCancellationToken), receiverDisposed: true);
            await survivor.CompleteAsync(message, TestCancellationToken);
        }
        finally
        {
            await stopped.DisposeAsync();
        }
    }

    /// <summary>
    /// A message whose processes keep crashing while they hold it, never settling or releasing it, is delivered again
    /// each time with a higher delivery count, to a new transport over the same broker. A crash leaves the leases to
    /// lapse, or, without <see cref="TransportCapabilities.LeaseExpiration"/>, closes the connection.
    /// </summary>
    [Fact]
    public async Task DeliveryCount_WhenProcessesKeepCrashingWhileHoldingTheMessage_KeepsGrowing()
    {
        Assert.SkipUnless(DeliveryCountSurvivesACrash, "The transport's delivery count does not survive a crash.");
        var source = MessageSource.Queue(NewName("crashes"));
        DeleteAfterTest(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("crash", "id-crash")], TestCancellationToken);

        var processes = new List<CrashingTransport>();
        try
        {
            int previous = 0;
            for (int i = 0; i < 3; i++)
            {
                var process = new CrashingTransport(CreatePeerTransport());
                processes.Add(process);
                var receiver = await process.CreateReceiverAsync(source, new ReceiverOptions { LeaseDuration = ShortLease }, TestCancellationToken);
                var held = await ReceiveOneAsync(receiver, ShortLease + DeliveryTimeout);
                Assert.Equal("id-crash", held.MessageId);
                Assert.True(held.DeliveryCount > previous, $"DeliveryCount stayed at {held.DeliveryCount} after {i} crashes.");
                previous = held.DeliveryCount;
                await process.CrashAsync();
            }

            await using var survivor = await CreateReceiverAsync(source);
            var message = await ReceiveOneAsync(survivor, ShortLease + DeliveryTimeout);
            Assert.True(message.DeliveryCount > previous, $"DeliveryCount stayed at {message.DeliveryCount} after the third crash.");
            await survivor.CompleteAsync(message, TestCancellationToken);
        }
        finally
        {
            foreach (var process in processes)
                await process.DisposeAsync();
        }
    }

    /// <summary>Settling a delivery whose lease moved to a newer delivery throws <see cref="MessageLeaseLostException"/> and leaves the newer one alone.</summary>
    [Fact]
    public async Task StaleSettlement_FailsWithLeaseLostAndLeavesTheNewDeliveryIntact()
    {
        Assert.SkipUnless(Transport.Capabilities.LeaseExpiration, "The transport does not expire leases.");
        var source = MessageSource.Queue(NewName("stale"));
        await using var first = await CreateReceiverAsync(source, ShortLease);
        await using var second = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("contested", "id-contested")], TestCancellationToken);

        var stale = await ReceiveOneAsync(first);
        var current = await ReceiveOneAsync(second, ShortLease + DeliveryTimeout);
        Assert.Equal(stale.MessageId, current.MessageId);

        await AssertStaleSettlementLeavesTheNewDeliveryIntactAsync(source, first, stale, second, current, receiverDisposed: false);
    }

    /// <summary>Settling through a disposed receiver throws and leaves the message's newer delivery alone.</summary>
    [Fact]
    public async Task StaleSettlement_AfterTheReceiverIsDisposed_FailsAndLeavesTheNewDeliveryIntact()
    {
        var source = MessageSource.Queue(NewName("stale-closed"));
        await using var first = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("contested", "id-contested")], TestCancellationToken);
        var stale = await ReceiveOneAsync(first);
        await first.DisposeAsync();

        await using var second = await CreateReceiverAsync(source);
        var current = await ReceiveOneAsync(second);

        Assert.Equal(stale.MessageId, current.MessageId);
        Assert.True(current.DeliveryCount > stale.DeliveryCount, $"DeliveryCount stayed at {current.DeliveryCount} after the receiver was disposed.");
        await AssertStaleSettlementLeavesTheNewDeliveryIntactAsync(source, first, stale, second, current, receiverDisposed: true);
    }

    /// <summary>A dead-lettered message leaves its queue and is received from its dead-letter queue with its id, body, headers and reason.</summary>
    [Fact]
    public async Task DeadLetter_MovesTheMessageToTheDeadLetterQueue()
    {
        var source = MessageSource.Queue(NewName("dlq"));
        await using var receiver = await CreateReceiverAsync(source, ShortLease);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("poison", "id-poison", new Dictionary<string, string> { ["custom"] = "kept" })], TestCancellationToken);

        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "conformance reason", TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var deadLetter = await ReceiveOneAsync(deadLetters);
        Assert.Equal("id-poison", deadLetter.MessageId);
        Assert.Equal("poison", Encoding.UTF8.GetString(deadLetter.Body.Span));
        Assert.Equal("kept", deadLetter.Headers["custom"]);
        Assert.Equal("conformance reason", deadLetter.Headers[KnownHeaders.DeadLetterReason]);
        await deadLetters.CompleteAsync(deadLetter, TestCancellationToken);

        await AssertNothingReceivedAsync(receiver, ShortLease + TimeSpan.FromSeconds(1));
    }

    /// <summary>A message dead-lettered from a subscription goes to that subscription's dead-letter queue and no other.</summary>
    [Fact]
    public async Task DeadLetter_FromASubscription_GoesToThatSubscriptionsDeadLetterQueue()
    {
        string topic = NewName("dlq-topic");
        var source = MessageSource.Subscription(topic, "conformance");
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("bad event", "id-event")], TestCancellationToken);

        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "bad event", TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var deadLetter = await ReceiveOneAsync(deadLetters);
        Assert.Equal("id-event", deadLetter.MessageId);
        await deadLetters.CompleteAsync(deadLetter, TestCancellationToken);
    }

    /// <summary>A message at the size limit can be dead-lettered with a long reason without being lost.</summary>
    [Fact]
    public async Task DeadLetter_OfAMessageAtTheSizeLimitWithALongReason_KeepsTheMessage()
    {
        var headers = new Dictionary<string, string> { [KnownHeaders.MessageType] = "conformance.size" };
        var source = MessageSource.Queue(NewName("dlq-size"));
        long limit = Transport.GetCapabilities(MessageDestination.For(source)).MaxMessageSize ?? 64 * 1024;
        var body = new byte[(int)(limit - MessageSize.Of("dead-at-limit", ReadOnlySpan<byte>.Empty, headers))];
        Random.Shared.NextBytes(body);
        string reason = new('r', 4096);
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [new OutgoingMessage { MessageId = "dead-at-limit", Body = body, Headers = headers }], TestCancellationToken);

        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), reason, TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var deadLetter = await ReceiveOneAsync(deadLetters);
        Assert.True(deadLetter.Body.Span.SequenceEqual(body), "The dead letter's body changed.");
        Assert.Equal("conformance.size", deadLetter.Headers[KnownHeaders.MessageType]);
        string kept = deadLetter.Headers[KnownHeaders.DeadLetterReason];
        Assert.StartsWith(kept, reason);
        Assert.True(kept.Length >= 1024, $"The dead-letter reason was cut to {kept.Length} characters; at least the first 1,024 must be kept.");
    }

    /// <summary>
    /// A message at the size limit with as many headers as the size-limit tests send can be dead-lettered with a long
    /// reason, keeping its body, every header and at least the first 1,024 characters of the reason, however the
    /// transport frames headers.
    /// </summary>
    [Fact]
    public async Task DeadLetter_OfAMessageAtTheSizeLimitWithManyHeaders_KeepsTheMessageAndItsHeaders()
    {
        var headers = ManyHeaders();
        var source = MessageSource.Queue(NewName("dlq-headers"));
        long limit = Transport.GetCapabilities(MessageDestination.For(source)).MaxMessageSize ?? 64 * 1024;
        var body = new byte[(int)(limit - MessageSize.Of("dead-with-headers", ReadOnlySpan<byte>.Empty, headers))];
        Random.Shared.NextBytes(body);
        string reason = new('r', 4096);
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [new OutgoingMessage { MessageId = "dead-with-headers", Body = body, Headers = headers }], TestCancellationToken);

        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), reason, TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var deadLetter = await ReceiveOneAsync(deadLetters);
        Assert.Equal("dead-with-headers", deadLetter.MessageId);
        Assert.True(deadLetter.Body.Span.SequenceEqual(body), "The dead letter's body changed.");
        foreach (var (key, value) in headers)
            Assert.Equal(value, deadLetter.Headers[key]);
        string kept = deadLetter.Headers[KnownHeaders.DeadLetterReason];
        Assert.StartsWith(kept, reason);
        Assert.True(kept.Length >= 1024, $"The dead-letter reason was cut to {kept.Length} characters; at least the first 1,024 must be kept.");
    }

    /// <summary>Dead-lettering two messages with the same id keeps both dead letters, each with its reason.</summary>
    [Fact]
    public async Task DeadLetter_OfTheSameMessageAgain_KeepsBothDeadLetters()
    {
        var source = MessageSource.Queue(NewName("dlq-twice"));
        await using var receiver = await CreateReceiverAsync(source);

        for (int i = 0; i < 2; i++)
        {
            await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("poison", "id-poison")], TestCancellationToken);
            await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), $"attempt {i}", TestCancellationToken);
        }

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var messages = await ReceiveAsync(deadLetters, 2);
        Assert.Equal(["attempt 0", "attempt 1"], messages.Select(m => m.Headers[KnownHeaders.DeadLetterReason]).Order());
        Assert.All(messages, m => Assert.Equal("id-poison", m.MessageId));
    }

    /// <summary>
    /// A message sent with a delivery time is not received before it, including one an hour out (or
    /// <see cref="TransportCapabilities.MaxDelay"/>, when that is shorter), which a transport must not cut short.
    /// </summary>
    [Fact]
    public async Task DeliverAt_DelaysDelivery()
    {
        Assert.SkipWhen(Transport.Capabilities.MaxDelay == TimeSpan.Zero, "The transport does not support delays.");
        var source = MessageSource.Queue(NewName("delay"));
        await using var receiver = await CreateReceiverAsync(source);
        var longDelay = Transport.Capabilities.MaxDelay is { } maxDelay && maxDelay < TimeSpan.FromHours(1) ? maxDelay : TimeSpan.FromHours(1);
        var stopwatch = Stopwatch.StartNew();

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [
            Message("scheduled", "id-scheduled") with { DeliverAt = DateTimeOffset.UtcNow.Add(ShortDelay) },
            Message("much later", "id-much-later") with { DeliverAt = DateTimeOffset.UtcNow.Add(longDelay) }
        ], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver, ShortDelay + DeliveryTimeout);
        Assert.Equal("id-scheduled", message.MessageId);
        Assert.True(stopwatch.Elapsed >= ShortDelay * 0.75, $"Delivered after {stopwatch.Elapsed}, expected at least {ShortDelay}.");
        await receiver.CompleteAsync(message, TestCancellationToken);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("canary", "canary")], TestCancellationToken);
        await AssertOnlyReceivedAsync(receiver, "canary");
    }

    /// <summary>A message published with a delivery time reaches subscriptions no earlier than it.</summary>
    [Fact]
    public async Task DeliverAt_DelaysPublishedMessages()
    {
        Assert.SkipWhen(Transport.Capabilities.MaxPublishDelay == TimeSpan.Zero, "The transport does not support publish delays.");
        string topic = NewName("publish-delay");
        await using var receiver = await CreateReceiverAsync(MessageSource.Subscription(topic, "delayed"));
        var stopwatch = Stopwatch.StartNew();

        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("later event") with { DeliverAt = DateTimeOffset.UtcNow.Add(ShortDelay) }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver, ShortDelay + DeliveryTimeout);
        Assert.True(stopwatch.Elapsed >= ShortDelay * 0.75, $"Delivered after {stopwatch.Elapsed}, expected at least {ShortDelay}.");
        Assert.Equal(1, message.DeliveryCount);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Receivers sharing a queue each get different messages, and every message is delivered.</summary>
    [Fact]
    public async Task CompetingReceivers_EachMessageIsDeliveredOnce()
    {
        var source = MessageSource.Queue(NewName("compete"));
        await using var first = await CreateReceiverAsync(source);
        await using var second = await CreatePeerReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), Enumerable.Range(0, 20).Select(i => Message($"m{i}", $"id-{i}")).ToList(), TestCancellationToken);

        var received = new ConcurrentBag<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        timeout.CancelAfter(DeliveryTimeout * 2);

        async Task DrainAsync(IMessageReceiver receiver)
        {
            while (received.Count < 20 && !timeout.IsCancellationRequested)
            {
                foreach (var message in await receiver.ReceiveAsync(5, TimeSpan.FromSeconds(1), TestCancellationToken))
                {
                    received.Add(message.MessageId);
                    await receiver.CompleteAsync(message, TestCancellationToken);
                }
            }
        }

        await Task.WhenAll(DrainAsync(first), DrainAsync(second));

        Assert.Equal(20, received.Count);
        Assert.Equal(20, received.Distinct().Count());
    }

    /// <summary>
    /// Concurrent receives on one receiver, which Foundatio makes when <see cref="TransportCapabilities.MaxConcurrentReceives"/>
    /// allows it, never hand out a message twice and, with ordered groups, never hand out a message of a group while an
    /// earlier one returned by another call is unsettled.
    /// </summary>
    [Fact]
    public async Task ConcurrentReceives_OnOneReceiver_NeverHandOutAMessageTwiceAndKeepGroupsInOrder()
    {
        int concurrency = Transport.Capabilities.MaxConcurrentReceives;
        Assert.SkipWhen(concurrency <= 1, "The transport does not allow concurrent receives.");
        bool ordered = Transport.Capabilities.OrderedGroups;
        var source = MessageSource.Queue(NewName("concurrent"));
        await using var receiver = await CreateReceiverAsync(source);

        const int groups = 4, perGroup = 10, ungrouped = 40;
        var messages = Enumerable.Range(0, groups * perGroup)
            .Select(i => Message($"g{i % groups}-{i / groups}", $"g{i % groups}-{i / groups:D2}") with { GroupKey = $"g{i % groups}" })
            .Concat(Enumerable.Range(0, ungrouped).Select(i => Message($"u{i}", $"u-{i:D2}")))
            .ToList();
        int sendBatchSize = Math.Max(1, Transport.Capabilities.MaxSendBatchSize);
        for (int i = 0; i < messages.Count; i += sendBatchSize)
            await Transport.SendAsync(MessageDestination.Queue(source.Name), messages.GetRange(i, Math.Min(sendBatchSize, messages.Count - i)), TestCancellationToken);

        var received = new ConcurrentDictionary<string, int>();
        var groupOrders = new ConcurrentDictionary<string, List<string>>();
        var heldGroups = new ConcurrentDictionary<string, int>();
        var violations = new ConcurrentQueue<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout * 3;

        async Task ReceiveConcurrentlyAsync(int caller)
        {
            while (received.Count < messages.Count && DateTime.UtcNow < deadline)
            {
                var batch = await receiver.ReceiveAsync(5, TimeSpan.FromSeconds(1), TestCancellationToken);
                foreach (var message in batch)
                {
                    if (!received.TryAdd(message.MessageId, caller))
                        violations.Enqueue($"{message.MessageId} was handed out twice.");
                }

                var grouped = batch.Where(m => m.GroupKey is not null).ToList();
                if (ordered)
                {
                    foreach (string group in grouped.Select(m => m.GroupKey!).Distinct())
                    {
                        if (!heldGroups.TryAdd(group, caller))
                            violations.Enqueue($"Group {group} was handed out to two receive calls at once.");
                    }
                }

                foreach (var message in grouped)
                {
                    var order = groupOrders.GetOrAdd(message.GroupKey!, _ => []);
                    lock (order)
                        order.Add(message.MessageId);
                }

                // Hold the messages unsettled for a moment, so the other calls receive while they are held.
                await Task.Delay(10, TestCancellationToken);
                foreach (var message in batch)
                {
                    // Released before the group's last message is completed: until then nothing later of the group may be handed out.
                    if (ordered && message.GroupKey is { } group && ReferenceEquals(grouped.Last(m => m.GroupKey == group), message))
                        heldGroups.TryRemove(group, out _);

                    await receiver.CompleteAsync(message, TestCancellationToken);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Math.Min(concurrency, 8)).Select(caller => Task.Run(() => ReceiveConcurrentlyAsync(caller), TestCancellationToken)));

        Assert.Empty(violations);
        Assert.Equal(messages.Count, received.Count);
        if (ordered)
        {
            for (int group = 0; group < groups; group++)
                Assert.Equal(Enumerable.Range(0, perGroup).Select(i => $"g{group}-{i:D2}"), groupOrders[$"g{group}"]);
        }
    }

    /// <summary>A published message reaches every subscription of the topic.</summary>
    [Fact]
    public async Task Publish_DeliversACopyToEverySubscription()
    {
        string topic = NewName("fanout");
        await using var billing = await CreateReceiverAsync(MessageSource.Subscription(topic, "billing"));
        await using var shipping = await CreateReceiverAsync(MessageSource.Subscription(topic, "shipping"));

        await Transport.SendAsync(MessageDestination.Topic(topic), Enumerable.Range(0, 3).Select(i => Message($"e{i}", $"id-{i}")).ToList(), TestCancellationToken);

        foreach (var receiver in new[] { billing, shipping })
        {
            var messages = await ReceiveAsync(receiver, 3);
            Assert.Equal(["id-0", "id-1", "id-2"], messages.Select(m => m.MessageId).Order());
            foreach (var message in messages)
                await receiver.CompleteAsync(message, TestCancellationToken);
        }
    }

    /// <summary>A publish reaches the durable and instance subscriptions another process opened after the topic was first used.</summary>
    [Fact]
    public async Task Publish_AfterAnotherProcessSubscribes_ReachesItsNewSubscriptions()
    {
        string topic = NewName("late-process");
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("before", "id-before")], TestCancellationToken);

        await using var durable = await CreatePeerReceiverAsync(MessageSource.Subscription(topic, "late"));
        await using var instance = await CreatePeerReceiverAsync(MessageSource.InstanceSubscription(topic, "late"));
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("after", "id-after")], TestCancellationToken);

        foreach (var receiver in new[] { durable, instance })
        {
            var message = await ReceiveOneAsync(receiver);
            Assert.Equal("id-after", message.MessageId);
            await receiver.CompleteAsync(message, TestCancellationToken);
        }
    }

    /// <summary>A durable subscription keeps the messages published while none of its receivers is open.</summary>
    [Fact]
    public async Task Subscription_KeepsMessagesWhileNoReceiverIsOpen()
    {
        string topic = NewName("durable");
        var source = MessageSource.Subscription(topic, "offline");
        await (await CreateReceiverAsync(source)).DisposeAsync();

        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("while offline")], TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        var message = await ReceiveOneAsync(receiver);
        Assert.Equal("while offline", Encoding.UTF8.GetString(message.Body.Span));
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Receivers of one durable subscription share its messages, each delivered to one of them.</summary>
    [Fact]
    public async Task Subscription_CompetingReceiversShareMessages()
    {
        string topic = NewName("sub-compete");
        var source = MessageSource.Subscription(topic, "workers");
        await using var first = await CreateReceiverAsync(source);
        await using var second = await CreatePeerReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Topic(topic), Enumerable.Range(0, 10).Select(i => Message($"e{i}", $"id-{i}")).ToList(), TestCancellationToken);

        var received = new ConcurrentBag<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        timeout.CancelAfter(DeliveryTimeout * 2);

        async Task DrainAsync(IMessageReceiver receiver)
        {
            while (received.Count < 10 && !timeout.IsCancellationRequested)
            {
                foreach (var message in await receiver.ReceiveAsync(3, TimeSpan.FromSeconds(1), TestCancellationToken))
                {
                    received.Add(message.MessageId);
                    await receiver.CompleteAsync(message, TestCancellationToken);
                }
            }
        }

        await Task.WhenAll(DrainAsync(first), DrainAsync(second));
        Assert.Equal(10, received.Distinct().Count());
        Assert.Equal(10, received.Count);
    }

    /// <summary>Every open instance subscription gets a copy of each published message; a closed one stops getting copies, and a new one gets only what is published after it opens.</summary>
    [Fact]
    public async Task InstanceSubscriptions_EachGetACopyOnlyWhileOpen()
    {
        string topic = NewName("instances");
        var first = await CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "conformance"));
        await using var second = await CreatePeerReceiverAsync(MessageSource.InstanceSubscription(topic, "conformance"));

        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("to all", "id-all")], TestCancellationToken);
        foreach (var receiver in new[] { first, second })
        {
            var message = await ReceiveOneAsync(receiver);
            Assert.Equal("id-all", message.MessageId);
            await receiver.CompleteAsync(message, TestCancellationToken);
        }

        await first.DisposeAsync();
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("to remaining", "id-remaining")], TestCancellationToken);
        var remaining = await ReceiveOneAsync(second);
        Assert.Equal("id-remaining", remaining.MessageId);
        await second.CompleteAsync(remaining, TestCancellationToken);

        await using var late = await CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "conformance"));
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("to the late one", "id-late")], TestCancellationToken);
        await AssertOnlyReceivedAsync(late, "id-late");
    }

    /// <summary>
    /// Publishes succeed while instance subscribers of the topic open and close in another process, as they do on every
    /// deploy and scale-in, and an instance subscription open throughout gets every one of them.
    /// </summary>
    [Fact]
    public async Task Publish_WhileInstanceSubscribersComeAndGo_SucceedsAndReachesTheOpenOnes()
    {
        string topic = NewName("churn");
        await using var steady = await CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "steady"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        var published = new ConcurrentBag<string>();
        var publishers = Enumerable.Range(0, 2).Select(publisher => Task.Run(async () =>
        {
            for (int i = 0; i < 200 && !stop.IsCancellationRequested; i++)
            {
                string id = $"churn-{publisher}-{i}";
                await Transport.SendAsync(MessageDestination.Topic(topic), [Message("churn", id)], TestCancellationToken);
                published.Add(id);
                await Task.Delay(TimeSpan.FromMilliseconds(10), TestCancellationToken);
            }
        }, TestCancellationToken)).ToList();

        for (int i = 0; i < 5; i++)
        {
            var instance = await PeerTransport.CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "churn"), new ReceiverOptions(), TestCancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(50), TestCancellationToken);
            await instance.DisposeAsync();
        }

        await stop.CancelAsync();
        await Task.WhenAll(publishers);

        var received = new HashSet<string>(StringComparer.Ordinal);
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (!published.All(received.Contains))
        {
            Assert.True(DateTime.UtcNow < deadline, $"The open instance subscription got {received.Count} of {published.Count} publishes within {DeliveryTimeout}.");
            foreach (var message in await steady.ReceiveAsync(100, TimeSpan.FromSeconds(1), TestCancellationToken))
            {
                received.Add(message.MessageId);
                await steady.CompleteAsync(message, TestCancellationToken);
            }
        }
    }

    /// <summary>Publishing to a topic without subscriptions succeeds.</summary>
    [Fact]
    public Task Publish_WithoutSubscriptions_Succeeds()
    {
        return Transport.SendAsync(MessageDestination.Topic(NewName("nobody")), [Message("unheard")], TestCancellationToken);
    }

    /// <summary>A message sent to one subscription reaches it and none of the topic's other subscriptions.</summary>
    [Fact]
    public async Task SendToSubscription_DeliversOnlyToThatSubscription()
    {
        string topic = NewName("direct");
        await using var target = await CreateReceiverAsync(MessageSource.Subscription(topic, "target"));
        await using var other = await CreateReceiverAsync(MessageSource.Subscription(topic, "other"));
        await using var instance = await CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "conformance"));

        await Transport.SendAsync(MessageDestination.Subscription(topic, "target"), [Message("just you", "id-direct") with { GroupKey = "g" }], TestCancellationToken);

        var message = await ReceiveOneAsync(target);
        Assert.Equal("id-direct", message.MessageId);
        Assert.Equal("just you", Encoding.UTF8.GetString(message.Body.Span));
        Assert.Equal("g", message.GroupKey);
        await target.CompleteAsync(message, TestCancellationToken);

        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("to everyone", "id-everyone")], TestCancellationToken);
        await AssertOnlyReceivedAsync(other, "id-everyone");
        await AssertOnlyReceivedAsync(instance, "id-everyone");
    }

    /// <summary>A message sent to a subscription before any receiver exists is kept until one opens.</summary>
    [Fact]
    public async Task SendToSubscription_BeforeAnyReceiverExists_KeepsTheMessage()
    {
        var source = MessageSource.Subscription(NewName("direct-new"), "late");
        DeleteAfterTest(source);
        await Transport.SendAsync(MessageDestination.For(source), [Message("kept", "id-kept")], TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        var message = await ReceiveOneAsync(receiver);
        Assert.Equal("id-kept", message.MessageId);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>
    /// A send to one subscription creates it, as opening a receiver does: messages published to its topic afterwards
    /// reach it too, before any receiver of it exists.
    /// </summary>
    [Fact]
    public virtual async Task SendToSubscription_CreatesTheSubscriptionForLaterPublishes()
    {
        string topic = NewName("direct-creates");
        var source = MessageSource.Subscription(topic, "replayed");
        DeleteAfterTest(source);
        await Transport.SendAsync(MessageDestination.For(source), [Message("sent", "id-sent")], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("published", "id-published")], TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        var messages = await ReceiveAsync(receiver, 2);
        Assert.Equal(["id-published", "id-sent"], messages.Select(m => m.MessageId).Order());
        foreach (var message in messages)
            await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>
    /// <see cref="IMessageTransport.EnsureSubscriptionAsync"/> creates a subscription, from any process, without
    /// receiving: messages published afterwards wait in it for its first receiver. Called again once it holds messages,
    /// it leaves them as they were. Only a durable subscription can be created this way.
    /// </summary>
    [Fact]
    public virtual async Task EnsureSubscription_CreatesTheSubscriptionWithoutTouchingItsMessages()
    {
        string topic = NewName("provisioned");
        var source = MessageSource.Subscription(topic, "provisioned");
        DeleteAfterTest(source);
        await PeerTransport.EnsureSubscriptionAsync(source, TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("published", "id-published")], TestCancellationToken);
        await PeerTransport.EnsureSubscriptionAsync(source, TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        var message = await ReceiveOneAsync(receiver);
        Assert.Equal(("id-published", 1), (message.MessageId, message.DeliveryCount));
        await receiver.CompleteAsync(message, TestCancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => Transport.EnsureSubscriptionAsync(MessageSource.Queue(NewName("not-a-subscription")), TestCancellationToken));
    }

    /// <summary>Deleting a queue removes its pending messages and its dead letters.</summary>
    [Fact]
    public async Task Delete_Queue_RemovesItsMessagesAndDeadLetters()
    {
        var source = MessageSource.Queue(NewName("delete"));
        await using (var receiver = await CreateReceiverAsync(source))
        {
            await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("poison", "id-poison"), Message("pending", "id-pending")], TestCancellationToken);
            await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "conformance", TestCancellationToken);
        }

        await Transport.DeleteAsync(source, TestCancellationToken);

        await using var recreated = await CreateReceiverAsync(source);
        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("after", "id-after")], TestCancellationToken);
        var after = Assert.Single(await AssertOnlyReceivedAsync(recreated, "id-after", complete: false));
        await recreated.DeadLetterAsync(after, "conformance", TestCancellationToken);
        await AssertOnlyReceivedAsync(deadLetters, "id-after");
    }

    /// <summary>A deleted subscription loses its pending copies and gets none of later publishes until it is received from again.</summary>
    [Fact]
    public async Task Delete_Subscription_StopsCopiesUntilItIsReceivedAgain()
    {
        string topic = NewName("delete-sub");
        var source = MessageSource.Subscription(topic, "removed");
        await (await CreateReceiverAsync(source)).DisposeAsync();
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("before delete", "id-before")], TestCancellationToken);

        await Transport.DeleteAsync(source, TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("while deleted", "id-while")], TestCancellationToken);

        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("after", "id-after")], TestCancellationToken);
        await AssertOnlyReceivedAsync(receiver, "id-after");
    }

    /// <summary>Deleting a dead-letter source removes the dead letters and keeps the source's pending messages.</summary>
    [Fact]
    public async Task Delete_DeadLetterSource_RemovesOnlyTheDeadLetters()
    {
        var source = MessageSource.Queue(NewName("purge"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("poison", "id-poison")], TestCancellationToken);
        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "conformance", TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("good", "id-good")], TestCancellationToken);

        await Transport.DeleteAsync(MessageSource.DeadLetter(source), TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var good = await ReceiveOneAsync(receiver);
        Assert.Equal("id-good", good.MessageId);
        await receiver.DeadLetterAsync(good, "conformance", TestCancellationToken);
        await AssertOnlyReceivedAsync(deadLetters, "id-good");
    }

    /// <summary>
    /// Deleting a queue or durable subscription with an open receiver either throws, or leaves the receiver receiving what
    /// is sent afterwards, or makes it throw; it never silently stops delivering.
    /// </summary>
    [Theory]
    [InlineData(MessageSourceKind.Queue)]
    [InlineData(MessageSourceKind.Subscription)]
    public virtual async Task Delete_WhileAReceiverIsOpen_RefusesOrTheReceiverKeepsReceivingOrFaults(MessageSourceKind kind)
    {
        var source = kind == MessageSourceKind.Queue ? MessageSource.Queue(NewName("delete-open")) : MessageSource.Subscription(NewName("delete-open"), "open");
        var destination = kind == MessageSourceKind.Queue ? MessageDestination.Queue(source.Name) : MessageDestination.Topic(source.Topic!);
        await using var receiver = await CreatePeerReceiverAsync(source);
        await Transport.SendAsync(destination, [Message("before", "id-before")], TestCancellationToken);
        await receiver.CompleteAsync(await ReceiveOneAsync(receiver), TestCancellationToken);

        bool refused = false;
        try
        {
            await Transport.DeleteAsync(source, TestCancellationToken);
        }
        catch (MessageBusException ex)
        {
            _logger.LogInformation(ex, "The transport refused to delete a source with an open receiver");
            refused = true;
        }

        await Transport.SendAsync(destination, [Message("after", "id-after")], TestCancellationToken);
        if (refused)
        {
            await AssertOnlyReceivedAsync(receiver, "id-after");
            return;
        }

        IncomingMessage message;
        try
        {
            message = await ReceiveOneAsync(receiver);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The receiver of the deleted {source} neither received what was sent afterwards nor threw: it went silently deaf.");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "The receiver faulted after its source was deleted; replacing it");
            await using var replacement = await CreateReceiverAsync(source);

            // A subscription gets nothing published while it was deleted, until it is received from again.
            if (kind == MessageSourceKind.Subscription)
                await Transport.SendAsync(destination, [Message("after replacing", "id-replaced")], TestCancellationToken);

            var received = await ReceiveUntilAsync(replacement, kind == MessageSourceKind.Queue ? "id-after" : "id-replaced");
            Assert.All(received, m => Assert.Contains(m.MessageId, new[] { "id-after", "id-replaced" }));
            foreach (var replaced in received)
                await replacement.CompleteAsync(replaced, TestCancellationToken);
            return;
        }

        Assert.Equal("id-after", message.MessageId);
        await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>Deleting a source that does not exist succeeds.</summary>
    [Fact]
    public async Task Delete_WhenTheSourceDoesNotExist_Succeeds()
    {
        var queue = MessageSource.Queue(NewName("never"));
        await Transport.DeleteAsync(queue, TestCancellationToken);
        await Transport.DeleteAsync(queue, TestCancellationToken);
        await Transport.DeleteAsync(MessageSource.Subscription(NewName("never-topic"), "never"), TestCancellationToken);
        await Transport.DeleteAsync(MessageSource.DeadLetter(queue), TestCancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => Transport.DeleteAsync(MessageSource.InstanceSubscription(NewName("instances")), TestCancellationToken));
    }

    /// <summary>A sent message of exactly <see cref="TransportCapabilities.MaxMessageSize"/>, as <see cref="MessageSize"/> measures it, is received unchanged.</summary>
    [Fact]
    public async Task MaxMessageSize_MessageAtTheLimit_RoundTrips()
    {
        var source = MessageSource.Queue(NewName("size"));
        long? limit = Transport.GetCapabilities(MessageDestination.For(source)).MaxMessageSize;
        Assert.SkipUnless(limit is not null, "The transport does not declare a message size limit.");
        var headers = ManyHeaders();
        var body = new byte[(int)(limit.Value - MessageSize.Of("at-limit", ReadOnlySpan<byte>.Empty, headers))];
        Random.Shared.NextBytes(body);
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [new OutgoingMessage { MessageId = "at-limit", Body = body, Headers = headers }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        Assert.True(message.Body.Span.SequenceEqual(body), "The body at the size limit did not round-trip.");
        Assert.Equal(headers, message.Headers);
    }

    /// <summary>A published message of exactly <see cref="TransportCapabilities.MaxMessageSize"/> is received unchanged.</summary>
    [Fact]
    public async Task MaxMessageSize_PublishedMessageAtTheLimit_RoundTrips()
    {
        string topic = NewName("size-topic");
        long? limit = Transport.GetCapabilities(MessageDestination.Topic(topic)).MaxMessageSize;
        Assert.SkipUnless(limit is not null, "The transport does not declare a message size limit.");
        var headers = ManyHeaders();
        var body = new byte[(int)(limit.Value - MessageSize.Of("at-limit", ReadOnlySpan<byte>.Empty, headers))];
        Random.Shared.NextBytes(body);
        await using var receiver = await CreateReceiverAsync(MessageSource.Subscription(topic, "large"));

        await Transport.SendAsync(MessageDestination.Topic(topic), [new OutgoingMessage { MessageId = "at-limit", Body = body, Headers = headers }], TestCancellationToken);

        var message = await ReceiveOneAsync(receiver);
        Assert.True(message.Body.Span.SequenceEqual(body), "The published body at the size limit did not round-trip.");
        Assert.Equal(headers, message.Headers);
    }

    /// <summary>A message one byte over <see cref="TransportCapabilities.MaxMessageSize"/> throws <see cref="MessageTooLargeException"/>.</summary>
    [Fact]
    public Task MaxMessageSize_LargerMessage_ThrowsMessageTooLarge()
    {
        var source = MessageSource.Queue(NewName("too-big"));
        long? limit = Transport.GetCapabilities(MessageDestination.For(source)).MaxMessageSize;
        Assert.SkipUnless(limit is not null, "The transport does not declare a message size limit.");
        var body = new byte[(int)limit.Value + 1];
        DeleteAfterTest(source);

        return Assert.ThrowsAsync<MessageTooLargeException>(() => Transport.SendAsync(MessageDestination.Queue(source.Name),
            [new OutgoingMessage { MessageId = "too-big", Body = body }], TestCancellationToken));
    }

    /// <summary>A batch of <see cref="TransportCapabilities.MaxSendBatchSize"/> messages is delivered in full.</summary>
    [Fact]
    public async Task SendBatch_AtTheMaximumBatchSize_DeliversEveryMessage()
    {
        int count = Math.Min(Transport.Capabilities.MaxSendBatchSize, 100);
        var source = MessageSource.Queue(NewName("batch"));
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), Enumerable.Range(0, count).Select(i => Message($"m{i}", $"id-{i}")).ToList(), TestCancellationToken);

        var messages = await ReceiveAsync(receiver, count);
        Assert.Equal(count, messages.Select(m => m.MessageId).Distinct().Count());
    }

    /// <summary>A batch of large messages is delivered in full.</summary>
    [Fact]
    public async Task SendBatch_OfLargeMessages_DeliversEveryMessage()
    {
        int count = Math.Min(Transport.Capabilities.MaxSendBatchSize, 10);
        int size = (int)Math.Min(Transport.Capabilities.MaxMessageSize / 2 - 64 ?? 128 * 1024, 128 * 1024);
        var source = MessageSource.Queue(NewName("large-batch"));
        await using var receiver = await CreateReceiverAsync(source);
        var messages = Enumerable.Range(0, count).Select(i =>
        {
            var body = new byte[size];
            Random.Shared.NextBytes(body);
            return new OutgoingMessage { MessageId = $"id-{i}", Body = body };
        }).ToList();

        await Transport.SendAsync(MessageDestination.Queue(source.Name), messages, TestCancellationToken);

        var received = (await ReceiveAsync(receiver, count)).ToDictionary(m => m.MessageId);
        Assert.Equal(messages.Select(m => m.MessageId).Order(), received.Keys.Order());
        Assert.All(messages, m => Assert.True(received[m.MessageId].Body.Span.SequenceEqual(m.Body.Span), $"The body of {m.MessageId} changed."));
    }

    /// <summary>Queue, topic and subscription names with upper and lower case letters, digits, '.', '_' and '-' work.</summary>
    [Fact]
    public async Task Names_WithEveryAllowedCharacter_Work()
    {
        string name = NewName("Foundatio.Conformance_Name-v1");
        await using var queue = await CreateReceiverAsync(MessageSource.Queue(name));
        await using var subscription = await CreateReceiverAsync(MessageSource.Subscription(name, "Service.Name_v2-x"));

        await Transport.SendAsync(MessageDestination.Queue(name), [Message("queued")], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Topic(name), [Message("published")], TestCancellationToken);

        Assert.Equal("queued", Encoding.UTF8.GetString((await ReceiveOneAsync(queue)).Body.Span));
        Assert.Equal("published", Encoding.UTF8.GetString((await ReceiveOneAsync(subscription)).Body.Span));
    }

    /// <summary>Empty bodies and large binary bodies are received unchanged.</summary>
    [Fact]
    public async Task EmptyAndLargeBodies_RoundTrip()
    {
        int largeSize = (int)Math.Min(Transport.Capabilities.MaxMessageSize / 2 ?? 128 * 1024, 128 * 1024);
        var large = new byte[largeSize];
        Random.Shared.NextBytes(large);
        var source = MessageSource.Queue(NewName("bodies"));
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [
            new OutgoingMessage { MessageId = "empty", Body = ReadOnlyMemory<byte>.Empty },
            new OutgoingMessage { MessageId = "large", Body = large }
        ], TestCancellationToken);

        var messages = (await ReceiveAsync(receiver, 2)).ToDictionary(m => m.MessageId);
        Assert.Equal(0, messages["empty"].Body.Length);
        Assert.True(messages["large"].Body.Span.SequenceEqual(large));
    }

    /// <summary>Messages of a group are delivered in order, and none is delivered while an earlier one of its group is unsettled.</summary>
    [Fact]
    public async Task OrderedGroups_AreDeliveredInOrderAndHeldWhileEarlierOnesAreUnsettled()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        var source = MessageSource.Queue(NewName("groups"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, 4).Select(i => Message($"a{i}", $"a-{i}") with { GroupKey = "a" }).Append(Message("b0", "b-0") with { GroupKey = "b" }).ToList(),
            TestCancellationToken);

        var order = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (order.Count(id => id.StartsWith("a-")) < 4 && DateTime.UtcNow < deadline)
        {
            // Several messages of a group may arrive together, in order.
            var batch = await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);
            if (batch.Any(m => m.GroupKey == "a"))
            {
                // While any of them is unsettled, no later message of the group may be delivered, even as messages
                // sent after it are.
                string canary = $"canary-{order.Count}";
                await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("canary", canary) with { GroupKey = canary }], TestCancellationToken);
                var meanwhile = await ReceiveUntilAsync(receiver, canary);
                Assert.DoesNotContain(meanwhile, m => m.GroupKey == "a");
                batch = [.. batch, .. meanwhile];
            }

            foreach (var message in batch)
            {
                order.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        Assert.Equal(["a-0", "a-1", "a-2", "a-3"], order.Where(id => id.StartsWith("a-")));
        Assert.Contains("b-0", order);
    }

    /// <summary>Receivers in different processes never handle two messages of one group at the same time.</summary>
    [Fact]
    public async Task OrderedGroups_WithCompetingReceiversInSeparateProcesses_HoldTheGroupUntilItsEarlierMessageIsSettled()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        var source = MessageSource.Queue(NewName("groups-compete"));
        await using var first = await CreateReceiverAsync(source);
        await using var second = await CreatePeerReceiverAsync(source);
        IMessageReceiver[] receivers = [first, second];
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, 3).Select(i => Message($"a{i}", $"a-{i}") with { GroupKey = "a" }).ToList(), TestCancellationToken);

        var (holder, held) = Assert.Single(await ReceiveFromAnyAsync(receivers, 1, DeliveryTimeout));
        Assert.Equal("a-0", held.MessageId);

        // While a-0 is unsettled, no receiver may get a later message of its group, even as messages sent after it arrive.
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("b0", "b-0") with { GroupKey = "b" }], TestCancellationToken);
        var meanwhile = await ReceiveFromAnyUntilAsync(receivers, "b-0", DeliveryTimeout);
        Assert.DoesNotContain(meanwhile, d => d.Message.GroupKey == "a");
        foreach (var (receiver, message) in meanwhile)
            await receiver.CompleteAsync(message, TestCancellationToken);

        await holder.CompleteAsync(held, TestCancellationToken);
        var order = await DrainGroupInOrderAsync(receivers, "a", 2);
        Assert.Equal(["a-1", "a-2"], order);
    }

    /// <summary>A message abandoned with a delay holds back the rest of its group, on receivers in every process, until it is delivered again.</summary>
    [Fact]
    public async Task OrderedGroups_WithCompetingReceivers_ARetriedMessageHoldsBackItsGroupUntilItIsRedelivered()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        Assert.SkipWhen(Transport.Capabilities.MaxRetryDelay == TimeSpan.Zero, "The transport does not support retry delays.");
        var source = MessageSource.Queue(NewName("group-retry-compete"));
        await using var first = await CreateReceiverAsync(source);
        await using var second = await CreatePeerReceiverAsync(source);
        IMessageReceiver[] receivers = [first, second];
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, 2).Select(i => Message($"a{i}", $"a-{i}") with { GroupKey = "a" }).ToList(), TestCancellationToken);

        var (holder, held) = Assert.Single(await ReceiveFromAnyAsync(receivers, 1, DeliveryTimeout));
        Assert.Equal("a-0", held.MessageId);
        var stopwatch = Stopwatch.StartNew();
        await holder.AbandonAsync(held, ShortDelay, TestCancellationToken);

        var deliveries = await ReceiveFromAnyUntilAsync(receivers, "a-0", ShortDelay + DeliveryTimeout);
        var elapsed = stopwatch.Elapsed;
        int retriedAt = deliveries.FindIndex(d => d.Message.MessageId == "a-0");
        var (retriedBy, retried) = deliveries[retriedAt];
        Assert.True(elapsed >= ShortDelay * 0.75, $"Redelivered after {elapsed}, expected at least {ShortDelay}.");
        Assert.True(retried.DeliveryCount > held.DeliveryCount, $"DeliveryCount stayed at {retried.DeliveryCount} after the retry.");
        Assert.All(deliveries.Where(d => d.Message.MessageId == "a-1"), d =>
        {
            Assert.Same(retriedBy, d.Receiver);
            Assert.True(deliveries.IndexOf(d) > retriedAt, "a-1 was delivered while a-0 was waiting to be retried.");
        });

        var order = new List<string>();
        foreach (var (receiver, message) in deliveries)
        {
            order.Add(message.MessageId);
            await receiver.CompleteAsync(message, TestCancellationToken);
        }

        if (!order.Contains("a-1"))
            order.AddRange(await DrainGroupInOrderAsync(receivers, "a", 1));

        Assert.Equal(["a-0", "a-1"], order);
    }

    /// <summary>An abandoned message of a group is delivered again before the group's later messages.</summary>
    [Fact]
    public async Task OrderedGroups_AnAbandonedMessageIsRedeliveredBeforeLaterOnes()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        var source = MessageSource.Queue(NewName("group-retry"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, 3).Select(i => Message($"a{i}", $"a-{i}") with { GroupKey = "a" }).ToList(), TestCancellationToken);

        var first = await receiver.ReceiveAsync(10, DeliveryTimeout, TestCancellationToken);
        Assert.Equal("a-0", first[0].MessageId);
        foreach (var message in first.Reverse())
            await receiver.AbandonAsync(message, TimeSpan.Zero, TestCancellationToken);

        var order = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (order.Count < 3 && DateTime.UtcNow < deadline)
        {
            foreach (var message in await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken))
            {
                order.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        Assert.Equal(["a-0", "a-1", "a-2"], order);
    }

    /// <summary>A delayed message holds back the group's later messages until it is delivered.</summary>
    [Fact]
    public async Task OrderedGroups_ADelayedMessageHoldsBackItsGroup()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        Assert.SkipWhen(Transport.Capabilities.MaxDelay == TimeSpan.Zero, "The transport does not support delays.");
        var source = MessageSource.Queue(NewName("group-delay"));
        await using var receiver = await CreateReceiverAsync(source);
        var stopwatch = Stopwatch.StartNew();
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [
            Message("first", "a-0") with { GroupKey = "a", DeliverAt = DateTimeOffset.UtcNow.Add(ShortDelay) },
            Message("second", "a-1") with { GroupKey = "a" }
        ], TestCancellationToken);

        var order = new List<string>();
        var deadline = DateTime.UtcNow + ShortDelay + DeliveryTimeout;
        while (order.Count < 2 && DateTime.UtcNow < deadline)
        {
            foreach (var message in await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken))
            {
                order.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        Assert.Equal(["a-0", "a-1"], order);
        Assert.True(stopwatch.Elapsed >= ShortDelay * 0.75, $"The group was released after {stopwatch.Elapsed}, before its delayed first message was due.");
    }

    /// <summary>
    /// A group belongs to its source: an unsettled message of a group on one queue or subscription does not hold back
    /// messages of the same group key on another.
    /// </summary>
    [Fact]
    public async Task OrderedGroups_OnOtherSources_AreNotHeldBack()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        string topic = NewName("group-scope");
        var receivers = new List<IMessageReceiver>();
        try
        {
            foreach (var source in new[] { MessageSource.Queue(NewName("group-scope-a")), MessageSource.Queue(NewName("group-scope-b")),
                MessageSource.Subscription(topic, "a"), MessageSource.Subscription(topic, "b") })
            {
                receivers.Add(await CreateReceiverAsync(source));
                if (source.Kind == MessageSourceKind.Queue)
                    await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message(source.Name, source.Name) with { GroupKey = "shared" }], TestCancellationToken);
            }

            await Transport.SendAsync(MessageDestination.Topic(topic), [Message("published", "id-published") with { GroupKey = "shared" }], TestCancellationToken);

            // Each receive runs while the messages received before it are unsettled.
            var held = new List<IncomingMessage>();
            foreach (var receiver in receivers)
                held.Add(await ReceiveOneAsync(receiver));

            Assert.All(held, m => Assert.Equal("shared", m.GroupKey));
            for (int i = 0; i < receivers.Count; i++)
                await receivers[i].CompleteAsync(held[i], TestCancellationToken);
        }
        finally
        {
            foreach (var receiver in receivers)
                await receiver.DisposeAsync();
        }
    }

    /// <summary>
    /// Senders in several processes sending to one group at once never get two of its messages handed out together,
    /// and each sender's messages, sent one call after another, arrive in the order it sent them.
    /// </summary>
    [Fact]
    public async Task OrderedGroups_WithConcurrentSenders_HoldTheGroupAndKeepEachSendersOrder()
    {
        Assert.SkipUnless(Transport.Capabilities.OrderedGroups, "The transport does not order groups.");
        const int senders = 4, perSender = 5;
        var source = MessageSource.Queue(NewName("group-senders"));
        await using var receiver = await CreateReceiverAsync(source);
        IMessageTransport[] processes = [Transport, PeerTransport];

        var sending = Task.WhenAll(Enumerable.Range(0, senders).Select(sender => Task.Run(async () =>
        {
            for (int i = 0; i < perSender; i++)
                await processes[sender % processes.Length].SendAsync(MessageDestination.Queue(source.Name), [Message($"s{sender}-{i}", $"s{sender}-{i}") with { GroupKey = "g" }], TestCancellationToken);
        }, TestCancellationToken)));

        var order = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout * 2;
        while (order.Count < senders * perSender && DateTime.UtcNow < deadline)
        {
            var batch = await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);
            if (batch.Count == 0)
                continue;

            // While the batch is unsettled, no other message of the group may be handed out, even one whose send
            // committed after the batch was received.
            var meanwhile = await receiver.ReceiveAsync(10, TimeSpan.FromMilliseconds(100), TestCancellationToken);
            Assert.True(meanwhile.Count == 0, $"{String.Join(", ", meanwhile.Select(m => m.MessageId))} of group g was handed out while {String.Join(", ", batch.Select(m => m.MessageId))} was unsettled.");
            foreach (var message in batch)
            {
                order.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        await sending;
        Assert.Equal(senders * perSender, order.Count);
        for (int sender = 0; sender < senders; sender++)
            Assert.Equal(Enumerable.Range(0, perSender).Select(i => $"s{sender}-{i}"), order.Where(id => id.StartsWith($"s{sender}-", StringComparison.Ordinal)));
    }

    /// <summary>
    /// With <see cref="TransportCapabilities.OneOutstandingPerGroup"/>, no receive, on any receiver, returns a message of a
    /// group while another of it is unsettled, nor two of one group in one batch.
    /// </summary>
    [Fact]
    public async Task OneOutstandingPerGroup_ReceivesNeverReturnTwoMessagesOfAGroup()
    {
        Assert.SkipUnless(Transport.Capabilities is { OrderedGroups: true, OneOutstandingPerGroup: true }, "The transport does not hand out one message of a group at a time.");
        string[] groups = ["a", "b", "c"];
        const int perGroup = 3;
        var source = MessageSource.Queue(NewName("one-per-group"));
        await using var first = await CreateReceiverAsync(source);
        await using var second = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, perGroup).SelectMany(i => groups.Select(g => Message($"{g}{i}", $"{g}-{i}") with { GroupKey = g })).ToList(), TestCancellationToken);

        var order = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout * 2;
        while (order.Count < groups.Length * perGroup && DateTime.UtcNow < deadline)
        {
            var received = await Task.WhenAll(first.ReceiveAsync(10, TimeSpan.FromMilliseconds(500), TestCancellationToken), second.ReceiveAsync(10, TimeSpan.FromMilliseconds(500), TestCancellationToken));
            var meanwhile = await first.ReceiveAsync(10, TimeSpan.FromMilliseconds(100), TestCancellationToken);
            var outstanding = received[0].Concat(meanwhile).Select(m => (Receiver: first, Message: m)).Concat(received[1].Select(m => (Receiver: second, Message: m))).ToList();

            var twice = outstanding.GroupBy(o => o.Message.GroupKey).Where(g => g.Count() > 1).ToList();
            Assert.True(twice.Count == 0, $"Unsettled at once: {String.Join("; ", twice.Select(g => String.Join(", ", g.Select(o => o.Message.MessageId))))}.");
            foreach (var (receiver, message) in outstanding.OrderBy(o => o.Message.MessageId, StringComparer.Ordinal))
            {
                order.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        Assert.Equal(groups.Length * perGroup, order.Count);
        foreach (string group in groups)
            Assert.Equal(Enumerable.Range(0, perGroup).Select(i => $"{group}-{i}"), order.Where(id => id.StartsWith($"{group}-", StringComparison.Ordinal)));
    }

    /// <summary>A dead-letter queue does not hold groups back, so all dead letters of one group are received together.</summary>
    [Fact]
    public async Task DeadLetters_OfOneGroup_CanAllBeReceivedAtOnce()
    {
        var source = MessageSource.Queue(NewName("group-dlq"));
        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name),
            Enumerable.Range(0, 3).Select(i => Message($"a{i}", $"a-{i}") with { GroupKey = "a" }).ToList(), TestCancellationToken);
        for (int i = 0; i < 3; i++)
            await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "conformance", TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var messages = await ReceiveAsync(deadLetters, 3);

        Assert.Equal(["a-0", "a-1", "a-2"], messages.Select(m => m.MessageId).Order());
        Assert.All(messages, m => Assert.Equal("a", m.GroupKey));
    }

    /// <summary>A message whose deduplication id was recently sent to the same destination is dropped.</summary>
    [Fact]
    public async Task Deduplication_DropsMessagesWithASeenId()
    {
        Assert.SkipUnless(Transport.Capabilities.Deduplication, "The transport does not deduplicate.");
        var source = MessageSource.Queue(NewName("dedupe"));
        await using var receiver = await CreateReceiverAsync(source);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("one", "first") with { DeduplicationId = "same" }], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("two", "second") with { DeduplicationId = "same" }], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("canary", "canary") with { DeduplicationId = "other" }], TestCancellationToken);

        var messages = await ReceiveUntilAsync(receiver, "canary");
        Assert.Equal(["canary", "first"], messages.Select(m => m.MessageId).Order());
        foreach (var message in messages)
            await receiver.CompleteAsync(message, TestCancellationToken);
    }

    /// <summary>A repeated deduplication id is dropped within one batch, and when another process sends it.</summary>
    [Fact]
    public async Task Deduplication_InTheSameBatchOrFromAnotherProcess_DropsTheRepeat()
    {
        Assert.SkipUnless(Transport.Capabilities.Deduplication, "The transport does not deduplicate.");
        var source = MessageSource.Queue(NewName("dedupe-scope"));
        await using var receiver = await CreateReceiverAsync(source);
        var destination = MessageDestination.Queue(source.Name);

        await Transport.SendAsync(destination, [Message("one", "first") with { DeduplicationId = "same" }, Message("two", "second") with { DeduplicationId = "same" }], TestCancellationToken);
        await PeerTransport.SendAsync(destination, [Message("three", "third") with { DeduplicationId = "same" }], TestCancellationToken);
        await Transport.SendAsync(destination, [Message("canary", "canary")], TestCancellationToken);

        var messages = await ReceiveUntilAsync(receiver, "canary");
        Assert.Equal(["canary", "first"], messages.Select(m => m.MessageId).Order());
    }

    /// <summary>A deduplication id seen on one destination does not drop a message sent to another.</summary>
    [Fact]
    public async Task Deduplication_OnAnotherDestination_DeliversTheMessage()
    {
        Assert.SkipUnless(Transport.Capabilities.Deduplication, "The transport does not deduplicate.");
        var source = MessageSource.Queue(NewName("dedupe-a"));
        var other = MessageSource.Queue(NewName("dedupe-b"));
        await using var receiver = await CreateReceiverAsync(source);
        await using var otherReceiver = await CreateReceiverAsync(other);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("here", "here") with { DeduplicationId = "same" }], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Queue(other.Name), [Message("there", "there") with { DeduplicationId = "same" }], TestCancellationToken);

        Assert.Equal("here", (await ReceiveOneAsync(receiver)).MessageId);
        Assert.Equal("there", (await ReceiveOneAsync(otherReceiver)).MessageId);
    }

    /// <summary>A send that failed does not remember its deduplication ids, so the caller's retry is delivered.</summary>
    [Fact]
    public async Task Deduplication_AfterAFailedSend_DeliversTheRetry()
    {
        Assert.SkipUnless(Transport.Capabilities.Deduplication, "The transport does not deduplicate.");
        var source = MessageSource.Queue(NewName("dedupe-retry"));
        await using var receiver = await CreateReceiverAsync(source);
        var destination = MessageDestination.Queue(source.Name);

        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await SendIgnoringFailureAsync<OperationCanceledException>(destination, [Message("cancelled", "cancelled") with { DeduplicationId = "cancelled" }], cancelled.Token);
        }

        await Transport.SendAsync(destination, [Message("cancelled retry", "cancelled-retry") with { DeduplicationId = "cancelled" }], TestCancellationToken);

        if (Transport.GetCapabilities(destination).MaxMessageSize is { } limit)
        {
            var tooLarge = new OutgoingMessage { MessageId = "too-large", Body = new byte[(int)limit + 1] };
            await SendIgnoringFailureAsync<MessageTooLargeException>(destination, [Message("rejected", "rejected") with { DeduplicationId = "rejected" }, tooLarge], TestCancellationToken);
            await Transport.SendAsync(destination, [Message("rejected retry", "rejected-retry") with { DeduplicationId = "rejected" }], TestCancellationToken);
        }

        await Transport.SendAsync(destination, [Message("canary", "canary")], TestCancellationToken);

        // Whether or not the failed send got its message through, exactly one message per deduplication id arrives.
        var ids = (await ReceiveUntilAsync(receiver, "canary")).Select(m => m.MessageId).ToList();
        Assert.Single(ids, id => id.StartsWith("cancelled", StringComparison.Ordinal));
        if (Transport.GetCapabilities(destination).MaxMessageSize is not null)
            Assert.Single(ids, id => id.StartsWith("rejected", StringComparison.Ordinal));
    }

    /// <summary>A queue or subscription that does not exist yet counts as empty instead of throwing.</summary>
    [Fact]
    public async Task GetStats_OfASourceThatDoesNotExist_CountsAsEmpty()
    {
        var queue = MessageSource.Queue(NewName("stats-none"));
        var subscription = MessageSource.Subscription(NewName("stats-none-topic"), "none");
        DeleteAfterTest(queue);
        DeleteAfterTest(subscription);

        foreach (var source in new[] { queue, subscription })
        {
            var stats = await Transport.GetStatsAsync(source, TestCancellationToken);
            if (stats is null)
                continue;

            Assert.Equal(source, stats.Source);
            AssertCount(0, stats.Queued, source, "queued");
            AssertCount(0, stats.Delayed, source, "delayed");
            AssertCount(0, stats.InFlight, source, "in flight");
            AssertCount(0, stats.DeadLettered, source, "dead-lettered");
        }
    }

    /// <summary>Messages sent to a queue count as queued until they are received.</summary>
    [Fact]
    public async Task GetStats_AfterSendsToAQueue_CountsThemAsQueued()
    {
        var source = MessageSource.Queue(NewName("stats-queued"));
        DeleteAfterTest(source);
        Assert.SkipWhen((await GetStatsOrSkipAsync(source)).Queued is null, "The transport does not count queued messages.");

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("a"), Message("b"), Message("c")], TestCancellationToken);

        await WaitForStatsAsync(source, "3 queued and none in flight", s => s.Queued == 3 && Is(s.InFlight, 0) && Is(s.Delayed, 0));
    }

    /// <summary>
    /// <see cref="MessageSourceStats.OldestQueuedAt"/> is set while messages are queued on a transport that declares
    /// <see cref="TransportCapabilities.ReportsOldestQueuedAt"/>, as when the oldest became ready, so never before the
    /// send or after the read, and null once nothing is queued. It is always null on the others.
    /// </summary>
    [Fact]
    public async Task GetStats_WhileMessagesAreQueued_ReportsWhenTheOldestWasQueued()
    {
        var source = MessageSource.Queue(NewName("stats-oldest"));
        DeleteAfterTest(source);
        var empty = await GetStatsOrSkipAsync(source);
        Assert.SkipWhen(empty.Queued is null, "The transport does not count queued messages.");
        Assert.Null(empty.OldestQueuedAt);
        // The broker's clock, which stamps the messages, may differ a little from this process's.
        var tolerance = TimeSpan.FromSeconds(5);
        var before = DateTimeOffset.UtcNow;

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("first", "id-first")], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("second", "id-second")], TestCancellationToken);
        var queued = await WaitForStatsAsync(source, "2 queued", s => s.Queued == 2);
        var read = DateTimeOffset.UtcNow;

        if (Transport.Capabilities.ReportsOldestQueuedAt)
        {
            Assert.NotNull(queued.OldestQueuedAt);
            Assert.InRange(queued.OldestQueuedAt.Value, before - tolerance, read + tolerance);
        }
        else
        {
            Assert.Null(queued.OldestQueuedAt);
        }

        await using var receiver = await CreateReceiverAsync(source);
        foreach (var message in await ReceiveAsync(receiver, 2))
            await receiver.CompleteAsync(message, TestCancellationToken);

        var drained = await WaitForStatsAsync(source, "none queued after both were completed", s => s.Queued == 0);
        Assert.Null(drained.OldestQueuedAt);
    }

    /// <summary>
    /// A received message that is not settled yet counts as in flight instead of queued, and as neither once it is
    /// completed. A transport that cannot count in-flight messages may keep counting it as queued until it is settled.
    /// </summary>
    [Fact]
    public async Task GetStats_WhileAMessageIsReceivedAndNotSettled_CountsItInFlightInsteadOfQueued()
    {
        var source = MessageSource.Queue(NewName("stats-inflight"));
        DeleteAfterTest(source);
        var initial = await GetStatsOrSkipAsync(source);
        Assert.SkipWhen(initial.InFlight is null && initial.Queued is null, "The transport counts neither queued nor in-flight messages.");
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("leased", "id-leased")], TestCancellationToken);
        await WaitForStatsAsync(source, "1 queued", s => Is(s.Queued, 1) && Is(s.InFlight, 0));

        await using var receiver = await CreateReceiverAsync(source);
        var message = await ReceiveOneAsync(receiver);

        await WaitForStatsAsync(source, "1 in flight and none queued", s => s.InFlight is null || s.InFlight == 1 && Is(s.Queued, 0));
        await receiver.CompleteAsync(message, TestCancellationToken);
        await WaitForStatsAsync(source, "none in flight or queued after the complete", s => Is(s.InFlight, 0) && Is(s.Queued, 0));
    }

    /// <summary>A message sent with a future delivery time counts as delayed, not queued.</summary>
    [Fact]
    public async Task GetStats_AfterADelayedSend_CountsItAsDelayed()
    {
        Assert.SkipWhen(Transport.Capabilities.MaxDelay == TimeSpan.Zero, "The transport does not support delays.");
        var source = MessageSource.Queue(NewName("stats-delayed"));
        DeleteAfterTest(source);
        Assert.SkipWhen((await GetStatsOrSkipAsync(source)).Delayed is null, "The transport does not count delayed messages.");
        var delay = Transport.Capabilities.MaxDelay is { } maxDelay && maxDelay < TimeSpan.FromMinutes(5) ? maxDelay : TimeSpan.FromMinutes(5);

        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("later") with { DeliverAt = DateTimeOffset.UtcNow.Add(delay) }], TestCancellationToken);

        await WaitForStatsAsync(source, "1 delayed and none queued", s => s.Delayed == 1 && Is(s.Queued, 0) && Is(s.InFlight, 0));
    }

    /// <summary>A dead-lettered message counts as dead-lettered, and no longer as queued or in flight.</summary>
    [Fact]
    public async Task GetStats_AfterADeadLetter_CountsItAsDeadLettered()
    {
        var source = MessageSource.Queue(NewName("stats-dlq"));
        await using var receiver = await CreateReceiverAsync(source);
        Assert.SkipWhen((await GetStatsOrSkipAsync(source)).DeadLettered is null, "The transport does not count dead letters.");
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("poison", "id-poison")], TestCancellationToken);

        await receiver.DeadLetterAsync(await ReceiveOneAsync(receiver), "conformance", TestCancellationToken);

        await WaitForStatsAsync(source, "1 dead-lettered and none queued or in flight", s => s.DeadLettered == 1 && Is(s.Queued, 0) && Is(s.InFlight, 0));
    }

    /// <summary>Each durable subscription counts the copies published to it, plus messages sent to it alone.</summary>
    [Fact]
    public async Task GetStats_OfEachSubscription_CountsItsOwnPublishedCopies()
    {
        string topic = NewName("stats-topic");
        var first = MessageSource.Subscription(topic, "first");
        var second = MessageSource.Subscription(topic, "second");
        await (await CreateReceiverAsync(first)).DisposeAsync();
        await (await CreateReceiverAsync(second)).DisposeAsync();
        Assert.SkipWhen((await GetStatsOrSkipAsync(first)).Queued is null, "The transport does not count queued messages.");

        await Transport.SendAsync(MessageDestination.Topic(topic), [Message("one"), Message("two")], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Subscription(topic, "first"), [Message("only first")], TestCancellationToken);

        await WaitForStatsAsync(first, "3 queued", s => s.Queued == 3);
        await WaitForStatsAsync(second, "2 queued", s => s.Queued == 2);
    }

    /// <summary>A dead-letter source has no counts of its own: its count is the DeadLettered of the source it belongs to.</summary>
    [Fact]
    public async Task GetStats_OfADeadLetterSource_ThrowsArgumentException()
    {
        var queue = MessageSource.Queue(NewName("stats-dlq-source"));
        DeleteAfterTest(queue);

        await Assert.ThrowsAsync<ArgumentException>(() => Transport.GetStatsAsync(MessageSource.DeadLetter(queue), TestCancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Transport.GetStatsAsync(MessageSource.DeadLetter(MessageSource.Subscription(NewName("stats-dlq-topic"), "s")), TestCancellationToken));
    }

    /// <summary>An instance subscription may be uncountable: the call returns null, or counts that are never negative, without throwing.</summary>
    [Fact]
    public async Task GetStats_OfAnInstanceSubscription_ReturnsNullOrCounts()
    {
        var source = MessageSource.InstanceSubscription(NewName("stats-instances"), "conformance");
        await using var receiver = await CreateReceiverAsync(source);

        var stats = await Transport.GetStatsAsync(source, TestCancellationToken);

        if (stats is null)
            return;

        Assert.Equal(source, stats.Source);
        Assert.All(new[] { stats.Queued, stats.Delayed, stats.InFlight, stats.DeadLettered }, count => Assert.True(count is null or >= 0, $"A count was {count}."));
    }

    /// <summary>End to end: a sent message is handled once across competing hosts on this transport.</summary>
    [Fact]
    public async Task Messaging_SentMessageIsHandledOnceByCompetingServices()
    {
        string name = NewName("cmd");
        DeleteAfterTest(MessageSource.Queue(name));
        var handled = new ConcurrentBag<int>();
        Action<FoundatioMessagingBuilder> configure = m => m.MapMessage<ConformanceMessage>(name).AddConsumer<ConformanceMessage>((message, _, _) =>
        {
            handled.Add(message.Value);
            return Task.CompletedTask;
        });

        await using var first = await MessagingTestHost.StartAsync(Transport, Log, "worker", configure);
        await using var second = await MessagingTestHost.StartAsync(PeerTransport, Log, "worker", configure);
        for (int i = 0; i < 5; i++)
            await first.Client.SendAsync(new ConformanceMessage(i), cancellationToken: TestCancellationToken);

        await WaitForAsync(() => handled.Count >= 5);
        await second.Client.SendAsync(new ConformanceMessage(99), cancellationToken: TestCancellationToken);
        await WaitForAsync(() => handled.Contains(99));

        Assert.Equal([0, 1, 2, 3, 4, 99], handled.Order());
    }

    /// <summary>End to end: a published event reaches every service's subscriber once, and every instance subscriber.</summary>
    [Fact]
    public async Task Messaging_PublishedEventReachesEveryServiceAndEveryInstance()
    {
        string name = NewName("evt");
        DeleteAfterTest(MessageSource.Subscription(name, "billing"));
        DeleteAfterTest(MessageSource.Subscription(name, "shipping"));
        var received = new ConcurrentBag<string>();
        Action<FoundatioMessagingBuilder> Configure(string label) => m => m
            .MapMessage<ConformanceMessage>(name)
            .AddSubscriber<ConformanceMessage>((message, _, _) => { received.Add($"{label}:service:{message.Value}"); return Task.CompletedTask; })
            .AddSubscriber<ConformanceMessage>((message, _, _) => { received.Add($"{label}:instance:{message.Value}"); return Task.CompletedTask; }, new SubscriptionOptions { Scope = SubscriptionScope.Instance });

        await using var billing1 = await MessagingTestHost.StartAsync(Transport, Log, "billing", Configure("billing1"));
        await using var billing2 = await MessagingTestHost.StartAsync(PeerTransport, Log, "billing", Configure("billing2"));
        await using var shipping = await MessagingTestHost.StartAsync(Transport, Log, "shipping", Configure("shipping"));

        await billing1.Client.PublishAsync(new ConformanceMessage(1), cancellationToken: TestCancellationToken);
        await WaitForAsync(() => received.Count(r => r.EndsWith(":1")) >= 5);
        await billing1.Client.PublishAsync(new ConformanceMessage(2), cancellationToken: TestCancellationToken);
        await WaitForAsync(() => received.Count(r => r.EndsWith(":2")) >= 5);

        foreach (int value in new[] { 1, 2 })
        {
            var copies = received.Where(r => r.EndsWith($":{value}")).ToList();
            Assert.Equal(1, copies.Count(r => r.StartsWith("billing") && r.Contains(":service:")));
            Assert.Equal(1, copies.Count(r => r.StartsWith("shipping:service:")));
            Assert.Equal([$"billing1:instance:{value}", $"billing2:instance:{value}", $"shipping:instance:{value}"], copies.Where(r => r.Contains(":instance:")).Order());
        }
    }

    /// <summary>
    /// End to end: a producer that provisions another service's subscription with <c>ProvisionSubscription</c> keeps the
    /// events it publishes before that service first starts, and the service gets each of them once.
    /// </summary>
    [Fact]
    public async Task Messaging_ProvisionedSubscription_KeepsEventsPublishedBeforeTheSubscriberFirstStarts()
    {
        string name = NewName("provisioned-evt");
        DeleteAfterTest(MessageSource.Subscription(name, "billing"));
        var received = new ConcurrentBag<int>();

        await using (var web = await MessagingTestHost.StartAsync(Transport, Log, "web", m => m.MapMessage<ConformanceMessage>(name).ProvisionSubscription<ConformanceMessage>("billing")))
        {
            await web.Client.PublishAsync(new ConformanceMessage(1), cancellationToken: TestCancellationToken);
            await web.Client.PublishAsync(new ConformanceMessage(2), cancellationToken: TestCancellationToken);
        }

        await using var billing = await MessagingTestHost.StartAsync(PeerTransport, Log, "billing", m => m.MapMessage<ConformanceMessage>(name).AddSubscriber<ConformanceMessage>((message, _, _) =>
        {
            received.Add(message.Value);
            return Task.CompletedTask;
        }));
        await WaitForAsync(() => received.Count >= 2);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestCancellationToken);

        Assert.Equal([1, 2], received.Order());
    }

    /// <summary>
    /// End to end: an instance-scoped handler class of several event types that share a topic opens one instance
    /// subscription per host, and gets each event once.
    /// </summary>
    [Fact]
    public async Task Messaging_InstanceSubscriberOfSeveralTypesOnOneTopic_OpensOneSubscriptionAndGetsEachEventOnce()
    {
        string topic = NewName("notifications");
        var first = new ConformanceNotifications.Log();
        var second = new ConformanceNotifications.Log();
        Action<FoundatioMessagingBuilder> configure = m => m
            .MapMessage<ConformanceMessage>($"{topic}.message", topic: topic)
            .MapMessage<ConformanceSignal>($"{topic}.signal", topic: topic)
            .AddSubscriber<ConformanceNotifications>(new SubscriptionOptions { Scope = SubscriptionScope.Instance });

        await using var firstHost = await MessagingTestHost.StartAsync(Transport, Log, "web", configure, s => s.AddSingleton(first));
        await using var secondHost = await MessagingTestHost.StartAsync(PeerTransport, Log, "web", configure, s => s.AddSingleton(second));

        await firstHost.Client.PublishAsync(new ConformanceMessage(1), cancellationToken: TestCancellationToken);
        await firstHost.Client.PublishAsync(new ConformanceSignal("a"), cancellationToken: TestCancellationToken);
        await WaitForAsync(() => first.Received.Count >= 2 && second.Received.Count >= 2);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestCancellationToken);

        foreach (var (host, log) in new[] { (firstHost, first), (secondHost, second) })
        {
            var processor = Assert.Single(host.Services.GetRequiredService<MessagingStatus>().GetProcessors());
            Assert.StartsWith($"instance:{topic}/", processor.Name);
            Assert.Equal(["message:1", "signal:a"], log.Received.Order());
        }
    }

    /// <summary>End to end: a handler that keeps throwing is retried, then its message is dead-lettered.</summary>
    [Fact]
    public async Task Messaging_FailingMessageIsRetriedThenDeadLettered()
    {
        string name = NewName("poison");
        DeleteAfterTest(MessageSource.Queue(name));
        int attempts = 0;
        await using var host = await MessagingTestHost.StartAsync(Transport, Log, "worker", m => m
            .MapMessage<ConformanceMessage>(name)
            .AddConsumer<ConformanceMessage>((_, context, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException($"boom {context.Attempt}");
            }, new HandlerOptions { RetryPolicy = new RetryPolicy { MaxAttempts = 3, Delay = RetryPolicy.FixedDelay(TimeSpan.FromMilliseconds(100)) } }));

        await host.Client.SendAsync(new ConformanceMessage(1), cancellationToken: TestCancellationToken);

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(MessageSource.Queue(name)));
        var deadLetter = await ReceiveOneAsync(deadLetters, DeliveryTimeout * 2);
        Assert.Equal(3, attempts);
        Assert.Contains("boom 3", deadLetter.Headers[KnownHeaders.DeadLetterReason]);
        Assert.Equal(name, deadLetter.Headers[KnownHeaders.MessageType]);
    }

    /// <summary>
    /// End to end: a message whose handler kills its process every time is dead-lettered without running the handler
    /// again once its deliveries pass the retry policy's attempts plus the allowance for deliveries that are not
    /// attempts, and its dead-letter handler runs. The test releases the message unsettled until at most the last two
    /// deliveries within the limit are left; each of those crashes a process, whose lease then lapses, and the next
    /// process dead-letters the message.
    /// </summary>
    [Fact]
    public async Task Messaging_HandlerThatCrashesTheProcessEveryTime_IsDeadLetteredOnceDeliveriesPassTheLimit()
    {
        Assert.SkipUnless(DeliveryCountSurvivesACrash, "The transport's delivery count does not survive a crash.");
        const int crashes = 2;
        var policy = RetryPolicy.None;
        int limit = policy.MaxAttempts + MessageDispatcher.MaxUncountedDeliveries;
        Assert.SkipWhen(BrokerMaxDeliveryCount <= limit, $"The broker dead-letters a message after {BrokerMaxDeliveryCount} deliveries, before Foundatio would.");
        string name = NewName("crash-loop");
        var source = MessageSource.Queue(name);
        DeleteAfterTest(source);
        var log = new CrashLog();
        await using (var web = await MessagingTestHost.StartAsync(Transport, Log, "web", m => m.MapMessage<ConformanceMessage>(name)))
            await web.Client.SendAsync(new ConformanceMessage(1), cancellationToken: TestCancellationToken);

        await using (var receiver = await CreateReceiverAsync(source))
        {
            IncomingMessage delivery;
            while ((delivery = await ReceiveOneAsync(receiver)).DeliveryCount < limit - crashes)
                await receiver.AbandonAsync(delivery, TimeSpan.Zero, TestCancellationToken);

            await receiver.AbandonAsync(delivery, TimeSpan.Zero, TestCancellationToken);
        }

        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        var processes = new List<(MessagingTestHost Host, CrashingTransport Transport)>();
        try
        {
            // Processes that may crash lease briefly, so their leases lapse soon; the one that dead-letters leases as usual.
            while (!log.DeadLettered.Task.IsCompleted)
            {
                Assert.True(processes.Count <= crashes, $"The message was not dead-lettered after {processes.Count} processes; their handlers saw attempts {String.Join(", ", log.Attempts)}.");
                bool mayCrash = log.Attempts.IsEmpty || log.Attempts.Last() < limit;
                var process = new CrashingTransport(CreatePeerTransport());
                var host = await MessagingTestHost.StartAsync(process, Log, "worker", m => m
                    .MapMessage<ConformanceMessage>(name)
                    .AddConsumer<CrashingHandler>(new HandlerOptions { RetryPolicy = policy, MaxConcurrency = 1, LeaseDuration = mayCrash ? ShortLease : null }),
                    s => s.AddSingleton(log).AddSingleton(process));
                processes.Add((host, process));
                await Task.WhenAny(process.Crashed.Task, log.DeadLettered.Task).WaitAsync(ShortLease + DeliveryTimeout * 2, TestCancellationToken);
            }

            string reason = await log.DeadLettered.Task;
            var deadLetter = await ReceiveOneAsync(deadLetters, DeliveryTimeout);

            Assert.InRange(log.Attempts.Count, 1, crashes);
            Assert.All(log.Attempts, attempt => Assert.InRange(attempt, limit - crashes + 1, limit));
            Assert.Contains("the process may have crashed handling it", reason);
            Assert.Equal(reason, deadLetter.Headers[KnownHeaders.DeadLetterReason]);
            await deadLetters.CompleteAsync(deadLetter, TestCancellationToken);
        }
        finally
        {
            foreach (var (host, process) in processes)
            {
                await host.DisposeAsync();
                await process.DisposeAsync();
            }
        }
    }

    /// <summary>End to end: a delayed send is handled no earlier than its delay.</summary>
    [Fact]
    public async Task Messaging_DelayedSendIsHandledAfterTheDelay()
    {
        Assert.SkipWhen(Transport.Capabilities.MaxDelay == TimeSpan.Zero, "The transport does not support delays.");
        string name = NewName("later");
        DeleteAfterTest(MessageSource.Queue(name));
        var handledAt = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();
        await using var host = await MessagingTestHost.StartAsync(Transport, Log, "worker", m => m
            .MapMessage<ConformanceMessage>(name)
            .AddConsumer<ConformanceMessage>((_, _, _) => { handledAt.TrySetResult(stopwatch.Elapsed); return Task.CompletedTask; }));

        await host.Client.SendAsync(new ConformanceMessage(1), new SendOptions { Delay = ShortDelay }, TestCancellationToken);

        var elapsed = await handledAt.Task.WaitAsync(ShortDelay + DeliveryTimeout, TestCancellationToken);
        Assert.True(elapsed >= ShortDelay * 0.75, $"Handled after {elapsed}, expected at least {ShortDelay}.");
    }

    /// <summary>End to end: dead letters replayed through <see cref="IMessageAdmin"/> are handled again.</summary>
    [Fact]
    public async Task Messaging_ReplayedDeadLettersAreHandledAgain()
    {
        string name = NewName("replay");
        int attempts = 0;
        var handled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await MessagingTestHost.StartAsync(Transport, Log, "worker", m => m
            .MapMessage<ConformanceMessage>(name)
            .AddSubscriber<ConformanceMessage>((message, _, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new InvalidOperationException("fails the first time");

                handled.TrySetResult(message.Value);
                return Task.CompletedTask;
            }, new SubscriptionOptions { RetryPolicy = RetryPolicy.None }));

        var admin = host.Services.GetRequiredService<IMessageAdmin>();
        var source = MessageSource.Subscription(name, "worker");
        DeleteAfterTest(source);
        await host.Client.PublishAsync(new ConformanceMessage(7), cancellationToken: TestCancellationToken);

        IReadOnlyList<DeadLetterMessage> deadLetters;
        var deadline = DateTime.UtcNow + DeliveryTimeout * 2;
        while ((deadLetters = await admin.PeekDeadLettersAsync(source, cancellationToken: TestCancellationToken)).Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The message was never dead-lettered.");
            await Task.Delay(100, TestCancellationToken);
        }

        Assert.Single(deadLetters);
        Assert.Equal(new ConformanceMessage(7), deadLetters[0].Message);
        Assert.Contains("fails the first time", deadLetters[0].Reason);

        Assert.Equal(1, await admin.ReplayDeadLettersAsync(source, cancellationToken: TestCancellationToken));
        Assert.Equal(7, await handled.Task.WaitAsync(DeliveryTimeout, TestCancellationToken));
        Assert.Empty(await admin.PeekDeadLettersAsync(source, cancellationToken: TestCancellationToken));
    }

    /// <summary>End to end: dead letters can be paged, and one replayed or deleted by id through <see cref="IMessageAdmin"/>.</summary>
    [Fact]
    public async Task Messaging_DeadLettersArePagedAndReplayedOrDeletedById()
    {
        string name = NewName("dlq-admin");
        var source = MessageSource.Queue(name);
        DeleteAfterTest(source);
        bool fixedHandler = false;
        var handled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await MessagingTestHost.StartAsync(Transport, Log, "worker", m => m
            .MapMessage<ConformanceMessage>(name)
            .AddConsumer<ConformanceMessage>((message, context, _) =>
            {
                if (!Volatile.Read(ref fixedHandler))
                    context.DeadLetter($"message {message.Value} is invalid");
                else
                    handled.TrySetResult(message.Value);

                return Task.CompletedTask;
            }));

        var admin = host.Services.GetRequiredService<IMessageAdmin>();
        var ids = await host.Client.SendBatchAsync(Enumerable.Range(0, 6).Select(i => new ConformanceMessage(i)), m => new MessageKeys { MessageId = $"{name}-{m.Value}" }, cancellationToken: TestCancellationToken);
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"{name}-{i}"), ids);

        IReadOnlyList<DeadLetterMessage> all;
        var deadline = DateTime.UtcNow + DeliveryTimeout * 2;
        while ((all = await admin.PeekDeadLettersAsync(source, max: 10, cancellationToken: TestCancellationToken)).Count < 6)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Only {all.Count} of 6 messages were dead-lettered.");
            await Task.Delay(100, TestCancellationToken);
        }

        Assert.Equal(ids.Order(), all.Select(d => d.MessageId).Order());
        Assert.Equal(2, (await admin.PeekDeadLettersAsync(source, skip: 4, max: 10, cancellationToken: TestCancellationToken)).Count);
        Assert.Empty(await admin.PeekDeadLettersAsync(source, skip: 6, max: 10, cancellationToken: TestCancellationToken));

        if (Transport.Capabilities.InOrderCompletion)
        {
            await Assert.ThrowsAsync<MessageBusException>(() => admin.ReplayDeadLetterAsync(source, $"{name}-3", TestCancellationToken));
            await Assert.ThrowsAsync<MessageBusException>(() => admin.DeleteDeadLetterAsync(source, $"{name}-4", TestCancellationToken));
            Assert.Equal(6, (await admin.PeekDeadLettersAsync(source, max: 10, cancellationToken: TestCancellationToken)).Count);
            return;
        }

        Volatile.Write(ref fixedHandler, true);
        Assert.True(await admin.ReplayDeadLetterAsync(source, $"{name}-3", TestCancellationToken));
        Assert.Equal(3, await handled.Task.WaitAsync(DeliveryTimeout, TestCancellationToken));
        Assert.True(await admin.DeleteDeadLetterAsync(source, $"{name}-4", TestCancellationToken));
        Assert.False(await admin.DeleteDeadLetterAsync(source, $"{name}-missing", TestCancellationToken));

        var remaining = await admin.PeekDeadLettersAsync(source, max: 10, cancellationToken: TestCancellationToken);
        Assert.Equal([$"{name}-0", $"{name}-1", $"{name}-2", $"{name}-5"], remaining.Select(d => d.MessageId).Order());
    }

    /// <summary>
    /// A transport used for the first time inside an ambient <see cref="System.Transactions.TransactionScope"/>, one
    /// that rolls back and then one that completes, doesn't break either scope or itself: the completing scope commits,
    /// and the transport keeps sending and receiving afterwards. Whether a send inside a rolled-back scope is delivered
    /// is the transport's choice.
    /// </summary>
    [Fact]
    public async Task SendAndReceive_InsideAnAmbientTransactionScope_LeaveTheScopeAndTheTransportWorking()
    {
        var source = MessageSource.Queue(NewName("ambient"));
        DeleteAfterTest(source);
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("rolled-back", "rolled-back")], TestCancellationToken);

        using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("completed", "completed")], TestCancellationToken);
            scope.Complete();
        }

        await using var receiver = await CreateReceiverAsync(source);
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("after", "after")], TestCancellationToken);
        var received = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (!received.Contains("after") && DateTime.UtcNow < deadline)
        {
            using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            foreach (var message in await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken))
            {
                received.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }

            scope.Complete();
        }

        Assert.Contains("completed", received);
        Assert.Contains("after", received);
    }

    /// <summary>Deletes the sources the test created, then disposes every transport it tracked.</summary>
    public override async ValueTask DisposeAsync()
    {
        if (_transport is not null && !_createdSources.IsEmpty)
            await DeleteCreatedSourcesAsync(_transport);

        foreach (var transport in _transports)
        {
            try
            {
                await transport.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing transport");
            }
        }

        await base.DisposeAsync();
    }

    /// <summary>Disposes <paramref name="transport"/> when the test ends, and returns it.</summary>
    protected T Track<T>(T transport) where T : IMessageTransport
    {
        _transports.Add(transport);
        return transport;
    }

    /// <summary>
    /// Deletes the queue or subscription, with its dead letters, once the test ends. <see cref="CreateReceiverAsync"/>
    /// and <see cref="CreatePeerReceiverAsync"/> already do this for the sources they open.
    /// </summary>
    protected void DeleteAfterTest(MessageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind == MessageSourceKind.InstanceSubscription)
            return;

        _createdSources.TryAdd(source.ToString(), source);
    }

    /// <summary>A unique, valid name so concurrent tests never share queues or topics.</summary>
    protected static string NewName(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    /// <summary>Opens a receiver through <see cref="Transport"/> with <paramref name="lease"/> (30 seconds by default), and deletes the source after the test.</summary>
    protected Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, TimeSpan? lease = null)
    {
        DeleteAfterTest(source);
        return Transport.CreateReceiverAsync(source, new ReceiverOptions { LeaseDuration = lease ?? TimeSpan.FromSeconds(30) }, TestCancellationToken);
    }

    /// <summary>Opens a receiver through <see cref="PeerTransport"/>, as another process would.</summary>
    protected Task<IMessageReceiver> CreatePeerReceiverAsync(MessageSource source, TimeSpan? lease = null)
    {
        DeleteAfterTest(source);
        return PeerTransport.CreateReceiverAsync(source, new ReceiverOptions { LeaseDuration = lease ?? TimeSpan.FromSeconds(30) }, TestCancellationToken);
    }

    /// <summary>A message with a UTF-8 <paramref name="body"/>, and <paramref name="id"/> or a new one.</summary>
    protected static OutgoingMessage Message(string body, string? id = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        return new OutgoingMessage
        {
            MessageId = id ?? Guid.NewGuid().ToString("N"),
            Body = Encoding.UTF8.GetBytes(body),
            Headers = headers ?? new Dictionary<string, string>()
        };
    }

    /// <summary>Receives one message, failing after <paramref name="timeout"/> (<see cref="DeliveryTimeout"/> by default).</summary>
    protected async Task<IncomingMessage> ReceiveOneAsync(IMessageReceiver receiver, TimeSpan? timeout = null)
    {
        return (await ReceiveAsync(receiver, 1, timeout)).Single();
    }

    /// <summary>Receives <paramref name="count"/> messages without settling them, failing after <paramref name="timeout"/> (<see cref="DeliveryTimeout"/> by default).</summary>
    protected async Task<IReadOnlyList<IncomingMessage>> ReceiveAsync(IMessageReceiver receiver, int count, TimeSpan? timeout = null)
    {
        var messages = new List<IncomingMessage>();
        var deadline = DateTime.UtcNow + (timeout ?? DeliveryTimeout);
        while (messages.Count < count)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Received {messages.Count} of {count} messages from {receiver.Source} within {timeout ?? DeliveryTimeout}.");

            messages.AddRange(await receiver.ReceiveAsync(count - messages.Count, remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), TestCancellationToken));
        }

        return messages;
    }

    /// <summary>
    /// Receives until the message with <paramref name="messageId"/> arrives and returns everything received up to and
    /// including its batch, without settling anything. Send that message after the ones a test expects not to see, so
    /// the receiver has demonstrably been delivering while they could have arrived.
    /// </summary>
    protected async Task<IReadOnlyList<IncomingMessage>> ReceiveUntilAsync(IMessageReceiver receiver, string messageId, TimeSpan? timeout = null)
    {
        var messages = new List<IncomingMessage>();
        var deadline = DateTime.UtcNow + (timeout ?? DeliveryTimeout);
        while (!messages.Any(m => m.MessageId == messageId))
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Message {messageId} did not arrive from {receiver.Source} within {timeout ?? DeliveryTimeout}; received {String.Join(", ", messages.Select(m => m.MessageId))}.");

            messages.AddRange(await receiver.ReceiveAsync(10, remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), TestCancellationToken));
        }

        return messages;
    }

    /// <summary>Asserts that the next message from <paramref name="receiver"/> is <paramref name="messageId"/>, with nothing before it.</summary>
    protected async Task<IReadOnlyList<IncomingMessage>> AssertOnlyReceivedAsync(IMessageReceiver receiver, string messageId, bool complete = true)
    {
        var messages = await ReceiveUntilAsync(receiver, messageId);
        Assert.Equal([messageId], messages.Select(m => m.MessageId));
        if (complete)
        {
            foreach (var message in messages)
                await receiver.CompleteAsync(message, TestCancellationToken);
        }

        return messages;
    }

    /// <summary>Fails if <paramref name="receiver"/> receives anything within <paramref name="duration"/>.</summary>
    protected async Task AssertNothingReceivedAsync(IMessageReceiver receiver, TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            var remaining = deadline - DateTime.UtcNow;
            var messages = await receiver.ReceiveAsync(10, remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), TestCancellationToken);
            Assert.True(messages.Count == 0, $"Unexpectedly received message {messages.FirstOrDefault()?.MessageId} from {receiver.Source}.");
        }
    }

    /// <summary>Polls <paramref name="condition"/> until it holds, failing after <paramref name="timeout"/> (<see cref="DeliveryTimeout"/> by default).</summary>
    protected async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DeliveryTimeout);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The condition was not met in time.");

            await Task.Delay(50, TestCancellationToken);
        }
    }

    /// <summary>
    /// Checks <see cref="IncomingMessage.LeaseExpiresAt"/>, when the transport reports it, against a lease of
    /// <see cref="ShortLease"/> granted by a call that started at <paramref name="started"/> and returned at
    /// <paramref name="returned"/>, and returns the earliest time the lease may end.
    /// </summary>
    private DateTimeOffset AssertLeaseExpiresAt(IncomingMessage message, DateTimeOffset started, DateTimeOffset returned)
    {
        if (message.LeaseExpiresAt is not { } expiresAt)
            return started + ShortLease;

        Assert.True(expiresAt > returned, $"LeaseExpiresAt was {expiresAt:O}, already past when the call returned at {returned:O}.");
        Assert.True(expiresAt >= started + ShortLease / 2,
            $"LeaseExpiresAt was {expiresAt - started} after the call started, less than half of the {ShortLease} lease.");
        Assert.True(expiresAt <= returned + ShortLease + LeaseClockTolerance,
            $"LeaseExpiresAt was {expiresAt - returned} after the call returned, longer than the {ShortLease} lease; " +
            "a transport whose broker decides the lease sets ShortLease to the lease it grants in the tests.");
        return expiresAt;
    }

    /// <summary>Fails when a message is received again earlier than <paramref name="leaseEnd"/>, less a quarter of <see cref="ShortLease"/>.</summary>
    private void AssertNotRedeliveredBefore(DateTimeOffset leaseEnd, string when)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(now >= leaseEnd - ShortLease / 4, $"The message was delivered again {leaseEnd - now} before {when}.");
    }

    private async Task AssertStaleSettlementLeavesTheNewDeliveryIntactAsync(MessageSource source, IMessageReceiver staleReceiver, IncomingMessage stale,
        IMessageReceiver currentReceiver, IncomingMessage current, bool receiverDisposed)
    {
        await AssertLeaseLostAsync(() => staleReceiver.RenewAsync(stale, TestCancellationToken), receiverDisposed);
        await AssertLeaseLostAsync(() => staleReceiver.AbandonAsync(stale, TimeSpan.Zero, TestCancellationToken), receiverDisposed);
        await AssertLeaseLostAsync(() => staleReceiver.DeadLetterAsync(stale, "stale", TestCancellationToken), receiverDisposed);
        bool staleCompleteFailed = await TryAssertLeaseLostAsync(() => staleReceiver.CompleteAsync(stale, TestCancellationToken), receiverDisposed);
        Assert.True(staleCompleteFailed || StaleCompleteMayRemoveTheMessage,
            "Completing a delivery whose lease was lost succeeded instead of throwing MessageLeaseLostException. Only a transport whose broker " +
            "cannot tell a stale receipt from the current one may accept it; such a transport's tests override StaleCompleteMayRemoveTheMessage.");

        // The stale abandon must not have released the newer delivery: a message sent afterwards arrives alone.
        await Transport.SendAsync(MessageDestination.Queue(source.Name), [Message("canary", "canary")], TestCancellationToken);
        var canary = Assert.Single(await AssertOnlyReceivedAsync(currentReceiver, "canary", complete: false));

        if (staleCompleteFailed)
        {
            await currentReceiver.RenewAsync(current, TestCancellationToken);
            await currentReceiver.AbandonAsync(current, TimeSpan.Zero, TestCancellationToken);
            var again = await ReceiveOneAsync(currentReceiver);
            Assert.Equal(current.MessageId, again.MessageId);
            Assert.True(again.DeliveryCount > current.DeliveryCount, $"DeliveryCount stayed at {again.DeliveryCount} after the abandon.");
            await currentReceiver.CompleteAsync(again, TestCancellationToken);
        }
        else
        {
            // The broker could not tell the stale receipt from the current one, so the message may be gone.
            _logger.LogInformation("The stale complete of {MessageId} was accepted", stale.MessageId);
            await TryAssertLeaseLostAsync(() => currentReceiver.CompleteAsync(current, TestCancellationToken), receiverDisposed: false);
        }

        // Nor may the stale dead-letter have moved it.
        await currentReceiver.DeadLetterAsync(canary, "canary", TestCancellationToken);
        await using var deadLetters = await CreateReceiverAsync(MessageSource.DeadLetter(source));
        await AssertOnlyReceivedAsync(deadLetters, "canary");
    }

    /// <summary>Asserts that a settlement of a delivery whose lease was lost throws, as the contract requires.</summary>
    private static async Task AssertLeaseLostAsync(Func<Task> settle, bool receiverDisposed)
    {
        Assert.True(await TryAssertLeaseLostAsync(settle, receiverDisposed), "Settling or renewing a delivery whose lease was lost succeeded instead of throwing MessageLeaseLostException.");
    }

    /// <summary>Returns false when the settlement succeeded, and fails the test when it threw anything but lease lost.</summary>
    private static async Task<bool> TryAssertLeaseLostAsync(Func<Task> settle, bool receiverDisposed)
    {
        try
        {
            await settle();
            return false;
        }
        catch (MessageLeaseLostException)
        {
            return true;
        }
        catch (ObjectDisposedException) when (receiverDisposed)
        {
            return true;
        }
        catch (Exception ex)
        {
            Assert.Fail($"Settling a delivery whose lease was lost threw {ex.GetType().Name} instead of MessageLeaseLostException: {ex.Message}");
            return false;
        }
    }

    /// <summary>Receives from every receiver at once, as competing consumers do, until one of them gets messages.</summary>
    private async Task<List<(IMessageReceiver Receiver, IncomingMessage Message)>> ReceiveFromAnyAsync(IReadOnlyList<IMessageReceiver> receivers, int maxMessages, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var batches = await Task.WhenAll(receivers.Select(r => r.ReceiveAsync(maxMessages, TimeSpan.FromSeconds(1), TestCancellationToken)));
            var deliveries = receivers.Zip(batches).SelectMany(p => p.Second.Select(m => (p.First, m))).ToList();
            if (deliveries.Count > 0)
                return deliveries;

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"No receiver got a message within {timeout}.");
        }
    }

    /// <summary>Like <see cref="ReceiveUntilAsync"/>, across competing receivers, in the order they were received.</summary>
    private async Task<List<(IMessageReceiver Receiver, IncomingMessage Message)>> ReceiveFromAnyUntilAsync(IReadOnlyList<IMessageReceiver> receivers, string messageId, TimeSpan timeout)
    {
        var deliveries = new List<(IMessageReceiver Receiver, IncomingMessage Message)>();
        var deadline = DateTime.UtcNow + timeout;
        while (!deliveries.Any(d => d.Message.MessageId == messageId))
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Message {messageId} did not arrive within {timeout}; received {String.Join(", ", deliveries.Select(d => d.Message.MessageId))}.");

            deliveries.AddRange(await ReceiveFromAnyAsync(receivers, 10, remaining));
        }

        return deliveries;
    }

    /// <summary>Receives a group's remaining messages from competing receivers, settling each, and returns their order.</summary>
    private async Task<List<string>> DrainGroupInOrderAsync(IReadOnlyList<IMessageReceiver> receivers, string groupKey, int count)
    {
        var order = new List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (order.Count < count)
        {
            var deliveries = await ReceiveFromAnyAsync(receivers, 10, deadline - DateTime.UtcNow);
            var grouped = deliveries.Where(d => d.Message.GroupKey == groupKey).ToList();
            Assert.True(grouped.Select(d => d.Receiver).Distinct().Count() <= 1, $"Messages of group {groupKey} were delivered to two receivers at once.");
            foreach (var (receiver, message) in deliveries)
            {
                if (message.GroupKey == groupKey)
                    order.Add(message.MessageId);

                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        return order;
    }

    /// <summary>Reads the counts of <paramref name="source"/>, skipping the test when the transport cannot count it.</summary>
    private async Task<MessageSourceStats> GetStatsOrSkipAsync(MessageSource source)
    {
        var stats = await Transport.GetStatsAsync(source, TestCancellationToken);
        Assert.SkipWhen(stats is null, $"The transport does not count {source.Kind} sources.");
        Assert.Equal(source, stats!.Source);
        return stats;
    }

    /// <summary>Polls the counts of <paramref name="source"/> until <paramref name="condition"/> holds, failing after <see cref="StatsTimeout"/>.</summary>
    private async Task<MessageSourceStats> WaitForStatsAsync(MessageSource source, string expected, Func<MessageSourceStats, bool> condition)
    {
        var deadline = DateTime.UtcNow + StatsTimeout;
        while (true)
        {
            var stats = await GetStatsOrSkipAsync(source);
            if (condition(stats))
                return stats;

            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail($"{source} did not count {expected} within {StatsTimeout}; it counted {Describe(stats.Queued)} queued, {Describe(stats.Delayed)} delayed, " +
                    $"{Describe(stats.InFlight)} in flight and {Describe(stats.DeadLettered)} dead-lettered.");
            }

            await Task.Delay(100, TestCancellationToken);
        }

        static string Describe(long? count) => count?.ToString() ?? "(not counted)";
    }

    /// <summary>True when the transport does not report <paramref name="count"/>, or reports <paramref name="expected"/>.</summary>
    private static bool Is(long? count, long expected) => count is null || count == expected;

    private static void AssertCount(long expected, long? count, MessageSource source, string what)
    {
        if (count is not null)
            Assert.True(count == expected, $"{source} counted {count} {what}; expected {expected}.");
    }

    private async Task SendIgnoringFailureAsync<TException>(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken) where TException : Exception
    {
        try
        {
            await Transport.SendAsync(destination, messages, cancellationToken);
        }
        catch (TException ex)
        {
            _logger.LogInformation("The send failed as intended: {Message}", ex.Message);
        }
    }

    private async Task DeleteCreatedSourcesAsync(IMessageTransport transport)
    {
        using var timeout = new CancellationTokenSource(CleanupTimeout);
        var sources = _createdSources.Values
            .Select(s => s.Kind == MessageSourceKind.DeadLetter && _createdSources.ContainsKey(s.DeadLetterOf!.ToString()) ? null : s)
            .OfType<MessageSource>();

        await Task.WhenAll(sources.Select(async source =>
        {
            try
            {
                await transport.DeleteAsync(source, timeout.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete {Source} after the test", source);
            }
        }));
    }

    private static Dictionary<string, string> ManyHeaders()
    {
        var headers = new Dictionary<string, string> { [KnownHeaders.MessageType] = "conformance.size", [KnownHeaders.CorrelationId] = "size-test" };
        for (int i = 0; i < 100; i++)
            headers[$"h{i}"] = "v";

        return headers;
    }

    private static string PadToMaxIdLength(string prefix, char fill) => prefix + new string(fill, OutgoingMessage.MaxIdLength - prefix.Length);

    /// <summary>What the crash-loop test's handlers saw: the attempts that crashed, and the dead-letter reason.</summary>
    private sealed class CrashLog
    {
        public ConcurrentQueue<int> Attempts { get; } = new();
        public TaskCompletionSource<string> DeadLettered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Crashes its host's process on every attempt, and records the dead letter.</summary>
    private sealed class CrashingHandler(CrashLog log, CrashingTransport process) : IMessageHandler<ConformanceMessage>, IDeadLetterHandler<ConformanceMessage>
    {
        public async Task HandleAsync(ConformanceMessage message, IMessageContext context, CancellationToken cancellationToken)
        {
            log.Attempts.Enqueue(context.Attempt);
            await process.CrashAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task OnDeadLetteredAsync(ConformanceMessage message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken)
        {
            log.DeadLettered.TrySetResult(reason);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// One process's transport, which can crash. From <see cref="CrashAsync"/> on, its receivers hand out, settle and
    /// renew nothing, and disposing them releases nothing, as if the process had died. A transport whose leases expire
    /// stays open until the test ends, so the crashed process's leases lapse; one without lease expiry is disposed at
    /// once, as the broker sees the connection of a crashed process close.
    /// </summary>
    private sealed class CrashingTransport(IMessageTransport inner) : IMessageTransport
    {
        private readonly CancellationTokenSource _crashed = new();
        private int _disposed;

        /// <summary>Completes when the process crashes.</summary>
        public TaskCompletionSource Crashed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TransportCapabilities Capabilities => inner.Capabilities;

        public async Task CrashAsync()
        {
            await _crashed.CancelAsync();
            if (!inner.Capabilities.LeaseExpiration)
                await DisposeInnerAsync();

            Crashed.TrySetResult();
        }

        public Task SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.SendAsync(destination, messages, cancellationToken);
        }

        public Task EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.EnsureSubscriptionAsync(subscription, cancellationToken);
        }

        public async Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return new Receiver(this, await inner.CreateReceiverAsync(source, options, cancellationToken));
        }

        public Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.GetStatsAsync(source, cancellationToken);
        }

        public Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default)
        {
            ThrowIfCrashed();
            return inner.DeleteAsync(source, cancellationToken);
        }

        /// <summary>Disposes the inner transport, unless the crash already did. Only the test calls it: hosts leave transports they are given open.</summary>
        public ValueTask DisposeAsync() => DisposeInnerAsync();

        private ValueTask DisposeInnerAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? inner.DisposeAsync() : ValueTask.CompletedTask;

        private void ThrowIfCrashed()
        {
            if (_crashed.IsCancellationRequested)
                throw new ObjectDisposedException(nameof(CrashingTransport), "The process crashed.");
        }

        private sealed class Receiver(CrashingTransport process, IMessageReceiver inner) : IMessageReceiver
        {
            public MessageSource Source => inner.Source;

            public async Task<IReadOnlyList<IncomingMessage>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default)
            {
                if (!process._crashed.IsCancellationRequested)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, process._crashed.Token);
                    try
                    {
                        var messages = await inner.ReceiveAsync(maxMessages, maxWait, linked.Token);
                        if (!process._crashed.IsCancellationRequested)
                            return messages;
                    }
                    catch (Exception) when (process._crashed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                    }
                }

                // A crashed process receives nothing more; what its last receive got lapses with the rest.
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            }

            public Task CompleteAsync(IncomingMessage message, CancellationToken cancellationToken = default)
            {
                process.ThrowIfCrashed();
                return inner.CompleteAsync(message, cancellationToken);
            }

            public Task AbandonAsync(IncomingMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
            {
                process.ThrowIfCrashed();
                return inner.AbandonAsync(message, delay, cancellationToken);
            }

            public Task DeadLetterAsync(IncomingMessage message, string reason, CancellationToken cancellationToken = default)
            {
                process.ThrowIfCrashed();
                return inner.DeadLetterAsync(message, reason, cancellationToken);
            }

            public Task RenewAsync(IncomingMessage message, CancellationToken cancellationToken = default)
            {
                process.ThrowIfCrashed();
                return inner.RenewAsync(message, cancellationToken);
            }

            public ValueTask DisposeAsync() => process._crashed.IsCancellationRequested ? ValueTask.CompletedTask : inner.DisposeAsync();
        }
    }

    /// <summary>The message the end-to-end tests send.</summary>
    /// <param name="Value">Tells the messages of a test apart.</param>
    public sealed record ConformanceMessage(int Value);

    /// <summary>A second event type, for tests of several types on one topic.</summary>
    /// <param name="Name">Tells the signals of a test apart.</param>
    public sealed record ConformanceSignal(string Name);

    /// <summary>Handles both conformance event types, recording each in <see cref="Log"/>.</summary>
    public sealed class ConformanceNotifications(ConformanceNotifications.Log log) : IMessageHandler<ConformanceMessage>, IMessageHandler<ConformanceSignal>
    {
        /// <inheritdoc />
        public Task HandleAsync(ConformanceMessage message, IMessageContext context, CancellationToken cancellationToken)
        {
            log.Received.Enqueue($"message:{message.Value}");
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task HandleAsync(ConformanceSignal message, IMessageContext context, CancellationToken cancellationToken)
        {
            log.Received.Enqueue($"signal:{message.Name}");
            return Task.CompletedTask;
        }

        /// <summary>What one host's handler received.</summary>
        public sealed class Log
        {
            /// <summary>The events received, as "message:value" or "signal:name".</summary>
            public ConcurrentQueue<string> Received { get; } = new();
        }
    }
}
