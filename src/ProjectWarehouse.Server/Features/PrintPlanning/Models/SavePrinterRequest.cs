using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed class SavePrinterRequest
{
    [JsonRequired]
    public Guid WarehouseId { get; init; }

    [Required, JsonRequired, MaxLength(Printer.NameMaxLength)]
    public string Name { get; init; } = null!;

    [EnumDataType(typeof(PrinterType))]
    public PrinterType? Type { get; init; }

    [MaxLength(Printer.ModelMaxLength)]
    public string? Model { get; init; }

    [JsonRequired]
    public bool IsActive { get; init; }

    [Range(0, WarehousePrintSettings.MaximumMinutes)]
    public int? PreparationMinutes { get; init; }
}
