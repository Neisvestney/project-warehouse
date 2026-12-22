using System.Text.Json;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Domain;

public enum PrintShiftProfile
{
    Light = 0,
    Normal = 1,
    Busy = 2,
    Rush = 3,
}

public sealed class PrintShift(Guid warehouseId, DateOnly date)
{
    private readonly List<PrintShiftRevision> revisions = [];

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid WarehouseId { get; private set; } = warehouseId;
    public DateOnly Date { get; private set; } = date;
    public PrintShiftProfile? Profile { get; private set; }
    public string? InitialPlanJson { get; private set; }
    public string? CurrentPlanJson { get; private set; }
    public DateTime? CapturedAt { get; private set; }
    public DateTime? PreliminaryAt { get; private set; }
    public int Revision { get; private set; }
    public IReadOnlyCollection<PrintShiftRevision> Revisions => revisions.AsReadOnly();

    public bool TrySavePreliminary(DateTime opensAt, PrintShiftProfile profile, string planJson, DateTime savedAt)
    {
        RequireUtc(opensAt);
        if (Revision != 0 || savedAt >= opensAt || savedAt <= PreliminaryAt)
            return false;
        Validate(profile, planJson, savedAt);
        PreliminaryAt = savedAt;
        CurrentPlanJson = planJson;
        Profile = profile;
        return true;
    }

    public void RecordPreliminaryChange(int number, PrintShiftProfile? previous, Guid? authorId, string reason = "ShiftSettings")
    {
        if (number >= 0 || Revision != 0 || PreliminaryAt is null || Profile is null || CurrentPlanJson is null)
            throw new InvalidOperationException("Expected a preliminary shift plan.");
        revisions.Add(new PrintShiftRevision(Id, number, previous, Profile.Value, CurrentPlanJson,
            reason, PreliminaryAt.Value, authorId));
    }

    public bool TryRecover(DateTime opensAt, PrintShiftProfile profile, string planJson, DateTime recoveredAt)
    {
        RequireUtc(opensAt);
        if (Revision != 0 || recoveredAt < opensAt)
            return false;
        Validate(profile, planJson, recoveredAt);
        if (PreliminaryAt is { } saved && saved < opensAt)
            TryCaptureInitialPlan(Profile!.Value, CurrentPlanJson!, saved);
        Append(profile, planJson, "Recovery", recoveredAt, null);
        return true;
    }

    public bool TryCaptureInitialPlan(PrintShiftProfile profile, string planJson, DateTime capturedAt,
        Guid? authorId = null)
    {
        if (Revision != 0)
            return false;

        Append(profile, planJson, "InitialPlan", capturedAt, authorId);
        InitialPlanJson = planJson;
        CapturedAt = capturedAt;
        return true;
    }

    public bool TryRevise(int expectedRevision, PrintShiftProfile profile, string planJson, string reason,
        DateTime createdAt, Guid? authorId = null)
    {
        if (Revision == 0 || expectedRevision != Revision)
            return false;

        Append(profile, planJson, reason, createdAt, authorId);
        return true;
    }

    private void Append(PrintShiftProfile profile, string planJson, string reason, DateTime createdAt, Guid? authorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Validate(profile, planJson, createdAt);
        revisions.Add(new PrintShiftRevision(Id, Revision + 1, Profile, profile, planJson, reason, createdAt, authorId));
        Revision++;
        Profile = profile;
        CurrentPlanJson = planJson;
        PreliminaryAt = null;
    }

    private static void Validate(PrintShiftProfile profile, string planJson, DateTime createdAt)
    {
        if (!Enum.IsDefined(profile))
            throw new ArgumentOutOfRangeException(nameof(profile));
        RequireUtc(createdAt);
        using var document = JsonDocument.Parse(planJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected a JSON object.", nameof(planJson));
    }

    private static void RequireUtc(DateTime timestamp)
    {
        if (timestamp.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Expected a UTC timestamp.", nameof(timestamp));
    }
}

public sealed class PrintShiftRevision
{
    internal PrintShiftRevision(Guid shiftId, int number, PrintShiftProfile? previousProfile, PrintShiftProfile profile,
        string planJson, string reason, DateTime createdAt, Guid? authorId)
    {
        ShiftId = shiftId;
        Number = number;
        PreviousProfile = previousProfile;
        Profile = profile;
        PlanJson = planJson;
        Reason = reason;
        CreatedAt = createdAt;
        AuthorId = authorId;
    }

    public Guid ShiftId { get; private set; }
    public int Number { get; private set; }
    public PrintShiftProfile? PreviousProfile { get; private set; }
    public PrintShiftProfile Profile { get; private set; }
    public string PlanJson { get; private set; }
    public string Reason { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public Guid? AuthorId { get; private set; }
}
