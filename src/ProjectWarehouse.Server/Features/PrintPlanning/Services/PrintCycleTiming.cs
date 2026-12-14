using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal static class PrintCycleTiming
{
    internal const int HandlingMinutes = 15;

    internal static int Preparation(int? printerMinutes, WarehousePrintSettings settings) =>
        printerMinutes ?? settings.PreparationMinutes;

    internal static DateTime PrintingStartsAt(DateTime start, int preparation, bool tracksTelemetry,
        DateTime? observed, DateTime now)
    {
        if (observed is { } actual)
            return actual > start ? actual : start;

        var estimate = start.AddMinutes(preparation);
        return tracksTelemetry && now > estimate ? now : estimate;
    }
}
