using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal static class GatewayProtocol
{
    public const string Subprotocol = "warehouse-gateway.v1";
    public const int ChunkSize = 4096;
    public const int MaxReplySize = 64 * 1024;
    public const int MaxHttpResponseBodySize = 32 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static bool IsCanonicalIpv4(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            ip.ToString() != value)
            return false;

        address = ip;
        return true;
    }

    public static bool IsPrivateIpv4(string value)
    {
        if (!IsCanonicalIpv4(value, out var address))
            return false;

        return address.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];
    }
}

internal abstract record GatewayCommand(Guid RequestId, int TimeoutMs, string Type)
{
    [JsonPropertyName("traceparent")]
    public string? TraceParent { get; init; }
}

internal sealed record GatewayHttpCommand(
    Guid RequestId, int TimeoutMs, string Ip, int Port, string Method, string Path,
    Dictionary<string, string> Headers, long BodyLength)
    : GatewayCommand(RequestId, TimeoutMs, "http.request")
{
    public string? BodySha256 { get; init; }
    [JsonIgnore]
    public string? PrinterSerial { get; init; }
}

internal sealed record GatewayDiscoveryCommand(
    Guid RequestId, int TimeoutMs, int Port, byte[] Payload, int WaitMs)
    : GatewayCommand(RequestId, TimeoutMs, "udp.discover");

internal sealed record GatewayReply(
    Guid RequestId, string Type, int? StatusCode, Dictionary<string, string>? Headers,
    byte[]? Body, GatewayDatagram[]? Datagrams, string? Code)
{
    public bool IsValidFor(GatewayCommand command) =>
        RequestId == command.RequestId && (Type switch
        {
            "error" => Code is { Length: > 0 and <= 64 } &&
                Code.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'),
            "http.result" => command is GatewayHttpCommand && StatusCode is >= 200 and <= 599 &&
                Headers is { Count: <= 32 } && Headers.All(header =>
                    header.Key.Length is > 0 and <= 128 && header.Value is { Length: <= 1024 }) &&
                Body is { Length: <= GatewayProtocol.MaxHttpResponseBodySize },
            "udp.result" => command is GatewayDiscoveryCommand && Datagrams is { Length: <= 32 } &&
                Datagrams.All(datagram => datagram is { Port: >= 1 and <= 65535, Payload.Length: <= 1024 } &&
                    GatewayProtocol.IsCanonicalIpv4(datagram.Ip, out _)),
            _ => false,
        });
}
