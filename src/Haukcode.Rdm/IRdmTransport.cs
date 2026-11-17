namespace Haukcode.Rdm;

/// <summary>
/// Carries RDM packets between an <see cref="RdmController"/> and the responders: a DMX interface
/// driving the line directly, a gateway protocol, or a simulation in tests.
/// </summary>
/// <remarks>
/// <para>
/// The controller sends one request at a time and waits for its outcome; the transport doesn't need
/// to match replies to requests beyond returning what arrived in this request's response window
/// (the controller checks the transaction number, UIDs, command class and PID itself). Timing, such
/// as how long to wait for a reply, is up to the transport.
/// </para>
/// <para>
/// Packets in both directions are complete E1.20 packets: start code 0xCC, sub-start code 0x01,
/// the message, and the checksum (see <see cref="RdmPacket.WriteFullPacket"/>). A transport that
/// carries the message without the start codes, like Art-Net, adds or strips them
/// (<see cref="RdmPacket.GetPacketData"/>).
/// </para>
/// </remarks>
public interface IRdmTransport
{
    /// <summary>Sends one RDM packet and returns what came back.</summary>
    /// <param name="packet">The complete E1.20 packet, start code through checksum.</param>
    /// <param name="discoveryUniqueBranch">
    /// True for DISC_UNIQUE_BRANCH: the answer has no RDM header and can be several responders
    /// colliding, so the transport returns the raw bytes heard in the response window
    /// (<see cref="RdmTransportResult.Heard"/>) instead of a validated reply.
    /// </param>
    /// <returns>
    /// <see cref="RdmTransportOutcome.Reply"/> with the reply packet,
    /// <see cref="RdmTransportOutcome.NoReply"/> when nothing answered in time,
    /// <see cref="RdmTransportOutcome.Sent"/> for a request that gets no reply (broadcast),
    /// <see cref="RdmTransportOutcome.Heard"/> with the raw bytes for DISC_UNIQUE_BRANCH, or
    /// <see cref="RdmTransportOutcome.NotSent"/> when the packet couldn't go out.
    /// </returns>
    Task<RdmTransportResult> SendAsync(ReadOnlyMemory<byte> packet, bool discoveryUniqueBranch, CancellationToken cancellationToken);
}
