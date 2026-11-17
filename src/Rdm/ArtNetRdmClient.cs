using System.Collections.Concurrent;
using Haukcode.Rdm.Packets.Management;

namespace Haukcode.ArtNet.Rdm;

/// <summary>
/// An <see cref="ArtNetClient"/> that also sends RDM to Art-Net nodes in ArtRdm packets and
/// matches the responses to the requests. The RDM controller logic (follow-ups for ACK_TIMER and
/// ACK_OVERFLOW, reply matching) is <see cref="RdmController"/> from Haukcode.Rdm, running over
/// an <see cref="ArtNetRdmTransport"/>.
/// </summary>
public class ArtNetRdmClient : ArtNetClient
{
    public ArtNetRdmClient(
        IPAddress localAddress,
        IPAddress localSubnetMask,
        Func<Haukcode.ArtNet.Internal.ReceiveDataPacket, Task>? channelWriter = null,
        Action? channelWriterComplete = null,
        int port = DefaultPort,
        UId? rdmId = null,
        int senderCount = 1)
        // The base client only parses received packets when there's a channel writer, and
        // RequestAsync needs them parsed to see its responses
        : base(localAddress, localSubnetMask, channelWriter ?? IgnorePacket, channelWriterComplete, port, rdmId, senderCount)
    {
    }

    private static Task IgnorePacket(Haukcode.ArtNet.Internal.ReceiveDataPacket packet) => Task.CompletedTask;

    // Offsets in RDM data as ArtRdm carries it (from the Message Length byte on)
    internal const int DestinationIdOffset = 1;
    internal const int SourceIdOffset = 7;
    internal const int TransactionNumberOffset = 13;
    internal const int CommandOffset = 18;
    internal const int ParameterIdOffset = 19;

    // One counter for every request this client sends, so transaction numbers of requests to
    // different nodes and devices don't overlap while they're pending
    private readonly RdmTransactionCounter transactionNumbers = new();

    // Requests waiting for their response, by transaction number
    private readonly ConcurrentDictionary<byte, PendingRequest> pendingRequests = new();

    /// <summary>How long <see cref="RequestAsync"/> waits for each response unless told otherwise.</summary>
    public static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Most follow-up requests <see cref="RequestAsync"/> sends for one request: repeats for
    /// ACK_OVERFLOW and polls of QUEUED_MESSAGE after ACK_TIMER.
    /// </summary>
    public const int MaxFollowUpRequests = RdmController.MaxFollowUpRequests;

    /// <summary>Port-Addresses are 15 bits.</summary>
    public const ushort MaxPortAddress = 0x7FFF;

    /// <summary>The sub-device id that addresses all sub-devices.</summary>
    public const ushort AllSubDevices = RdmController.AllSubDevices;

    /// <summary>
    /// A transport to the devices on one Port-Address of one node, for an
    /// <see cref="RdmController"/>.
    /// </summary>
    /// <param name="portAddress">The 15-bit Port-Address the devices are on.</param>
    /// <param name="responseTimeout">How long to wait for each response; <see cref="DefaultResponseTimeout"/> when null.</param>
    public ArtNetRdmTransport CreateTransport(IPEndPoint destination, ushort portAddress, TimeSpan? responseTimeout = null) =>
        new(this, destination, portAddress, responseTimeout ?? DefaultResponseTimeout);

    /// <summary>
    /// An RDM controller for the devices on one Port-Address of one node, with
    /// <see cref="ArtNetClient.RdmId"/> as its UID and this client's transaction numbers.
    /// </summary>
    /// <param name="portAddress">The 15-bit Port-Address the devices are on.</param>
    /// <param name="responseTimeout">How long to wait for each response; <see cref="DefaultResponseTimeout"/> when null.</param>
    public RdmController CreateController(IPEndPoint destination, ushort portAddress, TimeSpan? responseTimeout = null) =>
        new(CreateTransport(destination, portAddress, responseTimeout), RdmId, this.transactionNumbers);

    /// <param name="targetUniverse">The 15-bit Port-Address the device is on.</param>
    public Task SendRdm(RdmPacket packet, IPEndPoint targetAddress, ushort targetUniverse, UId targetId)
    {
        return SendRdm(packet, targetAddress, targetUniverse, targetId, RdmId);
    }

    /// <param name="targetUniverse">The 15-bit Port-Address the device is on.</param>
    /// <remarks>
    /// Every packet gets the next transaction number, starting at 0 (E1.20 6.2.6: "increment this
    /// field every time an RDM packet is transmitted"); responses echo it, so it identifies which
    /// request a response belongs to.
    /// </remarks>
    public Task SendRdm(RdmPacket packet, IPEndPoint targetAddress, ushort targetUniverse, UId targetId, UId sourceId)
    {
        if (targetUniverse > MaxPortAddress)
            throw new ArgumentOutOfRangeException(nameof(targetUniverse), targetUniverse, $"The Port-Address must be 0 to {MaxPortAddress}.");

        packet.Header.SourceId = sourceId;
        packet.Header.DestinationId = targetId;
        packet.Header.TransactionNumber = this.transactionNumbers.Next();

        if (targetId is SubDeviceUId subDevice)
            packet.Header.SubDevice = subDevice.SubDeviceId;

        // E1.20 9: "GET commands sent to the SUB_DEVICE_ALL_CALL Sub-Device ID are not allowed"
        if (packet.Header.Command == RdmCommands.Get && packet.Header.SubDevice == AllSubDevices)
            throw new InvalidOperationException("A GET can't be sent to all sub-devices (0xFFFF).");

        return SendRdmData(RdmPacket.WritePacketData(packet), targetAddress, targetUniverse);
    }

