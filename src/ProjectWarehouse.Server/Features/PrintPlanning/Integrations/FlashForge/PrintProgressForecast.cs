namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal static class PrintProgressForecast
{
    private const int Capacity = 4096;
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(1);
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Guid, Sample> Samples = [];

    private sealed record Sample(string? FileName, DateTime SeenAt, bool Paused, DateTime Anchor,
        double? Ratio, int Seconds);

    internal static void Observe(Guid runId, string? fileName, DateTime observedAt, FlashForgeDetail? detail)
    {
        if (detail is null)
            return;

        lock (Gate)
        {
            Samples.TryGetValue(runId, out var previous);
            if (previous?.SeenAt >= observedAt)
                return;
            if (previous is null && Samples.Count == Capacity)
                Samples.Remove(Samples.MinBy(pair => pair.Value.SeenAt).Key);

            var paused = detail.Status is "pause" or "pausing";
            if (string.IsNullOrEmpty(fileName) || detail.PrintFileName != fileName ||
                (!paused && detail.Status != "printing"))
            {
                // Keep the timestamp so a delayed active sample cannot revive this run.
                Samples[runId] = new(null, observedAt, false, observedAt, null, 0);
                return;
            }

            var ratio = detail.ProgressRatio;
            if (ratio == 0)
                ratio = null;
            var seconds = Math.Max(0, detail.PrintDuration);
            var unchanged = previous?.FileName == fileName && previous.Paused == paused &&
                previous.Ratio == ratio && (ratio is not null || previous.Seconds == seconds);
            Samples[runId] = new(fileName, observedAt, paused, unchanged ? previous!.Anchor : observedAt,
                ratio, seconds);
        }
    }

    internal static (bool Active, bool Paused, DateTime? EstimatedEndAt) Read(Guid runId, string? fileName,
        DateTime asOf, int durationMinutes)
    {
        lock (Gate)
        {
            if (string.IsNullOrEmpty(fileName) || !Samples.TryGetValue(runId, out var sample) ||
                sample.FileName != fileName || asOf < sample.SeenAt || asOf - sample.SeenAt > Freshness)
                return default;

            if (sample.Paused || durationMinutes <= 0 || sample.Ratio is null && sample.Seconds == 0)
                return (true, sample.Paused, null);

            var durationSeconds = durationMinutes * 60d;
            var remaining = sample.Ratio is { } ratio
                ? durationSeconds * (1 - ratio)
                : durationSeconds - sample.Seconds;
            if (remaining <= 0 || remaining > (DateTime.MaxValue - sample.Anchor).TotalSeconds)
                return (true, false, null);

            var end = sample.Anchor.AddSeconds(remaining);
            // Visit snapshots and PostgreSQL timestamps must agree exactly.
            return (true, false, end.AddTicks(-(end.Ticks % TimeSpan.TicksPerMicrosecond)));
        }
    }
}
