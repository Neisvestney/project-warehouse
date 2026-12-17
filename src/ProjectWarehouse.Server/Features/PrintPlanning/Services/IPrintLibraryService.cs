using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintLibraryService
{
    IQueryable<PrintPlateVersion> VersionsWithDetails();

    Task<PrintPlateVersion?> LockVersionForEditAsync(Guid versionId, CancellationToken ct);

    PrintPlateVersion CreateDraft(PrintPlate plate, DataFile file, string sha256, PrintGCodeMetadata? metadata);

    Task<PrintPlateVersionDto> SetVersionRetiredAtAsync(PrintPlateVersion version, DateTime? retiredAt, CancellationToken ct);

    Task<AppProblemDetails?> SetComponentsAsync(
        PrintProductRecipe recipe, PrintPartQuantityRequest[] components, CancellationToken ct);

    Task<AppProblemDetails?> SetVersionParametersAsync(
        PrintPlateVersion version, SavePrintPlateVersionRequest request, CancellationToken ct);
}
