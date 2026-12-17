using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintGCodeService
{
    Task<(DataFile? File, string? Sha256, PrintGCodeMetadata? Metadata, AppProblemDetails? Error)> StoreAsync(
        IFormFile? input, Guid? createdById, CancellationToken ct);
}
