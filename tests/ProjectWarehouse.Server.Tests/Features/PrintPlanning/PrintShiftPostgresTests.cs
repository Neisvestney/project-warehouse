using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;
using ProjectWarehouse.Server.Migrations;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintShiftPostgresTests
{
    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PRINT_SHIFT_POSTGRES") != "1")
                Skip = "Set PRINT_SHIFT_POSTGRES=1 to test in an isolated local PostgreSQL schema.";
        }
    }

    [PostgresFact]
    public Task ConcurrentRecoveryKeepsOneInitialSnapshotAndOneCurrentPlan() => RunAsync();

    [PostgresFact]
    public Task AutoPlanPersistsAndReplaysDevSnapshot() => RunAsync(Replay);

    [PostgresFact]
    public Task TelemetryForecastPersistsMatchingRunAndAssignmentTimes() => RunAsync(ReplayTelemetryForecast);

    [PostgresFact]
    public Task PendingTransfersUseIndependentGatewayQueues() => RunAsync(queue: true);

    [PostgresFact]
    public Task LateReadinessRecalculatesEachCalledVisitOnce() => RunAsync((options, config) => ReplayLateShift(options, config));

    [PostgresFact]
    public Task ReadinessInArrivalMinutePreventsLaterApprovalFromMovingVisit() =>
        RunAsync((options, config) => ReplayLateShift(options, config, onTime: true));

    private static async Task RunAsync(Func<DbContextOptions<ApplicationDbContext>, IConfiguration, Task>? replay = null,
        bool queue = false)
    {
        var directory = Path.GetFullPath("../../../../../src/ProjectWarehouse.Server", AppContext.BaseDirectory);
        var config = new ConfigurationBuilder().SetBasePath(directory)
            .AddJsonFile("appsettings.json").AddJsonFile("appsettings.Development.json")
            .AddInMemoryCollection(DotNetEnv.Env.NoEnvVars().Load(Path.Combine(directory, "../../.env")))
            .AddUserSecrets<ApplicationDbContext>(optional: true).AddEnvironmentVariables().Build();
        var schema = $"shift_test_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(config.GetConnectionString("DefaultConnection"))
        {
            SearchPath = schema
        };
        if (string.IsNullOrEmpty(connection.Password))
            connection.Password = config["POSTGRES_PASSWORD"];
        Assert.True(connection.Host is "localhost" or "127.0.0.1" or "::1");
        await using var source = new NpgsqlDataSourceBuilder(connection.ConnectionString).EnableDynamicJson().Build();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(source).UseProjectables().Options;
        await using var db = new ApplicationDbContext(options);
        await using var create = source.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("""CREATE TABLE "AspNetUsers" ("Id" uuid PRIMARY KEY)""");
            if (replay is not null || queue)
            {
                await CopyTables(source);
                if (queue)
                {
                    await CheckQueueAsync(db);
                    return;
                }
            }
            else
                await db.Database.ExecuteSqlRawAsync("""CREATE TABLE "Warehouses" ("Id" uuid PRIMARY KEY)""");
            var generator = db.GetService<IMigrationsSqlGenerator>();
            foreach (var command in generator.Generate(new AddPrintShifts().UpOperations))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            if (replay is not null)
            {
                await replay(options, config);
                return;
            }
            var warehouse = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"Warehouses\" VALUES ({warehouse})");
            var opens = new DateTime(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
            var shift = new PrintShift(warehouse, DateOnly.FromDateTime(opens));
            Assert.True(shift.TrySavePreliminary(opens, PrintShiftProfile.Normal, """{"plan":0}""", opens.AddHours(-1)));
            db.PrintShifts.Add(shift);
            await db.SaveChangesAsync();

            await using var first = new ApplicationDbContext(options);
            await using var second = new ApplicationDbContext(options);
            var a = await first.PrintShifts.SingleAsync();
            var b = await second.PrintShifts.SingleAsync();
            Assert.True(a.TryRecover(opens, PrintShiftProfile.Normal, """{"plan":1}""", opens));
            Assert.True(b.TryRecover(opens, PrintShiftProfile.Normal, """{"plan":2}""", opens));
            var outcomes = await Task.WhenAll(Save(first), Save(second));
            Assert.Single(outcomes, ok => ok);
            var saved = await db.PrintShifts.AsNoTracking().Include(s => s.Revisions).SingleAsync();
            Assert.Equal(2, saved.Revision);
            Assert.Equal(opens.AddHours(-1), saved.CapturedAt);
            Assert.Null(saved.PreliminaryAt);
            Assert.Equal(0, Plan(saved.InitialPlanJson!));
            Assert.Equal(outcomes[0] ? 1 : 2, Plan(saved.CurrentPlanJson!));
            Assert.Collection(saved.Revisions.OrderBy(r => r.Number),
                r => Assert.Equal(saved.InitialPlanJson, r.PlanJson),
                r => Assert.Equal(saved.CurrentPlanJson, r.PlanJson));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }

        static int Plan(string json) => JsonSerializer.Deserialize<JsonElement>(json).GetProperty("plan").GetInt32();

        static async Task<bool> Save(ApplicationDbContext context)
        {
            try
            {
                await context.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                return false;
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException
                       { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_PrintShiftRevisions" })
            {
                return false;
            }
        }
    }

    private static async Task CopyTables(NpgsqlDataSource source)
    {
        await using var copy = source.CreateCommand("""
            DO $$
            DECLARE t text;
            BEGIN
                FOR t IN SELECT tablename FROM pg_tables WHERE schemaname = 'public'
                    AND (tablename LIKE 'Print%' AND tablename NOT LIKE 'PrintShift%' OR tablename IN
                    ('Warehouses','DataFiles','CatalogItems','InventoryItems','StoragePlacesNodes',
                     'ItemsGroup','StoragePlaces','ReceiptItems','ReceiptItemPlacements','Receipts'))
                LOOP
                    EXECUTE format('CREATE TABLE %I (LIKE public.%I INCLUDING INDEXES)', t, t);
                    EXECUTE format('INSERT INTO %I SELECT * FROM public.%I', t, t);
                END LOOP;
            END $$;
            ALTER TABLE "PrintRuns" ADD COLUMN IF NOT EXISTS "AutomaticStartDeadline" timestamp with time zone;
            """);
        await copy.ExecuteNonQueryAsync();
    }

    private static async Task CheckQueueAsync(ApplicationDbContext db)
    {
        var warehouse = Guid.NewGuid();
        var gateways = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var now = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);
        var file = new DataFile
        {
            Id = Guid.NewGuid(), OriginalFileName = "test.gcode", StorageKey = Guid.NewGuid().ToString(),
            ContentType = DataFile.PrintGCodeContentType, SizeBytes = 1_000, CreatedAt = now
        };
        for (var i = 0; i < 17; i++)
        {
            var printer = new Printer
            {
                Id = Guid.NewGuid(), WarehouseId = warehouse, GatewayId = gateways[i % 2],
                Name = $"Batch-{i}", Type = PrinterType.FlashForgeAdventurer5M
            };
            db.PrintRuns.Add(new PrintRun
            {
                Id = Guid.NewGuid(), WarehouseId = warehouse, Printer = printer, GCodeFile = file,
                CustomDurationMinutes = 30, CreatedAt = now, StartedAt = now, RemoteStartPending = true,
                RemoteStartUnconfirmed = true, RemoteFileName = "test.gcode", AutomaticStartDeadline = now.AddHours(1)
            });
        }
        await db.SaveChangesAsync();
        var queue = await PrintGatewayQueue.LoadAsync(db, warehouse, now, 500, CancellationToken.None);
        Assert.Equal(17, queue.PreparedAt.Count);
        Assert.Equal(now.AddMinutes(18), queue.FreeAt[gateways[0]]);
        Assert.Equal(now.AddMinutes(16), queue.FreeAt[gateways[1]]);
    }

    private static async Task Replay(DbContextOptions<ApplicationDbContext> options, IConfiguration config)
    {
        await using var db = new ApplicationDbContext(options);
        var warehouse = await db.PrintPrinters.Where(p => p.IsActive).GroupBy(p => p.WarehouseId)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstAsync();
        var settings = config.GetSection(PrintPlanningOptions.SectionName).Get<PrintPlanningOptions>() ?? new();
        var state = new PrintAutoPlanState();
        PrintScheduleService Service(ApplicationDbContext context) => CreateService(context, settings, state);

        async Task<PrintAutoPlanState.Entry?> Plan(PrintAutoPlanState.Entry previous)
        {
            await using var context = new ApplicationDbContext(options);
            return await Service(context).UpdateAutoPlanAsync(warehouse, previous, CancellationToken.None);
        }

        var entry = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(state.Read(warehouse)));
        var shifts = await db.PrintShifts.AsNoTracking().Where(s => s.WarehouseId == warehouse).ToArrayAsync();
        Assert.NotEmpty(shifts);
        var prints = shifts.Select(s => JsonSerializer.Deserialize<JsonElement>(s.CurrentPlanJson!)
            .GetProperty("Assignments").Deserialize<PrintVisitAssignments>()!).SelectMany(a => a.Prints).ToArray();
        Assert.NotEmpty(prints);
        var runs = await db.PrintRuns.AsNoTracking().Where(r => r.WarehouseId == warehouse).ToDictionaryAsync(r => r.Id);
        foreach (var (id, print) in prints)
        {
            Assert.Equal(print.VersionId, runs[id].PlateVersionId);
            Assert.Equal(print.Slot.StartAt, runs[id].PlannedStartAt);
            Assert.Equal(print.Slot.ReleaseAt, runs[id].PlannedReleaseAt);
        }
        Assert.Null(await Plan(entry));
        var upcoming = Assert.Single(shifts, shift => shift.Revision == 0);
        var date = upcoming.Date;
        var originalWindow = PrintScheduleService.ReadShiftPlan(upcoming.CurrentPlanJson, upcoming.PreliminaryAt)!.Period;
        var laterStart = originalWindow.Start.AddMinutes(10);
        var (invalid, invalidError) = await Service(db).PreviewShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Busy, laterStart, originalWindow.Start), CancellationToken.None);
        Assert.Null(invalid);
        Assert.Equal(422, invalidError?.Status);
        var (preview, error) = await Service(db).PreviewShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Busy, laterStart, originalWindow.End), CancellationToken.None);
        Assert.Null(error);
        Assert.NotNull(preview);
        Assert.Equal(PrintShiftProfile.Busy, preview.Plan.Profile);
        Assert.Equal(laterStart, preview.Plan.Period.Start);
        Assert.Equal(originalWindow, preview.Current!.Period);
        Assert.Equal(upcoming.CurrentPlanJson, (await db.PrintShifts.AsNoTracking()
            .SingleAsync(s => s.Id == upcoming.Id)).CurrentPlanJson);
        Assert.NotNull(await Service(db).ApplyShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Light, preview.Token, laterStart, originalWindow.End), null, CancellationToken.None));
        Assert.Null(await Service(db).ApplyShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Busy, preview.Token, laterStart, originalWindow.End), null, CancellationToken.None));
        await using var fresh = new ApplicationDbContext(options);
        Assert.Equal(PrintShiftProfile.Busy, (await fresh.PrintShifts.SingleAsync(s => s.Id == upcoming.Id)).Profile);
        Assert.NotNull(await Service(fresh).ApplyShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Busy, preview.Token, laterStart, originalWindow.End), null, CancellationToken.None));
        var (_, mixedError) = await Service(fresh).PreviewShiftProfileAsync(warehouse, date,
            new(PrintShiftProfile.Busy, Replan: true), CancellationToken.None);
        Assert.Equal(422, mixedError?.Status);
        var (replan, replanError) = await Service(fresh).PreviewShiftProfileAsync(warehouse, date,
            new(null, Replan: true), CancellationToken.None);
        Assert.Null(replanError);
        Assert.NotNull(replan);
        Assert.Equal(PrintShiftProfile.Busy, replan.Plan.Profile);
        Assert.Equal(laterStart, replan.Plan.Period.Start);
        Assert.Equal("ShiftSettings", (await fresh.PrintShiftRevisions.SingleAsync(r => r.ShiftId == upcoming.Id)).Reason);
        Assert.NotNull(await Service(fresh).ApplyShiftProfileAsync(warehouse, date,
            new(null, replan.Token), null, CancellationToken.None));
        Assert.Null(await Service(fresh).ApplyShiftProfileAsync(warehouse, date,
            new(null, replan.Token, Replan: true), null, CancellationToken.None));
        var (reset, resetError) = await Service(fresh).PreviewShiftProfileAsync(warehouse, date,
            new(null), CancellationToken.None);
        Assert.Null(resetError);
        Assert.NotNull(reset);
        Assert.Equal(originalWindow, reset.Plan.Period);
        Assert.Equal(laterStart, reset.Current!.Period.Start);
        Assert.True(await fresh.PrintShiftRevisions.AnyAsync(r => r.ShiftId == upcoming.Id && r.Reason == "Replan"));
        var location = await fresh.Warehouses.SingleAsync(w => w.Id == warehouse);
        var original = location.PrintSettings ?? WarehousePrintSettings.Default(settings.AllowUnattendedPrinting);
        location.PrintSettings = original with { WalkMinutes = original.WalkMinutes == 5 ? 6 : 5 };
        await fresh.SaveChangesAsync();
        await using var changed = new ApplicationDbContext(options);
        Assert.NotNull(await Service(changed).ApplyShiftProfileAsync(warehouse, date,
            new(null, reset.Token), null, CancellationToken.None));
        Assert.Equal(PrintShiftProfile.Busy, (await changed.PrintShifts.SingleAsync(s => s.Id == upcoming.Id)).Profile);
        var (updatedReset, _) = await Service(changed).PreviewShiftProfileAsync(warehouse, date,
            new(null), CancellationToken.None);
        Assert.NotNull(updatedReset);
        Assert.Null(await Service(changed).ApplyShiftProfileAsync(warehouse, date,
            new(null, updatedReset.Token), null, CancellationToken.None));
        await using var restored = new ApplicationDbContext(options);
        var saved = await restored.PrintShifts.Include(s => s.Revisions).SingleAsync(s => s.Id == upcoming.Id);
        Assert.Equal(0, saved.Revision);
        Assert.Null(saved.InitialPlanJson);
        Assert.Equal(3, saved.Revisions.Count);
        Assert.Equal(original.DefaultProfile, saved.Profile);
        Assert.Equal(originalWindow, PrintScheduleService.ReadShiftPlan(saved.CurrentPlanJson, saved.PreliminaryAt)!.Period);
    }

    private static async Task ReplayTelemetryForecast(DbContextOptions<ApplicationDbContext> options, IConfiguration config)
    {
        await using var db = new ApplicationDbContext(options);
        var opening = PrintScheduleService.Minute(DateTime.UtcNow);
        var zone = opening.Hour < 20 ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        var localOpening = TimeZoneInfo.ConvertTimeFromUtc(opening, zone);
        var date = DateOnly.FromDateTime(localOpening);
        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(), Name = "Telemetry precision", TimeZoneId = zone.Id,
            WorkSchedule = new(Enumerable.Repeat(new WarehouseWorkDay([]), 7).ToArray(),
                [new(date, [new(localOpening.ToString("HH:mm", CultureInfo.InvariantCulture), "24:00")])]),
            PrintSettings = WarehousePrintSettings.Default(unattended: false)
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(), WarehouseId = warehouse.Id, Name = "Telemetry precision",
            Type = PrinterType.FlashForgeAdventurer5M
        };
        var file = new DataFile
        {
            Id = Guid.NewGuid(), OriginalFileName = "precision.gcode", StorageKey = Guid.NewGuid().ToString(),
            ContentType = DataFile.PrintGCodeContentType, SizeBytes = 1_000, CreatedAt = opening
        };
        const int durationMinutes = 20;
        var occupied = new PrintRun
        {
            Id = Guid.NewGuid(), WarehouseId = warehouse.Id, Printer = printer, GCodeFile = file,
            CustomDurationMinutes = durationMinutes, CreatedAt = opening.AddMinutes(-20),
            StartedAt = opening.AddMinutes(-10), RemoteFileName = file.OriginalFileName
        };
        var queued = new PrintRun
        {
            Id = Guid.NewGuid(), WarehouseId = warehouse.Id, Printer = printer, GCodeFile = file,
            CustomDurationMinutes = durationMinutes, CreatedAt = opening.AddMinutes(-10),
            GCodeSha256 = new string('A', 64)
        };
        db.Warehouses.Add(warehouse);
        db.PrintRuns.AddRange(occupied, queued);
        await db.SaveChangesAsync();

        var observedAt = DateTime.UtcNow;
        observedAt = observedAt.AddTicks(-(observedAt.Ticks % TimeSpan.TicksPerSecond));
        const double ratio = 0.50000000025;
        PrintProgressForecast.Observe(occupied.Id, occupied.RemoteFileName, observedAt,
            new FlashForgeDetail(null, "printing", occupied.RemoteFileName, 1, 600)
            {
                PrintProgress = JsonSerializer.SerializeToElement(ratio)
            });
        var expectedEnd = observedAt.AddSeconds(durationMinutes * 60d * (1 - ratio));
        Assert.NotEqual(0, expectedEnd.Ticks % TimeSpan.TicksPerMicrosecond);

        var settings = config.GetSection(PrintPlanningOptions.SectionName).Get<PrintPlanningOptions>() ?? new();
        var clock = new ShiftClock { Now = opening.AddMinutes(-1) };
        var logger = new AutoPlanLogger();
        var state = new PrintAutoPlanState();
        var entry = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(state.Read(warehouse.Id)));
        var json = await db.PrintShifts.Where(shift => shift.WarehouseId == warehouse.Id)
            .Select(shift => shift.CurrentPlanJson).SingleAsync();
        var assignments = JsonSerializer.Deserialize<JsonElement>(json!).GetProperty("Assignments")
            .Deserialize<PrintVisitAssignments>()!;
        var visit = Assert.Single(assignments.Visits);
        Assert.Equal(queued.Id, Assert.Single(visit.Cycles).Job.RunId);
        Assert.InRange(visit.NotifyAt, expectedEnd.AddTicks(-TimeSpan.TicksPerMicrosecond),
            expectedEnd.AddTicks(TimeSpan.TicksPerMicrosecond));
        var slot = Assert.IsType<PrintScheduleSlot>(assignments.ManualSlots[queued.Id]);
        var saved = await RunSchedules();
        Assert.Equal(slot.StartAt, saved[queued.Id].PlannedStartAt);
        Assert.Equal(slot.ReleaseAt, saved[queued.Id].PlannedReleaseAt);
        Assert.Equal(assignments.ExistingReleases[occupied.Id], saved[occupied.Id].PlannedReleaseAt);
        Assert.NotNull(saved[occupied.Id].ScheduleUpdatedAt);
        Assert.NotNull(saved[queued.Id].ScheduleUpdatedAt);

        logger.Events.Clear();
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Null(await Plan(entry));
        Assert.Empty(logger.Events);
        Assert.Equal(saved.OrderBy(row => row.Key), (await RunSchedules()).OrderBy(row => row.Key));
        Assert.Equal(json, await db.PrintShifts.Where(shift => shift.WarehouseId == warehouse.Id)
            .Select(shift => shift.CurrentPlanJson).SingleAsync());

        async Task<PrintAutoPlanState.Entry?> Plan(PrintAutoPlanState.Entry previous)
        {
            await using var context = new ApplicationDbContext(options);
            return await CreateService(context, settings, state, clock, logger)
                .UpdateAutoPlanAsync(warehouse.Id, previous, CancellationToken.None);
        }

        Task<Dictionary<Guid, (DateTime? PlannedStartAt, DateTime? PlannedReleaseAt, DateTime? ScheduleUpdatedAt)>>
            RunSchedules() => db.PrintRuns.Where(run => run.WarehouseId == warehouse.Id)
                .Select(run => new { run.Id, run.PlannedStartAt, run.PlannedReleaseAt, run.ScheduleUpdatedAt })
                .ToDictionaryAsync(run => run.Id, run => (run.PlannedStartAt, run.PlannedReleaseAt, run.ScheduleUpdatedAt));
    }

    private static async Task ReplayLateShift(DbContextOptions<ApplicationDbContext> options, IConfiguration config,
        bool onTime = false)
    {
        await using var db = new ApplicationDbContext(options);
        var warehouse = await db.PrintPrinters.Where(p => p.IsActive).GroupBy(p => p.WarehouseId)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstAsync();
        var settings = config.GetSection(PrintPlanningOptions.SectionName).Get<PrintPlanningOptions>() ?? new();
        var state = new PrintAutoPlanState();
        var clock = new ShiftClock { Now = PrintScheduleService.Minute(DateTime.UtcNow) };
        var logger = new AutoPlanLogger();
        await db.PrintRuns.Where(run => run.WarehouseId == warehouse && run.AutoPlanShiftStartAt == null &&
            run.StartedAt == null && run.Outcome == null).ExecuteDeleteAsync();
        var source = (await CreateService(db, settings, state, clock).LoadAsync(warehouse, clock.Now,
            CancellationToken.None, includeMix: true))!;
        Assert.All(source.Demand.Versions, version =>
            Assert.Equal(version.Printers.Select(p => p.Id).Order(), version.Printers.Select(p => p.Id)));
        var shift = PrintScheduleService.NextShift(source)!;
        var date = PrintSchedulePlanner.LocalDate(shift.Start, source.Zone);
        clock.Now = shift.Start;
        var opening = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(state.Read(warehouse)));
        Assert.Equal("InitialPlan", Assert.Single(logger.Calculations)["Trigger"]);
        var first = (await Assignments()).Visits.First();
        var firstPrinter = first.Cycles.First().Job.PrinterId;
        var firstRun = first.Cycles.First().Job.RunId!.Value;
        var before = await RunSchedules();
        Assert.NotEmpty(logger.StartChanges);
        var printer = db.PrintPrinters.Where(p => p.Id == firstPrinter);

        var late = first.NotifyAt.AddMinutes(90);
        clock.Now = late;
        await printer.ExecuteUpdateAsync(setters => setters.SetProperty(p => p.StatusObservedAt, late));
        logger.Events.Clear();
        Assert.Null(await Plan(opening));
        Assert.Empty(logger.Events);
        Assert.Equal(first.ArrivalAt, (await Assignments()).Visits.First().ArrivalAt);

        await Confirm(firstPrinter);
        var resumed = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(opening));
        var readinessCalculation = Assert.Single(logger.Calculations);
        Assert.Equal("Readiness", readinessCalculation["Trigger"]);
        var after = await RunSchedules();
        Assert.Equal(before[firstRun].Start, after[firstRun].Start);
        var expected = before.Keys.Union(after.Keys)
            .Where(id => before.GetValueOrDefault(id).Start != after.GetValueOrDefault(id).Start)
            .Select(id => new LoggedStartChange(id, after.TryGetValue(id, out var current) ? current.Printer : before[id].Printer,
                before.GetValueOrDefault(id).Start, current.Start, current.Updated));
        Assert.Equal(expected.OrderBy(change => change.PrintRunId), logger.StartChanges.OrderBy(change => change.PrintRunId));
        var saved = Assert.Single(logger.Events, fields => fields.ContainsKey("@UpdatedRunIds"));
        Assert.Equal(readinessCalculation["AutoPlanCalculationId"], saved["AutoPlanCalculationId"]);
        Assert.Contains(firstRun, Assert.IsAssignableFrom<IEnumerable<Guid>>(saved["@UpdatedRunIds"]));
        Assert.DoesNotContain(firstRun, Assert.IsAssignableFrom<IEnumerable<Guid>>(saved["@AddedRunIds"]));
        Assert.DoesNotContain(firstRun, Assert.IsAssignableFrom<IEnumerable<Guid>>(saved["@DeletedRunIds"]));
        var updated = await Assignments();
        Assert.Equal(first.NotifyAt, updated.Visits[0].NotifyAt);
        Assert.Equal(late, updated.Visits[0].ArrivalAt);
        Assert.Equal(first.Cycles.Select(c => c.Job), updated.Visits[0].Cycles.Select(c => c.Job));
        Assert.All(updated.Visits.Skip(1), visit => Assert.True(visit.NotifyAt >= updated.Visits[0].ServiceEnd));

        Assert.IsType<PrintAutoPlanState.Entry>(await Plan(new PrintAutoPlanState().Read(warehouse)));
        Assert.Equal(updated.Visits.Select(v => v.NotifyAt), (await Assignments()).Visits.Select(v => v.NotifyAt));
        clock.Now = late.AddMinutes(1);
        Assert.Null(await Plan(resumed));
        await printer.ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, (DateTime?)null));
        Assert.Null(await Plan(resumed));
        clock.Now = late.AddMinutes(2);
        await Confirm(firstPrinter);
        Assert.Null(await Plan(resumed));

        var firstRuns = updated.Visits[0].Cycles.Select(c => c.Job.RunId!.Value).ToArray();
        var firstFinished = updated.Visits[1].NotifyAt.AddMinutes(-15);
        Assert.True(firstFinished >= updated.Visits[0].ServiceEnd);
        clock.Now = firstFinished;
        await db.PrintRuns.Where(r => firstRuns.Contains(r.Id)).ExecuteUpdateAsync(setters => setters
            .SetProperty(r => r.StartedAt, late).SetProperty(r => r.EndedAt, firstFinished)
            .SetProperty(r => r.Outcome, PrintRunOutcome.Completed).SetProperty(r => r.BedReleasedAt, firstFinished)
            .SetProperty(r => r.InspectedAt, firstFinished));
        logger.Events.Clear();
        var afterFirst = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(resumed));
        var recalculation = Assert.Single(logger.Calculations);
        Assert.Equal("InputsChanged", recalculation["Trigger"]);
        Assert.Contains("Outcomes", Assert.IsType<string[]>(recalculation["@ChangedInputs"]));
        var second = (await Assignments()).Visits.First(v => v.NotifyAt > updated.Visits[0].NotifyAt);
        var secondPrinter = second.Cycles[0].Job.PrinterId;
        if (onTime)
        {
            clock.Now = PrintScheduleService.Minute(second.ArrivalAt).AddSeconds(30);
            await Confirm(secondPrinter);
            var arrived = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(afterFirst));
            Assert.Equal(afterFirst.Status, arrived.Status);
            Assert.Equal(afterFirst.Fingerprint, arrived.Fingerprint);
            clock.Now = second.ArrivalAt.AddMinutes(10);
            await Confirm(secondPrinter);
            Assert.Null(await Plan(arrived));
            Assert.Equal(second.ArrivalAt, (await Assignments()).Visits.First().ArrivalAt);
            return;
        }
        clock.Now = second.ArrivalAt.AddMinutes(10);
        Assert.Null(await Plan(afterFirst));
        Assert.Equal(second.ArrivalAt, (await Assignments()).Visits.First().ArrivalAt);

        await Confirm(secondPrinter);
        var secondResumed = Assert.IsType<PrintAutoPlanState.Entry>(await Plan(afterFirst));
        var midpoint = (await Assignments()).Visits.First();
        Assert.Equal(second.NotifyAt, midpoint.NotifyAt);
        Assert.Equal(clock.Now, midpoint.ArrivalAt);
        Assert.Equal(second.Cycles.Select(c => c.Job), midpoint.Cycles.Select(c => c.Job));

        clock.Now = clock.Now.AddMinutes(1);
        await Confirm(secondPrinter);
        Assert.Null(await Plan(secondResumed));

        async Task Confirm(Guid printerId)
        {
            await db.PrintPrinters.Where(p => p.Id == printerId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ReadyUntil, shift.End));
            state.ConfirmReadiness(warehouse, printerId, clock.Now);
        }

        async Task<PrintAutoPlanState.Entry?> Plan(PrintAutoPlanState.Entry previous)
        {
            await using var context = new ApplicationDbContext(options);
            return await CreateService(context, settings, state, clock, logger)
                .UpdateAutoPlanAsync(warehouse, previous, CancellationToken.None);
        }

        async Task<Dictionary<Guid, (Guid Printer, DateTime? Start, DateTime? Updated)>> RunSchedules() =>
            await db.PrintRuns.Where(run => run.WarehouseId == warehouse)
                .Select(run => new { run.Id, run.PrinterId, run.PlannedStartAt, run.ScheduleUpdatedAt })
                .ToDictionaryAsync(run => run.Id, run => (run.PrinterId, run.PlannedStartAt, run.ScheduleUpdatedAt));

        async Task<PrintVisitAssignments> Assignments()
        {
            var json = await db.PrintShifts.Where(s => s.WarehouseId == warehouse && s.Date == date)
                .Select(s => s.CurrentPlanJson).SingleAsync();
            return JsonSerializer.Deserialize<JsonElement>(json!).GetProperty("Assignments")
                .Deserialize<PrintVisitAssignments>()!;
        }
    }

    private static PrintScheduleService CreateService(ApplicationDbContext context, PrintPlanningOptions settings,
        PrintAutoPlanState state, TimeProvider? clock = null, ILogger<PrintScheduleService>? logger = null)
    {
        var inventory = new InventoryService(context, new HttpContextAccessor());
        var demand = new PrintDemandService(context, null!, null!, inventory, null!, null!);
        return new PrintScheduleService(context, new WarehouseWorkScheduleService(context), demand,
            null!, null!, null!, new EntityLockService(context), new RunLog(), null!, null!, state,
            Options.Create(settings), autoPlanTime: clock, logger: logger);
    }

    private sealed record LoggedStartChange(Guid PrintRunId, Guid PrinterId,
        DateTime? PreviousPlannedStartAt, DateTime? PlannedStartAt, DateTime? ScheduleUpdatedAt);

    private sealed class AutoPlanLogger : ILogger<PrintScheduleService>
    {
        internal List<Dictionary<string, object?>> Events { get; } = [];

        internal IEnumerable<Dictionary<string, object?>> Calculations =>
            Events.Where(fields => fields.ContainsKey("@ChangedInputs"));

        internal IEnumerable<LoggedStartChange> StartChanges =>
            Events.Where(fields => fields.ContainsKey("PrintRunId")).Select(fields => new LoggedStartChange(
                (Guid)fields["PrintRunId"]!, (Guid)fields["PrinterId"]!,
                (DateTime?)fields["PreviousPlannedStartAt"], (DateTime?)fields["PlannedStartAt"],
                (DateTime?)fields["ScheduleUpdatedAt"]))
            .Concat(Events.Where(fields => fields.ContainsKey("@PlannedStartChanges")).SelectMany(fields =>
                JsonSerializer.SerializeToElement(fields["@PlannedStartChanges"]).Deserialize<LoggedStartChange[]>()!));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> fields &&
                fields.Any(field => field.Key is "@ChangedInputs" or "@UpdatedRunIds" or
                    "PreviousPlannedStartAt" or "@PlannedStartChanges"))
                Events.Add(fields.ToDictionary());
        }
    }

    private sealed class ShiftClock : TimeProvider
    {
        public DateTime Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RunLog : IChangeLogService<PrintRunDto>
    {
        public Task CompareAndSaveBatchToChangelog(IEnumerable<ChangeLogChange<PrintRunDto>> changes,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task CompareAndSaveToChangelog(PrintRunDto? before, PrintRunDto? after, string? action = null,
            object? actionData = null) => throw new NotSupportedException();

        public IQueryable<ChangeLogEntry> GetChangelog(Guid entityId) => throw new NotSupportedException();
    }
}
