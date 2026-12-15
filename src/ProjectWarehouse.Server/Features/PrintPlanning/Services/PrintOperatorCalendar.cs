namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed class PrintOperatorCalendar(int capacity)
{
    private readonly SortedList<DateTime, int> changes = [];

    internal void Reserve(DateTime start, DateTime end)
    {
        if (end <= start)
            return;

        Change(start, 1);
        Change(end, -1);
    }

    internal DateTime FindStart(DateTime earliest, int minutes, DateTime? latest = null)
    {
        if (minutes == 0)
            return earliest;

        var active = 0;
        var start = earliest;
        for (var index = 0; index < changes.Count; index++)
        {
            var instant = changes.Keys[index];
            if (instant > start && active < capacity && instant >= start.AddMinutes(minutes))
                return start;

            active += changes.Values[index];
            if (instant <= start)
                continue;
            if (active >= capacity || active - changes.Values[index] >= capacity)
                start = instant;
            if (latest is { } limit && start > limit)
                return start;
        }

        return start;
    }

    internal DateTime? NextVisit(DateTime earliest, DateTime latest, int minutes)
    {
        if (minutes == 0)
            return null;

        foreach (var instant in changes.Keys)
        {
            if (instant <= earliest)
                continue;
            if (instant > latest)
                break;
            var start = FindStart(instant, minutes, latest);
            if (start <= latest)
                return start;
        }

        return null;
    }

    internal PrintOperatorCalendar Copy()
    {
        var copy = new PrintOperatorCalendar(capacity);
        foreach (var (instant, delta) in changes)
            copy.changes.Add(instant, delta);
        return copy;
    }

    internal int CountVisits(DateTime start, DateTime end, int gapMinutes)
    {
        var active = 0;
        var count = 0;
        DateTime? lastEnd = null;
        foreach (var (instant, delta) in changes)
        {
            if (instant >= end)
                break;
            if (active == 0 && delta > 0 && instant >= start &&
                (lastEnd is null || lastEnd.Value.AddMinutes(gapMinutes) < instant))
                count++;
            active += delta;
            if (active == 0)
                lastEnd = instant;
        }
        return count;
    }

    private void Change(DateTime at, int amount)
    {
        var count = changes.GetValueOrDefault(at) + amount;
        if (count == 0)
            changes.Remove(at);
        else
            changes[at] = count;
    }
}
