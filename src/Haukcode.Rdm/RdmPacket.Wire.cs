namespace Haukcode.Rdm;

/// <summary>
/// Writing and reading RDM messages as whole byte arrays, in the two forms transports use: the
/// complete E1.20 packet as it goes on a DMX line (start code 0xCC, sub-start code 0x01, ...,
/// checksum), and the RDM data Art-Net carries in ArtRdm (from the Message Length byte on, without
/// the start codes, ending with the checksum).
/// </summary>
public abstract partial class RdmPacket
{
    /// <summary>The start code and sub-start code in front of the RDM data in a complete packet.</summary>
    public const int StartCodesLength = 2;

    /// <summary>
    /// Writes the packet as RDM data in the form ArtRdm carries it: from the Message Length byte
    /// on, without the start codes, ending with the checksum.
    /// </summary>
    /// <remarks>
    /// Text goes out as UTF-8 only when the header's controller flags say the controller handles
    /// Unicode (<see cref="RdmControllerFlags.Unicode"/>).
    /// </remarks>
    public static byte[] WritePacketData(RdmPacket packet) => WriteBytes(packet, withStartCodes: false);

    /// <summary>
    /// Writes the packet as a complete E1.20 packet, as it goes on a DMX line: start code 0xCC,
    /// sub-start code 0x01, the message, and the checksum.
    /// </summary>
    public static byte[] WriteFullPacket(RdmPacket packet) => WriteBytes(packet, withStartCodes: true);

    private static byte[] WriteBytes(RdmPacket packet, bool withStartCodes)
    {
        using var stream = new MemoryStream();
        var writer = new RdmBinaryWriter(stream)
        {
            AllowUnicode = packet.Header.ControllerFlags.HasFlag(RdmControllerFlags.Unicode)
        };

        if (withStartCodes)
        {
            writer.WriteByte((byte)DmxStartCodes.RDM);
            writer.WriteByte((byte)RdmVersions.SubMessage);
        }

        int dataStart = (int)stream.Position;
        WritePacket(packet, writer);
        writer.WriteUInt16(CalculateMessageChecksum(stream.GetBuffer().AsSpan(dataStart, (int)stream.Length - dataStart)));

        return stream.ToArray();
    }

    /// <summary>
    /// The RDM data (from the Message Length byte on, ending with the checksum) of a complete
    /// E1.20 packet; anything after the checksum is left out.
    /// </summary>
    /// <exception cref="InvalidPacketException">The packet doesn't start with the RDM start codes or is shorter than its Message Length.</exception>
    public static ReadOnlySpan<byte> GetPacketData(ReadOnlySpan<byte> fullPacket)
    {
        if (fullPacket.Length < StartCodesLength + 1
            || fullPacket[0] != (byte)DmxStartCodes.RDM
            || fullPacket[1] != (byte)RdmVersions.SubMessage)
        {
            throw new InvalidPacketException("The packet doesn't start with the RDM start code and sub-start code.");
        }

        // Message Length counts the start codes but not the checksum
        int length = fullPacket[2] + 2;
        if (fullPacket[2] < 24 || fullPacket.Length < length)
            throw new InvalidPacketException($"The packet is {fullPacket.Length} bytes but its Message Length is {fullPacket[2]}.");

        return fullPacket[StartCodesLength..length];
    }

    /// <summary>
    /// True when <paramref name="fullPacket"/> is a complete E1.20 packet (start codes, message and
    /// a matching checksum).
    /// </summary>
    public static bool IsFullPacketValid(ReadOnlySpan<byte> fullPacket) =>
        fullPacket.Length >= StartCodesLength + 1
        && fullPacket[0] == (byte)DmxStartCodes.RDM
        && fullPacket[1] == (byte)RdmVersions.SubMessage
        && IsChecksumValid(fullPacket[StartCodesLength..]);

    /// <summary>
    /// Reads a packet from a complete E1.20 packet, as it comes off a DMX line: start code 0xCC,
    /// sub-start code 0x01, the message, and the checksum.
    /// </summary>
    /// <exception cref="InvalidPacketException">The start codes are wrong, or the checksum is missing or wrong.</exception>
    public static RdmPacket ReadFullPacket(ReadOnlySpan<byte> fullPacket, bool validateChecksum = true) =>
        ReadPacket(GetPacketData(fullPacket), validateChecksum);
}
