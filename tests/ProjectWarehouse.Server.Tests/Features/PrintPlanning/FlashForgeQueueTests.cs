using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class FlashForgeQueueTests
{
    [Fact]
    public void RetryRequiresTheCurrentFailedPendingAttempt()
    {
        var started = DateTime.UtcNow;
        var run = new PrintRun
        {
            StartedAt = started,
            RemoteFileName = "plate.gcode",
            RemoteStartPending = true,
            RemoteStartUnconfirmed = true,
            RemoteStartError = new AppFieldError { Code = ErrorCode.PrintPrinterNotReady },
        };

        Assert.True(FlashForgeRunService.CanRetry(run, started));
        run.StartedAt = started.AddSeconds(1);
        Assert.False(FlashForgeRunService.CanRetry(run, started));
        run.RemoteStartPending = false;
        Assert.False(FlashForgeRunService.CanRetry(run, run.StartedAt.Value));
        run.RemoteStartPending = true;
        run.RemoteStartError = null;
        Assert.False(FlashForgeRunService.CanRetry(run, run.StartedAt.Value));
    }

    [Fact]
    public void EmptyQueueHasNoSelection() =>
        Assert.Equal(-1, FlashForgeMonitor.SelectPending([], 0));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    public void CachedStartCannotStarveHead(int bypasses, int expected) =>
        Assert.Equal(expected, FlashForgeMonitor.SelectPending([false, true, true], bypasses));

    [Fact]
    public void CachedHeadKeepsItsPlace() =>
        Assert.Equal(0, FlashForgeMonitor.SelectPending([true, true], 0));

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, false)]
    [InlineData(true, null, false)]
    [InlineData(true, -1, false)]
    public void PreparationWaitsUntilDueAndSkipsBlockedRuns(bool blocked, int? retryOffsetSeconds, bool expected)
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var retryAt = retryOffsetSeconds is { } offset ? now.AddSeconds(offset) : (DateTime?)null;

        Assert.Equal(expected, FlashForgeMonitor.IsPreparationDue(blocked, retryAt, now));
    }

    [Theory]
    [InlineData(ErrorCode.WarehouseGatewayOffline, true)]
    [InlineData(ErrorCode.WarehouseGatewayBusy, true)]
    [InlineData(ErrorCode.WarehouseGatewayDisconnected, false)]
    [InlineData(ErrorCode.WarehouseGatewayTimeout, false)]
    [InlineData(ErrorCode.WarehouseGatewayTransportError, false)]
    public void OnlyKnownUnsentCommandsMayReturnToPreparation(ErrorCode code, bool expected)
    {
        var error = AppProblems.Root(502, code, "Gateway error.");

        Assert.Equal(expected, FlashForgeRunService.WasNotDispatched(error));
    }

    [Theory]
    [InlineData("printer_connect_failed", true)]
    [InlineData("connection_failed", false)]
    [InlineData("invalid_download", false)]
    public void OnlyFailedTcpConnectProvesPrinterDidNotReceiveStart(string gatewayCode, bool unsent)
    {
        var error = AppProblems.Root(502, ErrorCode.WarehouseGatewayTransportError, "Gateway error.",
            new Dictionary<string, object> { ["gatewayCode"] = gatewayCode });

        Assert.Equal(unsent, FlashForgeRunService.WasNotDispatched(error));
        if (gatewayCode == "invalid_download")
            Assert.False(FlashForgeRunService.CanRetryUpload(error));
    }

    [Theory]
    [InlineData("printer_write_failed")]
    [InlineData("download_failed")]
    public void TransferInterruptionsCanRetryPreparation(string gatewayCode)
    {
        var error = AppProblems.Root(502, ErrorCode.WarehouseGatewayTransportError, "Transfer interrupted.",
            new Dictionary<string, object> { ["gatewayCode"] = gatewayCode });

        Assert.True(FlashForgeRunService.CanRetryUpload(error));
        Assert.False(FlashForgeRunService.WasNotDispatched(error));
    }
}
