using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintPartChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintPartDto>(changeLog, AppEntityType.PrintPart);

public sealed class PrintProductRecipeChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintProductRecipeDto>(changeLog, AppEntityType.PrintProductRecipe);

public sealed class PrintPlateChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintPlateDto>(changeLog, AppEntityType.PrintPlate);

public sealed class PrintPlateVersionChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintPlateVersionDto>(changeLog, AppEntityType.PrintPlateVersion);

public sealed class PrintRunChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintRunDto>(changeLog, AppEntityType.PrintRun);

public sealed class PrintDemandChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintDemandDto>(changeLog, AppEntityType.PrintDemand);

public sealed class PrintPartStockChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintPartStockDto>(changeLog, AppEntityType.PrintPartStock);

public sealed class PrintAssemblyReleaseChangelogService(IChangeLogService changeLog)
    : TypedChangeLogService<PrintAssemblyReleaseDto>(changeLog, AppEntityType.PrintAssemblyRelease);
