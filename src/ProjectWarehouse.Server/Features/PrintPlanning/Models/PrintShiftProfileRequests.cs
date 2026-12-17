using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PreviewPrintShiftProfileRequest(
    [property: JsonRequired] [param: EnumDataType(typeof(PrintShiftProfile))] PrintShiftProfile? Profile);

public sealed record ApplyPrintShiftProfileRequest(
    [property: JsonRequired] [param: EnumDataType(typeof(PrintShiftProfile))] PrintShiftProfile? Profile,
    [param: Required] string Token);

public sealed record PrintShiftProfilePreview(string Token, PrintShiftPlanSummary Plan, int ReserveMinutes);
