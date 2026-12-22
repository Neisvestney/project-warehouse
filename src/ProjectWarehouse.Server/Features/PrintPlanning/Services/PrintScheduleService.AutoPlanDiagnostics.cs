using System.Security.Cryptography;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private static string AutoPlanHash(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data));

    private static Dictionary<string, string> AutoPlanInputSections(ReadOnlySpan<byte> inputs, ReadOnlySpan<byte> plan)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        AddSections(inputs);
        AddSections(plan);
        return sections;

        void AddSections(ReadOnlySpan<byte> json)
        {
            var reader = new Utf8JsonReader(json);
            reader.Read();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                if (name != "Inputs")
                    sections.Add(name, AutoPlanHash(json[start..(int)reader.BytesConsumed]));
            }
        }
    }

    private static string AutoPlanTrigger(PrintAutoPlanState.Entry previous, ProfileChange? change, bool readinessReplan)
    {
        if (change is not null)
            return change.StartVisit ? "StartVisit" : "ShiftSettings";
        if (previous.Status.HasError)
            return "RetryAfterError";
        if (previous.Fingerprint is null)
            return "InitialPlan";
        return readinessReplan ? "Readiness" : "InputsChanged";
    }

    private void LogAutoPlanChanges(Guid warehouseId, AutoPlanRunChanges changes)
    {
        const int batchSize = 20;
        logger?.LogInformation(
            "Saved print auto-plan {AutoPlanCalculationId} for warehouse {WarehouseId} from {Trigger} with added runs {@AddedRunIds}, updated runs {@UpdatedRunIds}, deleted runs {@DeletedRunIds}",
            changes.CalculationId, warehouseId, changes.Trigger, changes.Added, changes.Updated, changes.Deleted);

        if (changes.Starts.Count == 1)
        {
            var change = changes.Starts[0];
            logger?.LogInformation(
                "Print auto-plan {AutoPlanCalculationId} changed PlannedStartAt for run {PrintRunId} on printer {PrinterId} in warehouse {WarehouseId} from {PreviousPlannedStartAt} to {PlannedStartAt} with schedule update {ScheduleUpdatedAt}",
                changes.CalculationId, change.PrintRunId, change.PrinterId, warehouseId, change.PreviousPlannedStartAt,
                change.PlannedStartAt, change.ScheduleUpdatedAt);
            return;
        }

        foreach (var batch in changes.Starts.Chunk(batchSize))
            logger?.LogInformation(
                "Print auto-plan {AutoPlanCalculationId} changed PlannedStartAt in warehouse {WarehouseId} for runs {@PlannedStartChanges}",
                changes.CalculationId, warehouseId, batch);
    }

    private sealed record AutoPlanStartChange(Guid PrintRunId, Guid PrinterId,
        DateTime? PreviousPlannedStartAt, DateTime? PlannedStartAt, DateTime? ScheduleUpdatedAt);

    private sealed class AutoPlanRunChanges(string trigger)
    {
        internal Guid CalculationId { get; } = Guid.NewGuid();
        internal string Trigger { get; } = trigger;
        internal List<Guid> Added { get; } = [];
        internal List<Guid> Updated { get; } = [];
        internal List<Guid> Deleted { get; } = [];
        internal List<AutoPlanStartChange> Starts { get; } = [];

        internal void Capture(IReadOnlyDictionary<Guid, PrintRunDto> before, IEnumerable<PrintRunDto> saved,
            IEnumerable<PrintRunDto> deleted, DateTime updatedAt)
        {
            var savedAt = new DateTime(updatedAt.Ticks - updatedAt.Ticks % TimeSpan.TicksPerMicrosecond, updatedAt.Kind);
            foreach (var run in saved)
            {
                var previous = before.GetValueOrDefault(run.Id);
                (previous is null ? Added : Updated).Add(run.Id);
                if (previous?.PlannedStartAt != run.PlannedStartAt)
                    Starts.Add(new(run.Id, run.PrinterId, previous?.PlannedStartAt, run.PlannedStartAt, savedAt));
            }

            foreach (var run in deleted)
            {
                Deleted.Add(run.Id);
                if (run.PlannedStartAt is not null)
                    Starts.Add(new(run.Id, run.PrinterId, run.PlannedStartAt, null, null));
            }
        }
    }
}
