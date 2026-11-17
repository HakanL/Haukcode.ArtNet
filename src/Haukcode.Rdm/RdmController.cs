using Haukcode.Rdm.Packets.Management;
using Haukcode.Rdm.Packets.Status;

namespace Haukcode.Rdm;

/// <summary>
/// An RDM controller over any <see cref="IRdmTransport"/>: fills in the header (source UID,
/// destination, transaction number, sub-device), matches replies to requests, follows up
/// ACK_TIMER and ACK_OVERFLOW the way E1.20 6.3 describes, and runs discovery.
/// </summary>
/// <remarks>
/// Run one request at a time per controller (and per line): the transport has one response
/// window, and a responder restarts an ACK_OVERFLOW transfer when it sees a different PID or
/// command class.
/// </remarks>
public partial class RdmController
{
    // Offsets in RDM data (from the Message Length byte on, without the start codes)
    private const int DestinationIdOffset = 1;
    private const int SourceIdOffset = 7;
    private const int TransactionNumberOffset = 13;
    private const int ResponseTypeOffset = 14;
    private const int CommandOffset = 18;
    private const int ParameterIdOffset = 19;

    /// <summary>
    /// Most follow-up requests <see cref="RequestAsync"/> sends for one request: repeats for
    /// ACK_OVERFLOW and polls of QUEUED_MESSAGE after ACK_TIMER.
    /// </summary>
    public const int MaxFollowUpRequests = 256;

    /// <summary>The sub-device id that addresses all sub-devices.</summary>
    public const ushort AllSubDevices = 0xFFFF;

    // Wait between polls of QUEUED_MESSAGE while the responder has nothing queued yet
    private static readonly TimeSpan QueuedMessagePollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IRdmTransport transport;
    private readonly RdmTransactionCounter transactionNumbers;

    /// <param name="transport">Carries the packets.</param>
    /// <param name="sourceId">This controller's UID, the source of every request.</param>
    /// <param name="transactionNumbers">
    /// Where transaction numbers come from; share one between controllers on the same line or
    /// gateway. A new counter when null.
    /// </param>
    public RdmController(IRdmTransport transport, UId sourceId, RdmTransactionCounter? transactionNumbers = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        this.transactionNumbers = transactionNumbers ?? new RdmTransactionCounter();
    }

    /// <summary>This controller's UID.</summary>
    public UId SourceId { get; }

    /// <summary>
    /// Sends a GET and returns the typed response.
    /// </summary>
    /// <typeparam name="TReply">The response type, for example <c>DeviceInfo.GetReply</c>.</typeparam>
    /// <exception cref="RdmNackException">The responder answered with NACK_REASON.</exception>
    /// <exception cref="TimeoutException">No response arrived.</exception>
    /// <exception cref="InvalidPacketException">The response isn't a <typeparamref name="TReply"/> or isn't valid.</exception>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public Task<TReply> GetAsync<TReply>(RdmRequestPacket request, UId targetId, CancellationToken cancellationToken = default)
        where TReply : RdmPacket
    {
        if (request.Header.Command != RdmCommands.Get)
            throw new ArgumentException("The request isn't a GET.", nameof(request));

        return RequestAsync<TReply>(request, targetId, cancellationToken);
    }

    /// <summary>
    /// Sends a SET to one device and returns the response (an ACK carries no data for most
    /// PIDs). Broadcast SETs get no response; send them with <see cref="SendAsync"/>.
    /// </summary>
    /// <exception cref="RdmNackException">The responder answered with NACK_REASON.</exception>
    /// <exception cref="TimeoutException">No response arrived.</exception>
    /// <exception cref="InvalidPacketException">The response isn't valid.</exception>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public Task<RdmPacket> SetAsync(RdmRequestPacket request, UId targetId, CancellationToken cancellationToken = default)
    {
        if (request.Header.Command != RdmCommands.Set)
            throw new ArgumentException("The request isn't a SET.", nameof(request));

        return RequestAsync<RdmPacket>(request, targetId, cancellationToken);
    }

    /// <summary>
    /// Sends a GET or SET and returns the response as <typeparamref name="TReply"/>, throwing
    /// <see cref="RdmNackException"/> on a NACK.
    /// </summary>
    /// <exception cref="RdmNackException">The responder answered with NACK_REASON.</exception>
    /// <exception cref="TimeoutException">No response arrived.</exception>
    /// <exception cref="InvalidPacketException">The response isn't a <typeparamref name="TReply"/> or isn't valid.</exception>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public async Task<TReply> RequestAsync<TReply>(RdmRequestPacket request, UId targetId, CancellationToken cancellationToken = default)
        where TReply : RdmPacket
    {
        var response = await RequestAsync(request, targetId, cancellationToken);

        if (response is RdmNack nack)
            throw new RdmNackException(nack);

        return response as TReply
            ?? throw new InvalidPacketException($"The response to {request.Header.ParameterId} is a {response.GetType().FullName}, not a {typeof(TReply).FullName}.");
    }

