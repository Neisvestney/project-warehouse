using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal static class PrintCycleTiming
{
    internal const int HandlingMinutes = 15;

    internal static int Preparation(bool printOnly, int? printerMinutes, WarehousePrintSettings settings) =>
        printOnly ? printerMinutes ?? settings.PreparationMinutes : 0;

    internal static DateTime PrintingStartsAt(DateTime start, int preparation, bool printOnly, bool tracksTelemetry,
        DateTime? observed, DateTime now)
    {
        if (!printOnly)
            return start;
        if (observed is { } actual)
            return actual > start ? actual : start;

        var estimate = start.AddMinutes(preparation);
        return tracksTelemetry && now > estimate ? now : estimate;
    }
}
