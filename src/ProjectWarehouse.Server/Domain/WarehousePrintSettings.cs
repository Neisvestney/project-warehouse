using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Domain;

public sealed record WarehousePrintSettings(
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int PreparationMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int ShiftStartOffsetMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int ShiftEndOffsetMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int BetweenRunsMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int RemovalMinutes,
    [property: JsonRequired] bool AllowUnattendedPrinting)
{
    public const int MaximumMinutes = 1440;

    public static WarehousePrintSettings Default(bool unattended) => new(10, 0, 0, 0, 5, unattended);
}
