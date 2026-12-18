using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PrinterReadinessDto(Guid PrinterId, string PrinterName, DateTime? ReadyUntil,
    bool CanConfirm, bool CanRevoke);

public sealed record SetPrinterReadinessRequest([property: JsonRequired] Guid WarehouseId,
    [property: JsonRequired] [MinLength(1), MaxLength(200)] Guid[] PrinterIds, [property: JsonRequired] bool Ready);

public sealed record PrinterReadinessResult(Guid PrinterId, bool Success, string? Error);
