using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Models;

public sealed record PreviewPrintShiftProfileRequest(
    [property: JsonRequired] [param: EnumDataType(typeof(PrintShiftProfile))] PrintShiftProfile? Profile,
    DateTime? Start = null, DateTime? End = null, bool StartVisit = false, bool Replan = false);

public sealed record ApplyPrintShiftProfileRequest(
    [property: JsonRequired] [param: EnumDataType(typeof(PrintShiftProfile))] PrintShiftProfile? Profile,
    [param: Required] string Token, DateTime? Start = null, DateTime? End = null, bool StartVisit = false, bool Replan = false);

public sealed record PrintShiftProfilePreview(string Token, PrintShiftPlanSummary Plan, int ReserveMinutes,
    PrintShiftPlanSummary? Current);
