using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrinterStatusDto(
    Guid Id, PrinterConnectionStatus? Connection, DateTime? ObservedAt, bool PreviouslyObserved,
    string? Activity, string? FileName,
    bool MatchesWmsRun, bool BedOccupied, PrinterBedRunDto? WmsRun, bool GatewayUploading = false);

public sealed record PrinterBedRunDto(
    Guid Id, string PlateName, PrintRunStatus Status,
    bool TracksPrinterTelemetry, bool RemoteStartUnconfirmed, bool RemoteNeedsReview);

public enum PrinterConnectionStatus
{
    Unmanaged = 0,
    NotConfigured = 1,
    GatewayOffline = 2,
    PrinterUnavailable = 4,
    Online = 5,
}
