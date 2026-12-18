using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Services;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrinterConnectionService(
    ApplicationDbContext db, IEntityLockService locks, WarehouseGatewayCommands gateway,
    FlashForgeCredentials credentials, IChangeLogService<PrinterDto> changeLog,
    GatewaySessions sessions, IRealtimeNotifier notifier, IHttpContextAccessor httpContextAccessor,
    ILogger<PrinterConnectionService> logger) : IPrinterConnectionService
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
                Run = new PrinterBedRunDto(run.Id, run.DisplayName, run.Status,
                    run.RemoteFileName != null, run.RemoteStartUnconfirmed, run.RemoteNeedsReview),
                run.RemoteFileName,
            }).ToDictionaryAsync(run => run.PrinterId, ct);

        var gatewayStatuses = printers.Where(printer => printer.GatewayId != null)
            .Select(printer => (printer.WarehouseId, GatewayId: printer.GatewayId!.Value)).Distinct()
            .ToDictionary(key => key, key => sessions.Find(key.WarehouseId, key.GatewayId)?.ReadStatus() ?? default);

        return printers.Select(printer =>
        {
            var bed = beds.GetValueOrDefault(printer.Id);
            var (connectedAt, operation) = printer.GatewayId is { } gatewayId
                ? gatewayStatuses.GetValueOrDefault((printer.WarehouseId, gatewayId))
                : default;
            var connection = printer switch
            {
                { Type: not PrinterType.FlashForgeAdventurer5M } => PrinterConnectionStatus.Unmanaged,
                { GatewayId: null } => PrinterConnectionStatus.NotConfigured,
                _ when connectedAt == null => PrinterConnectionStatus.GatewayOffline,
                _ => printer.ObservedConnection,
            };
            var online = connection == PrinterConnectionStatus.Online;
            var activity = online ? printer.ObservedActivity : null;
            var canSeeRun = bed?.WarehouseId == printer.WarehouseId;
            var matches = canSeeRun && online && printer.ObservedFileHash is { } observedHash &&
                (bed?.Run.Status == PrintRunStatus.Printing || activity is "completed" or "cancel" or "error") &&
                FlashForgePrinterTelemetry.FileHash(printer, bed?.RemoteFileName) is { } expectedHash &&
                observedHash.AsSpan().SequenceEqual(expectedHash);
            var previouslyObserved = printer.StatusObservedAt < connectedAt;
            var observedAt = connection switch
            {
                PrinterConnectionStatus.GatewayOffline => printer.Gateway?.DisconnectedAt,
                PrinterConnectionStatus.Online or PrinterConnectionStatus.PrinterUnavailable => printer.StatusObservedAt,
                _ => null,
            };
            return new PrinterStatusDto(printer.Id, connection, observedAt, previouslyObserved, activity,
                online ? printer.ObservedFileName : null, matches, bed is not null, canSeeRun ? bed?.Run : null,
                operation == WarehouseGatewayOperation.UploadFile);
        }).ToArray();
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

        var http = httpContextAccessor.HttpContext;
        var outbox = http is not null ? RealtimeOutbox.Open(http) : null;
        try
        {
            var result = await SaveConnectionAsync(warehouseId, request, query, name!, addressVerified, ct);
            if (http is not null && outbox is not null)
                await outbox.FlushAsync(http, notifier, ct);
            return result;
        }
        catch
        {
            if (http is not null)
                outbox?.Discard(http);
            throw;
        }
    }

    private Task<(PrinterDto?, AppProblemDetails?)> SaveConnectionAsync(Guid warehouseId, ConnectPrinterRequest request,
        GatewayPrinterRequest query, string name, bool addressVerified, CancellationToken ct) =>
        db.Database.ExecuteInTransactionAsync<(PrinterDto?, AppProblemDetails?)>("printer.connect", async () =>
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
            printer.Name = name;
            printer.GatewayId = request.GatewayId;
            printer.Ip = query.Ip;
            printer.SerialNumber = query.SerialNumber;
            printer.ProtectedCheckCode = credentials.Protect(query.CheckCode);
            ClearObservation(db, printer);
            await db.SaveChangesAsync(ct);
            var after = PrinterDto.From(printer);
            await changeLog.CompareAndSaveToChangelog(before, after, "connect");
            return (after, null);
        }, ct);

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
        ClearConnection(db, printer);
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

    internal static void ClearConnection(ApplicationDbContext db, Printer printer)
    {
        printer.GatewayId = null;
        printer.Ip = null;
        printer.SerialNumber = null;
        printer.ProtectedCheckCode = null;
        ClearObservation(db, printer);
    }

    private static void ClearObservation(ApplicationDbContext db, Printer printer)
    {
        printer.ReadyUntil = null;
        printer.StatusObservedAt = null;
        printer.ObservedConnection = null;
        printer.ObservedActivity = null;
        printer.ObservedFileName = null;
        printer.ObservedFileHash = null;

        var entry = db.Entry(printer);
        if (entry.State != EntityState.Added)
        {
            entry.Property(item => item.StatusObservedAt).IsModified = true;
            entry.Property(item => item.ObservedConnection).IsModified = true;
            entry.Property(item => item.ObservedActivity).IsModified = true;
            entry.Property(item => item.ObservedFileName).IsModified = true;
            entry.Property(item => item.ObservedFileHash).IsModified = true;
        }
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

        if (FlashForgePrinterTelemetry.ReadDetail(result) is not { } detail)
            return (null, AppProblems.UnprocessableEntity("checkCode", ErrorCode.PrinterConnectionRejected,
                "The Adventurer 5M did not accept these connection details."));

        var name = detail.Name?.Trim();
        return name is { Length: > 0 and <= Printer.NameMaxLength } && !name.Any(char.IsControl)
            ? (name, null)
            : (null, AppProblems.UnprocessableEntity("root", ErrorCode.PrinterDeviceNameUnavailable,
                "The printer did not return a valid name."));
    }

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
