# Haukcode.Rdm

A transport-independent ANSI E1.20 RDM (Remote Device Management) library for .NET (8.0+), with
no dependencies beyond the .NET runtime.

- Packet building and parsing for every PID in ANSI E1.20-2025, E1.37-1, E1.37-2, E1.37-7 and the
  RDM PIDs of E1.33, as typed classes (`DeviceInfo.Get` / `DeviceInfo.GetReply`, ...)
- Complete E1.20 packets (start code 0xCC through checksum) for DMX interfaces, and the RDM data
  form Art-Net carries
- `RdmController`: GET/SET with reply matching, NACK handling, ACK_TIMER / QUEUED_MESSAGE and
  ACK_OVERFLOW reassembly, and binary-search discovery (DISC_UNIQUE_BRANCH, DISC_MUTE,
  DISC_UN_MUTE)
- Runs over any transport that implements `IRdmTransport`: send one packet, return what came back

Art-Net support lives in [Haukcode.ArtNet](https://www.nuget.org/packages/Haukcode.ArtNet), which
builds on this package.

## Using it with your own transport

```csharp
using Haukcode.Rdm;
using Haukcode.Rdm.Packets.Product;

public class MyInterfaceTransport : IRdmTransport
{
    public async Task<RdmTransportResult> SendAsync(ReadOnlyMemory<byte> packet, bool discoveryUniqueBranch, CancellationToken cancellationToken)
    {
        // Send the complete packet (0xCC ... checksum) and report what happened:
        // RdmTransportResult.Reply(replyPacket), .NoReply, .Sent (broadcast),
        // .Heard(rawBytes) for DISC_UNIQUE_BRANCH, or .NotSent(reason)
    }
}

var controller = new RdmController(new MyInterfaceTransport(), sourceId: new UId(0x7FF0, 0x00000001));

IReadOnlyList<UId> devices = await controller.DiscoverAsync();

foreach (var device in devices)
{
    var info = await controller.GetAsync<DeviceInfo.GetReply>(new DeviceInfo.Get(), device);
    var label = await controller.GetAsync<DeviceLabel.GetReply>(new DeviceLabel.Get(), device);
    Console.WriteLine($"{device}: {label.Label}, footprint {info.DmxFootprint}");
}
```

## License

MIT. Source and issues: https://github.com/HakanL/Haukcode.ArtNet
