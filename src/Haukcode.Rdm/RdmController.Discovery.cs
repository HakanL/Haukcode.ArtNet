using Haukcode.Rdm.Packets.Discovery;

namespace Haukcode.Rdm;

public partial class RdmController
{
    /// <summary>
    /// Runs a full discovery (E1.20 7): un-mutes every device, searches the whole UID range with
    /// DISC_UNIQUE_BRANCH and DISC_MUTE, and, when <paramref name="unMuteWhenDone"/> is true,
    /// un-mutes every device again at the end.
    /// </summary>
    /// <param name="unMuteWhenDone">
    /// Broadcast DISC_UN_MUTE at the end (also when the search fails or is canceled), so the
    /// devices answer the next discovery. Pass false to leave them muted for
    /// <see cref="DiscoverMoreAsync"/>, which then finds only devices added since.
    /// </param>
    /// <returns>The devices found, each confirmed with DISC_MUTE, in the order they were found.</returns>
    /// <exception cref="RdmNotSentException">The transport couldn't send a discovery request.</exception>
    public async Task<IReadOnlyList<UId>> DiscoverAsync(bool unMuteWhenDone = true, CancellationToken cancellationToken = default)
    {
        try
        {
            return await CreateDiscovery().DiscoverAsync(cancellationToken);
        }
        finally
        {
            if (unMuteWhenDone)
                await UnMuteAllAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Incremental discovery: searches without un-muting first, so only devices that aren't muted
    /// (new ones, or ones that lost power) answer. They stay muted afterwards.
    /// </summary>
    /// <exception cref="RdmNotSentException">The transport couldn't send a discovery request.</exception>
    public Task<IReadOnlyList<UId>> DiscoverMoreAsync(CancellationToken cancellationToken = default) =>
        CreateDiscovery().DiscoverMoreAsync(cancellationToken);

    /// <summary>
    /// Broadcasts DISC_UNIQUE_BRANCH for the range and returns the bytes heard in the response
    /// window (possibly several devices colliding; decode with
    /// <see cref="DiscoveryUniqueBranchResponse.TryDecode"/>), or null when nothing answered.
    /// </summary>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public async Task<byte[]?> UniqueBranchAsync(UId lowerBound, UId upperBound, CancellationToken cancellationToken = default)
    {
        var request = new DiscoveryUniqueBranch.Request { LowerBoundId = lowerBound, UpperBoundId = upperBound };
        PrepareHeader(request, UId.Broadcast, this.transactionNumbers.Next());

        var result = await this.transport.SendAsync(RdmPacket.WriteFullPacket(request), discoveryUniqueBranch: true, cancellationToken);
        ThrowIfNotSent(result, request);

        // A transport may hand back what it heard as a reply; either way it's the raw bytes
        return result.Outcome is RdmTransportOutcome.Heard or RdmTransportOutcome.Reply && !result.Data.IsEmpty
            ? result.Data.ToArray()
            : null;
    }

    /// <summary>
    /// Sends DISC_MUTE to the device; true when it answered with a valid DISC_MUTE response.
    /// </summary>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public async Task<bool> MuteAsync(UId deviceId, CancellationToken cancellationToken = default)
    {
        var request = new DiscoveryMute.Request();
        byte number = this.transactionNumbers.Next();
        PrepareHeader(request, RootId(deviceId), number);

        var result = await this.transport.SendAsync(RdmPacket.WriteFullPacket(request), discoveryUniqueBranch: false, cancellationToken);
        ThrowIfNotSent(result, request);

        return result.Outcome == RdmTransportOutcome.Reply && IsMuteResponse(result.Data.Span, number, deviceId);
    }

    private bool IsMuteResponse(ReadOnlySpan<byte> fullPacket, byte number, UId deviceId)
    {
        if (!RdmPacket.IsFullPacketValid(fullPacket))
            return false;

        var data = RdmPacket.GetPacketData(fullPacket);

        return data.Length >= 24
            && (RdmCommands)data[CommandOffset] == RdmCommands.DiscoveryResponse
            && (RdmParameters)ReadUInt16(data, ParameterIdOffset) == RdmParameters.DiscoveryMute
            && data[TransactionNumberOffset] == number
            && MatchesUId(data, SourceIdOffset, deviceId)
            && MatchesUId(data, DestinationIdOffset, SourceId);
    }

    /// <summary>Broadcasts DISC_UN_MUTE so every device takes part in discovery again.</summary>
    /// <exception cref="RdmNotSentException">The transport couldn't send the request.</exception>
    public async Task UnMuteAllAsync(CancellationToken cancellationToken = default)
    {
        await SendAsync(new DiscoveryUnMute.Request(), UId.Broadcast, cancellationToken);
    }

    private RdmDiscovery CreateDiscovery() => new(UniqueBranchAsync, MuteAsync, UnMuteAllAsync);
}
