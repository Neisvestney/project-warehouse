using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Domain;

public sealed record WarehousePrintSettings(
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int PreparationMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int ShiftStartOffsetMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int ShiftEndOffsetMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int BetweenRunsMinutes,
    [property: JsonRequired] [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int RemovalMinutes,
    [property: JsonRequired] bool AllowUnattendedPrinting,
    [param: Range(1, WarehousePrintSettings.MaximumOperators)] int OperatorCount = 1,
    [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int WalkMinutes = 5,
    [param: Range(0, WarehousePrintSettings.MaximumMinutes)] int ReserveMinutes = 15,
    [param: EnumDataType(typeof(PrintShiftProfile))] PrintShiftProfile DefaultProfile = PrintShiftProfile.Normal)
{
    public const int MaximumMinutes = 1440;
    public const int MaximumOperators = 100;

    public static WarehousePrintSettings Default(bool unattended) => new(10, 0, 0, 0, 5, unattended);
}
