using AutoMapper;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintLibraryService(
    ApplicationDbContext db,
    IListUpdater listUpdater,
    IEntityLockService locks,
    IChangeLogService<PrintPlateVersionDto> versionChangeLog)
    : IPrintLibraryService
{
    public IQueryable<PrintPlateVersion> VersionsWithDetails() => db.PrintPlateVersions
        .Include(version => version.Plate)
        .Include(version => version.File)
        .Include(version => version.Outputs).ThenInclude(output => output.Part)
        .Include(version => version.CompatiblePrinters).ThenInclude(compatibility => compatibility.Printer)
        .AsSplitQuery();

    public async Task<PrintPlateVersion?> LockVersionForEditAsync(Guid versionId, CancellationToken ct)
    {
        var plateId = await db.PrintPlateVersions.Where(version => version.Id == versionId)
            .Select(version => (Guid?)version.PlateId).SingleOrDefaultAsync(ct);
        if (plateId is not { } id)
            return null;

        await locks.LockAsync<PrintPlate>(id, ct);
        return await VersionsWithDetails().SingleOrDefaultAsync(version => version.Id == versionId, ct);
    }

    public PrintPlateVersion CreateDraft(PrintPlate plate, DataFile file, string sha256, PrintGCodeMetadata? metadata)
    {
        var version = new PrintPlateVersion
        {
            Id = Guid.NewGuid(),
            PlateId = plate.Id,
            Plate = plate,
            Number = ++plate.LastVersionNumber,
            FileId = file.Id,
            File = file,
            Sha256 = sha256,
            GCodeMetadata = metadata,
            DurationMinutes = metadata?.EstimateMinutes(),
        };
        db.PrintPlateVersions.Add(version);
        return version;
    }

    public async Task<PrintPlateVersionDto> SetVersionRetiredAtAsync(
        PrintPlateVersion version, DateTime? retiredAt, CancellationToken ct)
    {
        var before = PrintPlateVersionDto.From(version);
        version.RetiredAt = retiredAt;
        await db.SaveChangesAsync(ct);
        var dto = PrintPlateVersionDto.From(version);
        await versionChangeLog.CompareAndSaveToChangelog(before, dto);
        return dto;
    }

    public async Task<AppProblemDetails?> SetComponentsAsync(
        PrintProductRecipe recipe, PrintPartQuantityRequest[] components, CancellationToken ct)
    {
        var (parts, error) = await LoadPartsAsync(components, "components", ct);
        if (error is not null)
            return error;

        listUpdater.UpdateList(components.ToList(), recipe.Components, db.Set<PrintProductComponent>(),
            (component, input) => component.PartId == input.PartId,
            _ => false,
            (input, component) =>
            {
                component.RecipeId = recipe.Id;
                component.Part = parts[input.PartId];
            });
        return null;
    }

    public async Task<AppProblemDetails?> SetVersionParametersAsync(
        PrintPlateVersion version, SavePrintPlateVersionRequest request, CancellationToken ct)
    {
        var (parts, error) = await LoadPartsAsync(request.Outputs, "outputs", ct);
        if (error is not null)
            return error;

        var ids = request.CompatiblePrinterIds.Distinct().ToArray();
        if (request.AnyPrinter != (ids.Length == 0) || ids.Length != request.CompatiblePrinterIds.Length)
            return AppProblems.UnprocessableEntity("compatiblePrinterIds", ErrorCode.ValidationError,
                "Choose all printers or a non-empty list of distinct printers.");

        var printers = await db.PrintPrinters.Where(printer => ids.Contains(printer.Id))
            .ToDictionaryAsync(printer => printer.Id, ct);
        if (printers.Count != ids.Length)
            return AppProblems.UnprocessableEntity("compatiblePrinterIds", ErrorCode.PrinterNotFound,
                "A compatible printer does not exist.");

        version.DurationMinutes = request.DurationMinutes;
        version.AnyPrinter = request.AnyPrinter;
        listUpdater.UpdateList(request.Outputs.ToList(), version.Outputs, db.Set<PrintPlateOutput>(),
            (output, input) => output.PartId == input.PartId,
            _ => false,
            (input, output) =>
            {
                output.VersionId = version.Id;
                output.Part = parts[input.PartId];
            });

        listUpdater.UpdateList(printers.Values.ToList(), version.CompatiblePrinters, db.Set<PrintPlatePrinter>(),
            (compatibility, printer) => compatibility.PrinterId == printer.Id,
            _ => false,
            (printer, compatibility) =>
            {
                compatibility.VersionId = version.Id;
                compatibility.PrinterId = printer.Id;
                compatibility.Printer = printer;
            });
        return null;
    }

    private async Task<(Dictionary<Guid, PrintPart> Parts, AppProblemDetails? Error)> LoadPartsAsync(
        PrintPartQuantityRequest[] input, string field, CancellationToken ct)
    {
        if (input.Any(part => part is null))
            return ([], AppProblems.UnprocessableEntity(field, ErrorCode.Required, "Part entries are required."));

        var ids = input.Select(part => part.PartId).Distinct().ToArray();
        if (ids.Length != input.Length)
            return ([], AppProblems.UnprocessableEntity(field, ErrorCode.ValidationError,
                "A part can appear only once."));

        await locks.LockManyAsync<PrintPart>(ids, ct);
        var parts = await db.PrintParts.Where(part => ids.Contains(part.Id)).ToDictionaryAsync(part => part.Id, ct);
        return parts.Count == ids.Length
            ? (parts, null)
            : (parts, AppProblems.UnprocessableEntity(field, ErrorCode.PrintPartNotFound, "A part does not exist."));
    }
}

public sealed class PrintLibraryMappingProfile : Profile
{
    public PrintLibraryMappingProfile()
    {
        CreateMap<PrintPartQuantityRequest, PrintProductComponent>(MemberList.None);
        CreateMap<PrintPartQuantityRequest, PrintPlateOutput>(MemberList.None);
        CreateMap<Printer, PrintPlatePrinter>(MemberList.None);
    }
}
