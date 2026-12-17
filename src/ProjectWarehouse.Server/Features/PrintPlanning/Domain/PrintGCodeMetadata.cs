namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public sealed record PrintGCodeMetadata(
    int? EstimatedPrintSeconds,
    string? FilamentType,
    decimal? FilamentWeightGrams,
    int? LayerCount,
    decimal? LayerHeightMm,
    string? ProfileName,
    string? Slicer)
{
    internal int? EstimateMinutes() => EstimatedPrintSeconds is { } seconds ? (seconds + 59) / 60 : null;
}
