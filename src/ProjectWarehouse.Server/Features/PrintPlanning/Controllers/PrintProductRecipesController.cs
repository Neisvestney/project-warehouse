using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Controllers;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Concurrency;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Controllers;

[Authorize]
[Route(PrintPlanningExtensions.ApiPrefix + "/recipes")]
public sealed class PrintProductRecipesController(
    ApplicationDbContext db,
    EntityAccessRegistry access,
    IPrintLibraryService library,
    IChangeLogService<PrintProductRecipeDto> changeLog) : AppControllerBase
{
    private EntityAccessRule<PrintProductRecipe> Rule => access.For<PrintProductRecipe>();

    /// <summary>List the shared product compositions.</summary>
    /// <remarks>Matches catalog search text and, when provided, any of the selected catalog item IDs.</remarks>
    [HttpGet]
    [ProducesResponseType<Paginated<PrintProductRecipeDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery][MaxLength(200)] string? searchString = null,
        [FromQuery] Guid[]? catalogItemIds = null,
        [FromQuery][Range(1, int.MaxValue)] int page = 1,
        [FromQuery][Range(1, 200)] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var recipes = (await Rule.QueryAsync(User, AccessLevel.View, ct))
            .WhereMatchesSearch(recipe => recipe.CatalogItem.SearchString, searchString, fuzzy: true);
        if (catalogItemIds is { Length: > 0 })
            recipes = recipes.Where(recipe => catalogItemIds.Contains(recipe.Id));

        return Ok(await recipes.OrderBy(recipe => recipe.CatalogItem.FullName).ThenBy(recipe => recipe.Id)
            .Select(PrintProductRecipeDto.Projection).ToPaginatedAsync(page, pageSize, ct));
    }

    /// <summary>Get the print composition of a catalog product.</summary>
    /// <remarks>Returns 404 <c>printProductRecipeNotFound</c> if the product has no composition.</remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<PrintProductRecipeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.View, ct)) is { } denied)
            return denied;

        var dto = await FindSnapshotAsync(id, ct);
        return dto is null ? NotFound(ErrorCode.PrintProductRecipeNotFound, "Print composition not found.") : Ok(dto);
    }

    /// <summary>Set the complete print composition of a catalog product.</summary>
    /// <remarks>
    /// Requires unscoped <c>print_planning.manage</c>. Returns 404 <c>catalogItemNotFound</c> for an unknown
    /// product and 422 <c>printPartNotFound</c> for unknown parts. Components must be distinct.
    /// </remarks>
    [HttpPut("{id:guid}")]
    [LocksEntity<CatalogItem>]
    [ProducesResponseType<PrintProductRecipeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Save(Guid id, SavePrintProductRecipeRequest request, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var item = await db.CatalogItems.FindAsync([id], ct);
        if (item is null)
            return NotFound(ErrorCode.CatalogItemNotFound, "Catalog item not found.");
        if (item.IsArchived || item.Type is not (CatalogItemType.Standard or CatalogItemType.Unit))
            return UnprocessableEntity("id", ErrorCode.ValidationError, "Choose an active physical catalog item.");

        var before = await FindSnapshotAsync(id, ct);
        var recipe = await db.PrintProductRecipes.Include(recipe => recipe.Components)
            .FirstOrDefaultAsync(recipe => recipe.Id == id, ct);
        if (recipe is null)
        {
            recipe = new PrintProductRecipe { Id = id, CatalogItem = item };
            db.PrintProductRecipes.Add(recipe);
        }

        if (await library.SetComponentsAsync(recipe, request.Components, ct) is { } error)
            return Problem(error);
        await db.SaveChangesAsync(ct);

        var dto = await FindSnapshotAsync(id, ct);
        await changeLog.CompareAndSaveToChangelog(before, dto);
        return Ok(dto);
    }

    /// <summary>Delete the print composition of a product without open print demands.</summary>
    /// <remarks>Returns 409 <c>printProductRecipeHasOpenDemands</c> while any warehouse has an open demand for the product.</remarks>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.PrintPlanning.Manage)]
    [LocksEntity<CatalogItem>]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<AppProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (AccessError(await Rule.PrecheckAsync(User, AccessLevel.Edit, ct)) is { } denied)
            return denied;

        var recipe = await db.PrintProductRecipes.FindAsync([id], ct);
        if (recipe is null)
            return NotFound(ErrorCode.PrintProductRecipeNotFound, "Print composition not found.");
        if (await db.PrintDemands.AnyAsync(demand => demand.CatalogItemId == id && demand.ClosedAt == null, ct))
            return Conflict(ErrorCode.PrintProductRecipeHasOpenDemands, "The product still has an open print demand.");

        var before = await FindSnapshotAsync(id, ct);
        db.PrintProductRecipes.Remove(recipe);
        await db.SaveChangesAsync(ct);
        await changeLog.CompareAndSaveToChangelog(before, null);
        return NoContent();
    }

    private Task<PrintProductRecipeDto?> FindSnapshotAsync(Guid id, CancellationToken ct) =>
        db.PrintProductRecipes.Where(recipe => recipe.Id == id).Select(PrintProductRecipeDto.Projection)
            .FirstOrDefaultAsync(ct);
}
