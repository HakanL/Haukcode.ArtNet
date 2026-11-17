using Haukcode.Rdm.Packets.Management;

namespace Haukcode.Rdm;

/// <summary>The responder answered a request with NACK_REASON.</summary>
public class RdmNackException : Exception
{
    public RdmNackException(RdmNack nack)
        : base($"The responder NACKed {nack.Header.ParameterId}: {nack.Reason}.")
    {
        Nack = nack;
    }

    /// <summary>The NACK response, with its header.</summary>
    public RdmNack Nack { get; }

    public NackReason Reason => Nack.Reason;
}