    /// <summary>
    /// Sends a GET or SET to one device and waits for its response, following up the way E1.20
    /// 6.3 describes: on ACK_OVERFLOW the request is repeated and the parts are joined into one
    /// packet, and on ACK_TIMER / ACK_TIMER_HI_RES the controller waits the estimated time and
    /// then fetches the response with GET QUEUED_MESSAGE.
    /// </summary>
    /// <param name="targetId">The device; a <see cref="SubDeviceUId"/> addresses one of its sub-devices.</param>
    /// <returns>The response: the typed packet for an ACK, or <see cref="RdmNack"/> for a NACK.</returns>
    /// <remarks>
    /// A response must carry the request's transaction number, come from the target device, be
    /// addressed to <see cref="SourceId"/>, and have the request's PID and the response command
    /// class (GET_COMMAND_RESPONSE for a GET). Responses to QUEUED_MESSAGE carry the PID of the
    /// queued message, so other queued messages fetched while looking for this one are skipped;
    /// read them yourself if you need them.
    /// </remarks>
    /// <exception cref="TimeoutException">A response didn't arrive.</exception>
    /// <exception cref="InvalidPacketException">The responses don't make up a valid response to the request.</exception>
    /// <exception cref="RdmNotSentException">The transport couldn't send a request.</exception>
    public async Task<RdmPacket> RequestAsync(RdmRequestPacket request, UId targetId, CancellationToken cancellationToken = default)
    {
        if (request.Header.Command != RdmCommands.Get && request.Header.Command != RdmCommands.Set)
            throw new ArgumentException("Only GET and SET requests get a response.", nameof(request));
        if (IsBroadcast(targetId))
            throw new ArgumentException("Broadcast requests get no response; send them with SendAsync.", nameof(targetId));

        var overflow = new List<ReadOnlyMemory<byte>>();

        // The request to repeat on ACK_OVERFLOW: the original, or QUEUED_MESSAGE once the
        // response is deferred
        RdmRequestPacket current = request;
        bool queued = false;

        byte[] response = await ExchangeAsync(current, targetId, matchParameter: true, cancellationToken);

        for (int followUps = 0; ; followUps++)
        {
            if (followUps > MaxFollowUpRequests)
                throw new InvalidPacketException($"No complete response after {MaxFollowUpRequests} follow-up requests.");

            switch ((RdmResponseTypes)response[ResponseTypeOffset])
            {
                case RdmResponseTypes.AckOverflow:
                    overflow.Add(response);
                    response = await ExchangeAsync(current, queued ? RootId(targetId) : targetId, matchParameter: !queued, cancellationToken);
                    break;

                case RdmResponseTypes.AckTimer:
                case RdmResponseTypes.AckTimerHiRes:
                    if (overflow.Count > 0)
                        throw new InvalidPacketException("ACK_TIMER in the middle of an ACK_OVERFLOW sequence.");

                    var timer = (RdmAckTimer)RdmPacket.ReadPacket(response);
                    await Task.Delay(timer.EstimatedResponseDelay, cancellationToken);

                    current = new QueuedMessage.Get { StatusType = StatusTypes.Error };
                    current.Header.ControllerFlags = request.Header.ControllerFlags;
                    queued = true;
                    response = await GetQueuedResponseAsync(current, request.Header, targetId, cancellationToken);
                    break;

                case RdmResponseTypes.NackReason:
                    return RdmPacket.ReadPacket(response);

                default:
                    if (overflow.Count == 0)
                        return RdmPacket.ReadPacket(response);

                    overflow.Add(response);
                    return RdmPacket.ReadOverflowPacket(overflow);
            }

            // Parts of a queued ACK_OVERFLOW response come back through QUEUED_MESSAGE too, and so
            // can unrelated queued messages in between
            if (queued && !IsResponseTo(response, request.Header))
                response = await GetQueuedResponseAsync(current, request.Header, targetId, cancellationToken);
        }
    }

    /// <summary>
    /// Sends a request without waiting for a response: a broadcast (to <see cref="UId.Broadcast"/>
    /// or a manufacturer broadcast), or a request whose response you don't need.
    /// </summary>
    /// <returns>What the transport reported; a reply, if any, is not checked.</returns>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public async Task<RdmTransportResult> SendAsync(RdmRequestPacket request, UId targetId, CancellationToken cancellationToken = default)
    {
        PrepareHeader(request, targetId, this.transactionNumbers.Next());

        var result = await this.transport.SendAsync(RdmPacket.WriteFullPacket(request), discoveryUniqueBranch: false, cancellationToken);
        ThrowIfNotSent(result, request);

        return result;
    }