    /// <summary>
    /// Sends a GET or SET and waits for its response, following up ACK_OVERFLOW and ACK_TIMER
    /// (see <see cref="RdmController.RequestAsync(RdmRequestPacket, UId, CancellationToken)"/>).
    /// </summary>
    /// <param name="targetUniverse">The 15-bit Port-Address the device is on.</param>
    /// <param name="responseTimeout">How long to wait for each response; <see cref="DefaultResponseTimeout"/> when null.</param>
    /// <returns>The response: the typed packet for an ACK, or <see cref="RdmNack"/> for a NACK.</returns>
    /// <remarks>
    /// Don't run other requests to the same device while one is collecting ACK_OVERFLOW data: the
    /// responder restarts the transfer when it receives a different PID or command class.
    /// </remarks>
    /// <exception cref="TimeoutException">A response didn't arrive in time.</exception>
    /// <exception cref="InvalidPacketException">The responses don't make up a valid response.</exception>
    public Task<RdmPacket> RequestAsync(
        RdmRequestPacket packet,
        IPEndPoint targetAddress,
        ushort targetUniverse,
        UId targetId,
        TimeSpan? responseTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (targetUniverse > MaxPortAddress)
            throw new ArgumentOutOfRangeException(nameof(targetUniverse), targetUniverse, $"The Port-Address must be 0 to {MaxPortAddress}.");

        return CreateController(targetAddress, targetUniverse, responseTimeout).RequestAsync(packet, targetId, cancellationToken);
    }

    /// <summary>Sends RDM data (from the Message Length byte on, with the checksum) in an ArtRdm packet.</summary>
    internal Task SendRdmData(byte[] rdmData, IPEndPoint targetAddress, ushort portAddress)
    {
        var artRdm = new ArtRdmPacket
        {
            Address = (byte)(portAddress & 0x00FF),
            Net = (byte)(portAddress >> 8),
            SubStartCode = (byte)RdmVersions.SubMessage,
            RdmData = rdmData
        };

        return QueuePacketForSending(targetAddress, artRdm);
    }

    /// <summary>
    /// Sends a GET or SET as RDM data and waits for the RDM data of its response; null when none
    /// arrived in time.
    /// </summary>
    internal async Task<byte[]?> ExchangeAsync(byte[] rdmData, IPEndPoint targetAddress, ushort portAddress, TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte number = rdmData[TransactionNumberOffset];
        var pending = new PendingRequest(rdmData);

        // Registered before sending so a fast response can't arrive first. Transaction numbers
        // wrap after 256 requests; a stale entry with the same number is replaced
        this.pendingRequests[number] = pending;
        try
        {
            await SendRdmData(rdmData, targetAddress, portAddress);

            return await pending.Response.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            this.pendingRequests.TryRemove(new KeyValuePair<byte, PendingRequest>(number, pending));
        }
    }

    protected override void OnPacketReceived(ArtNetPacket packet, IPEndPoint source)
    {
        if (packet is not ArtRdmPacket artRdm || this.pendingRequests.IsEmpty)
            return;

        var data = artRdm.RdmData;
        if (data.Length < 24 || !RdmPacket.IsChecksumValid(data))
            return;

        if (this.pendingRequests.TryGetValue(data[TransactionNumberOffset], out var pending) && pending.Matches(data))
            pending.Response.TrySetResult(data);
    }

    /// <summary>
    /// A request waiting for its response: one from the request's destination to its source, with
    /// the response command class and, except for QUEUED_MESSAGE (whose responses carry the PID of
    /// the queued message), the request's PID.
    /// </summary>
    private sealed class PendingRequest
    {
        private readonly byte[] request;

        public PendingRequest(byte[] request)
        {
            this.request = request;
        }

        // Completed on the receive thread; continuations must not run there
        public TaskCompletionSource<byte[]> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Matches(byte[] data)
        {
            if (data[CommandOffset] != this.request[CommandOffset] + 1)
                return false;

            var parameterId = ReadUInt16(this.request, ParameterIdOffset);
            if ((RdmParameters)parameterId != RdmParameters.QueuedMessage && ReadUInt16(data, ParameterIdOffset) != parameterId)
                return false;

            return data.AsSpan(DestinationIdOffset, 6).SequenceEqual(this.request.AsSpan(SourceIdOffset, 6))
                && data.AsSpan(SourceIdOffset, 6).SequenceEqual(this.request.AsSpan(DestinationIdOffset, 6));
        }

        private static ushort ReadUInt16(byte[] data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);
    }
}
