using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public interface IPrinterConnectionService
{
    Task<IReadOnlyList<PrinterStatusDto>> GetStatusesAsync(IReadOnlyList<Printer> printers, CancellationToken ct);
    Task<(IReadOnlyList<DiscoveredPrinter>? Value, AppProblemDetails? Error)> DiscoverAsync(
        Guid warehouseId, Guid gatewayId, CancellationToken ct);
    Task<(PrinterDto? Value, AppProblemDetails? Error)> ConnectAsync(
        Guid warehouseId, ConnectPrinterRequest request, CancellationToken ct);
    Task<AppProblemDetails?> DisconnectAsync(Guid warehouseId, Guid printerId, CancellationToken ct);
    Task<(IReadOnlyList<PrinterRefreshResult>? Value, AppProblemDetails? Error)> RefreshAsync(
        Guid warehouseId, CancellationToken ct);
}
