using System.Buffers.Binary;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class FlashForgeDiscoveryTests
{
    [Theory]
    [InlineData(276)]
    [InlineData(280)]
    public void FindsBaseAdventurer5MWithEitherPacketSize(int length)
    {
        var payload = new byte[length];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0x88, 2), 0x0023);
        "SNSAMPLE123"u8.CopyTo(payload.AsSpan(0x92));

        var device = FlashForgeDiscovery.Read(new("192.168.10.11", 48899, payload));

        Assert.NotNull(device);
        Assert.Equal("192.168.10.11", device.Ip);
        Assert.Equal("SNSAMPLE123", device.SerialNumber);
        Assert.Null(device.PrinterId);
    }

    [Fact]
    public void IgnoresIncompatibleDevicesAndIncompleteDatagrams()
    {
        var payload = new byte[280];
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(0x88, 2), 0x0024);
        "SNSAMPLE123"u8.CopyTo(payload.AsSpan(0x92));

        Assert.Null(FlashForgeDiscovery.Read(new("192.168.10.11", 48899, payload)));
        Assert.Null(FlashForgeDiscovery.Read(new("192.168.10.11", 48899, payload[..150])));
    }
}
