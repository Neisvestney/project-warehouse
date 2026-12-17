using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintShiftTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
    private readonly PrintShift shift = new(Guid.NewGuid(), DateOnly.FromDateTime(Start));
    private const string Initial = """{"visits":3}""";
    private const string Updated = """{"visits":2}""";

    [Fact]
    public void OnTimeOpeningCapturesTheNewCalculationOverTheDraft()
    {
        Assert.True(shift.TrySavePreliminary(Start, PrintShiftProfile.Normal, Initial, Start.AddHours(-1)));
        Assert.True(shift.TryCaptureInitialPlan(PrintShiftProfile.Busy, Updated, Start));
        Assert.Null(shift.PreliminaryAt);
        Assert.Equal(Start, shift.CapturedAt);
        Assert.Equal(Updated, shift.InitialPlanJson);
        Assert.Equal("InitialPlan", Assert.Single(shift.Revisions).Reason);
    }

    [Fact]
    public void RecoveryUsesLastPlanSavedStrictlyBeforeOpening()
    {
        var saved = Start.AddMinutes(-5);
        var now = Start.AddMinutes(40);
        Assert.True(shift.TrySavePreliminary(Start, PrintShiftProfile.Light, "{}", Start.AddHours(-1)));
        Assert.True(shift.TrySavePreliminary(Start, PrintShiftProfile.Normal, Initial, saved));
        Assert.False(shift.TrySavePreliminary(Start, PrintShiftProfile.Busy, "{}", saved.AddSeconds(-1)));
        Assert.False(shift.TrySavePreliminary(Start, PrintShiftProfile.Busy, "{}", Start));
        Assert.False(shift.TryRecover(Start, PrintShiftProfile.Busy, Updated, saved));
        Assert.True(shift.TryRecover(Start, PrintShiftProfile.Busy, Updated, now));
        Assert.Equal(saved, shift.CapturedAt);
        Assert.Equal(Initial, shift.InitialPlanJson);
        Assert.Equal(Updated, shift.CurrentPlanJson);
        Assert.Null(shift.PreliminaryAt);
        Assert.Equal(2, shift.Revision);
        Assert.Equal(PrintShiftProfile.Normal, shift.Revisions.First().Profile);
        Assert.Equal(now, shift.Revisions.Last().CreatedAt);
        Assert.False(shift.TryRecover(Start, PrintShiftProfile.Busy, "{}", now));
    }

    [Fact]
    public void MissingOriginalRemainsMissingAfterRecoveryAndRevisions()
    {
        var now = Start.AddMinutes(40);
        Assert.True(shift.TryRecover(Start, PrintShiftProfile.Normal, Updated, now));
        Assert.False(shift.TryCaptureInitialPlan(PrintShiftProfile.Normal, Initial, Start));
        Assert.False(shift.TrySavePreliminary(Start, PrintShiftProfile.Normal, Initial, Start.AddMinutes(-1)));
        Assert.True(shift.TryRevise(1, PrintShiftProfile.Busy, "{}", "Profile", now.AddMinutes(1)));
        Assert.Null(shift.CapturedAt);
        Assert.Null(shift.InitialPlanJson);
        Assert.Equal("Recovery", shift.Revisions.First().Reason);
        Assert.Equal(2, shift.Revision);
    }

    [Fact]
    public void CaptureAndRevisionPreserveOriginalAndRejectStaleWrites()
    {
        var author = Guid.NewGuid();
        var time = Start.AddHours(1);
        Assert.False(shift.TryRevise(0, PrintShiftProfile.Normal, Initial, "Recalculate", Start));
        Assert.True(shift.TryCaptureInitialPlan(PrintShiftProfile.Normal, Initial, Start));
        Assert.True(shift.TryRevise(1, PrintShiftProfile.Busy, Updated, "Profile", time, author));
        Assert.False(shift.TryCaptureInitialPlan(PrintShiftProfile.Light, "{}", time));
        Assert.False(shift.TryRevise(1, PrintShiftProfile.Rush, "{}", "Profile", time));

        Assert.Equal(Start, shift.CapturedAt);
        Assert.Equal(Initial, shift.InitialPlanJson);
        Assert.Equal(Updated, shift.CurrentPlanJson);
        Assert.Equal(PrintShiftProfile.Busy, shift.Profile);
        Assert.Equal(2, shift.Revision);
        Assert.Collection(shift.Revisions, first =>
        {
            Assert.Equal(1, first.Number);
            Assert.Null(first.AuthorId);
            Assert.Null(first.PreviousProfile);
            Assert.Equal(Initial, first.PlanJson);
        }, second =>
        {
            Assert.Equal(shift.Id, second.ShiftId);
            Assert.Equal(2, second.Number);
            Assert.Equal(author, second.AuthorId);
            Assert.Equal(time, second.CreatedAt);
            Assert.Equal("Profile", second.Reason);
            Assert.Equal(PrintShiftProfile.Normal, second.PreviousProfile);
            Assert.Equal(PrintShiftProfile.Busy, second.Profile);
            Assert.Equal(Updated, second.PlanJson);
        });
    }

    [Fact]
    public void TrackingAppendsRevisionWithoutUpdatingInitialPlan()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql().UseProjectables().Options);
        shift.TryCaptureInitialPlan(PrintShiftProfile.Normal, Initial, Start);
        db.Attach(shift);
        shift.TryRevise(1, PrintShiftProfile.Busy, Updated, "Profile", Start);

        var entry = db.Entry(shift);
        Assert.True(entry.Property(x => x.Revision).Metadata.IsConcurrencyToken);
        Assert.True(entry.Property(x => x.PreliminaryAt).Metadata.IsConcurrencyToken);
        Assert.True(entry.Property(x => x.CurrentPlanJson).IsModified);
        Assert.False(entry.Property(x => x.InitialPlanJson).IsModified);
        var added = Assert.Single(db.ChangeTracker.Entries<PrintShiftRevision>(), x => x.State == EntityState.Added);
        Assert.Equal(2, added.Entity.Number);
    }

    [Fact]
    public void InvalidInputLeavesShiftUnchanged()
    {
        Assert.Throws<ArgumentException>(() => shift.TryCaptureInitialPlan(PrintShiftProfile.Normal, "null", Start));
        Assert.Null(shift.CapturedAt);
        Assert.True(shift.TryCaptureInitialPlan(PrintShiftProfile.Normal, Initial, Start));
        Assert.Throws<ArgumentException>(() => shift.TryRevise(1, PrintShiftProfile.Busy, Updated, " ", Start));
        Assert.Single(shift.Revisions);
        Assert.Equal(Initial, shift.CurrentPlanJson);
        Assert.Equal(1, shift.Revision);
    }
}
