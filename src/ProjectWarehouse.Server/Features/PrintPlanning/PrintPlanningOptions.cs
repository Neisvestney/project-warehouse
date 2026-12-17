namespace ProjectWarehouse.Server.Features.PrintPlanning;

public sealed class PrintPlanningOptions
{
    public const string SectionName = "Features:PrintPlanning";

    public bool Enabled { get; init; }
    public string ReceiptTag { get; init; } = "3D-печать";
    public bool AllowUnattendedPrinting { get; init; }
    public long GCodeTransferBytesPerMinute { get; init; } = 12_000_000;
}
