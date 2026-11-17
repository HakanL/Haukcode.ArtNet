using Haukcode.Rdm.Packets.Discovery;
using Haukcode.Rdm.Packets.DMX;
using Haukcode.Rdm.Packets.Management;
using Haukcode.Rdm.Packets.Product;
using Haukcode.Rdm.Packets.Status;

namespace Haukcode.Rdm.Tests;

/// <summary>
/// <see cref="RdmController"/> over a fake <see cref="IRdmTransport"/> that hands over complete
/// E1.20 packets, the way a DMX interface does.
/// </summary>
[TestClass]
public class RdmControllerTests
{
    private static readonly UId Controller = new(0x7FF0, 0x00000001);
    private static readonly UId Device = new(0x4744, 0x00000123);

    [TestMethod]
    public async Task GetAsync_SendsACompletePacket_AndReturnsTheTypedReply()
    {
        var transport = new FakeTransport((request, _) => Reply(request, new DeviceLabel.GetReply { Label = "Fixture" }));
        var controller = new RdmController(transport, Controller);

        var reply = await controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device);
        Assert.AreEqual("Fixture", reply.Label);

        await controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device);

        var sent = transport.Sent;
        Assert.HasCount(2, sent);
        Assert.AreEqual(0xCC, sent[0].Packet[0]);
        Assert.AreEqual(0x01, sent[0].Packet[1]);
        Assert.IsTrue(RdmPacket.IsFullPacketValid(sent[0].Packet));
        Assert.IsFalse(sent[0].DiscoveryUniqueBranch);
        Assert.AreEqual(Controller, sent[0].Request.Header.SourceId);
        Assert.AreEqual(Device, sent[0].Request.Header.DestinationId);
        Assert.AreEqual(RdmParameters.DeviceLabel, sent[0].Request.Header.ParameterId);
        Assert.AreEqual(0, sent[0].Request.Header.TransactionNumber);
        Assert.AreEqual(1, sent[1].Request.Header.TransactionNumber);
    }

    [TestMethod]
    public async Task Nack_IsReturnedByRequestAsync_AndThrownByGetAsync()
    {
        var transport = new FakeTransport((request, _) =>
            Reply(request, new RdmNack(RdmCommands.GetResponse, RdmParameters.DeviceLabel) { Reason = NackReason.UnknownPid }));
        var controller = new RdmController(transport, Controller);

        var nack = Assert.IsInstanceOfType<RdmNack>(await controller.RequestAsync(new DeviceLabel.Get(), Device));
        Assert.AreEqual(NackReason.UnknownPid, nack.Reason);

        var exception = await Assert.ThrowsExactlyAsync<RdmNackException>(() => controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device));
        Assert.AreEqual(NackReason.UnknownPid, exception.Reason);
    }

    [TestMethod]
    public async Task NoReply_Throws()
    {
        var controller = new RdmController(new FakeTransport((_, _) => RdmTransportResult.NoReply), Controller);

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device));
    }

    [TestMethod]
    public async Task NotSent_Throws()
    {
        var controller = new RdmController(new FakeTransport((_, _) => RdmTransportResult.NotSent("Line busy")), Controller);

        var exception = await Assert.ThrowsExactlyAsync<RdmNotSentException>(() => controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device));
        Assert.AreEqual("Line busy", exception.Reason);
    }

    [TestMethod]
    public async Task ReplyForAnotherTransaction_IsRejected()
    {
        var transport = new FakeTransport((request, _) =>
            Reply(request, new DeviceLabel.GetReply { Label = "Stale" }, transactionNumber: (byte)(request.Header.TransactionNumber + 1)));
        var controller = new RdmController(transport, Controller);

        await Assert.ThrowsExactlyAsync<InvalidPacketException>(() => controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device));
    }

    [TestMethod]
    public async Task ReplyFromAnotherDevice_IsRejected()
    {
        var transport = new FakeTransport((request, _) =>
            Reply(request, new DeviceLabel.GetReply { Label = "Other" }, source: new UId(0x4744, 0x999)));
        var controller = new RdmController(transport, Controller);

        await Assert.ThrowsExactlyAsync<InvalidPacketException>(() => controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device));
    }

    [TestMethod]
    public async Task AckOverflow_RepeatsTheRequest_AndJoinsTheParts()
    {
        var devices = Enumerable.Range(1, 43).Select(i => new UId(0x1234, (uint)i)).ToList();
        int part = 0;
        var transport = new FakeTransport((request, _) =>
        {
            Assert.AreEqual(RdmParameters.ProxiedDevices, request.Header.ParameterId);
            return Reply(request, new ProxiedDevices.GetReply { DeviceIds = devices }, recordSize: 6, part: part++);
        });
        var controller = new RdmController(transport, Controller);

        var reply = await controller.GetAsync<ProxiedDevices.GetReply>(new ProxiedDevices.Get(), Device);

        CollectionAssert.AreEqual(devices, reply.DeviceIds);
        Assert.HasCount(2, transport.Sent);
        Assert.AreNotEqual(transport.Sent[0].Request.Header.TransactionNumber, transport.Sent[1].Request.Header.TransactionNumber);
    }

    [TestMethod]
    public async Task AckTimer_FetchesTheDeferredResponseWithQueuedMessage()
    {
        int step = 0;
        var transport = new FakeTransport((request, _) => step++ switch
        {
            0 => Reply(request, new RdmAckTimer(RdmCommands.GetResponse, RdmParameters.DeviceLabel) { ResponseType = RdmResponseTypes.AckTimerHiRes, EstimatedResponseTime = 1 }),
            // Nothing queued yet, then another queued message, then the deferred response
            1 => Reply(request, new StatusMessage.GetReply { StatusMessages = [] }),
            2 => Reply(request, new DmxStartAddress.GetReply { DmxAddress = 17 }),
            _ => Reply(request, new DeviceLabel.GetReply { Label = "Later" })
        });
        var controller = new RdmController(transport, Controller);

        var reply = await controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), Device);

        Assert.AreEqual("Later", reply.Label);
        Assert.HasCount(4, transport.Sent);
        Assert.IsTrue(transport.Sent.Skip(1).All(s => s.Request.Header.ParameterId == RdmParameters.QueuedMessage));
    }

    [TestMethod]
    public async Task Broadcast_IsSentWithoutWaiting()
    {
        var transport = new FakeTransport((_, _) => RdmTransportResult.Sent);
        var controller = new RdmController(transport, Controller);

        var result = await controller.SendAsync(new DmxStartAddress.Set { DmxAddress = 1 }, UId.Broadcast);

        Assert.AreEqual(RdmTransportOutcome.Sent, result.Outcome);
        Assert.AreEqual(UId.Broadcast, transport.Sent[0].Request.Header.DestinationId);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => controller.RequestAsync(new DmxStartAddress.Set { DmxAddress = 1 }, UId.Broadcast));
    }

    [TestMethod]
    public async Task Discovery_FindsTwoDevices_ThroughACollision_AndUnMutesAtTheEnd()
    {
        var line = new SimulatedLine([new UId(0x4744, 0x00000001), new UId(0x0102, 0x03040506)]);
        var controller = new RdmController(new FakeTransport(line.Handle), Controller);

        var found = await controller.DiscoverAsync();

        CollectionAssert.AreEquivalent(line.Devices, found.ToList());
        Assert.IsTrue(line.SawCollision, "Both devices should answer the first DISC_UNIQUE_BRANCH at once.");

        var sent = line.Sent;
        Assert.AreEqual(RdmParameters.DiscoveryUnMute, sent[0].Header.ParameterId);
        Assert.AreEqual(RdmParameters.DiscoveryUnMute, sent[^1].Header.ParameterId);
        Assert.AreEqual(UId.Broadcast, sent[^1].Header.DestinationId);
        Assert.IsTrue(sent.Where(p => p.Header.ParameterId == RdmParameters.DiscoveryUniqueBranch).All(p => p.Header.DestinationId.Equals(UId.Broadcast)));
        Assert.AreEqual(0, line.MutedCount, "Every device is un-muted again.");
    }

    [TestMethod]
    public async Task Discovery_CanLeaveDevicesMuted_ForIncrementalDiscovery()
    {
        var line = new SimulatedLine([new UId(0x4744, 0x00000001), new UId(0x4744, 0x00000002)]);
        var controller = new RdmController(new FakeTransport(line.Handle), Controller);

        Assert.HasCount(2, await controller.DiscoverAsync(unMuteWhenDone: false));
        Assert.AreEqual(2, line.MutedCount);

        line.Devices.Add(new UId(0x4744, 0x00000003));
        CollectionAssert.AreEqual(new[] { new UId(0x4744, 0x00000003) }, (await controller.DiscoverMoreAsync()).ToList());
    }

    [TestMethod]
    public void FullPacket_RoundTrips_AndMatchesTheArtNetForm()
    {
        var packet = new DeviceLabel.GetReply { Label = "Fixture" };
        packet.Header.SourceId = Device;
        packet.Header.DestinationId = Controller;
        packet.Header.TransactionNumber = 7;

        byte[] full = RdmPacket.WriteFullPacket(packet);
        byte[] data = RdmPacket.WritePacketData(packet);

        CollectionAssert.AreEqual(data, full.Skip(2).ToArray());
        CollectionAssert.AreEqual(data, RdmPacket.GetPacketData(full).ToArray());
        Assert.IsTrue(RdmPacket.IsFullPacketValid(full));
        Assert.AreEqual("Fixture", Assert.IsInstanceOfType<DeviceLabel.GetReply>(RdmPacket.ReadFullPacket(full)).Label);

        // Bytes after the checksum are left out
        CollectionAssert.AreEqual(data, RdmPacket.GetPacketData([.. full, 0x00, 0x00]).ToArray());

        full[0] = 0x00;
        Assert.IsFalse(RdmPacket.IsFullPacketValid(full));
        Assert.ThrowsExactly<InvalidPacketException>(() => RdmPacket.ReadFullPacket(full));

        full[0] = 0xCC;
        full[^1] ^= 0xFF;
        Assert.ThrowsExactly<InvalidPacketException>(() => RdmPacket.ReadFullPacket(full));
    }

    /// <summary>
    /// A reply to <paramref name="request"/> as a complete packet: one message, or the given part
    /// of an ACK_OVERFLOW sequence.
    /// </summary>
    private static RdmTransportResult Reply(RdmPacket request, RdmResponsePacket reply, byte? transactionNumber = null, int recordSize = 1, int part = 0, UId? source = null)
    {
        reply.Header.DestinationId = request.Header.SourceId;
        reply.Header.SourceId = source ?? request.Header.DestinationId;
        reply.Header.TransactionNumber = transactionNumber ?? request.Header.TransactionNumber;
        reply.Header.SubDevice = request.Header.SubDevice;

        return RdmTransportResult.Reply(ToFullPacket(RdmPacket.WriteResponseMessages(reply, recordSize)[part]));
    }

    private static byte[] ToFullPacket(byte[] rdmData) => [(byte)DmxStartCodes.RDM, (byte)RdmVersions.SubMessage, .. rdmData];

    private sealed record SentPacket(byte[] Packet, bool DiscoveryUniqueBranch, RdmPacket Request);

    /// <summary>Records what's sent and answers through a handler.</summary>
    private sealed class FakeTransport(Func<RdmPacket, bool, RdmTransportResult> handler) : IRdmTransport
    {
        public List<SentPacket> Sent { get; } = [];

        public Task<RdmTransportResult> SendAsync(ReadOnlyMemory<byte> packet, bool discoveryUniqueBranch, CancellationToken cancellationToken)
        {
            Assert.IsTrue(RdmPacket.IsFullPacketValid(packet.Span), "The controller sends complete packets with a valid checksum.");

            var request = RdmPacket.ReadFullPacket(packet.Span);
            Sent.Add(new SentPacket(packet.ToArray(), discoveryUniqueBranch, request));

            return Task.FromResult(handler(request, discoveryUniqueBranch));
        }
    }

    /// <summary>Responders on one DMX line: several answering DISC_UNIQUE_BRANCH at once collide.</summary>
    private sealed class SimulatedLine(List<UId> devices)
    {
        private readonly HashSet<UId> muted = [];

        public List<UId> Devices => devices;

        public List<RdmPacket> Sent { get; } = [];

        public bool SawCollision { get; private set; }

        public int MutedCount => this.muted.Count;

        private static ulong Value(UId id) => ((ulong)id.ManufacturerId << 32) | id.DeviceId;

        public RdmTransportResult Handle(RdmPacket request, bool discoveryUniqueBranch)
        {
            Sent.Add(request);

            switch (request)
            {
                case DiscoveryUniqueBranch.Request branch:
                    Assert.IsTrue(discoveryUniqueBranch);
                    return UniqueBranch(branch.LowerBoundId, branch.UpperBoundId);

                case DiscoveryMute.Request:
                    var device = devices.FirstOrDefault(d => d.Equals(request.Header.DestinationId));
                    if (device == null)
                        return RdmTransportResult.NoReply;

                    this.muted.Add(device);
                    var reply = new DiscoveryMute.Reply();
                    reply.Header.SourceId = device;
                    reply.Header.DestinationId = request.Header.SourceId;
                    reply.Header.TransactionNumber = request.Header.TransactionNumber;
                    return RdmTransportResult.Reply(RdmPacket.WriteFullPacket(reply));

                case DiscoveryUnMute.Request:
                    Assert.AreEqual(UId.Broadcast, request.Header.DestinationId);
                    this.muted.Clear();
                    return RdmTransportResult.Sent;

                default:
                    Assert.Fail($"Unexpected {request.Header.ParameterId}");
                    return RdmTransportResult.NotSent();
            }
        }

        private RdmTransportResult UniqueBranch(UId lower, UId upper)
        {
            var answering = devices.Where(d => !this.muted.Contains(d) && Value(d) >= Value(lower) && Value(d) <= Value(upper)).ToList();
            if (answering.Count == 0)
                return RdmTransportResult.NoReply;

            // The line ORs-and-ANDs colliding signals; ORing the encodings is a fair stand-in
            var response = DiscoveryUniqueBranchResponse.Encode(answering[0]);
            foreach (var other in answering.Skip(1).Select(d => DiscoveryUniqueBranchResponse.Encode(d)))
            {
                SawCollision = true;
                for (int i = 0; i < response.Length; i++)
                    response[i] |= other[i];
            }

            return RdmTransportResult.Heard(response);
        }
    }
}
