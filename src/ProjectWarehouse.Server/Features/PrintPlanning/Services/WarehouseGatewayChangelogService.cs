using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class WarehouseGatewayChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<WarehouseGatewayDto>(changeLog, AppEntityType.WarehouseGateway);
