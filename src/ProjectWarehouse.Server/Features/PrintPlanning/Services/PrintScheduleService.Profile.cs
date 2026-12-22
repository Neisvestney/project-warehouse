using System.Security.Cryptography;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private sealed record ProfileChange(DateOnly Date, PrintShiftProfile? Profile, string? Token, Guid? AuthorId,
        DateTime? Start, DateTime? End, bool StartVisit, bool Replan)
    {
        internal string Reason => Replan ? "Replan" : StartVisit ? "StartVisit" : "ShiftSettings";
        internal bool Invalid { get; set; }
        internal bool OpeningEarly { get; set; }
        internal string? PreviousJson { get; set; }
        internal PrintShiftProfilePreview? Preview { get; set; }
    }

    public async Task<(PrintShiftProfilePreview? Value, AppProblemDetails? Error)> PreviewShiftProfileAsync(
        Guid warehouseId, DateOnly date, PreviewPrintShiftProfileRequest request, CancellationToken ct)
    {
        var change = new ProfileChange(date, request.Profile, null, null, request.Start, request.End,
            request.StartVisit, request.Replan);
        await TryConfigureAsync(warehouseId, change, ct);
        if (change.Invalid)
            return (null, InvalidSlot());
        return change.Preview is null ? (null, Changed()) : (change.Preview, null);
    }

    public async Task<AppProblemDetails?> ApplyShiftProfileAsync(Guid warehouseId, DateOnly date,
        ApplyPrintShiftProfileRequest request, Guid? authorId, CancellationToken ct)
    {
        var change = new ProfileChange(date, request.Profile, request.Token, authorId, request.Start, request.End,
            request.StartVisit, request.Replan);
        var updated = await TryConfigureAsync(warehouseId, change, ct);
        if (change.Invalid)
            return InvalidSlot();
        if (updated is null)
            return Changed();
        autoPlanState.Update(warehouseId, updated);
        return null;
    }

    private async Task<PrintAutoPlanState.Entry?> TryConfigureAsync(Guid warehouseId, ProfileChange change,
        CancellationToken ct)
    {
        try
        {
            return await CalculateAutoPlanAsync(warehouseId, autoPlanState.Read(warehouseId), change, ct);
        }
        catch (PrintVisitSnapshotException)
        {
            change.Invalid = true;
            return null;
        }
    }

    private static string ProfileToken(ScheduleSource source, string signature, ProfileChange change,
        PrintVisitAssignments proposed) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.WarehouseId, source.AsOf, source.PlanVersions, source.Assignments, signature,
            change.Start, change.End, change.StartVisit, change.Replan, change.PreviousJson,
            change.Date, change.Profile, proposed.Metrics, proposed.Pickup, proposed.ManualPickups,
            Visits = proposed.Visits.Select(v => new
            {
                v.NotifyAt, v.ArrivalAt, v.ServiceEnd, v.BeforeBreak,
                Cycles = v.Cycles.Select(c => c with { Job = c.Job with { RunId = null } })
            })
        })));
}
