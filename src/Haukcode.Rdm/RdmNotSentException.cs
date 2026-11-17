namespace Haukcode.Rdm;

/// <summary>The transport couldn't send an RDM packet (<see cref="RdmTransportOutcome.NotSent"/>).</summary>
public class RdmNotSentException : Exception
{
    public RdmNotSentException(RdmCommands command, RdmParameters parameterId, string? reason)
        : base($"The {command} {parameterId} request wasn't sent" + (reason != null ? $": {reason}" : "."))
    {
        Reason = reason;
    }

    /// <summary>The reason the transport gave, if any.</summary>
    public string? Reason { get; }
}
