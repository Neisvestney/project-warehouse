using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrinterConnectionService(
    ApplicationDbContext db, IEntityLockService locks, WarehouseGatewayCommands gateway,
    FlashForgeCredentials credentials, IChangeLogService<PrinterDto> changeLog,
    IHostApplicationLifetime lifetime, ILogger<PrinterConnectionService> logger) : IPrinterConnectionService
{
    public async Task<IReadOnlyList<PrinterStatusDto>> GetStatusesAsync(
        IReadOnlyList<Printer> printers, CancellationToken ct)
    {
        if (printers.Count == 0)
            return [];

        var ids = printers.Select(printer => printer.Id).ToArray();
        var beds = await db.PrintRuns.AsNoTracking()
            .Where(run => ids.Contains(run.PrinterId) && run.StartedAt != null && run.BedReleasedAt == null)
            .Select(run => new
            {
                run.PrinterId,
                run.WarehouseId,
                Run = new PrinterBedRunDto(run.Id, run.PlateVersion.Plate.Name, run.Status,
                    run.RemoteFileName != null, run.RemoteStartUnconfirmed, run.RemoteNeedsReview),
                run.RemoteFileName,
            }).ToDictionaryAsync(run => run.PrinterId, ct);

        var groups = await Task.WhenAll(printers.GroupBy(printer => printer.GatewayId).Select(async group =>
        {
            var statuses = new List<PrinterStatusDto>();
            foreach (var printer in group)
            {
                ct.ThrowIfCancellationRequested();
                var (connection, detail, visibleFileName) = await ProbeAsync(printer);
                var bed = beds.GetValueOrDefault(printer.Id);
                var activity = detail switch
                {
                    { Status: "printing", PrintLayer: 0, PrintDuration: 0 } => "preparing",
                    _ => detail?.Status,
                };
                var fileName = activity is "preparing" or "printing" or "pausing" or "pause" or "canceling" or
                    "completed" or "cancel" or "error" ? detail?.PrintFileName : null;
                var canSeeRun = bed?.WarehouseId == printer.WarehouseId;
                var matches = canSeeRun && !string.IsNullOrEmpty(fileName) &&
                    (bed?.Run.Status == PrintRunStatus.Printing || activity is "completed" or "cancel" or "error") &&
                    string.Equals(fileName, bed?.RemoteFileName, StringComparison.Ordinal);
                statuses.Add(new(printer.Id, connection, activity, fileName is null ? null : visibleFileName,
                    matches, bed is not null, canSeeRun ? bed?.Run : null));
            }
            return statuses;
        }));
        return groups.SelectMany(group => group).ToArray();
    }

    private async Task<(PrinterConnectionStatus Connection, FlashForgeDetail? Detail, string? VisibleFileName)> ProbeAsync(
        Printer printer)
    {
        if (printer.Type != PrinterType.FlashForgeAdventurer5M)
            return (PrinterConnectionStatus.Unmanaged, null, null);
        if (printer.GatewayId is not { } gatewayId)
            return (PrinterConnectionStatus.NotConfigured, null, null);
        if (credentials.Read(printer) is not { } request)
            return (PrinterConnectionStatus.PrinterUnavailable, null, null);

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["PrinterId"] = printer.Id });
        // Canceling an in-flight command closes the shared gateway session.
        var (result, error) = await gateway.GetPrinterDetailsAsync(printer.WarehouseId, gatewayId, request,
            lifetime.ApplicationStopping, backgroundProbe: true);
        if (ReadDetail(result) is { } detail)
            return (PrinterConnectionStatus.Online, detail,
                string.IsNullOrEmpty(request.CheckCode)
                    ? null
                    : detail.PrintFileName?.Replace(request.CheckCode, "[redacted]", StringComparison.OrdinalIgnoreCase));

        return (error?.Errors.GetValueOrDefault("root")?.FirstOrDefault()?.Code switch
        {
            ErrorCode.WarehouseGatewayOffline or ErrorCode.WarehouseGatewayDisconnected
                => PrinterConnectionStatus.GatewayOffline,
            ErrorCode.WarehouseGatewayBusy => PrinterConnectionStatus.GatewayBusy,
            _ => PrinterConnectionStatus.PrinterUnavailable,
        }, null, null);
    }

    public async Task<(IReadOnlyList<DiscoveredPrinter>? Value, AppProblemDetails? Error)> DiscoverAsync(
        Guid warehouseId, Guid gatewayId, CancellationToken ct)
    {
        if (!await HasGatewayAsync(warehouseId, gatewayId, ct))
            return (null, GatewayMissing());

        var (datagrams, error) = await gateway.DiscoverAsync(warehouseId, gatewayId, ct);
        if (error is not null)
            return (null, error);

        var devices = (datagrams ?? []).Select(FlashForgeDiscovery.Read).OfType<DiscoveredPrinter>()
            .DistinctBy(device => device.SerialNumber, StringComparer.OrdinalIgnoreCase)
            .OrderBy(device => device.SerialNumber, StringComparer.OrdinalIgnoreCase).ToList();
        var serials = devices.Select(device => device.SerialNumber.ToUpperInvariant()).ToArray();
        var registered = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId &&
                printer.SerialNumber != null && serials.Contains(printer.SerialNumber.ToUpper()))
            .Select(printer => new { printer.SerialNumber, printer.Id, printer.Name })
            .ToDictionaryAsync(printer => printer.SerialNumber!, StringComparer.OrdinalIgnoreCase, ct);
        return (devices.Select(device => registered.TryGetValue(device.SerialNumber, out var printer)
            ? device with { PrinterId = printer.Id, RegisteredName = printer.Name }
            : device).ToList(), null);
    }

    public async Task<(PrinterDto? Value, AppProblemDetails? Error)> ConnectAsync(
        Guid warehouseId, ConnectPrinterRequest request, CancellationToken ct)
    {
        if (!await HasGatewayAsync(warehouseId, request.GatewayId, ct))
            return (null, GatewayMissing());

        var query = new GatewayPrinterRequest { Ip = request.Ip.Trim(), SerialNumber = request.SerialNumber, CheckCode = request.CheckCode };
        using var scope = request.PrinterId is { } knownId
            ? logger.BeginScope(new Dictionary<string, object> { ["PrinterId"] = knownId }) : null;
        var addressVerified = false;
        if (request.PrinterId is { } id)
        {
            var current = await db.PrintPrinters.AsNoTracking().Where(printer => printer.Id == id && printer.WarehouseId == warehouseId)
                .Select(printer => new { printer.GatewayId, printer.Ip, printer.SerialNumber }).SingleOrDefaultAsync(ct);
            if (current is null)
                return (null, PrinterMissing());
            if (current.GatewayId == request.GatewayId && current.Ip != query.Ip && GatewayProtocol.IsPrivateIpv4(query.Ip) &&
                string.Equals(current.SerialNumber, query.SerialNumber, StringComparison.OrdinalIgnoreCase) &&
                await IsRemoteBedOccupiedAsync(db, id, ct))
            {
                var (datagrams, discoveryError) = await gateway.DiscoverAsync(warehouseId, request.GatewayId, ct);
                if (discoveryError is not null)
                    return (null, discoveryError);

                addressVerified = (datagrams ?? []).Select(FlashForgeDiscovery.Read).OfType<DiscoveredPrinter>()
                    .Any(device => device.Ip == query.Ip &&
                        device.SerialNumber.Equals(query.SerialNumber, StringComparison.OrdinalIgnoreCase));
                if (!addressVerified)
                    return (null, AppProblems.UnprocessableEntity("ip", ErrorCode.PrinterConnectionRejected,
                        "The gateway did not find this printer at the requested address."));
            }
        }

        var (name, error) = await ReadNameAsync(warehouseId, request.GatewayId, query, ct);
        if (error is not null)
            return (null, error);

        return await db.Database.ExecuteInTransactionAsync<(PrinterDto?, AppProblemDetails?)>("printer.connect", async () =>
        {
            var serialKey = query.SerialNumber.ToUpperInvariant();
            await locks.LockKeyAsync("printer.serial", serialKey, ct);
            await locks.LockAsync<WarehouseGateway>(request.GatewayId, ct);
            if (!await HasGatewayAsync(warehouseId, request.GatewayId, ct))
                return (null, GatewayMissing());
            if (await db.PrintPrinters.AnyAsync(printer => printer.SerialNumber != null &&
                    printer.SerialNumber.ToUpper() == serialKey && printer.Id != request.PrinterId, ct))
                return (null, AppProblems.ConflictField("serialNumber", ErrorCode.PrinterSerialAlreadyRegistered,
                    "This serial number is already registered."));

            Printer printer;
            PrinterDto? before = null;
            if (request.PrinterId is { } printerId)
            {
                await locks.LockAsync<Printer>(printerId, ct);
                var existing = await FindAsync(warehouseId, printerId, ct);
                if (existing is null)
                    return (null, PrinterMissing());
                printer = existing;
                if (printer.SerialNumber is { } previous && !previous.Equals(query.SerialNumber, StringComparison.OrdinalIgnoreCase))
                    return (null, AppProblems.ConflictField("serialNumber", ErrorCode.PrinterSerialAlreadyRegistered,
                        "Disconnect this printer before changing its serial number."));
                if (printer.GatewayId is not null && (printer.GatewayId != request.GatewayId || printer.Ip != query.Ip) &&
                    !(addressVerified && printer.GatewayId == request.GatewayId && printer.SerialNumber is not null) &&
                    await IsRemoteBedOccupiedAsync(db, printerId, ct))
                    return (null, ConnectionInUse());
                before = PrinterDto.From(printer);
            }
            else
            {
                var warehouse = await db.Warehouses.FindAsync([warehouseId], ct);
                if (warehouse is null)
                    return (null, WarehouseMissing());
                printer = new Printer { Id = Guid.NewGuid(), WarehouseId = warehouseId, Warehouse = warehouse };
                db.PrintPrinters.Add(printer);
            }

            printer.Type = PrinterType.FlashForgeAdventurer5M;
            printer.Model = Printer.Adventurer5MModel;
            printer.Name = name!;
            printer.GatewayId = request.GatewayId;
            printer.Ip = query.Ip;
            printer.SerialNumber = query.SerialNumber;
            printer.ProtectedCheckCode = credentials.Protect(query.CheckCode);
            await db.SaveChangesAsync(ct);
            var after = PrinterDto.From(printer);
            await changeLog.CompareAndSaveToChangelog(before, after, "connect");
            return (after, null);
        }, ct);
    }

    public async Task<AppProblemDetails?> DisconnectAsync(Guid warehouseId, Guid printerId, CancellationToken ct)
    {
        var printer = await FindAsync(warehouseId, printerId, ct);
        if (printer is null)
            return PrinterMissing();
        if (printer.SerialNumber is null)
            return null;
        if (await IsRemoteBedOccupiedAsync(db, printerId, ct))
            return ConnectionInUse();

        var before = PrinterDto.From(printer);
        ClearConnection(printer);
        await db.SaveChangesAsync(ct);
        await changeLog.CompareAndSaveToChangelog(before, PrinterDto.From(printer), "disconnect");
        return null;
    }

    public async Task<(IReadOnlyList<PrinterRefreshResult>? Value, AppProblemDetails? Error)> RefreshAsync(
        Guid warehouseId, CancellationToken ct)
    {
        if (!await db.Warehouses.AnyAsync(warehouse => warehouse.Id == warehouseId, ct))
            return (null, WarehouseMissing());
        var connected = await db.PrintPrinters.AsNoTracking().Where(printer => printer.WarehouseId == warehouseId &&
                printer.GatewayId != null && printer.Type == PrinterType.FlashForgeAdventurer5M)
            .OrderBy(printer => printer.Name).ThenBy(printer => printer.Id).ToListAsync(ct);

        var results = await Task.WhenAll(connected.GroupBy(printer => printer.GatewayId!.Value).Select(async group =>
        {
            var items = new List<RefreshItem>();
            foreach (var printer in group)
            {
                using var scope = logger.BeginScope(new Dictionary<string, object> { ["PrinterId"] = printer.Id });
                if (credentials.Read(printer) is not { } query)
                {
                    items.Add(new(printer, null, ErrorCode.PrinterConnectionRejected));
                    continue;
                }
                var (name, error) = await ReadNameAsync(warehouseId, group.Key, query, ct);
                items.Add(new(printer, name, error?.Errors.Values.SelectMany(errors => errors).FirstOrDefault()?.Code));
            }
            return items;
        }));

        return await db.Database.ExecuteInTransactionAsync<(IReadOnlyList<PrinterRefreshResult>?, AppProblemDetails?)>(
            "printer.refresh_names", async () =>
            {
                var items = results.SelectMany(group => group).ToDictionary(item => item.Printer.Id);
                var ids = items.Keys.ToArray();
                await locks.LockManyAsync<Printer>(ids, ct: ct);
                var current = await db.PrintPrinters.Include(printer => printer.Warehouse)
                    .Where(printer => printer.WarehouseId == warehouseId && ids.Contains(printer.Id))
                    .ToDictionaryAsync(printer => printer.Id, ct);
                var summary = new List<PrinterRefreshResult>(ids.Length);
                var changes = new List<ChangeLogChange<PrinterDto>>();
                foreach (var snapshot in connected)
                {
                    var item = items[snapshot.Id];
                    if (!current.TryGetValue(snapshot.Id, out var printer) ||
                        printer.GatewayId != snapshot.GatewayId || printer.Ip != snapshot.Ip ||
                        printer.SerialNumber != snapshot.SerialNumber || printer.ProtectedCheckCode != snapshot.ProtectedCheckCode)
                    {
                        summary.Add(new(snapshot.Id, snapshot.Name, ErrorCode.PrinterConnectionRejected));
                        continue;
                    }
                    if (item.Name is { } name && printer.Name != name)
                    {
                        var before = PrinterDto.From(printer);
                        printer.Name = name;
                        changes.Add(new(before, PrinterDto.From(printer)));
                    }
                    summary.Add(new(printer.Id, printer.Name, item.Error));
                }
                await db.SaveChangesAsync(ct);
                await changeLog.CompareAndSaveBatchToChangelog(changes, ct);
                return (summary, null);
            }, ct);
    }

    internal static void ClearConnection(Printer printer)
    {
        printer.GatewayId = null;
        printer.Ip = null;
        printer.SerialNumber = null;
        printer.ProtectedCheckCode = null;
    }

    internal static Task<bool> IsRemoteBedOccupiedAsync(ApplicationDbContext db, Guid id, CancellationToken ct) =>
        db.PrintRuns.AnyAsync(run => run.PrinterId == id && run.RemoteFileName != null && run.BedReleasedAt == null, ct);

    internal static AppProblemDetails ConnectionInUse() => AppProblems.Conflict(ErrorCode.PrinterConnectionInUse,
        "Clear the printer bed before changing its connection.");

    private async Task<(string? Name, AppProblemDetails? Error)> ReadNameAsync(
        Guid warehouseId, Guid gatewayId, GatewayPrinterRequest request, CancellationToken ct)
    {
        var (result, error) = await gateway.GetPrinterDetailsAsync(warehouseId, gatewayId, request, ct);
        if (error is not null)
            return (null, error);

        if (ReadDetail(result) is not { } detail)
            return (null, AppProblems.UnprocessableEntity("checkCode", ErrorCode.PrinterConnectionRejected,
                "The Adventurer 5M did not accept these connection details."));

        var name = detail.Name?.Trim();
        return name is { Length: > 0 and <= Printer.NameMaxLength } && !name.Any(char.IsControl)
            ? (name, null)
            : (null, AppProblems.UnprocessableEntity("root", ErrorCode.PrinterDeviceNameUnavailable,
                "The printer did not return a valid name."));
    }

    private static FlashForgeDetail? ReadDetail(GatewayHttpResult? result) =>
        FlashForgeResponse.Read(result) is { Code: 0, Detail: { } detail } &&
        detail.Pid is null or FlashForgeDiscovery.Adventurer5MProductId ? detail : null;

    private Task<bool> HasGatewayAsync(Guid warehouseId, Guid gatewayId, CancellationToken ct) =>
        db.WarehouseGateways.AnyAsync(row => row.Id == gatewayId && row.WarehouseId == warehouseId, ct);

    private Task<Printer?> FindAsync(Guid warehouseId, Guid printerId, CancellationToken ct) =>
        db.PrintPrinters.Include(printer => printer.Warehouse)
            .SingleOrDefaultAsync(printer => printer.WarehouseId == warehouseId && printer.Id == printerId, ct);

    private static AppProblemDetails GatewayMissing() => AppProblems.NotFound(ErrorCode.WarehouseGatewayNotFound,
        "Gateway not found in this warehouse.");

    private static AppProblemDetails WarehouseMissing() => AppProblems.NotFound(ErrorCode.WarehouseNotFound,
        "Warehouse not found.");

    private static AppProblemDetails PrinterMissing() => AppProblems.NotFound(ErrorCode.PrinterNotFound,
        "Printer not found in this warehouse.");

    private sealed record RefreshItem(Printer Printer, string? Name, ErrorCode? Error);
}
