using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;

namespace ProjectWarehouse.Server.Features.PrintPlanning;

public static class PrintPlanningExtensions
{
    public const string ApiPrefix = "/api/print-planning";

    public static IServiceCollection AddPrintPlanning(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PrintPlanningOptions>().Bind(configuration.GetSection(PrintPlanningOptions.SectionName))
            .Validate(options => !options.Enabled || options.ReceiptTag?.Trim() is { Length: > 0 and <= 100 },
                "The production receipt tag must contain between 1 and 100 characters.")
            .Validate(options => options.GCodeTransferBytesPerMinute > 0,
                "The G-code transfer rate in bytes per minute must be positive.");
        services.AddScoped<IChangeLogService<PrinterDto>, PrinterChangelogService>();
        services.AddScoped<IChangeLogService<WarehouseGatewayDto>, WarehouseGatewayChangelogService>();
        services.AddSingleton<GatewaySessions>();
        services.AddScoped<WarehouseGatewayCommands>();
        services.AddScoped<FlashForgeCredentials>();
        services.AddScoped<FlashForgePrinterTelemetry>();
        services.AddScoped<IPrinterConnectionService, PrinterConnectionService>();
        services.AddScoped<IFlashForgeRunService, FlashForgeRunService>();
        if (configuration.GetValue<bool>(PrintPlanningOptions.SectionName + ":Enabled"))
            services.AddHostedService<FlashForgeMonitor>();
        services.AddScoped<IChangeLogService<PrintPartDto>, PrintPartChangelogService>();
        services.AddScoped<IChangeLogService<PrintProductRecipeDto>, PrintProductRecipeChangelogService>();
        services.AddScoped<IChangeLogService<PrintPlateDto>, PrintPlateChangelogService>();
        services.AddScoped<IChangeLogService<PrintPlateVersionDto>, PrintPlateVersionChangelogService>();
        services.AddScoped<IChangeLogService<PrintRunDto>, PrintRunChangelogService>();
        services.AddScoped<IPrintLibraryService, PrintLibraryService>();
        services.AddScoped<IPrintGCodeService, PrintGCodeService>();
        services.AddScoped<IPrintRunService, PrintRunService>();
        services.AddScoped<PrintDemandService>();
        services.AddScoped<IPrintDemandService>(provider => provider.GetRequiredService<PrintDemandService>());
        services.AddSingleton<PrintAutoPlanState>();
        services.AddScoped<IPrinterReadinessService, PrinterReadinessService>();
        services.AddScoped<PrintScheduleService>();
        services.AddScoped<IPrintScheduleService>(provider => provider.GetRequiredService<PrintScheduleService>());
        if (configuration.GetValue<bool>(PrintPlanningOptions.SectionName + ":Enabled"))
            services.AddHostedService<PrintAutoPlanWorker>();
        services.AddScoped<IChangeLogService<PrintDemandDto>, PrintDemandChangelogService>();
        services.AddScoped<IPrintOutputService, PrintOutputService>();
        services.AddScoped<IChangeLogService<PrintPartStockDto>, PrintPartStockChangelogService>();
        services.AddScoped<IChangeLogService<PrintAssemblyReleaseDto>, PrintAssemblyReleaseChangelogService>();
        return services;
    }
}
