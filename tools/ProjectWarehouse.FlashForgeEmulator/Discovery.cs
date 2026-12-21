using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

internal sealed class Discovery(IReadOnlyDictionary<IPAddress, Printer> printers, ILogger<Discovery> logger)
    : BackgroundService
{
    private const int Port = 48899;
    private const int PacketLength = 276;

    private sealed record Responder(Socket Socket, IPAddress Address, int Interface, IPAddress? Broadcast, byte[] Packet);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = Bind(IPAddress.Any);
        var clients = new List<Responder>();
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Select(adapter => adapter.GetIPProperties())
                .SelectMany(properties => properties.UnicastAddresses
                    .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(address => (Address: address, Interface: properties.GetIPv4Properties().Index)))
                .ToLookup(entry => entry.Address.Address);
            foreach (var (address, printer) in printers)
            {
                var (alias, interfaceIndex) = interfaces[address].FirstOrDefault();
                clients.Add(new(Bind(address), address, interfaceIndex, BroadcastAddress(alias), CreatePacket(printer.Options)));
            }

            var receivers = clients.Select(client => ReceiveAsync(client.Socket, [client], false, stoppingToken));
            await Task.WhenAll(receivers.Append(ReceiveAsync(listener, clients, true, stoppingToken)));
        }
        finally
        {
            foreach (var client in clients)
                client.Socket.Dispose();
        }
    }

    private static Socket Bind(IPAddress address)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(new IPEndPoint(address, Port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ReceiveAsync(Socket listener, IReadOnlyList<Responder> replies, bool receivesBroadcast,
        CancellationToken ct)
    {
        var buffer = new byte[ushort.MaxValue];
        var sender = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult received;
            try
            {
                received = await listener.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, sender, ct);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }

            if (received.ReceivedBytes != 1 || buffer[0] != 0)
                continue;

            var destination = received.PacketInformation.Address;
            var directed = replies.FirstOrDefault(reply => reply.Address.Equals(destination));
            if (directed is not null)
            {
                await ReplyAsync(directed, received.RemoteEndPoint, ct);
                continue;
            }

            if (receivesBroadcast)
                foreach (var reply in replies)
                    if (reply.Interface == received.PacketInformation.Interface &&
                        (destination.Equals(IPAddress.Broadcast) || destination.Equals(reply.Broadcast)))
                        await ReplyAsync(reply, received.RemoteEndPoint, ct);
        }
    }

    private async Task ReplyAsync(Responder responder, EndPoint destination, CancellationToken ct)
    {
        try
        {
            await responder.Socket.SendToAsync(responder.Packet, SocketFlags.None, destination, ct);
        }
        catch (SocketException error)
        {
            logger.LogWarning(error, "Discovery reply from {Source} to {Destination} failed", responder.Address, destination);
        }
    }

    private static IPAddress? BroadcastAddress(UnicastIPAddressInformation? address)
    {
        if (address is null || address.PrefixLength >= 31 || IPAddress.IsLoopback(address.Address))
            return null;

        var ip = BinaryPrimitives.ReadUInt32BigEndian(address.Address.GetAddressBytes());
        var mask = BinaryPrimitives.ReadUInt32BigEndian(address.IPv4Mask.GetAddressBytes());
        Span<byte> broadcast = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(broadcast, ip | ~mask);
        return new IPAddress(broadcast);
    }

    private static byte[] CreatePacket(PrinterOptions options)
    {
        var packet = new byte[PacketLength];
        Encoding.UTF8.GetBytes(options.Name, packet.AsSpan(0, 128));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x84), 8899);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x86), 0x2b71);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x88), 0x23);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x8c), 0x5a02);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0x8e), 8898);
        Encoding.ASCII.GetBytes(options.SerialNumber, packet.AsSpan(0x92, 128));
        return packet;
    }
}
