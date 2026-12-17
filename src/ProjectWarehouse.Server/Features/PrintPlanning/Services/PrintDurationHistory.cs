using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal static class PrintDurationHistory
{
    public static async Task<Dictionary<(string Sha256, PrinterType Type), int>> LoadAsync(
        ApplicationDbContext db, Guid warehouseId, string[] hashes, DateTime asOf, CancellationToken ct)
    {
        if (hashes.Length == 0)
            return [];

        var since = asOf.AddDays(-90);
        var samples = await db.PrintRuns
            .Where(run => run.WarehouseId == warehouseId && run.PlateVersionId != null &&
                hashes.Contains(run.PlateVersion!.Sha256) &&
                run.Outcome == PrintRunOutcome.Completed && run.ObservedCompletedPrintSeconds > 0 &&
                run.EndedAt >= since && run.EndedAt <= asOf)
            .OrderByDescending(run => run.EndedAt).ThenBy(run => run.Id)
            .Take(2_000)
            .Select(run => new { run.PlateVersion!.Sha256, run.Printer.Type, run.ObservedCompletedPrintSeconds })
            .ToListAsync(ct);

        return samples.GroupBy(sample => (sample.Sha256, sample.Type))
            .Select(group => (group.Key, Minutes: Estimate(group.Select(sample =>
                sample.ObservedCompletedPrintSeconds!.Value / 60d))))
            .Where(result => result.Minutes.HasValue)
            .ToDictionary(result => result.Key, result => result.Minutes!.Value);
    }

    internal static int? Estimate(IEnumerable<double> observations)
    {
        var samples = observations.Where(minutes => minutes is > 0 and <= 525_600)
            .Take(9).Order().ToArray();
        if (samples.Length < 3)
            return null;

        return (int)Math.Ceiling((samples[(samples.Length - 1) / 2] + samples[samples.Length / 2]) / 2);
    }
}
