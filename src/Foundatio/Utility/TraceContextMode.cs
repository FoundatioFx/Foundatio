namespace Foundatio;

/// <summary>
/// Controls how the activity that processes a message relates to the trace context the producer sent with it.
/// </summary>
public enum TraceContextMode
{
    /// <summary>
    /// The processing activity continues the producer's trace as a child of the producer's context
    /// and also links to it. When another activity is current when processing starts, it is linked too.
    /// </summary>
    ParentAndLink = 0,

    /// <summary>
    /// The processing activity does not continue the producer's trace. It starts in the consumer's current trace
    /// (or a new trace when there is none) and only links to the producer's context. Use this for fan-out
    /// or long delays, where one trace spanning every consumer would grow too wide or too long.
    /// </summary>
    LinkOnly = 1
}
