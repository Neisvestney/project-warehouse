using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgeRunService(
    ApplicationDbContext db,
    IEntityLockService locks,
    IPrintRunService runs,
    IFileStorage files,
    WarehouseGatewayCommands gateway,
    FlashForgeCredentials credentialsStore,
    IChangeLogService<PrintRunDto> changeLog,
    ILogger<FlashForgeRunService> logger) : IFlashForgeRunService
{
    private static readonly TimeSpan DispatchGrace = TimeSpan.FromSeconds(30);

    public async Task<(PrintRunDto? Run, AppProblemDetails? Error)> StartAsync(
        Guid id, StartPrintRunRequest request, CancellationToken ct)
    {
        var target = await LoadAsync(id, ct);
        if (target is null)
            return (null, AppProblems.NotFound(ErrorCode.PrintRunNotFound, "Print run not found."));
        if (PrintRunService.CheckExpectedAssignment(request, target.PrinterId, target.PlateVersionId) is { } changed)
            return (null, changed);
        if (target.Outcome is not null)
            return (null, InvalidState("The print run already has an outcome."));
        if (target.StartedAt is not null)
            return target.RemoteFileName is null
                ? (null, InvalidState("The print run has already been started manually."))
                : (await SnapshotAsync(id, ct), null);
        if (!target.Printer.IsActive || target.Printer.WarehouseId != target.WarehouseId)
            return (null, InvalidState("The printer needs to be active in the warehouse of the print run."));
        if (GetCredentials(target.Printer) is not { } credentials)
            return (null, InvalidState("The printer needs a valid connection before remote start."));
        if (await db.PrintRuns.AnyAsync(run => run.PrinterId == target.PrinterId &&
                run.StartedAt != null && run.BedReleasedAt == null, ct))
            return (null, AppProblems.Conflict(ErrorCode.PrintPrinterBedOccupied, "The printer bed is still occupied."));

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["PrintRunId"] = id, ["PrinterId"] = target.PrinterId,
        });

        var fileName = $"pw-{target.Sha256}.gcode";
        if (await CheckReadyAsync(target, credentials, ct) is { } problem)
            return (null, problem);

        var hadFile = await db.PrintRuns.AnyAsync(run => run.PrinterId == target.PrinterId &&
            run.RemoteFileName == fileName && !run.RemoteStartUnconfirmed, ct);
        if (!hadFile)
        {
            if (await UploadAsync(target, credentials, fileName, ct) is { } uploadError)
                return (null, uploadError);
            if (await CheckReadyAsync(target, credentials, ct) is { } readyError)
                return (null, readyError);
        }

        var (reservationAt, reserveError) = await db.Database.ExecuteInTransactionAsync<(DateTime?, AppProblemDetails?)>("print.forge.reserve", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            await locks.LockAsync<Printer>(target.PrinterId, ct);
            var run = await db.PrintRuns.FindAsync([id], ct);
            if (run is null)
                return (null, AppProblems.NotFound(ErrorCode.PrintRunNotFound, "Print run not found."));
            if (PrintRunService.CheckExpectedAssignment(request, run.PrinterId, run.PlateVersionId) is { } assignmentError)
                return (null, assignmentError);
            if (run.StartedAt is not null)
                return (null, run.RemoteFileName is null ? InvalidState("The print run was started manually.") : null);
            if (!await db.PrintPrinters.AnyAsync(printer => printer.Id == target.PrinterId &&
                    printer.GatewayId == target.Printer.GatewayId && printer.Ip == target.Printer.Ip &&
                    printer.SerialNumber == target.Printer.SerialNumber &&
                    printer.ProtectedCheckCode == target.Printer.ProtectedCheckCode, ct))
                return (null, InvalidState("The printer connection changed during preparation."));

            var before = await SnapshotAsync(id, ct);
            if (await runs.StartAsync(run, request, ct) is { } error)
                return (null, error);

            run.RemoteFileName = fileName;
            run.RemoteStartUnconfirmed = true;
            var reserved = await SaveAsync(run, before, "flashforge.start_requested", ct);
            return (reserved?.StartedAt, null);
        }, ct);

        if (reserveError is not null)
            return (null, reserveError);
        if (reservationAt is null)
            return (await SnapshotAsync(id, ct), null);

        return await db.Database.ExecuteInTransactionAsync("print.forge.dispatch", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            var run = (await db.PrintRuns.FindAsync([id], ct))!;
            await db.Entry(run).ReloadAsync(ct);
            if (run.Outcome is not null || run.StartedAt != reservationAt || !run.RemoteStartUnconfirmed ||
                run.RemoteNeedsReview)
                return (await SnapshotAsync(id, ct), (AppProblemDetails?)null);

            await locks.LockAsync<Printer>(target.PrinterId, ct);
            var before = await SnapshotAsync(id, ct);
            var currentPrinter = await db.PrintPrinters.AsNoTracking().SingleAsync(printer => printer.Id == target.PrinterId, ct);
            var (ack, error) = GetCredentials(currentPrinter) is { } currentCredentials
                ? await DispatchAsync(target with { Printer = currentPrinter }, currentCredentials, fileName, hadFile, ct)
                : ((bool?)false, InvalidState("The printer needs a valid connection before remote start."));
            if (ack is null && error is null)
                return (before, null);

            run.RemoteStartUnconfirmed = false;
            if (error is not null)
            {
                run.StartedAt = null;
                run.RemoteFileName = null;
            }
            var saved = await SaveAsync(run, before, error is null ? "flashforge.start_confirmed" : "flashforge.start_rejected", ct);
            return (error is null ? saved : null, error);
        }, ct);
    }

    public async Task<AppProblemDetails?> ConfirmNotStartedAsync(PrintRun run, DateTime expectedStartedAt,
        CancellationToken ct)
    {
        if (run.StartedAt != expectedStartedAt || run.Outcome is not null || !run.RemoteNeedsReview ||
            run.RemoteFileName is null || run.ObservedPrintingAt is not null)
            return InvalidState("This start attempt cannot be returned to the queue.");

        await locks.LockAsync<Printer>(run.PrinterId, ct);
        var target = await LoadAsync(run.Id, ct);
        if (target is null || GetCredentials(target.Printer) is not { } credentials)
            return InvalidState("The printer needs a valid connection to verify that it is ready.");
        if (await CheckReadyAsync(target, credentials, ct) is { } problem)
            return problem;

        run.StartedAt = null;
        run.RemoteFileName = null;
        run.RemoteStartUnconfirmed = false;
        run.RemoteNeedsReview = false;
        run.RemotePrinterError = false;
        run.PlannedStartAt = null;
        run.IsSchedulePinned = false;
        run.ScheduleUpdatedAt = null;
        return null;
    }

    public Task PollAsync(Guid id, CancellationToken ct) =>
        db.Database.ExecuteInTransactionAsync("print.forge.reconcile", () => ReconcileAsync(id, ct), ct);

    private async Task ReconcileAsync(Guid id, CancellationToken ct)
    {
        await locks.LockAsync<PrintRun>(id, ct);
        var target = await LoadAsync(id, ct);
        if (target is not { StartedAt: { } started, RemoteFileName: { } fileName, Outcome: null })
            return;

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["PrintRunId"] = id, ["PrinterId"] = target.PrinterId,
        });
        FlashForgeDetail? detail = null;
        if (GetCredentials(target.Printer) is { } credentials)
        {
            var (response, _) = await gateway.GetPrinterDetailsAsync(target.WarehouseId, target.Printer.GatewayId!.Value,
                credentials, ct);
            if (FlashForgeResponse.Read(response) is { Code: 0 } result)
                detail = result.Detail;
        }
        var now = DateTime.UtcNow;
        var status = string.Equals(detail?.PrintFileName, fileName, StringComparison.Ordinal) ? detail?.Status : null;
        var active = status is "printing" or "pausing" or "pause" or "canceling";
        var printerError = status is "error";
        var terminal = status switch
        {
            "completed" => PrintRunOutcome.Completed,
            "cancel" => PrintRunOutcome.Canceled,
            _ => (PrintRunOutcome?)null,
        };
        var acknowledged = active || terminal is not null;
        var reviewAfterGrace = !acknowledged && now - started >= DispatchGrace;
        var sawFirstLayer = (active || printerError) && detail is not null &&
            (detail.PrintLayer > 0 || detail.PrintDuration > 0);
        if (!acknowledged && !printerError && !reviewAfterGrace)
            return;

        var run = (await db.PrintRuns.FindAsync([id], ct))!;
        var hasPrinterError = printerError || run.RemotePrinterError && status != "printing" && terminal is null;
        var review = hasPrinterError || reviewAfterGrace;
        if (terminal is null && (!active || !run.RemoteStartUnconfirmed) &&
            review == run.RemoteNeedsReview && hasPrinterError == run.RemotePrinterError &&
            (!sawFirstLayer || run.ObservedPrintingAt is not null))
            return;

        await locks.LockAsync<Printer>(target.PrinterId, ct);
        if (!await db.PrintPrinters.AnyAsync(printer => printer.Id == target.PrinterId &&
                printer.GatewayId == target.Printer.GatewayId && printer.Ip == target.Printer.Ip, ct))
            return;

        var before = await SnapshotAsync(id, ct);
        if (acknowledged)
            run.RemoteStartUnconfirmed = false;
        run.RemoteNeedsReview = review;
        run.RemotePrinterError = hasPrinterError;
        if (sawFirstLayer && run.ObservedPrintingAt is null)
        {
            var elapsed = Math.Clamp(detail!.PrintDuration, 0, Math.Max(0, (now - started).TotalSeconds));
            run.ObservedPrintingAt = now.AddSeconds(-elapsed);
        }
        if (terminal is { } outcome)
            await runs.SetOutcomeAsync(run, outcome, ct);

        await SaveAsync(run, before, "flashforge.telemetry", ct);
        logger.LogInformation("FlashForge run {PrintRunId} reconciled with {PrinterState}, review required: {NeedsReview}",
            id, detail?.Status, run.RemoteNeedsReview);
    }

    private async Task<(bool? Acknowledged, AppProblemDetails? Error)> DispatchAsync(
        Target target, GatewayPrinterRequest credentials, string fileName, bool hadFile, CancellationToken ct)
    {
        var id = target.Printer.GatewayId!.Value;
        var (result, gatewayError) = await gateway.StartPrintAsync(target.WarehouseId, id, credentials, fileName, ct);
        var code = FlashForgeResponse.Read(result)?.Code;
        if (code == 3 && hadFile)
        {
            if (await UploadAsync(target, credentials, fileName, ct) is { } uploadError)
                return (false, uploadError);
            if (await CheckReadyAsync(target, credentials, ct) is { } readyError)
                return (false, readyError);

            (result, gatewayError) = await gateway.StartPrintAsync(target.WarehouseId, id, credentials, fileName, ct);
            code = FlashForgeResponse.Read(result)?.Code;
        }

        if (gatewayError?.Status is StatusCodes.Status409Conflict or StatusCodes.Status503ServiceUnavailable)
            return (false, gatewayError);

        return code switch
        {
            null => (null, null),
            0 => (true, null),
            2 => (false, AppProblems.Conflict(ErrorCode.PrintPrinterBedOccupied, "The printer reports that it is busy.")),
            _ => (false, PrinterError("The printer rejected the start command.", code)),
        };
    }

    private async Task<AppProblemDetails?> CheckReadyAsync(Target target, GatewayPrinterRequest credentials, CancellationToken ct)
    {
        var (result, error) = await gateway.GetPrinterDetailsAsync(target.WarehouseId, target.Printer.GatewayId!.Value,
            credentials, ct);
        if (error is not null)
            return error;

        var response = FlashForgeResponse.Read(result);
        return response switch
        {
            { Code: 0, Detail.Status: "ready" } => null,
            { Code: 0, Detail.Status: not null } => AppProblems.Conflict(ErrorCode.PrintPrinterBedOccupied,
                "The printer must report ready before a remote start."),
            _ => PrinterError("The printer did not return valid status details.", response?.Code),
        };
    }

    private async Task<AppProblemDetails?> UploadAsync(
        Target target, GatewayPrinterRequest credentials, string fileName, CancellationToken ct)
    {
        if (target.FileBytes is <= 0 or > WarehouseGatewayCommands.MaxFileSize)
            return AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTooLarge,
                "The printer accepts G-code up to 32 MiB.");
        await using var stream = await files.OpenReadAsync(target.StorageKey, ct);
        if (stream is null)
            return AppProblems.NotFound(ErrorCode.DataFileNotFound, "The G-code file could not be read.");

        var (result, error) = await gateway.UploadAsync(target.WarehouseId, target.Printer.GatewayId!.Value,
            credentials, fileName, target.FileBytes, () => stream, ct);
        var code = FlashForgeResponse.Read(result)?.Code;
        return error ?? (code == 0 ? null : PrinterError("The printer rejected the G-code upload.", code));
    }

    private async Task<PrintRunDto?> SaveAsync(PrintRun run, PrintRunDto? before, string action, CancellationToken ct)
    {
        await locks.LockAsync<Warehouse>(run.WarehouseId, ct);
        await db.SaveChangesAsync(ct);
        var after = await SnapshotAsync(run.Id, ct);
        await changeLog.CompareAndSaveToChangelog(before, after, action: action);
        return after;
    }

    private Task<PrintRunDto?> SnapshotAsync(Guid id, CancellationToken ct) => db.PrintRuns.AsSplitQuery()
        .Where(run => run.Id == id).Select(PrintRunDto.Projection).SingleOrDefaultAsync(ct);

    private Task<Target?> LoadAsync(Guid id, CancellationToken ct) => db.PrintRuns.AsNoTracking().Where(run => run.Id == id)
        .Select(run => new Target(run.WarehouseId, run.PrinterId, run.PlateVersionId, run.Printer, run.StartedAt,
            run.Outcome, run.RemoteFileName, run.PlateVersion.Sha256, run.PlateVersion.File.StorageKey,
            run.PlateVersion.File.SizeBytes)).SingleOrDefaultAsync(ct);

    private GatewayPrinterRequest? GetCredentials(Printer printer) =>
        printer is { Type: PrinterType.FlashForgeAdventurer5M, GatewayId: not null } ? credentialsStore.Read(printer) : null;

    private static AppProblemDetails InvalidState(string message) => AppProblems.Conflict(ErrorCode.PrintRunInvalidState, message);

    private static AppProblemDetails PrinterError(string message, int? code) => AppProblems.Root(
        StatusCodes.Status502BadGateway, ErrorCode.WarehouseGatewayTransportError, message,
        code is { } value ? new Dictionary<string, object> { ["printerCode"] = value } : null);

    private sealed record Target(Guid WarehouseId, Guid PrinterId, Guid PlateVersionId, Printer Printer,
        DateTime? StartedAt, PrintRunOutcome? Outcome, string? RemoteFileName, string Sha256, string StorageKey, long FileBytes);
}
