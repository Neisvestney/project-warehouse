-- Stop scheduling before use. Verify all 17 rows before replacing ROLLBACK with COMMIT.
BEGIN;
CREATE TEMP TABLE restore_runs ON COMMIT DROP AS
SELECT r."Id", r."PrinterId", r."PlannedStartAt",
       (c#>>'{Job,MixCatalogItemId}')::uuid AS mix_id
FROM "PrintRuns" r JOIN "ChangeLogEntries" l ON l."EntityId" = r."Id",
     "PrintShifts" s cross join lateral jsonb_array_elements(s."CurrentPlanJson"::jsonb#>'{Assignments,ConflictedVisit,Cycles}') c where s."Date"='2026-12-20'
  AND s."WarehouseId"='aac4a492-d0e5-4dae-a328-10f5a134516e'
  AND r."WarehouseId"=s."WarehouseId"
  AND r."Id"=(c#>>'{Job,RunId}')::uuid
  AND r."PlateVersionId"=(c#>>'{Job,VersionId}')::uuid
  AND r."PrinterId"=(c#>>'{Job,PrinterId}')::uuid
  AND r."StartedAt" is null
  AND r."Outcome" is null
  AND r."AutoPlanShiftStartAt" is null
  AND not r."IsSchedulePinned"
  AND r."OperatorStartedAt" is null
  AND not (r."RemoteStartPending" or r."RemoteNeedsReview" or r."RemoteStartUnconfirmed")
  AND r."ManualPriority" = 0 AND r."CustomDurationMinutes" IS NULL
  AND r."AutoPlanMixCatalogItemId" IS NULL AND r."AutoPlanMixRevision" IS NULL
  AND NOT r."RemotePrinterError" AND NOT r."RemoteUploadPending"
  AND r."ObservedPrintingAt" IS NULL AND r."RemoteFileName" IS NULL
  AND l."EntityType" = 29 AND l."UserId" IS NULL
  AND l."CreatedAt" >= '2026-12-20 14:50:08+00' AND l."CreatedAt" < '2026-12-20 14:50:09+00'
  AND l."Diffs"::jsonb @> '[{"Path":"AutoPlanShiftStartAt","From":"2026-12-20T07:00:00Z","To":null}]'
  AND NOT EXISTS (
      SELECT 1 FROM "ChangeLogEntries" e
      WHERE e."EntityId" = r."Id" AND e."CreatedAt" >= l."CreatedAt" AND e."UserId" IS NOT NULL
  )
FOR UPDATE OF r;

TABLE restore_runs;
UPDATE "PrintRuns" r
SET "AutoPlanShiftStartAt" = '2026-12-20 07:00:00+00',
    "AutoPlanMixCatalogItemId" = t.mix_id,
    "ScheduleUpdatedAt" = now()
FROM restore_runs t
WHERE r."Id" = t."Id" AND (SELECT count(DISTINCT "Id") FROM restore_runs) = 17;
ROLLBACK;
