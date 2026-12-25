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
using ProjectWarehouse.Server.Infrastructure.Realtime;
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
    FlashForgePrinterTelemetry telemetry,
    IRealtimeNotifier notifier,
    IHttpContextAccessor httpContextAccessor,
    IChangeLogService<PrintRunDto> changeLog,
    ILogger<FlashForgeRunService> logger) : IFlashForgeRunService
{
    internal static readonly TimeSpan DispatchGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UnavailableGrace = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PreparationRetryDelay = TimeSpan.FromSeconds(15);

    public async Task<(PrintRunDto? Run, AppProblemDetails? Error)> QueueStartAsync(
        PrintRun run, StartPrintRunRequest request, CancellationToken ct)
    {
        if (PrintRunService.CheckExpectedAssignment(request, run) is { } changed)
            return (null, changed);
        if (run.Outcome is not null)
            return (null, InvalidState("The print run already has an outcome."));
        if (request.ExpectedStartedAt is { } expected && !CanRetry(run, expected.UtcDateTime))
            return (null, InvalidState("The failed remote start attempt has changed."));
        if (run.StartedAt is not null && request.ExpectedStartedAt is null)
            return run.RemoteFileName is null
                ? (null, InvalidState("The print run has already been started manually."))
                : (await SnapshotAsync(run.Id, ct), null);
        if (run.PlateVersionId is null && run.GCodeFileId is null)
            return (null, InvalidState("Load the G-code on the printer before starting this run manually."));

        await locks.LockAsync<Printer>(run.PrinterId, ct);
        var target = (await LoadAsync(run.Id, ct))!;
        if (GetCredentials(target.Printer) is null)
            return (null, InvalidState("The printer needs a valid connection before remote start."));
        if (!gateway.IsOnline(run.WarehouseId, target.Printer.GatewayId!.Value))
            return (null, GatewaySession.Offline());
        if (CheckFileSize(target) is { } fileError)
            return (null, fileError);
        if (string.IsNullOrEmpty(target.Sha256))
            return (null, InvalidState("The G-code file has no checksum."));

        var before = await SnapshotAsync(run.Id, ct);
        if (request.ExpectedStartedAt is { } retry)
        {
            var now = DateTime.UtcNow;
            var queuedAt = now.AddTicks(-(now.Ticks % 10));
            run.StartedAt = queuedAt > retry.UtcDateTime ? queuedAt : retry.UtcDateTime.AddTicks(10);
            run.OperatorStartedAt = run.StartedAt;
            run.RemoteStartError = null;
        }
        else if (await runs.StartAsync(run, request, ct) is { } problem)
            return (null, problem);

        run.RemoteFileName = $"pw-{target.Sha256}.gcode";
        run.AutomaticStartDeadline = request.AutomaticStartDeadline;
        run.RemoteUploadAttempts = 0;
        run.RemoteUploadRetryAt = null;
        run.RemoteStartPending = true;
        run.RemoteStartUnconfirmed = true;
        var after = await SaveAsync(run, before, "flashforge.start_requested", ct);
        await NotifyPrinterChangedAsync(run.PrinterId, ct);
        return (after, null);
    }

    internal static bool CanRetry(PrintRun run, DateTime expectedStartedAt) =>
        run.StartedAt == expectedStartedAt && run.Outcome is null && run.RemoteStartPending &&
        run.RemoteStartError is not null && run.RemoteFileName is not null && !run.RemoteNeedsReview;

    public async Task ProcessStartAsync(Guid id, DateTime queuedAt, bool interrupted, CancellationToken ct)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PrintRunId"] = id });

        try
        {
            var target = await LoadAsync(id, ct);
            if (target is not { RemoteStartPending: true, RemoteFileName: { } fileName } ||
                target.StartedAt != queuedAt || target.PreparationBlocked || target.RemoteUploadRetryAt > DateTime.UtcNow)
                return;

            var error = await PrepareAndDispatchAsync(id, target, fileName, ct);
            if (error is not null)
                await SavePreparationErrorAsync(id, queuedAt, error, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "FlashForge remote start failed for {PrintRunId}", id);
            await SavePreparationErrorAsync(id, queuedAt, Interrupted(), ct);
        }
    }

    private async Task<AppProblemDetails?> PrepareAndDispatchAsync(Guid id, Target target, string fileName, CancellationToken ct)
    {
        if (GetCredentials(target.Printer) is not { } credentials)
            return InvalidState("The printer needs a valid connection before remote start.");
        if (await CheckReadyAsync(target, credentials, ct) is { } problem)
            return problem;

        if (!target.RemoteUploadPending)
        {
            await DispatchAsync(id, target, fileName, retryMissingFile: !target.UploadCompleted, ct);
            return null;
        }
        var canUpload = await db.Database.ExecuteInTransactionAsync("print.forge.prepare_upload", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            var run = await db.PrintRuns.SingleAsync(run => run.Id == id, ct);
            await db.Entry(run).ReloadAsync(ct);
            if (!run.RemoteStartPending || run.StartedAt != target.StartedAt || run.RemoteStartError is not null)
                return false;
            if (run.RemoteUploadRetryAt is not null)
            {
                run.RemoteUploadRetryAt = null;
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct);
        if (!canUpload)
            return null;
        if (target.RemoteUploadRetryAt is not null)
            await NotifyScheduleChangedAsync(target.WarehouseId, ct);

        var uploadError = await UploadAsync(target, credentials, fileName, ct);
        if (uploadError is not null)
            return uploadError;

        var stillPending = await db.Database.ExecuteInTransactionAsync("print.forge.upload_observed", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            await locks.LockAsync<Printer>(target.PrinterId, ct);
            await ObserveFileAsync(target, credentials.SerialNumber, DateTime.UtcNow, uploaded: true, ct);
            var run = await db.PrintRuns.SingleAsync(run => run.Id == id, ct);
            await db.Entry(run).ReloadAsync(ct);
            var matches = run.RemoteStartPending && run.StartedAt == target.StartedAt && run.RemoteStartError is null;
            if (matches)
            {
                run.RemoteUploadPending = false;
                // Remember the completed upload so a later readiness retry preserves the missing-file limit.
                run.RemoteUploadAttempts = 1;
            }
            await db.SaveChangesAsync(ct);
            return matches;
        }, ct);
        if (!stillPending)
            return null;

        if (await CheckReadyAsync(target, credentials, ct) is { } readyError)
            return readyError;

        await DispatchAsync(id, target, fileName, retryMissingFile: false, ct);
        return null;
    }

    private async Task DispatchAsync(Guid id, Target target, string fileName, bool retryMissingFile, CancellationToken ct)
    {
        var dispatchAt = await db.Database.ExecuteInTransactionAsync<DateTime?>("print.forge.prepare_dispatch", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            var run = (await db.PrintRuns.FindAsync([id], ct))!;
            await db.Entry(run).ReloadAsync(ct);
            if (!run.RemoteStartPending || run.StartedAt != target.StartedAt || run.RemoteStartError is not null)
                return null;

            var before = await SnapshotAsync(id, ct);
            var now = DateTime.UtcNow;
            run.RemoteStartPending = false;
            run.RemoteUploadPending = false;
            run.RemoteUploadRetryAt = null;
            run.StartedAt = now.AddTicks(-(now.Ticks % 10));
            await SaveAsync(run, before, "flashforge.dispatching", ct);
            return run.StartedAt;
        }, ct);
        if (dispatchAt is null)
            return;

        await db.Database.ExecuteInTransactionAsync("print.forge.dispatch", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            var run = (await db.PrintRuns.FindAsync([id], ct))!;
            await db.Entry(run).ReloadAsync(ct);
            if (run.Outcome is not null || !run.RemoteStartUnconfirmed || run.RemoteNeedsReview ||
                run.StartedAt != dispatchAt)
                return;

            await locks.LockAsync<Printer>(target.PrinterId, ct);
            var before = await SnapshotAsync(id, ct);
            var printer = await db.PrintPrinters.AsNoTracking().SingleAsync(printer => printer.Id == target.PrinterId, ct);
            if (!printer.IsActive || printer.WarehouseId != target.WarehouseId ||
                printer.GatewayId != target.Printer.GatewayId || printer.SerialNumber != target.Printer.SerialNumber ||
                GetCredentials(printer) is not { } credentials)
            {
                RestorePending(run, target.StartedAt, uploadPending: false);
                run.RemoteStartError = FirstError(InvalidState("The printer connection changed during preparation."));
                await SaveAsync(run, before, "flashforge.preparation_blocked", ct);
                return;
            }
            if (printer.Ip != target.Printer.Ip || printer.ProtectedCheckCode != target.Printer.ProtectedCheckCode)
            {
                RestorePending(run, target.StartedAt, uploadPending: false);
                run.RemoteUploadRetryAt = DateTime.UtcNow + PreparationRetryDelay;
                await SaveAsync(run, before, "flashforge.start_deferred", ct);
                return;
            }

            var (response, gatewayError) = await gateway.StartPrintAsync(target.WarehouseId, printer.GatewayId!.Value,
                credentials, fileName, ct);
            if (WasNotDispatched(gatewayError))
            {
                RestorePending(run, target.StartedAt, uploadPending: false);
                run.RemoteUploadRetryAt = DateTime.UtcNow + PreparationRetryDelay;
                await SaveAsync(run, before, "flashforge.start_deferred", ct);
                return;
            }
            var printerReply = FlashForgeResponse.Read(response);
            var code = printerReply?.Code;
            if (printerReply?.ConfirmsMissingFile == true)
            {
                if (target.Sha256 is { } sha256 && printer.SerialNumber is { } serial &&
                    await db.PrinterGCodeFiles.FindAsync([target.PrinterId, serial, sha256], ct) is { } cached)
                    db.PrinterGCodeFiles.Remove(cached);
                if (retryMissingFile)
                {
                    RestorePending(run, target.StartedAt, uploadPending: true);
                    await SaveAsync(run, before, "flashforge.file_missing", ct);
                    return;
                }
            }

            if (code is null)
                return;

            var error = code switch
            {
                0 => null,
                2 => AppProblems.Conflict(ErrorCode.PrintPrinterNotReady, "The printer reports that it is busy."),
                _ => PrinterError("The printer rejected the start command.", code),
            };
            if (error is not null)
            {
                RestorePending(run, target.StartedAt, uploadPending: false);
                run.RemoteStartError = FirstError(error);
                await SaveAsync(run, before, "flashforge.start_rejected", ct);
                return;
            }

            run.RemoteStartUnconfirmed = false;
            await ObserveFileAsync(target, printer.SerialNumber!, DateTime.UtcNow, uploaded: false, ct);
            await SaveAsync(run, before, "flashforge.start_confirmed", ct);
        }, ct);
        await NotifyPrinterChangedAsync(target.PrinterId, ct);
        await NotifyScheduleChangedAsync(target.WarehouseId, ct);
    }

    private static void RestorePending(PrintRun run, DateTime? queuedAt, bool uploadPending)
    {
        run.RemoteStartPending = true;
        run.RemoteUploadPending = uploadPending;
        run.StartedAt = queuedAt;
    }

    private async Task SavePreparationErrorAsync(Guid id, DateTime queuedAt, AppProblemDetails error, CancellationToken ct)
    {
        var retry = CanRetryUpload(error);
        var changed = await db.Database.ExecuteInTransactionAsync<(Guid PrinterId, Guid WarehouseId)?>(
            "print.forge.start_failed", async () =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            var run = await db.PrintRuns.FindAsync([id], ct);
            if (run is null)
                return null;
            await db.Entry(run).ReloadAsync(ct);
            if (!run.RemoteStartPending || run.StartedAt != queuedAt || run.RemoteStartError is not null)
                return null;

            await locks.LockAsync<Printer>(run.PrinterId, ct);
            if (retry)
            {
                run.RemoteUploadRetryAt = DateTime.UtcNow + PreparationRetryDelay;
                await db.SaveChangesAsync(ct);
                return (run.PrinterId, run.WarehouseId);
            }

            var before = await SnapshotAsync(id, ct);
            run.RemoteUploadRetryAt = null;
            run.RemoteStartError = FirstError(error);
            await SaveAsync(run, before, "flashforge.preparation_blocked", ct);
            return (run.PrinterId, run.WarehouseId);
        }, ct);
        if (changed is { } runTarget)
        {
            await NotifyPrinterChangedAsync(runTarget.PrinterId, ct);
            await NotifyScheduleChangedAsync(runTarget.WarehouseId, ct);
        }
    }

    private static AppFieldError FirstError(AppProblemDetails error) =>
        error.Errors.Values.SelectMany(errors => errors).First();

    private static AppProblemDetails Interrupted() => AppProblems.Conflict(ErrorCode.PrintRemoteStartInterrupted,
        "Remote print preparation was interrupted.");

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
        run.RemoteUnavailableSince = null;
        run.RemoteNeedsReview = false;
        run.RemotePrinterError = false;
        run.PlannedStartAt = null;
        run.PlannedReleaseAt = null;
        run.IsSchedulePinned = false;
        run.ScheduleUpdatedAt = null;
        return null;
    }

    public async Task PollAsync(Guid id, CancellationToken ct)
    {
        var (observation, runChanged, fileName) = await db.Database.ExecuteInTransactionAsync(
            "print.forge.reconcile", () => ReconcileAsync(id, ct), ct);
        if (observation is null)
            return;
        PrintProgressForecast.Observe(id, fileName, observation.ObservedAt, observation.Detail);
        var printerChanged = await telemetry.SaveAsync(observation, ct);
        if (runChanged)
        {
            if (!printerChanged)
                await NotifyPrinterChangedAsync(observation.Printer.Id, ct);
            await NotifyScheduleChangedAsync(observation.Printer.WarehouseId, ct);
        }
    }

    private async Task<(FlashForgePrinterTelemetry.Observation? Observation, bool RunChanged, string? FileName)> ReconcileAsync(
        Guid id, CancellationToken ct)
    {
        await locks.LockAsync<PrintRun>(id, ct);
        var target = await LoadAsync(id, ct);
        if (target is not { StartedAt: { } started, RemoteFileName: { } fileName, RemoteStartPending: false, Outcome: null })
            return default;

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["PrintRunId"] = id, ["PrinterId"] = target.PrinterId,
        });
        var observation = await telemetry.ProbeAsync(target.Printer, ct);
        if (observation is null)
            return default;
        var detail = observation.Detail;
        var now = observation.ObservedAt;
        var run = (await db.PrintRuns.FindAsync([id], ct))!;
        var unavailableSince = detail is null ? run.RemoteUnavailableSince ?? now : (DateTime?)null;
        var unavailableChanged = unavailableSince != run.RemoteUnavailableSince;
        var status = string.Equals(detail?.PrintFileName, fileName, StringComparison.Ordinal) ? detail?.Status : null;
        var active = status is "printing" or "pausing" or "pause" or "canceling";
        var printerError = status is "error";
        var terminal = ReadTerminalOutcome(status, target.RemoteStartUnconfirmed);
        var acknowledged = active || terminal is not null;
        var reviewAfterGrace = !acknowledged && (detail is null
            ? now - unavailableSince!.Value >= UnavailableGrace
            : now - started >= DispatchGrace);
        var sawFirstLayer = (active || printerError) && detail is not null &&
            (detail.PrintLayer > 0 || detail.PrintDuration > 0);
        if (!acknowledged && !printerError && !reviewAfterGrace && !unavailableChanged)
            return (observation, false, fileName);

        var hasPrinterError = printerError || run.RemotePrinterError && status != "printing" && terminal is null;
        var review = hasPrinterError || reviewAfterGrace || detail is null && run.RemoteNeedsReview;
        if (!unavailableChanged && terminal is null && (!active || !run.RemoteStartUnconfirmed) &&
            review == run.RemoteNeedsReview && hasPrinterError == run.RemotePrinterError &&
            (!sawFirstLayer || run.ObservedPrintingAt is not null))
            return (observation, false, fileName);

        await locks.LockAsync<Printer>(target.PrinterId, ct);
        if (!await db.PrintPrinters.AnyAsync(printer => printer.Id == target.PrinterId &&
                printer.WarehouseId == target.WarehouseId && printer.GatewayId == target.Printer.GatewayId &&
                printer.Ip == target.Printer.Ip && printer.ProtectedCheckCode == target.Printer.ProtectedCheckCode, ct))
            return (observation, false, null);

        var before = await SnapshotAsync(id, ct);
        run.RemoteUnavailableSince = unavailableSince;
        var completedPrintSeconds = terminal == PrintRunOutcome.Completed &&
            run.ObservedPrintingAt is not null && !run.RemoteNeedsReview && !run.RemotePrinterError &&
            detail is { PrintDuration: > 0 } && detail.PrintDuration <= (now - started).TotalSeconds
                ? (int?)detail.PrintDuration
                : null;
        if (acknowledged && run.RemoteStartUnconfirmed)
        {
            run.RemoteStartUnconfirmed = false;
            if (target.Printer.SerialNumber is { } serial)
                await ObserveFileAsync(target, serial, now, uploaded: false, ct);
        }
        run.RemoteNeedsReview = review;
        run.RemotePrinterError = hasPrinterError;
        if (sawFirstLayer && run.ObservedPrintingAt is null)
        {
            var elapsed = Math.Clamp(detail!.PrintDuration, 0, Math.Max(0, (now - started).TotalSeconds));
            run.ObservedPrintingAt = now.AddSeconds(-elapsed);
        }
        if (terminal is { } outcome)
        {
            if (await runs.SetOutcomeAsync(run, outcome, ct) is null)
                run.ObservedCompletedPrintSeconds = completedPrintSeconds;
        }

        await SaveAsync(run, before, "flashforge.telemetry", ct);
        logger.LogInformation("FlashForge run {PrintRunId} reconciled with {PrinterState}, review required: {NeedsReview}",
            id, detail?.Status, run.RemoteNeedsReview);
        return (observation, true, fileName);
    }

    internal static PrintRunOutcome? ReadTerminalOutcome(string? status, bool startUnconfirmed) =>
        // The printer can still report a previous job with the same content-addressed filename.
        startUnconfirmed ? null : status switch
        {
            "completed" => PrintRunOutcome.Completed,
            "cancel" => PrintRunOutcome.Canceled,
            _ => null,
        };

    private ValueTask NotifyPrinterChangedAsync(Guid id, CancellationToken ct) =>
        notifier.PublishEntityChangedAsync(AppEntityType.Printer, id, httpContextAccessor.HttpContext, ct);

    private ValueTask NotifyScheduleChangedAsync(Guid warehouseId, CancellationToken ct) =>
        notifier.PublishEntityChangedAsync(AppEntityType.Warehouse, warehouseId, httpContext: null, ct: ct);

    private async Task ObserveFileAsync(Target target, string serial, DateTime observedAt, bool uploaded, CancellationToken ct)
    {
        if (target.Sha256 is not { } sha256)
            return;

        var entry = await db.PrinterGCodeFiles.FindAsync([target.PrinterId, serial, sha256], ct);
        if (entry is null)
        {
            entry = new PrinterGCodeFile
            {
                PrinterId = target.PrinterId,
                PrinterSerialNumber = serial,
                Sha256 = sha256,
                SizeBytes = target.FileBytes,
            };
            db.PrinterGCodeFiles.Add(entry);
        }

        if (uploaded)
            entry.UploadedAt = observedAt;
        else
            entry.LastUsedAt = observedAt;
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
            { Code: 0, Detail.Status: not null } => AppProblems.Conflict(ErrorCode.PrintPrinterNotReady,
                "The printer must report ready before a remote start."),
            _ => PrinterError("The printer did not return valid status details.", response?.Code),
        };
    }

    private async Task<AppProblemDetails?> UploadAsync(
        Target target, GatewayPrinterRequest credentials, string fileName, CancellationToken ct)
    {
        await using var stream = target.StorageKey is { } key ? await files.OpenReadAsync(key, ct) : null;
        if (stream is null)
            return AppProblems.NotFound(ErrorCode.DataFileNotFound, "The G-code file could not be read.");

        var (result, error) = await gateway.UploadAsync(target.WarehouseId, target.Printer.GatewayId!.Value,
            credentials, fileName, target.FileBytes, () => stream, ct);
        var code = FlashForgeResponse.Read(result)?.Code;
        return error ?? (code == 0 ? null : PrinterError("The printer rejected the G-code upload.", code));
    }

    internal static bool CanRetryUpload(AppProblemDetails error) =>
        error.Errors.Values.SelectMany(errors => errors).Any(field => field.Code switch
        {
            ErrorCode.WarehouseGatewayBusy or ErrorCode.WarehouseGatewayOffline or
                ErrorCode.WarehouseGatewayDisconnected or ErrorCode.WarehouseGatewayTimeout => true,
            ErrorCode.WarehouseGatewayTransportError =>
                field.Args?.GetValueOrDefault("gatewayCode") is "connection_failed" or "timeout" or
                    "printer_write_failed" or "download_failed",
            _ => false
        });

    internal static bool WasNotDispatched(AppProblemDetails? error) =>
        error?.Errors.Values.SelectMany(errors => errors).Any(field =>
            field.Code is ErrorCode.WarehouseGatewayBusy or ErrorCode.WarehouseGatewayOffline ||
            field.Code == ErrorCode.WarehouseGatewayTransportError &&
            field.Args?.GetValueOrDefault("gatewayCode") is "printer_connect_failed") == true;

    private static AppProblemDetails? CheckFileSize(Target target) =>
        target.FileBytes is <= 0 or > WarehouseGatewayCommands.MaxFileSize
            ? AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTooLarge, "The printer accepts G-code up to 100 MiB.")
            : null;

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
        .Select(run => new Target(run.WarehouseId, run.PrinterId, run.Printer, run.StartedAt,
            run.Outcome, run.RemoteFileName, run.RemoteStartPending, run.RemoteStartUnconfirmed,
            run.RemoteUploadPending, !run.RemoteUploadPending && run.RemoteUploadAttempts > 0,
            run.RemoteStartError != null, run.RemoteUploadRetryAt,
            run.PlateVersionId != null ? run.PlateVersion!.Sha256 : run.GCodeSha256,
            run.PlateVersionId != null ? run.PlateVersion!.File.StorageKey : run.GCodeFile!.StorageKey,
            (run.PlateVersionId != null ? (long?)run.PlateVersion!.File.SizeBytes : run.GCodeFile!.SizeBytes) ?? 0))
        .SingleOrDefaultAsync(ct);

    private GatewayPrinterRequest? GetCredentials(Printer printer) =>
        printer is { Type: PrinterType.FlashForgeAdventurer5M, GatewayId: not null } ? credentialsStore.Read(printer) : null;

    private static AppProblemDetails InvalidState(string message) => AppProblems.Conflict(ErrorCode.PrintRunInvalidState, message);

    private static AppProblemDetails PrinterError(string message, int? code) => AppProblems.Root(
        StatusCodes.Status502BadGateway, ErrorCode.WarehouseGatewayTransportError, message,
        code is { } value ? new Dictionary<string, object> { ["printerCode"] = value } : null);

    private sealed record Target(Guid WarehouseId, Guid PrinterId, Printer Printer,
        DateTime? StartedAt, PrintRunOutcome? Outcome, string? RemoteFileName, bool RemoteStartPending, bool RemoteStartUnconfirmed,
        bool RemoteUploadPending, bool UploadCompleted, bool PreparationBlocked, DateTime? RemoteUploadRetryAt,
        string? Sha256, string? StorageKey, long FileBytes);
}
