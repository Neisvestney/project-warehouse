using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/runs")]
public sealed class PrintRunsController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IPrintRunService service,
    IPrintScheduleService schedule,
    IFlashForgeRunService flashForge,
    IPrintOutputService output,
    IPrinterReadinessService printerReadiness,
    IPrintGCodeService gCode,
    IOptions<PrintPlanningOptions> planningOptions,
    IDataFileContentService fileContent,
    IEntityLockService locks,
    IRealtimeNotifier notifier,
    ILogger<PrintRunsController> logger,
    IChangeLogService<PrintRunDto> changeLog) : AppControllerBase
{
    private EntityAccessRule<PrintRun> Rule => access.For<PrintRun>();

    /// <summary>List manual print runs in the caller's warehouses.</summary>
    /// <remarks>Filter by runId to list a specific run. Summary counts apply to all matching runs. Printer options come from runs in the selected warehouse scope.</remarks>
    [HttpGet]
    [ProducesResponseType<PaginatedWithMeta<PrintRunDto, PrintRunListMeta>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery] Guid? runId,
        [FromQuery] Guid? warehouseId,
        [FromQuery] Guid? printerId,
        [FromQuery] PrintRunStatus? status,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var runs = await Rule.QueryAsync(User, AccessLevel.View, ct);
        if (warehouseId is { } warehouse)
            runs = runs.Where(run => run.WarehouseId == warehouse);
        var printerRows = await runs.Select(run => new { run.PrinterId, run.Printer.Name, WarehouseName = run.Warehouse.Name })
            .Distinct()
            .OrderBy(printer => printer.Name).ThenBy(printer => printer.PrinterId)
            .ThenBy(printer => printer.WarehouseName).ToListAsync(ct);
        var printers = printerRows.GroupBy(row => new { row.PrinterId, row.Name })
            .Select(group => new PrintRunPrinterOption(group.Key.PrinterId, group.Key.Name,
                group.Select(row => row.WarehouseName).ToArray())).ToArray();

        if (runId is { } id)
            runs = runs.Where(run => run.Id == id);
        if (printerId is { } printer)
            runs = runs.Where(run => run.PrinterId == printer);
        if (status is { } state)
            runs = runs.Where(run => run.Status == state);
        runs = runs.WhereMatchesSearch(run => run.DisplayName, search);

        var counts = await runs.GroupBy(_ => 1).Select(group => new
        {
            Total = group.Count(),
            Assigned = group.Count(run => run.Status == PrintRunStatus.Assigned),
            Printing = group.Count(run => run.Status == PrintRunStatus.Printing),
            AwaitingBed = group.Count(run => run.Status == PrintRunStatus.AwaitingRemoval ||
                run.Status == PrintRunStatus.AwaitingCleanup),
            AwaitingInspection = group.Count(run => run.AwaitsInspection),
        }).SingleOrDefaultAsync(ct);
        var paginated = await runs.AsSplitQuery().OrderByDescending(run => run.CreatedAt).ThenBy(run => run.Id)
            .Select(PrintRunDto.Projection).ToPaginatedAsync(page, pageSize, counts?.Total ?? 0, ct);
        return Ok(paginated.WithMeta(new PrintRunListMeta(printers, counts?.Assigned ?? 0, counts?.Printing ?? 0,
            counts?.AwaitingBed ?? 0, counts?.AwaitingInspection ?? 0)));
    }

    /// <summary>Get a print run and its assignment.</summary>
    /// <remarks>Returns 404 <c>printRunNotFound</c> for an unknown run.</remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var dto = await FindSnapshotAsync(id, ct);
        if (dto is null)
            return NotFound(ErrorCode.PrintRunNotFound, "Print run not found.");
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, dto.WarehouseId, ct)) is { } error)
            return error;

        return Ok(dto);
    }

    /// <summary>Find active published plate versions compatible with a printer in this warehouse.</summary>
    /// <remarks>
    /// An unavailable printer returns 422 <c>printPrinterUnavailable</c>. Use <c>plateId</c> to limit the choices
    /// to versions of a run's plate. Use <c>runId</c> to also include the version already assigned to that
    /// pending run, when compatible.
    /// </remarks>
    [HttpGet("version-options")]
    [ProducesResponseType<Paginated<PrintVersionOption>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetVersionOptions(
        [FromQuery] Guid warehouseId,
        [FromQuery] Guid printerId,
        [FromQuery] Guid? plateId,
        [FromQuery] Guid? runId,
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        var printer = await db.PrintPrinters.SingleOrDefaultAsync(
            candidate => candidate.Id == printerId && candidate.WarehouseId == warehouseId && candidate.IsActive, ct);
        if (printer is null)
            return UnprocessableEntity("printerId", ErrorCode.PrintPrinterUnavailable,
                "Choose an active printer from the warehouse of the print run.");

        var versions = db.PrintPlateVersions.Where(version => version.PublishedAt != null &&
                ((version.RetiredAt == null && !version.Plate.IsDisabled) || db.PrintRuns.Any(run => run.Id == runId &&
                    run.WarehouseId == warehouseId && run.StartedAt == null && run.Outcome == null &&
                    run.PlateVersionId == version.Id)) &&
                (version.AnyPrinter || version.CompatiblePrinters.Any(link => link.PrinterId == printerId)))
            .WhereMatchesSearch(version => version.Plate.Name, search);
        if (plateId is { } plate)
            versions = versions.Where(version => version.PlateId == plate);

        var managed = printer.Type == PrinterType.FlashForgeAdventurer5M && printer.GatewayId is not null;
        var serial = printer.SerialNumber;
        var bytesPerMinute = planningOptions.Value.GCodeTransferBytesPerMinute;
        return Ok(await versions.OrderBy(version => version.Plate.Name).ThenByDescending(version => version.Number)
            .ThenBy(version => version.Id)
            .Select(version => new PrintVersionOption(version.Id, version.Plate.Name, version.Number,
                version.DurationMinutes!.Value, version.File.OriginalFileName,
                version.Outputs.OrderBy(output => output.Part.Name).ThenBy(output => output.PartId)
                    .Select(output => new PrintPartQuantityDto(output.PartId, output.Part.Name, output.Quantity)).ToList(),
                version.GCodeMetadata,
                !managed ? null :
                db.PrinterGCodeFiles.Any(file => file.PrinterId == printerId &&
                    file.PrinterSerialNumber == serial && file.Sha256 == version.Sha256) ? 0 :
                (int)PrintVisitSimulation.TransferMinutes(version.File.SizeBytes, bytesPerMinute)))
            .ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Create a manual run from the library or reserve printer time for an external print.</summary>
    /// <remarks>
    /// The warehouse is fixed on the run. Returns 422 <c>printPrinterUnavailable</c>,
    /// <c>printPrinterIncompatible</c>, <c>printPlateVersionNotPublished</c> or
    /// <c>printPlateVersionRetired</c> for an invalid assignment.
    /// </remarks>
    [HttpPost]
    [Transactional]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(CreatePrintRunRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;

        return await CreateAsync(request.WarehouseId, request, ct);
    }

    private async Task<IActionResult> CreateAsync(Guid warehouseId, UpdatePrintRunAssignmentRequest request,
        CancellationToken ct, string? uploadedGCodeSha256 = null, PrintGCodeMetadata? metadata = null)
    {
        var run = new PrintRun { Id = Guid.NewGuid(), WarehouseId = warehouseId, CreatedAt = DateTime.UtcNow };
        if (await service.AssignAsync(run, request, ct, uploadedGCodeSha256, metadata) is { } error)
            return Problem(error);
        await locks.LockAsync<Warehouse>(warehouseId, ct);
        db.PrintRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var dto = await FindSnapshotAsync(run.Id, ct);
        await changeLog.CompareAndSaveToChangelog(null, dto);
        return CreatedAtAction(nameof(GetById), new { id = run.Id }, dto);
    }

    /// <summary>Edit a pending manual run's printer, source, duration and priority.</summary>
    /// <remarks>
    /// The warehouse stays fixed. Returns 409 <c>printRunInvalidState</c> once the run has started or ended,
    /// and 422 for an unavailable printer or an incompatible or unpublished version.
    /// </remarks>
    [HttpPut("{id:guid}/assignment")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> UpdateAssignment(Guid id, UpdatePrintRunAssignmentRequest request, CancellationToken ct) =>
        MutateAsync(id, run => service.AssignAsync(run, request, ct), ct);

    /// <summary>Create a manual run from an uploaded G-code file.</summary>
    [HttpPost("g-code")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(PrintGCodeService.MaxFileSizeBytes + 1024 * 1024)]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateWithGCode([FromQuery] Guid warehouseId,
        [FromForm] UploadPrintRunGCodeRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct)) is { } denied)
            return denied;
        return await WithGCodeAsync(request, (assignment, hash, metadata) => CreateAsync(warehouseId, assignment, ct, hash, metadata), ct);
    }

    /// <summary>Replace a pending manual run's source with an uploaded G-code file.</summary>
    [HttpPut("{id:guid}/g-code")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(PrintGCodeService.MaxFileSizeBytes + 1024 * 1024)]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateWithGCode(Guid id, [FromForm] UploadPrintRunGCodeRequest request,
        CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;
        var runs = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        if (!await runs.AnyAsync(run => run.Id == id, ct))
            return NotFound(ErrorCode.PrintRunNotFound, "Print run not found.");

        return await WithGCodeAsync(request, async (assignment, hash, metadata) =>
        {
            await locks.LockAsync<PrintRun>(id, ct);
            return await MutateAsync(id, run => service.AssignAsync(run, assignment, ct, hash, metadata), ct);
        }, ct);
    }

    /// <summary>Download the G-code uploaded for a manual run.</summary>
    [HttpGet("{id:guid}/g-code")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadGCode(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;
        var runs = await Rule.QueryAsync(User, AccessLevel.View, ct);
        var file = await runs.Where(run => run.Id == id).Select(run => run.GCodeFile).SingleOrDefaultAsync(ct);
        var content = file is null ? null : await fileContent.OpenOriginalAsync(file, ct);
        if (content is null)
            return NotFound(ErrorCode.DataFileNotFound, "G-code file content is missing.");

        Response.Headers.CacheControl = "private, no-store";
        return StreamDataFile(content with { ContentType = "application/octet-stream" });
    }

    private async Task<IActionResult> WithGCodeAsync(UploadPrintRunGCodeRequest request,
        Func<UpdatePrintRunAssignmentRequest, string, PrintGCodeMetadata?, Task<IActionResult>> mutate, CancellationToken ct)
    {
        // A failed attach leaves an unreferenced file for storage GC.
        var (file, hash, metadata, problem) = await gCode.StoreAsync(request.File, GetCurrentUserId(), ct);
        if (problem is not null)
            return Problem(problem);
        var assignment = new UpdatePrintRunAssignmentRequest
        {
            PrinterId = request.PrinterId,
            GCodeFileId = file!.Id,
            DurationMinutes = request.DurationMinutes ?? metadata?.EstimateMinutes(),
            ManualPriority = request.ManualPriority,
        };
        var outbox = RealtimeOutbox.Open(HttpContext);
        IActionResult result;
        try
        {
            result = await db.Database.ExecuteInTransactionAsync("print.run.attach_gcode", () => mutate(assignment, hash!, metadata), ct);
        }
        catch (EntityLockedException)
        {
            outbox.Discard(HttpContext);
            return Conflict(ErrorCode.EntityLocked, "The print run is being changed by another request.");
        }
        catch
        {
            outbox.Discard(HttpContext);
            throw;
        }
        await outbox.FlushAsync(HttpContext, notifier, ct);
        return result;
    }

    /// <summary>Reserve the assignment and printer bed before a manual start.</summary>
    /// <remarks>
    /// Start the physical printer only after a successful response. Returns 409 <c>printRunAssignmentChanged</c>
    /// if the printer or plate version differs, <c>printRunInvalidState</c> if the run has already started or ended,
    /// <c>printPrinterBedOccupied</c> until the previous run's bed has been released, or
    /// <c>printScheduleReplanning</c> while the schedule is pending or being recalculated.
    /// </remarks>
    [HttpPost("{id:guid}/start")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Start(Guid id, StartPrintRunRequest request, CancellationToken ct) =>
        MutateAsync(id, async run =>
            await CheckStartDuringReplanAsync(run, ct) ?? await service.StartAsync(run, request, ct), ct);

    /// <summary>Queue a print run on a connected FlashForge printer.</summary>
    /// <remarks>202 reserves the printer bed and schedules preparation. The run reports preparation errors
    /// and whether the printer confirmed the start. A printer that is busy or not ready reports
    /// <c>printPrinterNotReady</c> on the run. Supply expectedStartedAt to retry a failed pending attempt.
    /// Returns 409 <c>printRunAssignmentChanged</c> if the printer
    /// or plate version differs, <c>printPrinterBedOccupied</c> for an occupied bed, or <c>printRunInvalidState</c>
    /// when remote start is unavailable. Returns <c>printScheduleReplanning</c> while the schedule is pending or
    /// being recalculated. An uncertain dispatch keeps the bed reserved for reconciliation.</remarks>
    [HttpPost("{id:guid}/start-remote")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> StartRemote(Guid id, StartPrintRunRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;
        var run = await db.PrintRuns.FindAsync([id], ct);
        if (run is null)
            return NotFound(ErrorCode.PrintRunNotFound, "Print run not found.");
        if (AccessError(await Rule.CheckAsync(User, AccessLevel.Edit, run, ct)) is { } error)
            return error;

        if (await CheckStartDuringReplanAsync(run, ct) is { } blocked)
            return Problem(blocked);

        var (result, problem) = await flashForge.QueueStartAsync(run, request, ct);
        return problem is null ? Accepted(result) : Problem(problem);
    }

    /// <summary>Return a remote run to the queue after the operator verifies that printing did not begin.</summary>
    /// <remarks>
    /// The attempt must still require review, and the printer must report ready. Returns 409
    /// <c>printRunInvalidState</c> for a different or observed attempt, or <c>printPrinterNotReady</c> for a busy printer.
    /// </remarks>
    [HttpPost("{id:guid}/confirm-not-started")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<IActionResult> ConfirmNotStarted(Guid id, ConfirmPrintRunNotStartedRequest request, CancellationToken ct) =>
        MutateAsync(id, run => flashForge.ConfirmNotStartedAsync(run, request.ExpectedStartedAt.UtcDateTime, ct), ct);

    /// <summary>Record completion, cancellation or failure. A started run keeps the bed occupied.</summary>
    /// <remarks>
    /// Before start only cancellation is valid, and it does not occupy the bed.
    /// Returns 409 <c>printRunInvalidState</c> for an outcome unavailable in the current state.
    /// An expected start time must match the current attempt. When review is required, the attempt must still need it.
    /// Set requirePending with expectedStartedAt to cancel only while remote preparation is pending.
    /// </remarks>
    [HttpPost("{id:guid}/outcome")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> SetOutcome(Guid id, SetPrintRunOutcomeRequest request, CancellationToken ct) =>
        MutateAsync(id, run => (request.ExpectedStartedAt is { } expected && run.StartedAt != expected.UtcDateTime) ||
                (request.RequireReview && (request.ExpectedStartedAt is null || !run.RemoteNeedsReview)) ||
                (request.RequirePending && (request.ExpectedStartedAt is null || !run.RemoteStartPending))
            ? Task.FromResult<AppProblemDetails?>(AppProblems.Conflict(ErrorCode.PrintRunInvalidState,
                "The print run start attempt or review state has changed."))
            : service.SetOutcomeAsync(run, request.Outcome, ct), ct);

    /// <summary>Cancel pending print runs in one request.</summary>
    /// <remarks>Returns the successful IDs and a separate error for each run that could not be canceled.</remarks>
    [HttpPost("batch-cancel")]
    [Transactional]
    [ProducesResponseType<DocumentBatchTransitionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BatchCancel(CancelPrintRunsRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var ids = request.Ids.Distinct().ToArray();
        var editable = await Rule.QueryAsync(User, AccessLevel.Edit, ct);
        var editableIds = await editable.Where(run => ids.Contains(run.Id)).Select(run => run.Id).ToArrayAsync(ct);
        await locks.LockManyAsync<PrintRun>(editableIds, ct);
        var runs = await editable.Where(run => editableIds.Contains(run.Id)).ToDictionaryAsync(run => run.Id, ct);
        var pending = runs.Values.Where(run => run.StartedAt is null && run.Outcome is null).ToList();
        await locks.LockManyAsync<Warehouse>(pending.Select(run => run.WarehouseId).Distinct().ToArray(), ct);

        var pendingIds = pending.Select(run => run.Id).ToArray();
        var snapshots = db.PrintRuns.AsSplitQuery().Where(run => pendingIds.Contains(run.Id))
            .Select(PrintRunDto.Projection);
        var before = await snapshots.ToDictionaryAsync(run => run.Id, ct);
        var canceled = new List<Guid>();
        var failed = new List<DocumentBatchTransitionFailedItem>();
        foreach (var id in ids)
        {
            var problem = !runs.TryGetValue(id, out var run)
                ? AppProblems.NotFound(ErrorCode.PrintRunNotFound, "Print run not found.")
                : run.StartedAt is not null
                    ? AppProblems.Conflict(ErrorCode.PrintRunInvalidState, "Only pending print runs can be canceled in a batch.")
                    : await service.SetOutcomeAsync(run, PrintRunOutcome.Canceled, ct);
            if (problem is null)
                canceled.Add(id);
            else
                failed.Add(DocumentBatchTransitionFailedItem.From(id, null, problem));
        }

        if (before.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            var after = await snapshots.ToListAsync(ct);
            await changeLog.CompareAndSaveBatchToChangelog(after.Select(run =>
                new ChangeLogChange<PrintRunDto>(before[run.Id], run)), ct);
        }
        return Ok(new DocumentBatchTransitionResponse { TransitionedIds = canceled, FailedItems = failed });
    }

    /// <summary>Confirm that the operator removed the parts or cleared the printer bed.</summary>
    /// <remarks>Returns 409 <c>printRunInvalidState</c> if the run has no recorded start or outcome.</remarks>
    [HttpPost("{id:guid}/release-bed")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> ReleaseBed(Guid id, CancellationToken ct) =>
        MutateAsync(id, run => ReleaseBedAsync(run, ct), ct);

    private async Task<AppProblemDetails?> ReleaseBedAsync(PrintRun run, CancellationToken ct,
        PrintOperatorTask? task = null)
    {
        if (run.StartedAt is null || run.Outcome is null ||
            run.BedReleasedAt is not null && (task is null || run.ReleaseGroupId is not null))
            return await service.ReleaseBedAsync(run, ct);

        if (task is null)
        {
            await locks.LockAsync<Printer>(run.PrinterId, ct);
            await locks.LockAsync<Warehouse>(run.WarehouseId, ct);
            var board = await schedule.GetAsync(run.WarehouseId, User, ct);
            task = board?.Tasks.FirstOrDefault(t => t.Id == run.Id && t.Kind == PrintOperatorTaskKind.ReleaseBed);
        }
        run.ReleaseGroupId = task?.GroupId ?? $"released-{run.Id}";
        run.ReleaseGroupNotifyAt = task?.GroupNotifyAt;
        return await service.ReleaseBedAsync(run, ct);
    }

    /// <summary>Confirm good and rejected parts after removing the finished or interrupted print.</summary>
    /// <remarks>
    /// Requires <c>print_planning.confirm_output</c> or its assigned variant. A repeated identical
    /// inspection succeeds without adding stock again. Returns 409 <c>printOutputAlreadyInspected</c>
    /// for a conflicting repeat. Setting releaseBed also requires edit access to the run if still occupied.
    /// Approving the next start returns 409 printerReadinessUnavailable outside the active shift or for an unsupported printer.
    /// </remarks>
    [HttpPost("{id:guid}/inspection")]
    [LocksEntity<PrintRun>]
    [ProducesResponseType<PrintRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Inspect(Guid id, InspectPrintRunRequest request, CancellationToken ct) =>
        MutateAsync(id, async run =>
        {
            var released = request.ReleaseBed && run.BedReleasedAt is null;
            if (request.ReleaseBed && run.BedReleasedAt is null)
            {
                var edit = await Rule.CheckAsync(User, AccessLevel.Edit, run, ct);
                if (!edit.Allowed)
                    return GroupAccessProblem(edit);
                if (await ReleaseBedAsync(run, ct) is { } problem)
                    return problem;
            }
            var inspection = await output.InspectAsync(run, request, ct);
            if (inspection is null && released && request.ApproveNextStart)
                return await printerReadiness.ApproveReleasedAsync(run.WarehouseId, run.PrinterId, ct);
            return inspection;
        }, ct, confirmsOutput: true);

    /// <summary>Release completed group members' beds and confirm their expected good output.</summary>
    /// <remarks>Each member may return printerReadinessUnavailable if next-start approval is unavailable. Uncheck readiness to confirm output only.</remarks>
    [HttpPost("group-confirm")]
    [ProducesResponseType<PrintRunGroupResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ConfirmGroup(ConfirmPrintRunGroupRequest request, CancellationToken ct) =>
        Ok(await RunGroupAsync(request.WarehouseId, request.GroupId,
            request.RunIds.Distinct().Select(id => (id, (StartPrintRunRequest?)null)), ct, request.ReadyRunIds));

    /// <summary>List free connected printers and outstanding one-shot approvals.</summary>
    [HttpGet("readiness")]
    [ProducesResponseType<List<PrinterReadinessDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReadiness([FromQuery] Guid warehouseId,
        [FromServices] IPrinterReadinessService readiness, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.View, warehouseId, ct)) is { } denied)
            return denied;
        var edit = await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct);
        return Ok(await readiness.GetAsync(warehouseId, edit.Allowed, ct));
    }

    /// <summary>Approve or revoke one automatic start per printer for the active shift.</summary>
    /// <remarks>Per-printer errors are notReady, notArmed or failed.</remarks>
    [HttpPost("readiness")]
    [ProducesResponseType<List<PrinterReadinessResult>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetReadiness(SetPrinterReadinessRequest request,
        [FromServices] IPrinterReadinessService readiness, CancellationToken ct)
    {
        if (AccessError(await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, request.WarehouseId, ct)) is { } denied)
            return denied;
        return Ok(await readiness.SetAsync(request, ct));
    }

    /// <summary>Queue prepared members of a planned visit on connected printers.</summary>
    [HttpPost("group-start")]
    [ProducesResponseType<PrintRunGroupResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StartGroup(StartPrintRunGroupRequest request, CancellationToken ct)
    {
        if (request.Items.Any(item => item is null || item.Request is null) ||
            request.Items.Select(item => item.RunId).Distinct().Count() != request.Items.Length)
            return UnprocessableEntity("items", ErrorCode.ValidationError, "Provide one assignment per print run.");

        return Ok(await RunGroupAsync(request.WarehouseId, request.GroupId,
            request.Items.Select(item => (item.RunId, (StartPrintRunRequest?)item.Request)), ct));
    }

    private async Task<PrintRunGroupResult> RunGroupAsync(Guid warehouseId, string groupId,
        IEnumerable<(Guid Id, StartPrintRunRequest? Start)> items, CancellationToken ct, Guid[]? readyRunIds = null)
    {
        var outputRule = access.For<PrintPartStock>();
        var edit = await Rule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct);
        var confirm = await outputRule.CheckWarehouseAsync(User, AccessLevel.Edit, warehouseId, ct);
        var results = new List<PrintRunGroupItemResult>();
        foreach (var (id, start) in items)
        {
            try
            {
                var problem = await db.Database.ExecuteInTransactionAsync("print.operator_group", async () =>
                {
                    if (!edit.Allowed && (start is not null || !confirm.Allowed))
                        return GroupAccessProblem(edit);
                    await locks.LockAsync<PrintRun>(id, ct);
                    var run = await db.PrintRuns.FindAsync([id], ct);
                    if (run?.WarehouseId != warehouseId)
                        return AppProblems.NotFound(ErrorCode.PrintRunNotFound, "Print run not found.");
                    if ((start is not null || run.BedReleasedAt is null) && !edit.Allowed)
                        return GroupAccessProblem(edit);
                    if (start is null && run.PlateVersionId is not null && !confirm.Allowed)
                        return GroupAccessProblem(confirm);

                    await locks.LockAsync<Printer>(run.PrinterId, ct);
                    await locks.LockAsync<Warehouse>(warehouseId, ct);

                    if (start is not null && run.StartedAt is not null)
                        return await schedule.IsGroupMemberAsync(run, groupId, true, ct)
                            ? (await flashForge.QueueStartAsync(run, start, ct)).Error
                            : GroupStateProblem();
                    if (start is null && run.BedReleasedAt is not null && run.InspectedAt is not null &&
                        run.Outcome == PrintRunOutcome.Completed)
                    {
                        if (!await schedule.IsGroupMemberAsync(run, groupId, false, ct))
                            return GroupStateProblem();
                        return run.PlateVersionId is null ? null :
                            await output.InspectAsync(run, new InspectPrintRunRequest { AllGood = true }, ct);
                    }

                    var board = await schedule.GetAsync(warehouseId, User, ct);
                    var tasks = board?.Tasks.Where(task => task.Id == id && task.GroupId == groupId) ?? [];
                    if (start is not null)
                    {
                        if (!tasks.Any(task => task.CanGroupStart))
                            return GroupStateProblem();
                        if (await CheckStartDuringReplanAsync(run, ct) is { } blocked)
                            return blocked;
                        return (await flashForge.QueueStartAsync(run, start, ct)).Error;
                    }

                    return tasks.FirstOrDefault(task => task.CanGroupConfirm) is { } confirmTask
                        ? await ConfirmGroupRunAsync(run, confirmTask, readyRunIds?.Contains(id) == true &&
                            board!.RemotePrinters.Contains(run.PrinterId), ct)
                        : GroupStateProblem();
                }, ct);
                if (start is not null && problem is not null)
                    logger.LogInformation("Print group {PrintGroupId} did not queue run {PrintRunId}: {StatusCode} ({ErrorCodes})",
                        groupId, id, problem.Status, string.Join(",",
                            problem.Errors.Values.SelectMany(errors => errors).Select(error => error.Code).Distinct()));
                results.Add(new(id, problem));
            }
            catch (Exception error) when (error is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogError(error, "Print group action failed for run {PrintRunId}", id);
                results.Add(new(id, new AppProblemDetails
                {
                    Status = StatusCodes.Status500InternalServerError,
                    Title = "The print run action could not be completed.",
                }));
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return new(results);
    }

    private async Task<AppProblemDetails?> ConfirmGroupRunAsync(PrintRun run, PrintOperatorTask task, bool approveNextStart, CancellationToken ct)
    {
        var before = await FindSnapshotAsync(run.Id, ct);
        var released = run.BedReleasedAt is null;
        var problem = await ReleaseBedAsync(run, ct, task);
        if (problem is null && run.PlateVersionId is not null)
            problem = await output.InspectAsync(run, new InspectPrintRunRequest { AllGood = true }, ct);
        if (problem is null)
        {
            if (released && approveNextStart)
                if (await printerReadiness.ApproveReleasedAsync(run.WarehouseId, run.PrinterId, ct) is { } readinessProblem)
                    return readinessProblem;
            await SaveMutationAsync(run, before, ct);
        }
        return problem;
    }

    private static AppProblemDetails GroupStateProblem() =>
        AppProblems.Conflict(ErrorCode.PrintRunInvalidState, "The print run is no longer ready for this group action.");

    private static AppProblemDetails GroupAccessProblem(AccessVerdict verdict) =>
        AppProblems.Root(verdict.Denial == AccessDenial.TokenInvalid ? 401 : 403, verdict.Code, verdict.Message);

    private async Task<AppProblemDetails?> CheckStartDuringReplanAsync(PrintRun run, CancellationToken ct)
    {
        if (run.StartedAt is not null || run.Outcome is not null)
            return null;

        await locks.LockAsync<Printer>(run.PrinterId, ct);
        await locks.LockAsync<Warehouse>(run.WarehouseId, ct);
        return await schedule.CheckStartDuringReplanAsync(run.WarehouseId, ct);
    }

    private async Task<IActionResult> MutateAsync(
        Guid id, Func<PrintRun, Task<AppProblemDetails?>> mutate, CancellationToken ct, bool confirmsOutput = false)
    {
        var outputRule = access.For<PrintPartStock>();
        var precheck = confirmsOutput
            ? await outputRule.PrecheckAsync(User, AccessLevel.Edit, ct)
            : await Rule.PrecheckAsync(User, AccessLevel.Edit, ct);
        if (AccessError(precheck) is { } denied)
            return denied;

        var run = await db.PrintRuns.FindAsync([id], ct);
        if (run is null)
            return NotFound(ErrorCode.PrintRunNotFound, "Print run not found.");
        var verdict = confirmsOutput
            ? await outputRule.CheckWarehouseAsync(User, AccessLevel.Edit, run.WarehouseId, ct)
            : await Rule.CheckAsync(User, AccessLevel.Edit, run, ct);
        if (AccessError(verdict) is { } error)
            return error;

        var before = await FindSnapshotAsync(id, ct);
        if (await mutate(run) is { } mutationError)
            return Problem(mutationError);
        return Ok(await SaveMutationAsync(run, before, ct));
    }

    private async Task<PrintRunDto?> SaveMutationAsync(PrintRun run, PrintRunDto? before, CancellationToken ct)
    {
        await locks.LockAsync<Warehouse>(run.WarehouseId, ct);
        if (await db.SaveChangesAsync(ct) == 0)
            return before;

        var dto = await FindSnapshotAsync(run.Id, ct);
        await changeLog.CompareAndSaveToChangelog(before, dto);
        if (before is not null && dto is not null &&
            (before.Outcome != dto.Outcome || before.BedReleasedAt != dto.BedReleasedAt ||
                before.InspectedAt != dto.InspectedAt))
            await notifier.PublishEntityChangedAsync(AppEntityType.Warehouse, run.WarehouseId, HttpContext, ct);
        foreach (var printerId in new[] { before, dto }
                     .Where(snapshot => snapshot is { StartedAt: not null, BedReleasedAt: null })
                     .Select(snapshot => snapshot!.PrinterId).Distinct())
            await notifier.PublishEntityChangedAsync(AppEntityType.Printer, printerId, HttpContext, ct);
        return dto;
    }

    private Task<PrintRunDto?> FindSnapshotAsync(Guid id, CancellationToken ct) =>
        db.PrintRuns.AsSplitQuery().Where(run => run.Id == id).Select(PrintRunDto.Projection).FirstOrDefaultAsync(ct);
}
