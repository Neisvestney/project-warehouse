using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/parts")]
public sealed class PrintPartsController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IChangeLogService<PrintPartDto> changeLog) : AppControllerBase
{
    private EntityAccessRule<PrintPart> Rule => access.For<PrintPart>();

    /// <summary>List the shared part directory.</summary>
    [HttpGet]
    [ProducesResponseType<Paginated<PrintPartDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][MaxLength(200)] string? search,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var parts = (await Rule.QueryAsync(User, AccessLevel.View, ct)).WhereMatchesSearch(part => part.Name, search);
        return Ok(await parts.OrderBy(part => part.Name).ThenBy(part => part.Id)
            .Select(part => new PrintPartDto(part.Id, part.Name)).ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Create a shared print part.</summary>
    /// <remarks>Requires unscoped <c>print_planning.manage</c>.</remarks>
    [HttpPost]
    [Transactional]
    [ProducesResponseType<PrintPartDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(SavePrintPartRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var part = new PrintPart { Id = Guid.NewGuid(), Name = request.Name.Trim() };
        db.PrintParts.Add(part);
        await db.SaveChangesAsync(ct);

        var dto = new PrintPartDto(part.Id, part.Name);
        await changeLog.CompareAndSaveToChangelog(null, dto);
        return Ok(dto);
    }

    /// <summary>Rename a shared print part.</summary>
    /// <remarks>Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>printPartNotFound</c> for an unknown part.</remarks>
    [HttpPut("{id:guid}")]
    [LocksEntity<PrintPart>]
    [ProducesResponseType<PrintPartDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid id, SavePrintPartRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var part = await db.PrintParts.FindAsync([id], ct);
        if (part is null)
            return NotFound(ErrorCode.PrintPartNotFound, "Print part not found.");

        var before = new PrintPartDto(part.Id, part.Name);
        part.Name = request.Name.Trim();
        await db.SaveChangesAsync(ct);

        var dto = new PrintPartDto(part.Id, part.Name);
        await changeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Delete an unused shared print part.</summary>
    /// <remarks>Returns 409 <c>printPartInUse</c> when a recipe, plate version, stock balance or print history references the part.</remarks>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.PrintPlanning.Manage)]
    [LocksEntity<PrintPart>(ForDelete = true)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var part = await db.PrintParts.FindAsync([id], ct);
        if (part is null)
            return NotFound(ErrorCode.PrintPartNotFound, "Print part not found.");

        if (await db.Set<PrintProductComponent>().AnyAsync(component => component.PartId == id, ct) ||
            await db.Set<PrintPlateOutput>().AnyAsync(output => output.PartId == id, ct) ||
            await db.PrintPartStocks.AnyAsync(stock => stock.PartId == id, ct) ||
            await db.Set<PrintRunOutput>().AnyAsync(output => output.PartId == id, ct) ||
            await db.Set<PrintAssemblyComponent>().AnyAsync(component => component.PartId == id, ct))
            return Conflict(ErrorCode.PrintPartInUse, "The part is referenced by the print library, stock or print history.");

        var before = new PrintPartDto(part.Id, part.Name);
        db.PrintParts.Remove(part);
        await db.SaveChangesAsync(ct);
        await changeLog.CompareAndSaveToChangelog(before, null);
        return NoContent();
    }
}
