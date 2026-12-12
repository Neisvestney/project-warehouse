using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrinterChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrinterDto>(changeLog, AppEntityType.Printer);
