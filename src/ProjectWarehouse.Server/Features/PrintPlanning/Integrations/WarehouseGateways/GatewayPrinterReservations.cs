namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed class GatewayPrinterReservations
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Warehouse, string Ip), TaskCompletionSource> _byIp = [];
    private readonly Dictionary<(Guid Warehouse, string Serial), TaskCompletionSource> _bySerial = [];
    private readonly Dictionary<Guid, TaskCompletionSource> _connections = [];

    public Task Connected(Guid gateway)
    {
        lock (_gate)
        {
            if (_connections.Remove(gateway, out var previous))
                previous.TrySetResult();
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _connections.Add(gateway, next);
            return next.Task;
        }
    }

    public async Task ReleaseAfterDisconnectAsync(Guid warehouse, string ip, string? serial, int timeoutMs, Task reconnected)
    {
        try
        {
            await reconnected.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs + 2000));
        }
        catch (TimeoutException)
        {
            // The gateway's command deadline has elapsed even if it never reconnects.
        }
        Release(warehouse, ip, serial);
    }

    public Task? ReserveOrWait(Guid warehouse, GatewayHttpCommand command)
    {
        var serial = command.PrinterSerial?.Trim().ToUpperInvariant();
        lock (_gate)
        {
            if (_byIp.TryGetValue((warehouse, command.Ip), out var active) ||
                (!string.IsNullOrEmpty(serial) && _bySerial.TryGetValue((warehouse, serial), out active)))
                return active.Task;

            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _byIp.Add((warehouse, command.Ip), released);
            if (!string.IsNullOrEmpty(serial))
                _bySerial.Add((warehouse, serial), released);
            return null;
        }
    }

    public void Release(Guid warehouse, GatewayHttpCommand command) =>
        Release(warehouse, command.Ip, command.PrinterSerial);

    private void Release(Guid warehouse, string ip, string? printerSerial)
    {
        var serial = printerSerial?.Trim().ToUpperInvariant();
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(serial))
                _bySerial.Remove((warehouse, serial));
            if (_byIp.Remove((warehouse, ip), out var released))
                released.TrySetResult();
        }
    }
}
