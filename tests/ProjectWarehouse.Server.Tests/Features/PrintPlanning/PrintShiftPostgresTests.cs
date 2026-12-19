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
using Npgsql;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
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
    public Task ConcurrentRecoveryKeepsOneInitialSnapshotAndOneCurrentPlan() => RunAsync(false);

    [PostgresFact]
    public Task AutoPlanPersistsAndReplaysDevSnapshot() => RunAsync(true);

    [PostgresFact]
    public Task PendingTransfersUseIndependentGatewayQueues() => RunAsync(true, queue: true);

    private static async Task RunAsync(bool autoplan, bool queue = false)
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
            if (autoplan)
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
            if (autoplan)
            {
                await Replay(options, config);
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
        PrintScheduleService Service(ApplicationDbContext context)
        {
            var inventory = new InventoryService(context, new HttpContextAccessor());
            var demand = new PrintDemandService(context, null!, null!, inventory, null!, null!);
            return new PrintScheduleService(context, new WarehouseWorkScheduleService(context), demand,
                null!, null!, null!, new EntityLockService(context), new RunLog(), null!, null!, state,
                Options.Create(settings));
        }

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
        var (reset, resetError) = await Service(fresh).PreviewShiftProfileAsync(warehouse, date,
            new(null), CancellationToken.None);
        Assert.Null(resetError);
        Assert.NotNull(reset);
        Assert.Equal(originalWindow, reset.Plan.Period);
        Assert.Equal(laterStart, reset.Current!.Period.Start);
        Assert.Equal("ShiftSettings", (await fresh.PrintShiftRevisions.SingleAsync(r => r.ShiftId == upcoming.Id)).Reason);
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
        Assert.Equal(2, saved.Revisions.Count);
        Assert.Equal(original.DefaultProfile, saved.Profile);
        Assert.Equal(originalWindow, PrintScheduleService.ReadShiftPlan(saved.CurrentPlanJson, saved.PreliminaryAt)!.Period);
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
