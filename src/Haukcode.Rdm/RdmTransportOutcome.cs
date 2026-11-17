namespace Haukcode.Rdm;

/// <summary>What happened to a packet an <see cref="IRdmTransport"/> sent.</summary>
public enum RdmTransportOutcome
{
    /// <summary>A reply arrived; <see cref="RdmTransportResult.Data"/> is the complete reply packet.</summary>
    Reply,

    /// <summary>Nothing answered within the response window.</summary>
    NoReply,

    /// <summary>The packet went out and no reply is expected (a broadcast).</summary>
    Sent,

    /// <summary>
    /// Bytes were heard in the DISC_UNIQUE_BRANCH response window; <see cref="RdmTransportResult.Data"/>
    /// holds them as received, possibly several responders colliding.
    /// </summary>
    Heard,

    /// <summary>The packet couldn't be sent (line busy, interface gone, not supported by the transport).</summary>
    NotSent
}
