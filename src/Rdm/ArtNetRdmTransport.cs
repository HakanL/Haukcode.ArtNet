namespace Haukcode.ArtNet.Rdm;

/// <summary>
/// Carries RDM to one Port-Address of one Art-Net node, in ArtRdm packets, for an
/// <see cref="RdmController"/>. Create it with <see cref="ArtNetRdmClient.CreateTransport"/>.
/// </summary>
/// <remarks>
/// Art-Net carries only non-discovery RDM (the node runs discovery on its DMX line and reports
/// devices with ArtTodData), so discovery requests come back as
/// <see cref="RdmTransportOutcome.NotSent"/>. GET and SET to one device wait up to the response
/// timeout for an ArtRdm reply with the request's transaction number, from the target device to
/// this controller; anything else is sent and returns <see cref="RdmTransportOutcome.Sent"/>.
/// </remarks>
public sealed class ArtNetRdmTransport : IRdmTransport
{
    private readonly ArtNetRdmClient client;

    internal ArtNetRdmTransport(ArtNetRdmClient client, IPEndPoint destination, ushort portAddress, TimeSpan responseTimeout)
    {
        if (portAddress > ArtNetRdmClient.MaxPortAddress)
            throw new ArgumentOutOfRangeException(nameof(portAddress), portAddress, $"The Port-Address must be 0 to {ArtNetRdmClient.MaxPortAddress}.");

        this.client = client;
        Destination = destination;
        PortAddress = portAddress;
        ResponseTimeout = responseTimeout;
    }

    /// <summary>The node the packets go to.</summary>
    public IPEndPoint Destination { get; }

    /// <summary>The 15-bit Port-Address the devices are on.</summary>
    public ushort PortAddress { get; }

    /// <summary>How long to wait for each reply.</summary>
    public TimeSpan ResponseTimeout { get; }

    public async Task<RdmTransportResult> SendAsync(ReadOnlyMemory<byte> packet, bool discoveryUniqueBranch, CancellationToken cancellationToken)
    {
        byte[] rdmData = RdmPacket.GetPacketData(packet.Span).ToArray();
        var command = (RdmCommands)rdmData[ArtNetRdmClient.CommandOffset];

        if (discoveryUniqueBranch || command == RdmCommands.Discovery)
            return RdmTransportResult.NotSent("Art-Net doesn't carry RDM discovery; the node discovers devices and reports them with ArtTodData.");

        bool broadcast = rdmData[ArtNetRdmClient.DestinationIdOffset + 2] == 0xFF
            && rdmData[ArtNetRdmClient.DestinationIdOffset + 3] == 0xFF
            && rdmData[ArtNetRdmClient.DestinationIdOffset + 4] == 0xFF
            && rdmData[ArtNetRdmClient.DestinationIdOffset + 5] == 0xFF;

        if (broadcast || (command != RdmCommands.Get && command != RdmCommands.Set))
        {
            await this.client.SendRdmData(rdmData, Destination, PortAddress);
            return RdmTransportResult.Sent;
        }

        byte[]? reply = await this.client.ExchangeAsync(rdmData, Destination, PortAddress, ResponseTimeout, cancellationToken);
        if (reply == null)
            return RdmTransportResult.NoReply;

        var fullPacket = new byte[RdmPacket.StartCodesLength + reply.Length];
        fullPacket[0] = (byte)DmxStartCodes.RDM;
        fullPacket[1] = (byte)RdmVersions.SubMessage;
        reply.CopyTo(fullPacket, RdmPacket.StartCodesLength);

        return RdmTransportResult.Reply(fullPacket);
    }
}
