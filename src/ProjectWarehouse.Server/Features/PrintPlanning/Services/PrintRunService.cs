using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintRunService(ApplicationDbContext db, IEntityLockService locks) : IPrintRunService
{
    public async Task<AppProblemDetails?> AssignAsync(
        PrintRun run, Guid printerId, Guid versionId, CancellationToken ct)
    {
        if (run.StartedAt is not null || run.Outcome is not null)
            return InvalidState("Only a pending print run can be reassigned.");
        if (run.PlannedStartAt is not null && (run.PrinterId != printerId || run.PlateVersionId != versionId))
            return AppProblems.Conflict(ErrorCode.PrintScheduleSlotUnavailable,
                "Clear the accepted schedule slot before changing the print assignment.");

        if (await CheckAssignmentAsync(run.WarehouseId, printerId, versionId,
                requireActiveVersion: run.PlateVersionId != versionId, ct) is { } error)
            return error;

        if (run.PlateVersionId != Guid.Empty && run.PlateVersionId != versionId &&
            !await db.PrintPlateVersions.AnyAsync(version => version.Id == versionId &&
                db.PrintPlateVersions.Any(current => current.Id == run.PlateVersionId &&
                    current.PlateId == version.PlateId), ct))
            return AppProblems.UnprocessableEntity("plateVersionId", ErrorCode.ValidationError,
                "Choose a version of the same print plate.");

        if (run.PrinterId != printerId || run.PlateVersionId != versionId)
        {
            run.PlannedStartAt = null;
            run.IsSchedulePinned = false;
            run.ScheduleUpdatedAt = null;
            run.RemoteStartError = null;
        }
        run.PrinterId = printerId;
        run.PlateVersionId = versionId;
        return null;
    }

    public async Task<AppProblemDetails?> StartAsync(PrintRun run, StartPrintRunRequest request, CancellationToken ct)
    {
        if (CheckExpectedAssignment(request, run.PrinterId, run.PlateVersionId) is { } changed)
            return changed;
        if (run.Outcome is not null)
            return InvalidState("A finished or canceled print run cannot be started.");
        if (run.StartedAt is not null)
            return InvalidState("The print run has already been started.");

        if (await CheckAssignmentAsync(run.WarehouseId, run.PrinterId, run.PlateVersionId,
                requireActiveVersion: false, ct) is { } error)
            return error;

        if (await db.PrintRuns.AnyAsync(other => other.PrinterId == run.PrinterId &&
                other.StartedAt != null && other.BedReleasedAt == null, ct))
            return AppProblems.Conflict(ErrorCode.PrintPrinterBedOccupied, "The printer bed is still occupied.");

        run.StartedAt = DateTime.UtcNow;
        run.OperatorStartedAt = run.StartedAt;
        run.RemoteStartError = null;
        return null;
    }

    public async Task<AppProblemDetails?> SetOutcomeAsync(PrintRun run, PrintRunOutcome outcome, CancellationToken ct)
    {
        if (!Enum.IsDefined(outcome))
            return AppProblems.UnprocessableEntity("outcome", ErrorCode.InvalidFormat, "Unknown print run outcome.");
        if (run.Outcome == outcome)
            return null;
        if (run.Outcome is not null ||
            ((run.StartedAt is null || run.RemoteStartPending) && outcome != PrintRunOutcome.Canceled))
            return InvalidState("This outcome is not available in the current state.");

        if (run.StartedAt is not null)
            await locks.LockAsync<Printer>(run.PrinterId, ct);
        if (run.RemoteStartPending)
        {
            run.RemoteStartPending = false;
            run.StartedAt = null;
            run.RemoteFileName = null;
        }
        run.Outcome = outcome;
        run.EndedAt = DateTime.UtcNow;
        run.RemoteStartUnconfirmed = false;
        run.RemoteNeedsReview = false;
        run.RemotePrinterError = false;
        run.RemoteStartError = null;
        return null;
    }

    public async Task<AppProblemDetails?> ReleaseBedAsync(PrintRun run, CancellationToken ct)
    {
        if (run.StartedAt is null || run.Outcome is null)
            return InvalidState("Record the outcome of an active run before freeing the bed.");
        if (run.BedReleasedAt is not null)
            return null;

        await locks.LockAsync<Printer>(run.PrinterId, ct);
        run.BedReleasedAt = DateTime.UtcNow;
        return null;
    }

    private async Task<AppProblemDetails?> CheckAssignmentAsync(
        Guid warehouseId, Guid printerId, Guid versionId, bool requireActiveVersion, CancellationToken ct)
    {
        await locks.LockAsync<Printer>(printerId, ct);
        if (!await db.PrintPrinters.AnyAsync(
                printer => printer.Id == printerId && printer.WarehouseId == warehouseId && printer.IsActive, ct))
            return AppProblems.UnprocessableEntity("printerId", ErrorCode.PrintPrinterUnavailable,
                "Choose an active printer from the warehouse of the print run.");

        var versions = db.PrintPlateVersions.Where(version => version.Id == versionId);
        if (requireActiveVersion)
        {
            await locks.LockAsync<Warehouse>(warehouseId, ct);
            if (await versions.Select(version => (Guid?)version.PlateId).SingleOrDefaultAsync(ct) is { } plateId)
                await locks.LockAsync<PrintPlate>(plateId, ct);
        }

        var version = await versions
            .Select(version => new
            {
                version.PublishedAt,
                version.RetiredAt,
                version.Plate.IsDisabled,
                Compatible = version.AnyPrinter ||
                    version.CompatiblePrinters.Any(compatibility => compatibility.PrinterId == printerId),
            }).FirstOrDefaultAsync(ct);

        if (version?.PublishedAt is null)
            return AppProblems.UnprocessableEntity("plateVersionId", ErrorCode.PrintPlateVersionNotPublished,
                "Choose a published print plate version.");
        if (requireActiveVersion && (version.RetiredAt is not null || version.IsDisabled))
            return AppProblems.UnprocessableEntity("plateVersionId", ErrorCode.PrintPlateVersionRetired,
                "Choose the active version of this print plate.");

        return version.Compatible ? null : AppProblems.UnprocessableEntity(
            "plateVersionId", ErrorCode.PrintPrinterIncompatible, "This version is incompatible with the printer.");
    }

    internal static AppProblemDetails? CheckExpectedAssignment(
        StartPrintRunRequest request, Guid printerId, Guid plateVersionId) =>
        request.ExpectedPrinterId == printerId && request.ExpectedPlateVersionId == plateVersionId
            ? null
            : AppProblems.Conflict(ErrorCode.PrintRunAssignmentChanged, "The printer or plate version has changed.");

    private static AppProblemDetails InvalidState(string message) =>
        AppProblems.Conflict(ErrorCode.PrintRunInvalidState, message);
}
