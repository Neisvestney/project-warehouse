namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed class PrinterGCodeFile
{
    public Guid PrinterId { get; init; }
    public required string PrinterSerialNumber { get; init; }
    public required string Sha256 { get; init; }
    public long SizeBytes { get; init; }
    public DateTime? UploadedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}
