using System.Security.Cryptography;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private sealed record ProfileChange(DateOnly Date, PrintShiftProfile? Profile, string? Token, Guid? AuthorId)
    {
        internal PrintShiftProfilePreview? Preview { get; set; }
    }

    public async Task<(PrintShiftProfilePreview? Value, AppProblemDetails? Error)> PreviewShiftProfileAsync(
        Guid warehouseId, DateOnly date, PreviewPrintShiftProfileRequest request, CancellationToken ct)
    {
        var change = new ProfileChange(date, request.Profile, null, null);
        await CalculateAutoPlanAsync(warehouseId, autoPlanState.Read(warehouseId), change, ct);
        return change.Preview is null ? (null, Changed()) : (change.Preview, null);
    }

    public async Task<AppProblemDetails?> ApplyShiftProfileAsync(Guid warehouseId, DateOnly date,
        ApplyPrintShiftProfileRequest request, Guid? authorId, CancellationToken ct)
    {
        var change = new ProfileChange(date, request.Profile, request.Token, authorId);
        var updated = await CalculateAutoPlanAsync(warehouseId, autoPlanState.Read(warehouseId), change, ct);
        if (updated is null)
            return Changed();
        autoPlanState.Update(warehouseId, updated);
        return null;
    }

    private static string ProfileToken(ScheduleSource source, string signature, ProfileChange change,
        PrintVisitAssignments proposed) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.WarehouseId, source.AsOf, source.PlanVersions, source.Assignments, signature,
            change.Date, change.Profile, proposed.Metrics, proposed.Pickup, proposed.ManualPickups,
            Visits = proposed.Visits.Select(v => new
            {
                v.NotifyAt, v.ArrivalAt, v.ServiceEnd, v.BeforeBreak,
                Cycles = v.Cycles.Select(c => c with { Job = c.Job with { RunId = null } })
            })
        })));
}
