using System.Buffers.Binary;
using System.Text;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal static class FlashForgeDiscovery
{
    internal const int Adventurer5MProductId = 0x0023;

    internal static DiscoveredPrinter? Read(GatewayDatagram datagram)
    {
        if (datagram.Port != 48899 || datagram.Payload.Length < 276 || !GatewayProtocol.IsPrivateIpv4(datagram.Ip) ||
            BinaryPrimitives.ReadUInt16BigEndian(datagram.Payload.AsSpan(0x88, 2)) != Adventurer5MProductId)
            return null;

        var serial = datagram.Payload.AsSpan(0x92, 128);
        var terminator = serial.IndexOf((byte)0);
        if (terminator >= 0)
            serial = serial[..terminator];
        if (serial.IsEmpty)
            return null;
        foreach (var character in serial)
            if (character is < 0x21 or > 0x7e)
                return null;

        return new(datagram.Ip, Encoding.ASCII.GetString(serial), null, null);
    }
}
