using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

public sealed class GatewaySessions(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, IRealtimeNotifier notifier,
    ILogger<GatewaySessions> logger) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, GatewaySession> _sessions = new();
    private readonly GatewayTraceCache _traces = new();
    private readonly GatewayPrinterReservations _printers = new();

    internal GatewaySession? Find(Guid warehouseId, Guid id) =>
        _sessions.TryGetValue(id, out var session) && session.WarehouseId == warehouseId ? session : null;

    public void Disconnect(Guid warehouseId, Guid id) => Find(warehouseId, id)?.Stop();

    public async Task<AppProblemDetails?> ConnectAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        if (ReadTokenHash(context) is not { } tokenHash)
            return InvalidToken();

        var gateway = await FindByTokenAsync(tokenHash, ct);
        if (gateway is null)
            return InvalidToken();

        if (!context.WebSockets.IsWebSocketRequest ||
            !context.WebSockets.WebSocketRequestedProtocols.Contains(GatewayProtocol.Subprotocol, StringComparer.Ordinal))
            return AppProblems.Root(StatusCodes.Status400BadRequest, ErrorCode.ValidationError,
                "A WebSocket upgrade with the warehouse-gateway.v1 subprotocol is required.");

        var extendedUpload = context.Request.Headers["X-Warehouse-Gateway-Upload-Timeout"] == "900000";
        var pullUpload = context.Request.Headers["X-Warehouse-Pull"] == "1";
        var session = new GatewaySession(gateway.WarehouseId, gateway.Id, extendedUpload, logger, _traces,
            () => NotifyGatewayChangedAsync(gateway.Id), pullUpload, _printers);
        if (!_sessions.TryAdd(gateway.Id, session))
            return AppProblems.Conflict(ErrorCode.WarehouseGatewayBusy, "The gateway already has a connection.");

        try
        {
            // Reserve the session before checking revocation again so a concurrent revoke can stop it.
            if (await FindByTokenAsync(tokenHash, ct) is null)
                return InvalidToken();

            context.Response.Headers[GatewayTelemetry.Header] = "1";
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = GatewayProtocol.Subprotocol,
                KeepAliveInterval = TimeSpan.FromSeconds(20),
                KeepAliveTimeout = Timeout.InfiniteTimeSpan,
            });
            logger.LogInformation("Gateway {GatewayId} connected for warehouse {WarehouseId}", gateway.Id, gateway.WarehouseId);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
            var receiving = session.RunAsync(socket, stop.Token);
            if (session.IsOnline)
                await NotifyConnectionChangedAsync(gateway.Id, null);
            await receiving;
            return null;
        }
        finally
        {
            _sessions.TryRemove(gateway.Id, out _);
            logger.LogInformation("Gateway {GatewayId} session closed for warehouse {WarehouseId}", gateway.Id, gateway.WarehouseId);
            if (session.DisconnectedAt is { } disconnectedAt)
                await NotifyConnectionChangedAsync(gateway.Id, disconnectedAt);
        }
    }

    public async Task<AppProblemDetails?> TransferAsync(HttpContext context, Guid requestId)
    {
        context.Response.Headers.CacheControl = "no-store, no-transform";
        if (ReadTokenHash(context) is not { } tokenHash ||
            await FindByTokenAsync(tokenHash, context.RequestAborted) is not { } gateway)
            return InvalidToken();

        var session = Find(gateway.WarehouseId, gateway.Id);
        if (session is not null && await session.WriteTransferAsync(requestId, context))
            return null;

        return AppProblems.NotFound(ErrorCode.WarehouseGatewayNotFound, "The gateway transfer is unavailable.");
    }

    private static string? ReadTokenHash(HttpContext context) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var auth) &&
        auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
        auth.Parameter is { Length: 64 } token && token.All(char.IsAsciiHexDigit)
            ? HashToken(token)
            : null;

    private ValueTask NotifyGatewayChangedAsync(Guid id) =>
        notifier.PublishEntityChangedAsync(AppEntityType.WarehouseGateway, id, httpContext: null);

    private async Task NotifyConnectionChangedAsync(Guid id, DateTime? disconnectedAt)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (disconnectedAt is { } time)
            {
                await db.WarehouseGateways.Where(gateway => gateway.Id == id &&
                        (gateway.DisconnectedAt == null || gateway.DisconnectedAt < time))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(gateway => gateway.DisconnectedAt, time),
                        timeout.Token);
            }

            var printerIds = await db.PrintPrinters.Where(printer => printer.GatewayId == id)
                .Select(printer => printer.Id).ToListAsync(timeout.Token);
            foreach (var printerId in printerIds)
                await notifier.PublishEntityChangedAsync(AppEntityType.Printer, printerId, httpContext: null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not publish connection state for gateway {GatewayId}", id);
        }

        await NotifyGatewayChangedAsync(id);
    }

    public static string GenerateToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public void Dispose() => _traces.Dispose();

    public static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(token)));

    private async Task<GatewayIdentity?> FindByTokenAsync(string hash, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.WarehouseGateways.Where(gateway => gateway.TokenHash == hash)
            .Select(gateway => new GatewayIdentity(gateway.Id, gateway.WarehouseId)).SingleOrDefaultAsync(ct);
    }

    private static AppProblemDetails InvalidToken() =>
        AppProblems.Unauthorized(ErrorCode.InvalidCredentials, "The gateway token is invalid.");

    private sealed record GatewayIdentity(Guid Id, Guid WarehouseId);
}
