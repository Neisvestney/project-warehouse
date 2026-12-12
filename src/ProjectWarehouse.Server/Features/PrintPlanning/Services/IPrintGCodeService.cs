using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrintGCodeService
{
    Task<(DataFile? File, string? Sha256, AppProblemDetails? Error)> StoreAsync(
        IFormFile? input, Guid? createdById, CancellationToken ct);
}
