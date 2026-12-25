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
        PrintRun run, UpdatePrintRunAssignmentRequest request, CancellationToken ct, string? uploadedGCodeSha256 = null,
        PrintGCodeMetadata? metadata = null)
    {
        if (run.StartedAt is not null || run.Outcome is not null)
            return InvalidState("Only a pending print run can be reassigned.");
        if (run.AutoPlanShiftStartAt is not null)
            return InvalidState("Only a manual print run can be edited.");

        var (printerId, versionId, fileId, duration) =
            (request.PrinterId, request.PlateVersionId, request.GCodeFileId, request.DurationMinutes);
        if (request.ManualPriority is { } priority && !Enum.IsDefined(priority))
            return AppProblems.UnprocessableEntity("manualPriority", ErrorCode.InvalidFormat, "Unknown manual run priority.");
        if (versionId is null && duration is null)
            return AppProblems.UnprocessableEntity("durationMinutes", ErrorCode.Required,
                "Enter the estimated print duration.");
        if (versionId is not null && (fileId is not null || duration is not null))
            return AppProblems.UnprocessableEntity("plateVersionId", ErrorCode.ValidationError,
                "Use the plate version's file and duration for a library run.");
        if (fileId is not null && fileId != run.GCodeFileId && uploadedGCodeSha256 is null)
            return AppProblems.UnprocessableEntity("gCodeFileId", ErrorCode.ValidationError,
                "Upload a G-code file for this print run.");

        var changed = run.PrinterId != printerId || run.PlateVersionId != versionId ||
            run.GCodeFileId != fileId || run.CustomDurationMinutes != duration;
        if (run.IsSchedulePinned && changed)
            return AppProblems.Conflict(ErrorCode.PrintScheduleSlotUnavailable,
                "Remove the pin before changing the print assignment.");

        if (await CheckAssignmentAsync(run.WarehouseId, printerId, versionId,
                requireActiveVersion: run.PlateVersionId != versionId, ct) is { } error)
            return error;

        if (changed)
        {
            run.PlannedStartAt = null;
            run.PlannedReleaseAt = null;
            run.IsSchedulePinned = false;
            run.ScheduleUpdatedAt = null;
            run.RemoteStartError = null;
        }
        run.PrinterId = printerId;
        run.PlateVersionId = versionId;
        if (fileId != run.GCodeFileId)
            run.GCodeMetadata = metadata;
        run.GCodeFileId = fileId;
        run.GCodeSha256 = fileId is null ? null : uploadedGCodeSha256 ?? run.GCodeSha256;
        run.CustomDurationMinutes = duration;
        run.ManualPriority = request.ManualPriority ?? run.ManualPriority;
        return null;
    }

    public async Task<AppProblemDetails?> StartAsync(PrintRun run, StartPrintRunRequest request, CancellationToken ct)
    {
        if (CheckExpectedAssignment(request, run) is { } changed)
            return changed;
        if (run.Outcome is not null)
            return InvalidState("A finished or canceled print run cannot be started.");
        if (run.StartedAt is not null || request.ExpectedStartedAt is not null)
            return InvalidState("The print run has already been started.");

        if (await CheckAssignmentAsync(run.WarehouseId, run.PrinterId, run.PlateVersionId,
                requireActiveVersion: false, ct) is { } error)
            return error;

        var occupyingRunId = await db.PrintRuns
            .Where(other => other.PrinterId == run.PrinterId && other.StartedAt != null && other.BedReleasedAt == null)
            .Select(other => (Guid?)other.Id)
            .SingleOrDefaultAsync(ct);
        if (occupyingRunId is { } runId)
            return AppProblems.Root(StatusCodes.Status409Conflict, ErrorCode.PrintPrinterBedOccupied,
                "The printer bed is still occupied.", new Dictionary<string, object> { ["runId"] = runId });

        await db.PrintPrinters.Where(p => p.Id == run.PrinterId && p.ReadyUntil != null)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.ReadyUntil, (DateTime?)null), ct);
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
        if (outcome == PrintRunOutcome.Canceled && run.StartedAt is null && run.OperatorStartedAt is null &&
            run.AutoPlanShiftStartAt > DateTime.UtcNow)
            return InvalidState("Change the demand or production mix to remove a future auto-planned print run.");
        if (run.Outcome is not null ||
            ((run.StartedAt is null || run.RemoteStartPending) && outcome != PrintRunOutcome.Canceled))
            return InvalidState("This outcome is not available in the current state.");

        if (run.StartedAt is not null)
            await locks.LockAsync<Printer>(run.PrinterId, ct);
        if (run.RemoteStartPending)
        {
            run.RemoteStartPending = false;
            run.RemoteUploadPending = false;
            run.RemoteUploadAttempts = 0;
            run.RemoteUploadRetryAt = null;
            run.StartedAt = null;
            run.RemoteFileName = null;
        }
        run.Outcome = outcome;
        run.EndedAt = DateTime.UtcNow;
        run.RemoteStartUnconfirmed = false;
        run.RemoteUnavailableSince = null;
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
        if (run.PlateVersionId is null)
            run.InspectedAt = run.BedReleasedAt;
        return null;
    }

    private async Task<AppProblemDetails?> CheckAssignmentAsync(
        Guid warehouseId, Guid printerId, Guid? versionId, bool requireActiveVersion, CancellationToken ct)
    {
        await locks.LockAsync<Printer>(printerId, ct);
        if (!await db.PrintPrinters.AnyAsync(
                printer => printer.Id == printerId && printer.WarehouseId == warehouseId && printer.IsActive, ct))
            return AppProblems.UnprocessableEntity("printerId", ErrorCode.PrintPrinterUnavailable,
                "Choose an active printer from the warehouse of the print run.");

        if (versionId is null)
            return null;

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
        StartPrintRunRequest request, PrintRun run) =>
        request.ExpectedPrinterId == run.PrinterId && request.ExpectedPlateVersionId == run.PlateVersionId &&
            request.ExpectedGCodeFileId == run.GCodeFileId
            ? null
            : AppProblems.Conflict(ErrorCode.PrintRunAssignmentChanged, "The printer or print source has changed.");

    private static AppProblemDetails InvalidState(string message) =>
        AppProblems.Conflict(ErrorCode.PrintRunInvalidState, message);
}
