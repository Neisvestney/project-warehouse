using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Models;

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

    public static void UsePrintPlanning(this WebApplication app)
    {
        if (app.Services.GetRequiredService<IOptions<PrintPlanningOptions>>().Value.Enabled)
            return;

        app.UseWhen(context => context.Request.Path.StartsWithSegments(ApiPrefix), branch =>
            branch.Run(context =>
            {
                var problem = AppProblems.NotFound(ErrorCode.RouteNotFound, "The requested API endpoint does not exist.");
                var json = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value;
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return context.Response.WriteAsJsonAsync(
                    problem, json.JsonSerializerOptions, "application/problem+json", context.RequestAborted);
            }));
    }
}
