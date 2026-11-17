namespace Haukcode.Rdm;

/// <summary>The outcome of <see cref="IRdmTransport.SendAsync"/>.</summary>
public sealed class RdmTransportResult
{
    private RdmTransportResult(RdmTransportOutcome outcome, ReadOnlyMemory<byte> data = default, string? reason = null)
    {
        Outcome = outcome;
        Data = data;
        Reason = reason;
    }

    public RdmTransportOutcome Outcome { get; }

    /// <summary>
    /// The complete reply packet for <see cref="RdmTransportOutcome.Reply"/>, the raw bytes for
    /// <see cref="RdmTransportOutcome.Heard"/>, empty otherwise.
    /// </summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>Why the packet wasn't sent, for <see cref="RdmTransportOutcome.NotSent"/>; may be null.</summary>
    public string? Reason { get; }

    /// <summary>Nothing answered within the response window.</summary>
    public static RdmTransportResult NoReply { get; } = new(RdmTransportOutcome.NoReply);

    /// <summary>The packet went out and no reply is expected.</summary>
    public static RdmTransportResult Sent { get; } = new(RdmTransportOutcome.Sent);

    /// <summary>A reply arrived.</summary>
    /// <param name="fullPacket">The complete E1.20 reply packet, start code through checksum.</param>
    public static RdmTransportResult Reply(ReadOnlyMemory<byte> fullPacket) => new(RdmTransportOutcome.Reply, fullPacket);

    /// <summary>Bytes heard in the DISC_UNIQUE_BRANCH response window, as received.</summary>
    public static RdmTransportResult Heard(ReadOnlyMemory<byte> data) => new(RdmTransportOutcome.Heard, data);

    /// <summary>The packet couldn't be sent.</summary>
    public static RdmTransportResult NotSent(string? reason = null) => new(RdmTransportOutcome.NotSent, reason: reason);

    public override string ToString() => Outcome switch
    {
        RdmTransportOutcome.Reply or RdmTransportOutcome.Heard => $"{Outcome} ({Data.Length} bytes)",
        RdmTransportOutcome.NotSent when Reason != null => $"{Outcome} ({Reason})",
        _ => Outcome.ToString()
    };
}
