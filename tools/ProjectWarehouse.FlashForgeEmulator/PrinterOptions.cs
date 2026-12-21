using System.Net;
using System.Net.Sockets;

internal sealed record PrinterOptions
{
    public string Ip { get; init; } = "127.0.0.1";
    public string SerialNumber { get; init; } = "SNADVA5MEMU001";
    public string CheckCode { get; init; } = "12345678";
    public string Name { get; init; } = "Adventurer 5M Emulator";
    public int PreparationSeconds { get; init; } = 3;
    public int PrintSeconds { get; init; } = 60;
    public int ResponseDelayMs { get; init; }
    public int UploadBytesPerSecond { get; init; }
    public int FailUploadAttempts { get; init; }
    public int DropStartResponses { get; init; }
    public double? ErrorAtProgress { get; init; }

    public IPAddress Validate()
    {
        if (!IPAddress.TryParse(Ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) ||
            string.IsNullOrWhiteSpace(Name) || System.Text.Encoding.UTF8.GetByteCount(Name) > 127 ||
            string.IsNullOrEmpty(SerialNumber) || SerialNumber.Length > 127 ||
            SerialNumber.Any(character => character is < '!' or > '~') || string.IsNullOrWhiteSpace(CheckCode) ||
            PreparationSeconds < 0 || PrintSeconds <= 0 || ResponseDelayMs < 0 || UploadBytesPerSecond < 0 ||
            FailUploadAttempts < 0 || DropStartResponses < 0 ||
            ErrorAtProgress is { } progress && !(progress is >= 0 and < 1))
            throw new InvalidOperationException($"Invalid emulator printer configuration for IP '{Ip}'.");

        return address;
    }
}

internal sealed record EmulatorOptions(PrinterOptions[] Printers);
