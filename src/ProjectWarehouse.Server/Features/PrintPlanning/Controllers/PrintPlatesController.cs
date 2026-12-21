using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/plates")]
public sealed class PrintPlatesController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IEntityLockService locks,
    IPrintLibraryService library,
    IPrintGCodeService gCode,
    IDataFileContentService fileContent,
    IChangeLogService<PrintPlateDto> plateChangeLog,
    IChangeLogService<PrintPlateVersionDto> versionChangeLog) : AppControllerBase
{
    private EntityAccessRule<PrintPlate> Rule => access.For<PrintPlate>();
    private bool CanEditLibrary => AccessScope.Has(User, Permissions.PrintPlanning.Manage);

    /// <summary>List print plates. Draft-only plates are visible to users who manage the shared library.</summary>
    [HttpGet]
    [ProducesResponseType<Paginated<PrintPlateDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var plates = (await Rule.QueryAsync(User, AccessLevel.View, ct)).WhereMatchesSearch(plate => plate.Name, search);
        if (!CanEditLibrary)
            plates = plates.Where(plate => plate.Versions.Any(version => version.PublishedAt != null));
        return Ok(await plates.OrderBy(plate => plate.Name).ThenBy(plate => plate.Id)
            .Select(PrintPlateDto.Projection).ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Create a shared print plate.</summary>
    /// <remarks>Requires unscoped <c>print_planning.manage</c>. A plate hosts successive versions.</remarks>
    [HttpPost]
    [Transactional]
    [ProducesResponseType<PrintPlateDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreatePrintPlateRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var plate = new PrintPlate { Id = Guid.NewGuid(), Name = request.Name.Trim() };
        db.PrintPlates.Add(plate);
        await db.SaveChangesAsync(ct);

        var dto = PrintPlateDto.From(plate);
        await plateChangeLog.CompareAndSaveToChangelog(null, dto);
        return Ok(dto);
    }

    /// <summary>Get a print plate by ID.</summary>
    /// <remarks>Returns 404 <c>printPlateNotFound</c> for an unknown or inaccessible plate.</remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<PrintPlateDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var canEdit = CanEditLibrary;
        var dto = await db.PrintPlates.Where(plate => plate.Id == id &&
                (canEdit || plate.Versions.Any(version => version.PublishedAt != null)))
            .Select(plate => new PrintPlateDetailsDto(plate.Id, plate.Name, plate.IsDisabled,
                plate.Versions.Any(version => version.PublishedAt != null && version.RetiredAt == null)))
            .FirstOrDefaultAsync(ct);
        return dto is null ? NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.") : Ok(dto);
    }

    /// <summary>Rename a print plate across all its versions.</summary>
    /// <remarks>Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPlateNotFound</c> for an unknown plate.</remarks>
    [HttpPut("{id:guid}/name")]
    [Authorize(Policy = Permissions.PrintPlanning.Manage)]
    [LocksEntity<PrintPlate>]
    [ProducesResponseType<PrintPlateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Rename(Guid id, CreatePrintPlateRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var plate = await db.PrintPlates.FindAsync([id], ct);
        if (plate is null)
            return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");

        var before = PrintPlateDto.From(plate);
        plate.Name = request.Name.Trim();
        await db.SaveChangesAsync(ct);
        var dto = PrintPlateDto.From(plate);
        await plateChangeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Disable or enable a print plate for new assignments and planning.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Keeps publication and existing assignments intact.
    /// Returns 404 <c>printPlateNotFound</c> for an unknown plate.
    /// </remarks>
    [HttpPut("{id:guid}/disabled")]
    [Authorize(Policy = Permissions.PrintPlanning.Manage)]
    [LocksEntity<PrintPlate>]
    [ProducesResponseType<PrintPlateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetDisabled(Guid id, SetPrintPlateDisabledRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var plate = await db.PrintPlates.FindAsync([id], ct);
        if (plate is null)
            return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");

        var before = PrintPlateDto.From(plate);
        plate.IsDisabled = request.IsDisabled;
        await db.SaveChangesAsync(ct);
        var dto = PrintPlateDto.From(plate);
        await plateChangeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Delete a shared print plate with no versions.</summary>
    /// <remarks>Returns 409 <c>printPlateHasVersions</c> while the plate has any draft or published version.</remarks>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.PrintPlanning.Manage)]
    [LocksEntity<PrintPlate>(ForDelete = true)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var plate = await db.PrintPlates.FindAsync([id], ct);
        if (plate is null)
            return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");
        if (await db.PrintPlateVersions.AnyAsync(version => version.PlateId == id, ct))
            return Conflict(ErrorCode.PrintPlateHasVersions, "Print plates that have versions cannot be deleted.");

        var before = PrintPlateDto.From(plate);
        db.PrintPlates.Remove(plate);
        await db.SaveChangesAsync(ct);
        await plateChangeLog.CompareAndSaveToChangelog(before, null);
        return NoContent();
    }

    /// <summary>List versions of a plate in descending version order.</summary>
    /// <remarks>Drafts are visible to library managers. Compatibility names and IDs respect the caller's printer scope.</remarks>
    [HttpGet("{id:guid}/versions")]
    [ProducesResponseType<Paginated<PrintPlateVersionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVersions(
        Guid id,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var canEdit = CanEditLibrary;
        if (!await db.PrintPlates.AnyAsync(plate => plate.Id == id &&
                (canEdit || plate.Versions.Any(version => version.PublishedAt != null)), ct))
            return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");

        var versions = await library.VersionsWithDetails().AsNoTracking()
            .Where(version => version.PlateId == id && (canEdit || version.PublishedAt != null))
            .OrderByDescending(version => version.Number).ThenBy(version => version.Id)
            .ToPaginatedAsync(page, pageSize, ct);
        var printerScope = canEdit ? null : await VisiblePrinterIdsAsync(ct);

        return Ok(new Paginated<PrintPlateVersionDto>
        {
            Items = versions.Items.Select(version => PrintPlateVersionDto.From(version, printerScope)).ToList(),
            Total = versions.Total,
            Page = versions.Page,
            PageSize = versions.PageSize,
        });
    }

    /// <summary>Upload a G-code file as a new draft version of a plate.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Send <c>file</c> as multipart/form-data.
    /// The upload is stored unchanged with a SHA-256 digest. Accepts text .gcode and .gco files
    /// up to 100 MiB within a 101 MiB request limit.
    /// Returns 404 <c>printPlateNotFound</c> for an unknown plate, or 422 <c>dataFileEmpty</c>,
    /// <c>dataFileTooLarge</c>, <c>dataFileTypeNotAllowed</c> or <c>dataFileStorageError</c> for rejected uploads.
    /// </remarks>
    [HttpPost("{id:guid}/versions")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(PrintGCodeService.MaxFileSizeBytes + 1024 * 1024)]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UploadVersion(Guid id, IFormFile? file, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        if (!await db.PrintPlates.AnyAsync(plate => plate.Id == id, ct))
            return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");

        // A failed attach leaves an unreferenced file row that the storage GC can collect.
        var (storedFile, sha256, metadata, error) = await gCode.StoreAsync(file, GetCurrentUserId(), ct);
        if (error is not null)
            return Problem(error);

        try
        {
            return await db.Database.ExecuteInTransactionAsync<IActionResult>("print.version.upload", async () =>
            {
                await locks.LockAsync<PrintPlate>(id, ct);
                var plate = await db.PrintPlates.FindAsync([id], ct);
                if (plate is null)
                    return NotFound(ErrorCode.PrintPlateNotFound, "Print plate not found.");

                var version = library.CreateDraft(plate, storedFile!, sha256!, metadata);
                await db.SaveChangesAsync(ct);

                var dto = PrintPlateVersionDto.From(version);
                await versionChangeLog.CompareAndSaveToChangelog(null, dto);
                return Ok(dto);
            }, ct);
        }
        catch (EntityLockedException)
        {
            return Conflict(ErrorCode.EntityLocked, "The print plate is being changed by another request.");
        }
    }

    /// <summary>Set the print duration, expected output and printer compatibility of a draft version.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPlateVersionNotFound</c> for an unknown
    /// version, 409 <c>printPlateVersionPublished</c> for a published version, and 422 <c>printPartNotFound</c> or
    /// <c>printerNotFound</c> for unknown references.
    /// </remarks>
    [HttpPut("versions/{id:guid}")]
    [Transactional]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateVersion(Guid id, SavePrintPlateVersionRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        await locks.LockManyAsync<Printer>(request.CompatiblePrinterIds, ct);
        var version = await library.LockVersionForEditAsync(id, ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (version.PublishedAt is not null)
            return Conflict(ErrorCode.PrintPlateVersionPublished, "Published versions cannot be edited.");

        var before = PrintPlateVersionDto.From(version);
        if (await library.SetVersionParametersAsync(version, request, ct) is { } error)
            return Problem(error);
        await db.SaveChangesAsync(ct);

        var dto = PrintPlateVersionDto.From(version);
        await versionChangeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Save edited parameters as a new draft using the file of a published version.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPlateVersionNotFound</c> for an unknown
    /// version, 409 <c>printPlateVersionNotPublished</c> for a draft source, and 422 <c>printPartNotFound</c> or
    /// <c>printerNotFound</c> for unknown references.
    /// </remarks>
    [HttpPost("versions/{id:guid}/copy")]
    [Transactional]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CopyVersion(Guid id, SavePrintPlateVersionRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        await locks.LockManyAsync<Printer>(request.CompatiblePrinterIds, ct);
        var source = await library.LockVersionForEditAsync(id, ct);
        if (source is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (source.PublishedAt is null)
            return Conflict(ErrorCode.PrintPlateVersionNotPublished, "Only published versions can be copied.");

        var version = library.CreateDraft(source.Plate, source.File, source.Sha256, source.GCodeMetadata);
        if (await library.SetVersionParametersAsync(version, request, ct) is { } error)
            return Problem(error);
        await db.SaveChangesAsync(ct);

        var dto = PrintPlateVersionDto.From(version);
        await versionChangeLog.CompareAndSaveToChangelog(null, dto);
        return Ok(dto);
    }

    /// <summary>Publish a complete version and retire the previously active version of this plate.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPlateVersionNotFound</c> for an unknown
    /// version and 409 <c>printPlateVersionIncomplete</c> when draft parameters are missing.
    /// </remarks>
    [HttpPost("versions/{id:guid}/publish")]
    [Transactional]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PublishVersion(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var version = await library.LockVersionForEditAsync(id, ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (version.PublishedAt is not null)
            return Ok(PrintPlateVersionDto.From(version));
        if (version.DurationMinutes is null || version.Outputs.Count == 0 ||
            (!version.AnyPrinter && version.CompatiblePrinters.Count == 0))
            return Conflict(ErrorCode.PrintPlateVersionIncomplete, "Fill in the version parameters before publishing.");

        var before = PrintPlateVersionDto.From(version);
        var publishedAt = DateTime.UtcNow;
        var previous = await library.VersionsWithDetails().SingleOrDefaultAsync(other =>
            other.PlateId == version.PlateId && other.PublishedAt != null && other.RetiredAt == null, ct);
        if (previous is not null)
            await library.SetVersionRetiredAtAsync(previous, publishedAt, ct);

        version.PublishedAt = publishedAt;
        await db.SaveChangesAsync(ct);

        var dto = PrintPlateVersionDto.From(version);
        await versionChangeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Retire a published version so it can no longer be assigned to new runs.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Existing runs keep their version.
    /// Returns 404 <c>printPlateVersionNotFound</c> for an unknown version or 409
    /// <c>printPlateVersionNotPublished</c> for a draft.
    /// </remarks>
    [HttpPost("versions/{id:guid}/retire")]
    [Transactional]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RetireVersion(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var version = await library.LockVersionForEditAsync(id, ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (version.PublishedAt is null)
            return Conflict(ErrorCode.PrintPlateVersionNotPublished, "Only published versions can be retired.");

        return Ok(version.RetiredAt is null
            ? await library.SetVersionRetiredAtAsync(version, DateTime.UtcNow, ct)
            : PrintPlateVersionDto.From(version));
    }

    /// <summary>Reactivate a retired plate version when no other version is active.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. A disabled plate remains unavailable for new runs.
    /// Returns 404 <c>printPlateVersionNotFound</c> for an unknown version, 409 <c>printPlateVersionNotPublished</c>
    /// for a draft or 409 <c>printPlateAlreadyHasActiveVersion</c> when another version is active.
    /// </remarks>
    [HttpPost("versions/{id:guid}/reactivate")]
    [Transactional]
    [ProducesResponseType<PrintPlateVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReactivateVersion(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var version = await library.LockVersionForEditAsync(id, ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (version.PublishedAt is null)
            return Conflict(ErrorCode.PrintPlateVersionNotPublished, "Only published versions can be reactivated.");
        if (version.RetiredAt is null)
            return Ok(PrintPlateVersionDto.From(version));

        if (await db.PrintPlateVersions.AnyAsync(other =>
                other.PlateId == version.PlateId && other.PublishedAt != null && other.RetiredAt == null, ct))
            return Conflict(ErrorCode.PrintPlateAlreadyHasActiveVersion, "This print plate already has an active version.");

        return Ok(await library.SetVersionRetiredAtAsync(version, null, ct));
    }

    /// <summary>Delete a draft or retired plate version that is unused by print runs.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPlateVersionNotFound</c> for an unknown
    /// version and 409 <c>printPlateVersionActive</c> for an active version or
    /// <c>printPlateVersionInUse</c> for a version referenced by a run.
    /// </remarks>
    [HttpDelete("versions/{id:guid}")]
    [Transactional]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteVersion(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var version = await library.LockVersionForEditAsync(id, ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");
        if (version.PublishedAt is not null && version.RetiredAt is null)
            return Conflict(ErrorCode.PrintPlateVersionActive, "Retire the active version before deleting it.");

        await locks.LockAsync<PrintPlateVersion>(id, forDelete: true, ct: ct);
        if (await db.PrintRuns.AnyAsync(run => run.PlateVersionId == id, ct))
            return Conflict(ErrorCode.PrintPlateVersionInUse, "Versions referenced by print runs cannot be deleted.");

        var before = PrintPlateVersionDto.From(version);
        db.PrintPlateVersions.Remove(version);
        await db.SaveChangesAsync(ct);
        await versionChangeLog.CompareAndSaveToChangelog(before, null);
        return NoContent();
    }

    /// <summary>Download the immutable G-code bytes for manual transfer to a printer.</summary>
    /// <remarks>Draft files are visible to library managers. Returns 404 for an unavailable version or missing file.</remarks>
    [HttpGet("versions/{id:guid}/g-code")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadGCode(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var canEdit = CanEditLibrary;
        var version = await db.PrintPlateVersions.AsNoTracking().Include(version => version.File)
            .FirstOrDefaultAsync(version => version.Id == id && (canEdit || version.PublishedAt != null), ct);
        if (version is null)
            return NotFound(ErrorCode.PrintPlateVersionNotFound, "Print plate version not found.");

        var content = await fileContent.OpenOriginalAsync(version.File, ct);
        if (content is null)
            return NotFound(ErrorCode.DataFileNotFound, "G-code file content is missing.");

        Response.Headers.CacheControl = "private, no-store";
        return StreamDataFile(content with { ContentType = "application/octet-stream" });
    }

    private async Task<HashSet<Guid>> VisiblePrinterIdsAsync(CancellationToken ct)
    {
        var printers = await access.For<Printer>().QueryAsync(User, AccessLevel.View, ct);
        return await printers.Select(printer => printer.Id).ToHashSetAsync(ct);
    }
}
