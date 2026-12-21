using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using ProjectWarehouse.Server.Infrastructure.Observability;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed class GatewayTelemetry(Guid warehouseId, Guid gatewayId, ILogger logger, GatewayTraceCache traces)
{
    public const string Header = "X-Warehouse-Telemetry";
    public const int MaxBatchBytes = 4096;
    private const int MaxBatchEvents = 16;
    private const int MaxEventsPerMinute = 128;
    private long _windowStart = Stopwatch.GetTimestamp();
    private int _windowEvents;

    public void Receive(JsonElement batch)
    {
        if (!batch.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array ||
            events.GetArrayLength() > MaxBatchEvents)
            return;

        if (Stopwatch.GetElapsedTime(_windowStart) >= TimeSpan.FromMinutes(1))
        {
            _windowStart = Stopwatch.GetTimestamp();
            _windowEvents = 0;
        }

        var dropped = ReadInteger(batch, "dropped");
        var logCount = events.GetArrayLength() + (dropped > 0 ? 1 : 0);
        if (_windowEvents + logCount > MaxEventsPerMinute)
            return;
        _windowEvents += logCount;

        if (dropped > 0)
            logger.LogWarning("Gateway {GatewayId} at warehouse {WarehouseId} dropped {GatewayDroppedEvents} telemetry events",
                gatewayId, warehouseId, dropped);
        foreach (var item in events.EnumerateArray())
            LogEvent(item);
    }

    private void LogEvent(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("kind", out var kind) ||
            kind.ValueKind != JsonValueKind.String ||
            kind.GetString() is not ("sample" or "wifiDown" or "sessionDown" or "upload" or "progress") ||
            !logger.IsEnabled(LogLevel.Information))
            return;

        ActivityContext? context = null;
        if (item.TryGetProperty("traceparent", out var trace) && trace.ValueKind == JsonValueKind.String &&
            trace.GetString() is { Length: 55 } traceParent)
            context = traces.Find(gatewayId, traceParent);

        using var activity = context is { } parent
            ? AppTelemetry.Source.StartActivity("warehouse_gateway.telemetry", ActivityKind.Internal, parent)
            : null;
        activity?.SetTag("gateway.id", gatewayId);
        activity?.SetTag("gateway.telemetry.kind", kind.GetString());
        var ok = ReadInteger(item, "ok");
        logger.LogInformation(
            "Gateway {GatewayId} at warehouse {WarehouseId} telemetry {GatewayTelemetryKind}, uptime {UptimeMs} ms, RSSI {Rssi}, free heap {FreeHeapBytes}, minimum heap {MinimumHeapBytes}, largest block {LargestHeapBlockBytes}, reason {DisconnectReason}, transfer {TransferBytes} bytes, rate {TransferRateBps} bytes/s, wait {WaitMs} ms, write {WriteMs} ms, response {ResponseMs} ms, queue {QueueBytes} bytes, success {OperationOk}, command trace {GatewayCommandTraceId}/{GatewayCommandSpanId}, PHY {WifiPhy}, channel {WifiChannel}, power limit {MaxTxQuarterDbm} quarter dBm, HTTPS {HttpsPull}, open {DownloadOpenMs} ms, longest write stall {MaxStallMs} ms, socket error {SocketError}",
            gatewayId, warehouseId, kind.GetString(), ReadInteger(item, "ms"), ReadInteger(item, "rssi"),
            ReadInteger(item, "free"), ReadInteger(item, "minimum"), ReadInteger(item, "largest"),
            ReadInteger(item, "reason"), ReadInteger(item, "bytes"), ReadInteger(item, "rateBps"), ReadInteger(item, "waitMs"),
            ReadInteger(item, "writeMs"), ReadInteger(item, "responseMs"), ReadInteger(item, "queueBytes"),
            ok is 0 or 1 ? ok == 1 : (bool?)null, context?.TraceId.ToHexString(), context?.SpanId.ToHexString(),
            ReadInteger(item, "phy"), ReadInteger(item, "channel"), ReadInteger(item, "maxTxQuarterDbm"),
            ReadInteger(item, "https"), ReadInteger(item, "openMs"), ReadInteger(item, "maxStallMs"),
            ReadInteger(item, "socketError"));
    }

    private static long? ReadInteger(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) ? number : null;
}

internal sealed class GatewayTraceCache : IDisposable
{
    private readonly MemoryCache _contexts = new(new MemoryCacheOptions { SizeLimit = 4096 });

    public void Remember(Guid gatewayId, string traceParent, ActivityContext context) =>
        _contexts.Set((gatewayId, traceParent), context,
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30) });

    public ActivityContext? Find(Guid gatewayId, string traceParent) =>
        _contexts.TryGetValue<ActivityContext>((gatewayId, traceParent), out var context) ? context : null;

    public void Dispose() => _contexts.Dispose();
}