    /// <summary>
    /// Polls QUEUED_MESSAGE until the responder sends the deferred response to
    /// <paramref name="original"/>, skipping other queued messages and waiting while it answers
    /// with STATUS_MESSAGES (nothing queued yet).
    /// </summary>
    private async Task<byte[]> GetQueuedResponseAsync(RdmRequestPacket queuedMessage, RdmHeader original, UId targetId, CancellationToken cancellationToken)
    {
        // E1.20 10.3.1: QUEUED_MESSAGE goes to the root device, which holds its sub-devices' messages
        var rootId = RootId(targetId);

        for (int poll = 0; poll < MaxFollowUpRequests; poll++)
        {
            var response = await ExchangeAsync(queuedMessage, rootId, matchParameter: false, cancellationToken);

            if (IsResponseTo(response, original))
                return response;

            if ((RdmParameters)ReadUInt16(response, ParameterIdOffset) == RdmParameters.StatusMessage)
                await Task.Delay(QueuedMessagePollInterval, cancellationToken);
        }

        throw new InvalidPacketException($"The responder didn't queue the response to {original.ParameterId} within {MaxFollowUpRequests} polls.");
    }

    /// <summary>Sends one request and returns the RDM data (without the start codes) of its response.</summary>
    /// <param name="matchParameter">
    /// Whether the response must have the request's PID and command class; QUEUED_MESSAGE
    /// responses carry those of the queued message instead.
    /// </param>
    private async Task<byte[]> ExchangeAsync(RdmRequestPacket request, UId targetId, bool matchParameter, CancellationToken cancellationToken)
    {
        byte number = this.transactionNumbers.Next();
        PrepareHeader(request, targetId, number);

        var result = await this.transport.SendAsync(RdmPacket.WriteFullPacket(request), discoveryUniqueBranch: false, cancellationToken);
        ThrowIfNotSent(result, request);

        if (result.Outcome != RdmTransportOutcome.Reply)
            throw new TimeoutException($"No RDM response from {targetId} to {request.Header.Command} {request.Header.ParameterId} ({result.Outcome}).");

        if (!RdmPacket.IsFullPacketValid(result.Data.Span))
            throw new InvalidPacketException($"The response from {targetId} to {request.Header.ParameterId} isn't a valid RDM packet.");

        byte[] data = RdmPacket.GetPacketData(result.Data.Span).ToArray();
        if (data.Length < 24)
            throw new InvalidPacketException($"The response from {targetId} to {request.Header.ParameterId} is too short.");

        string? mismatch = Mismatch(data, number, targetId, matchParameter ? request.Header : null);
        if (mismatch != null)
            throw new InvalidPacketException($"The response from {targetId} to {request.Header.Command} {request.Header.ParameterId} {mismatch}.");

        return data;
    }

    /// <summary>Null when the response belongs to the request, otherwise what doesn't match.</summary>
    private string? Mismatch(byte[] data, byte transactionNumber, UId targetId, RdmHeader? request)
    {
        var command = (RdmCommands)data[CommandOffset];
        if (command != RdmCommands.GetResponse && command != RdmCommands.SetResponse)
            return $"has command class {command}";
        if (data[TransactionNumberOffset] != transactionNumber)
            return $"has transaction number {data[TransactionNumberOffset]}, not {transactionNumber}";
        if (!MatchesUId(data, DestinationIdOffset, SourceId))
            return "isn't addressed to this controller";
        if (!MatchesUId(data, SourceIdOffset, targetId))
            return "comes from another device";
        if (request != null && command != request.Command + 1)
            return $"has command class {command}";
        if (request != null && (RdmParameters)ReadUInt16(data, ParameterIdOffset) != request.ParameterId)
            return $"is for {(RdmParameters)ReadUInt16(data, ParameterIdOffset)}";

        return null;
    }

    /// <summary>Fills in the addressing fields of the header.</summary>
    private void PrepareHeader(RdmPacket packet, UId targetId, byte transactionNumber)
    {
        packet.Header.SourceId = SourceId;
        packet.Header.DestinationId = targetId;
        packet.Header.TransactionNumber = transactionNumber;

        if (targetId is SubDeviceUId subDevice)
            packet.Header.SubDevice = subDevice.SubDeviceId;

        // E1.20 9: "GET commands sent to the SUB_DEVICE_ALL_CALL Sub-Device ID are not allowed"
        if (packet.Header.Command == RdmCommands.Get && packet.Header.SubDevice == AllSubDevices)
            throw new InvalidOperationException("A GET can't be sent to all sub-devices (0xFFFF).");
    }

    private static void ThrowIfNotSent(RdmTransportResult result, RdmPacket request)
    {
        if (result.Outcome == RdmTransportOutcome.NotSent)
            throw new RdmNotSentException(request.Header.Command, request.Header.ParameterId, result.Reason);
    }

    private static UId RootId(UId targetId) => new UId(targetId.ManufacturerId, targetId.DeviceId);

    private static bool IsBroadcast(UId id) => id.DeviceId == 0xFFFFFFFF;

    private static bool IsResponseTo(byte[] response, RdmHeader request) =>
        (RdmCommands)response[CommandOffset] == request.Command + 1
        && (RdmParameters)ReadUInt16(response, ParameterIdOffset) == request.ParameterId;

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);

    private static bool MatchesUId(ReadOnlySpan<byte> data, int offset, UId id) =>
        ReadUInt16(data, offset) == id.ManufacturerId
        && (uint)((data[offset + 2] << 24) | (data[offset + 3] << 16) | (data[offset + 4] << 8) | data[offset + 5]) == id.DeviceId;
}
