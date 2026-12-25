import {useId, useState} from "react";
import {mdiPrinter3d} from "@mdi/js";
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Chip,
  IconButton,
  Menu,
  MenuItem,
  Stack,
  SvgIcon,
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableRow,
  TextField,
  Tooltip,
  Typography,
} from "@mui/material";
import AddIcon from "@mui/icons-material/Add";
import BlockIcon from "@mui/icons-material/Block";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import ViewTimelineOutlinedIcon from "@mui/icons-material/ViewTimelineOutlined";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {Link} from "react-router";
import PrintRemoteActions, {PreviousRunLink} from "@/features/printPlanning/PrintRemoteActions";
import {
  printRunsBatchCancelMutation,
  printRunsCreateMutation,
  printRunsCreateWithGCodeMutation,
  printRunsGetAllOptions,
  printRunsReleaseBedMutation,
  printRunsSetOutcomeMutation,
  printRunsStartMutation,
  printRunsStartRemoteMutation,
  printRunsUpdateAssignmentMutation,
  printRunsUpdateWithGCodeMutation,
  printersCreateMutation,
  printersGetWarehousesOptions,
  printSchedulesGetOptions,
} from "@/api/@tanstack/react-query.gen";
import type {PrintRunDto, PrintRunOutcome, PrintRunStatus} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import BulkBar from "@/components/BulkBar";
import ConfirmDialog from "@/components/ConfirmDialog";
import DataTableContainer from "@/components/DataTableContainer";
import FiltersBar from "@/components/FiltersBar";
import PageGenericHeader from "@/components/PageGenericHeader";
import SearchInput from "@/components/SearchInput";
import SelectionTableCell from "@/components/SelectionTableCell";
import TableRowEmpty from "@/components/TableRowEmpty";
import TableRowLoader from "@/components/TableRowLoader";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintRunTimeline from "@/features/printPlanning/PrintRunTimeline";
import {
  printPlanningConfirm,
  printPlanningConfirmAssigned,
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {usePrintGCodeDownload} from "@/features/printPlanning/usePrintGCodeDownload";
import {useAuth} from "@/hooks/useAuth";
import {useDebouncedLocalState} from "@/hooks/useDebouncedLocalState";
import {useHasPermission, useHasWarehousePermission} from "@/hooks/usePermission";
import {usePaginatedParams} from "@/hooks/usePaginatedParams";
import {useSelectedItems} from "@/hooks/useSelectedItems";
import {useSettledValue} from "@/hooks/useSettledValue";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {extractErrorMessage, resolveErrorMessage} from "@/utils/errorUtils";
import {pluralCount} from "@/utils/pluralUtils";
import {byOperation} from "@/utils/queryKeys";
import {matchesSearchTokens, normalizeSearch, toSearchTokens} from "@/utils/searchUtils";
import PrintRunAssignmentForm from "./PrintRunAssignmentForm";
import PrintInspectionDialog from "@/features/printPlanning/PrintInspectionDialog";

type RunAction = "start" | "startRemote" | "releaseBed" | PrintRunOutcome;
type ActionTarget = {run: PrintRunDto; action: RunAction};

const actionLabels: Record<RunAction, string> = {
  start: "Занять стол для ручного запуска",
  startRemote: "Запустить на принтере",
  releaseBed: "Стол свободен",
  completed: "Завершить печать",
  canceled: "Отменить прогон",
  failed: "Отметить срыв",
};

const outcomeLabels: Record<PrintRunOutcome, string> = {
  completed: "Завершён",
  canceled: "Отменён",
  failed: "Сорван",
};

const statusLabels: Record<PrintRunStatus, string> = {
  assigned: "Назначен",
  printing: "Печатается",
  awaitingRemoval: "Ожидает снятия",
  awaitingCleanup: "Ожидает очистки",
  ...outcomeLabels,
};

function parseId(value: string | null) {
  return value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value)
    ? value.toLowerCase()
    : null;
}

function parseStatus(value: string | null): PrintRunStatus | null {
  return value && Object.hasOwn(statusLabels, value) ? (value as PrintRunStatus) : null;
}

const getRunId = (run: PrintRunDto) => run.id;

function canCancelPendingRun(run: PrintRunDto, now: number) {
  return (
    !run.startedAt &&
    !run.outcome &&
    (!run.autoPlanShiftStartAt ||
      !!run.operatorStartedAt ||
      Date.parse(run.autoPlanShiftStartAt) <= now)
  );
}
const runNoun = {one: "прогон", few: "прогона", many: "прогонов"};

function PrintRunSearch({search, onChange}: {search: string; onChange: (value: string) => void}) {
  const [value, setValue] = useDebouncedLocalState(search, onChange);
  return (
    <SearchInput
      label="Название нарезки"
      value={value}
      onChange={(text) => setValue(text.slice(0, 200))}
    />
  );
}

export default function PrintRunsPage() {
  const [assignment, setAssignment] = useState<{run: PrintRunDto | null} | null>(null);
  const [actionTarget, setActionTarget] = useState<ActionTarget | null>(null);
  const startWarehouseId =
    actionTarget?.action === "start" || actionTarget?.action === "startRemote"
      ? actionTarget.run.warehouseId
      : null;
  const startSchedule = useQuery({
    ...printSchedulesGetOptions({path: {warehouseId: startWarehouseId ?? ""}}),
    enabled: Boolean(startWarehouseId),
    refetchInterval: startWarehouseId ? 3000 : false,
    meta: {suppressGlobalError: true},
  });
  const startBlockedReason = startWarehouseId
    ? startSchedule.isPending
      ? "Проверяем расписание."
      : !startSchedule.isError &&
          (startSchedule.data?.autoPlan?.isPending || startSchedule.data?.autoPlan?.isRunning)
        ? "Запуск будет доступен после пересчёта расписания."
        : undefined
    : undefined;
  const [inspecting, setInspecting] = useState<PrintRunDto | null>(null);
  const [cancelTargets, setCancelTargets] = useState<PrintRunDto[] | null>(null);
  const [cancelResult, setCancelResult] = useState<{
    count: number;
    failures: {id: string; label: string; message: string}[];
  } | null>(null);
  const [runId, setRunId] = useSyncedWithQueryState("runId", parseId, (value) => value);
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    parseId,
    (value) => value,
  );
  const [printerId, setPrinterId] = useSyncedWithQueryState("printerId", parseId, (value) => value);
  const [status, setStatus] = useSyncedWithQueryState("status", parseStatus, (value) => value);
  const [search, setSearch] = useSyncedWithQueryState(
    "search",
    (value) => value?.slice(0, 200) ?? "",
    (value) => value || null,
  );
  const searchTerm = search.trim();
  const pagination = usePaginatedParams(
    {},
    [],
    {
      runId: runId ?? undefined,
      warehouseId: warehouseId ?? undefined,
      printerId: printerId ?? undefined,
      status: status ?? undefined,
      search: searchTerm || undefined,
    },
    [runId, warehouseId, printerId, status, searchTerm],
  );
  const page = runId ? 1 : pagination.page;
  const runs = useQuery({
    ...printRunsGetAllOptions({query: {...pagination.fetchParams, page}}),
    refetchInterval: (query) =>
      status === null ||
      status === "assigned" ||
      query.state.data?.items.some((run) => run.tracksPrinterTelemetry && !run.outcome)
        ? 10000
        : false,
    meta: {suppressGlobalError: true},
  });
  const selection = useSelectedItems(getRunId, runs.data?.items);
  const settledRuns = useSettledValue(runs.data, runs.isFetching);
  const filterCount =
    Number(!!runId) + Number(!!warehouseId) + Number(!!printerId) + Number(!!status);
  const listStats = [
    {
      key: "total",
      label: filterCount || searchTerm ? "Найдено" : "Всего прогонов",
      value: settledRuns?.total ?? 0,
    },
    {key: "assigned", label: "Назначено", value: settledRuns?.meta.assignedCount ?? 0},
    {key: "printing", label: "Печатается", value: settledRuns?.meta.printingCount ?? 0},
    {key: "bed", label: "Ждут освобождения стола", value: settledRuns?.meta.awaitingBedCount ?? 0},
    {
      key: "inspection",
      label: "Ждут проверки деталей",
      value: settledRuns?.meta.awaitingInspectionCount ?? 0,
    },
  ].filter((stat) => stat.key === "total" || stat.value > 0 || (!settledRuns && runs.isFetching));
  const printerLabels = (runs.data?.meta.printers ?? []).map(({id, name, warehouseNames}) => ({
    id,
    name: !warehouseId && warehouseNames.length ? `${name} · ${warehouseNames.join(", ")}` : name,
  }));
  const labelCounts = new Map<string, number>();
  for (const {name} of printerLabels) labelCounts.set(name, (labelCounts.get(name) ?? 0) + 1);
  const printers = printerLabels.map((printer) =>
    (labelCounts.get(printer.name) ?? 0) > 1
      ? {...printer, name: `${printer.name} · ${printer.id.slice(0, 8)}`}
      : printer,
  );
  const knownPrinter = printers.find((printer) => printer.id === printerId);
  const unavailablePrinter =
    !knownPrinter && printerId
      ? {
          id: printerId,
          name: runs.isPending ? "Загрузка принтера…" : "Нет прогонов на принтере",
        }
      : null;
  const warehouseQuery = useQuery(printersGetWarehousesOptions());
  const warehouses = warehouseQuery.data ?? [];
  const knownWarehouse = warehouses.find((warehouse) => warehouse.id === warehouseId);
  const unavailableWarehouse =
    !knownWarehouse && warehouseId
      ? {id: warehouseId, name: warehouseQuery.isPending ? "Загрузка склада…" : "Склад недоступен"}
      : null;
  const canManage = useHasPermission([printPlanningManage, printPlanningManageAssigned]);
  const canManageAll = useHasPermission(printPlanningManage);
  const {user} = useAuth();
  const cancellable = selection.selectedItems.filter(
    (run) =>
      canCancelPendingRun(run, runs.dataUpdatedAt) &&
      (canManageAll || (canManage && user?.assignedWarehouseIds.includes(run.warehouseId))),
  );
  const searchTokens = toSearchTokens(searchTerm);
  const hiddenCount = selection.selectedItems.filter(
    (run) =>
      (runId && run.id !== runId) ||
      (warehouseId && run.warehouseId !== warehouseId) ||
      (printerId && run.printerId !== printerId) ||
      (status && run.status !== status) ||
      !matchesSearchTokens(normalizeSearch(run.plateName), searchTokens),
  ).length;
  const queryClient = useQueryClient();
  const {enqueueSnackbar} = useSnackbar();

  function invalidateRuns(run?: PrintRunDto) {
    if (run) selection.updateSelected(run);
    return Promise.all([
      queryClient.invalidateQueries({queryKey: byOperation("printRunsGetAll")}),
      queryClient.invalidateQueries({
        queryKey: byOperation("printRunsGetById", run ? {path: {id: run.id}} : undefined),
      }),
      queryClient.invalidateQueries({queryKey: byOperation("printSchedulesGet")}),
      queryClient.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")}),
    ]);
  }
  function assignmentSaved(run: PrintRunDto) {
    setAssignment(null);
    void invalidateRuns(run);
  }
  function actionSaved(run: PrintRunDto) {
    setActionTarget(null);
    void invalidateRuns(run);
  }
  const create = useMutation({
    ...printRunsCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (run) => {
      pagination.setPage(1);
      assignmentSaved(run);
    },
  });
  const update = useMutation({
    ...printRunsUpdateAssignmentMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: assignmentSaved,
  });
  const createWithGCode = useMutation({
    ...printRunsCreateWithGCodeMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (run) => {
      pagination.setPage(1);
      assignmentSaved(run);
    },
  });
  const updateWithGCode = useMutation({
    ...printRunsUpdateWithGCodeMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: assignmentSaved,
  });
  const createPrinter = useMutation({
    ...printersCreateMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      void queryClient.invalidateQueries({queryKey: byOperation("printersGetAll")});
    },
  });
  const start = useMutation({
    ...printRunsStartMutation(),
    onSuccess: (run) => {
      actionSaved(run);
      enqueueSnackbar(`Стол занят. Запустите печать на принтере «${run.printerName}».`, {
        variant: "success",
      });
    },
    onError: () => void invalidateRuns(),
  });
  const startRemote = useMutation({
    ...printRunsStartRemoteMutation(),
    onSuccess: (run) => {
      actionSaved(run);
      if (run.remoteStartPending) enqueueSnackbar("Запуск поставлен в очередь", {variant: "info"});
    },
    onError: () => void invalidateRuns(),
  });
  const release = useMutation({...printRunsReleaseBedMutation(), onSuccess: actionSaved});
  const setOutcome = useMutation({
    ...printRunsSetOutcomeMutation(),
    onSuccess: actionSaved,
    onError: () => void invalidateRuns(),
  });
  const batchCancel = useMutation({
    ...printRunsBatchCancelMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async (result) => {
      selection.removeIds(result.transitionedIds);
      setCancelResult({
        count: result.transitionedIds.length,
        failures: result.failedItems.map(({id, error}) => ({
          id,
          label: cancelTargets?.find((run) => run.id === id)?.plateName || "Прогон",
          message: resolveErrorMessage(error),
        })),
      });
      setCancelTargets(null);
      await invalidateRuns();
    },
  });
  const savingAssignment =
    create.isPending ||
    update.isPending ||
    createPrinter.isPending ||
    createWithGCode.isPending ||
    updateWithGCode.isPending;
  const savingAction =
    start.isPending || startRemote.isPending || release.isPending || setOutcome.isPending;

  function confirmAction() {
    if (!actionTarget || startBlockedReason) return;
    const {
      action,
      run: {id, printerId, plateVersionId, gCodeFileId, startedAt},
    } = actionTarget;
    if (action === "start" || action === "startRemote") {
      const body = {
        expectedPrinterId: printerId,
        expectedPlateVersionId: plateVersionId,
        expectedGCodeFileId: gCodeFileId,
      };
      if (action === "start") start.mutate({path: {id}, body});
      else startRemote.mutate({path: {id}, body});
    } else if (action === "releaseBed") release.mutate({path: {id}});
    else {
      setOutcome.mutate({
        path: {id},
        body: {
          outcome: action,
          expectedStartedAt: startedAt,
          requireReview: false,
          requirePending: actionTarget.run.remoteStartPending,
        },
      });
    }
  }

  return (
    <Stack spacing={2}>
      <AppBreadcrumbs path={[{name: "3D-печать", link: "/print-planning"}, {name: "Прогоны"}]} />
      <PageGenericHeader
        title="Прогоны"
        actions={
          canManage && (
            <Button
              variant="outlined"
              startIcon={<AddIcon />}
              onClick={() => setAssignment({run: null})}
            >
              Создать ручной прогон
            </Button>
          )
        }
      >
        <PrintRunSearch search={search} onChange={setSearch} />
      </PageGenericHeader>
      <FiltersBar
        activeCount={filterCount}
        actions={
          runId && (
            <Chip
              label="Отображается конкретный прогон"
              size="small"
              color="primary"
              variant="outlined"
              onDelete={() => setRunId(null)}
            />
          )
        }
        onReset={() => {
          setRunId(null);
          setWarehouseId(null);
          setPrinterId(null);
          setStatus(null);
        }}
      >
        <Autocomplete
          sx={{minWidth: 200}}
          options={unavailableWarehouse ? [unavailableWarehouse, ...warehouses] : warehouses}
          value={knownWarehouse ?? unavailableWarehouse}
          loading={warehouseQuery.isPending}
          getOptionLabel={(warehouse) => warehouse.name}
          getOptionKey={(warehouse) => warehouse.id}
          onChange={(_, selected) => {
            setWarehouseId(selected?.id ?? null);
            setPrinterId(null);
          }}
          renderInput={(params) => (
            <TextField {...params} size="small" label="Склад" placeholder="Все склады" />
          )}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка складов…"
        />
        <Autocomplete
          sx={{minWidth: 200}}
          options={unavailablePrinter ? [unavailablePrinter, ...printers] : printers}
          value={knownPrinter ?? unavailablePrinter}
          loading={runs.isPending}
          getOptionLabel={(printer) => printer.name}
          getOptionKey={(printer) => printer.id}
          isOptionEqualToValue={(option, value) => option.id === value.id}
          onChange={(_, selected) => setPrinterId(selected?.id ?? null)}
          renderInput={(params) => (
            <TextField {...params} size="small" label="Принтер" placeholder="Все принтеры" />
          )}
          noOptionsText="Нет принтеров с прогонами"
          loadingText="Загрузка принтеров…"
        />
        <TextField
          select
          size="small"
          label="Статус"
          value={status ?? ""}
          onChange={(event) => setStatus(parseStatus(event.target.value))}
          sx={{minWidth: 190}}
        >
          <MenuItem value="">Все статусы</MenuItem>
          {Object.entries(statusLabels).map(([value, label]) => (
            <MenuItem key={value} value={value}>
              {label}
            </MenuItem>
          ))}
        </TextField>
      </FiltersBar>
      {!runs.isLoadingError && (
        <BulkBar
          count={selection.selectedItems.length}
          countLabel={{one: "прогон выбран", few: "прогона выбрано", many: "прогонов выбрано"}}
          hiddenCount={hiddenCount}
          onClear={selection.clear}
          info={listStats}
          infoLoading={runs.isFetching}
          actions={
            cancellable.length
              ? [
                  {
                    key: "cancel",
                    label: "Отменить прогоны",
                    count: cancellable.length,
                    icon: <BlockIcon />,
                    danger: true,
                    pending: batchCancel.isPending,
                    disabled: batchCancel.isPending,
                    onClick: () => {
                      batchCancel.reset();
                      setCancelResult(null);
                      setCancelTargets(cancellable);
                    },
                  },
                ]
              : []
          }
        />
      )}
      {cancelResult && (
        <Alert
          severity={cancelResult.failures.length ? "warning" : "success"}
          onClose={() => setCancelResult(null)}
        >
          Отменено {pluralCount(cancelResult.count, runNoun)}.
          {cancelResult.failures.map(({id, label, message}) => (
            <Typography key={id} component="div" variant="body2">
              {label} · {id.slice(0, 8)} — {message}
            </Typography>
          ))}
        </Alert>
      )}
      {runs.isLoadingError ? (
        <Alert severity="error">Не удалось загрузить список</Alert>
      ) : (
        <DataTableContainer
          isFetching={runs.isFetching}
          count={runs.data?.total ?? 0}
          page={page}
          onPageChange={pagination.setPage}
          rowsPerPage={pagination.pageSize}
          onRowsPerPageChange={pagination.setPageSize}
        >
          <Table size="small">
            <TableHead>
              <TableRow>
                {canManage && (
                  <SelectionTableCell
                    checked={selection.allPageSelected}
                    indeterminate={selection.somePageSelected && !selection.allPageSelected}
                    onCheck={selection.toggleAll}
                    checkboxLabel="Выделить прогоны на странице"
                  />
                )}
                <TableCell>Прогон</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {runs.isPending ? (
                <TableRowLoader colSpan={canManage ? 2 : 1} />
              ) : runs.data?.items.length ? (
                runs.data.items.map((run) => (
                  <TableRow key={run.id} selected={selection.isSelected(run.id)}>
                    {canManage && (
                      <SelectionTableCell
                        checked={selection.isSelected(run.id)}
                        onCheck={(extendRange) => selection.toggle(run, extendRange)}
                        checkboxLabel={`Выделить прогон ${printRunLabel(run)} · ${run.printerName}`}
                      />
                    )}
                    <TableCell sx={{py: 2}}>
                      <RunRow
                        run={run}
                        canCancelPending={canCancelPendingRun(run, runs.dataUpdatedAt)}
                        onEdit={() => setAssignment({run})}
                        onAction={(action) => {
                          start.reset();
                          startRemote.reset();
                          setActionTarget({run, action});
                        }}
                        onInspect={() => setInspecting(run)}
                      />
                    </TableCell>
                  </TableRow>
                ))
              ) : (
                <TableRowEmpty
                  colSpan={canManage ? 2 : 1}
                  message={
                    runId
                      ? "Прогон не найден"
                      : filterCount || searchTerm
                        ? "Прогоны не найдены"
                        : "Прогонов пока нет"
                  }
                />
              )}
            </TableBody>
          </Table>
        </DataTableContainer>
      )}
      <ConfirmDialog
        open={cancelTargets !== null}
        title="Отменить выбранные прогоны?"
        confirmText="Отменить прогоны"
        confirmColor="error"
        onClose={() => setCancelTargets(null)}
        onConfirm={() => {
          if (cancelTargets) batchCancel.mutate({body: {ids: cancelTargets.map(getRunId)}});
        }}
        isPending={batchCancel.isPending}
      >
        <Typography variant="body2">
          Будет отменено {pluralCount(cancelTargets?.length ?? 0, runNoun)}.
        </Typography>
        {batchCancel.error && (
          <Alert severity="error">{extractErrorMessage(batchCancel.error)}</Alert>
        )}
      </ConfirmDialog>
      <PrintFormDialog
        target={assignment}
        title={assignment?.run ? "Редактировать ручной прогон" : "Создать ручной прогон"}
        busy={savingAssignment}
        onClose={() => setAssignment(null)}
      >
        {({run}) => (
          <PrintRunAssignmentForm
            run={run}
            selectedWarehouseId={warehouseId}
            busy={savingAssignment}
            onClose={() => setAssignment(null)}
            onCreatePrinter={(warehouseId, name, onSuccess, onError) =>
              createPrinter.mutate(
                {
                  query: {reuseByName: true},
                  body: {warehouseId, name, type: "unmanaged", isActive: true},
                },
                {onSuccess, onError},
              )
            }
            onSave={({warehouseId, ...body}, file, onError) => {
              if (file) {
                const upload = {
                  PrinterId: body.printerId,
                  DurationMinutes: body.durationMinutes ?? undefined,
                  ManualPriority: body.manualPriority ?? undefined,
                  File: file,
                };
                if (!run) createWithGCode.mutate({query: {warehouseId}, body: upload}, {onError});
                else updateWithGCode.mutate({path: {id: run.id}, body: upload}, {onError});
              } else if (!run) {
                create.mutate({body: {warehouseId, ...body}}, {onError});
              } else {
                update.mutate({path: {id: run.id}, body}, {onError});
              }
            }}
          />
        )}
      </PrintFormDialog>
      <ConfirmDialog
        open={actionTarget !== null}
        title={actionTarget ? `${actionLabels[actionTarget.action]}?` : ""}
        confirmText={actionTarget ? actionLabels[actionTarget.action] : undefined}
        confirmColor={
          actionTarget?.action === "canceled" || actionTarget?.action === "failed"
            ? "error"
            : "primary"
        }
        onClose={() => setActionTarget(null)}
        onConfirm={confirmAction}
        isPending={savingAction}
        confirmDisabled={Boolean(startBlockedReason)}
      >
        {startBlockedReason && <Alert severity="info">{startBlockedReason}</Alert>}
        {actionTarget && <RunActionMessage {...actionTarget} />}
        {actionTarget &&
          (actionTarget.action === "start" || actionTarget.action === "startRemote") && (
            <PreviousRunLink
              error={actionTarget.action === "start" ? start.error : startRemote.error}
              warehouseId={actionTarget.run.warehouseId}
              onClose={() => setActionTarget(null)}
            />
          )}
      </ConfirmDialog>
      <PrintInspectionDialog
        run={inspecting}
        onClose={() => setInspecting(null)}
        onInspected={(run) => {
          setInspecting(null);
          void invalidateRuns(run);
        }}
      />
    </Stack>
  );
}

function RunActionMessage({run, action}: ActionTarget) {
  if (action === "start" || action === "startRemote")
    return (
      <Stack spacing={1}>
        <Typography>
          {run.printerName} · {printRunLabel(run)}
        </Typography>
        <Typography>Проверьте свободный стол и материал перед запуском.</Typography>
        {action === "start" && (
          <Typography>
            Дождитесь подтверждения, что WMS заняла стол, затем запустите печать на принтере.
          </Typography>
        )}
      </Stack>
    );
  if (action === "releaseBed")
    return <>Подтвердите, что стол принтера «{run.printerName}» физически свободен.</>;
  if (run.remoteStartPending)
    return <>Прогон будет отменён, если WMS ещё не отправила команду запуска.</>;
  if (run.startedAt)
    return <>Сверьте исход на принтере. Стол останется занят до подтверждения освобождения.</>;
  return <>Запланированный прогон будет отменён.</>;
}

function RunRow({
  run,
  canCancelPending,
  onEdit,
  onAction,
  onInspect,
}: {
  run: PrintRunDto;
  canCancelPending: boolean;
  onEdit: () => void;
  onAction: (action: RunAction) => void;
  onInspect: () => void;
}) {
  const [menuAnchor, setMenuAnchor] = useState<HTMLElement | null>(null);
  const menuId = useId();
  const {download, canDownload} = usePrintGCodeDownload({
    versionId: run.plateVersionId,
    runId: run.gCodeFileId ? run.id : undefined,
    fileName: run.fileName,
  });
  const scheduleLink = {
    to: `/print-planning/schedule?warehouseId=${run.warehouseId}&runId=${run.id}`,
    state: {scrollToRun: true},
  };
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    run.warehouseId,
  );
  const canConfirm = useHasWarehousePermission(
    printPlanningConfirm,
    printPlanningConfirmAssigned,
    run.warehouseId,
  );
  const isPending = !run.startedAt && !run.outcome;
  const isPrinting = !!run.startedAt && !run.outcome;
  const awaitsRelease = !!run.startedAt && !!run.outcome && !run.bedReleasedAt;
  const actions: RunAction[] = run.remoteStartPending
    ? ["canceled"]
    : isPending
      ? run.canStartRemotely
        ? ["startRemote", "start"]
        : ["start"]
      : isPrinting
        ? ["completed", "failed", "canceled"]
        : awaitsRelease
          ? ["releaseBed"]
          : [];
  if (canCancelPending) actions.push("canceled");

  const canInspect = canConfirm && run.bedReleasedAt && !run.inspectedAt;
  const canEditAssignment = canEdit && isPending && !run.autoPlanShiftStartAt;
  const hasMenuActions =
    canDownload || canInspect || canEditAssignment || (canEdit && actions.length > 0);

  return (
    <Stack
      direction={{xs: "column", lg: "row"}}
      sx={{alignItems: {lg: "center"}, justifyContent: "space-between"}}
      spacing={1}
    >
      <Stack spacing={0.5} sx={{overflowWrap: "anywhere"}}>
        <Stack direction="row" useFlexGap sx={{flexWrap: "wrap", alignItems: "center"}} spacing={1}>
          <Typography sx={{fontWeight: 600}}>{printRunLabel(run)}</Typography>
          <Chip
            size="small"
            variant="outlined"
            label={
              run.remotePrinterError
                ? "Ошибка принтера · требуется сверка"
                : run.remoteNeedsReview
                  ? "Требуется сверка"
                  : run.remoteStartPending && run.remoteStartError
                    ? "Запуск требует внимания"
                    : run.remoteStartDeferred
                      ? "Ожидается связь"
                      : run.remoteStartUnconfirmed
                        ? run.remoteStartPending
                          ? "Подготовка к запуску"
                          : "Проверяем запуск"
                        : isPrinting && run.tracksPrinterTelemetry && !run.observedPrintingAt
                          ? "Подготовка"
                          : statusLabels[run.status]
            }
            color={
              run.remotePrinterError
                ? "error"
                : awaitsRelease
                  ? "warning"
                  : isPrinting
                    ? "info"
                    : "default"
            }
          />
          {awaitsRelease && run.outcome && (
            <Typography variant="caption" color="text.secondary">
              {outcomeLabels[run.outcome]}
            </Typography>
          )}
        </Stack>
        {run.remoteStartError && (
          <Typography variant="body2" color="error">
            {resolveErrorMessage(run.remoteStartError)}
          </Typography>
        )}
        <PrintRemoteActions run={run} />
        <Typography variant="body2" color="text.secondary">
          {run.printerName} · {printerTypeLabels[run.printerType]} · {run.warehouseName} ·{" "}
          {run.durationMinutes} мин
          {isPending &&
            !run.autoPlanShiftStartAt &&
            (run.manualPriority === "beforeDemands"
              ? " · до потребностей"
              : " · после потребностей")}
        </Typography>
        {run.expectedOutputs.length > 0 && (
          <Typography variant="body2">
            {run.expectedOutputs.map((part) => `${part.partName} × ${part.quantity}`).join(", ")}
          </Typography>
        )}
        {run.inspectedAt && run.actualOutputs.length > 0 && (
          <Typography variant="body2">
            Факт:{" "}
            {run.actualOutputs
              .map(
                (part) => `${part.partName} · годных ${part.goodCount}, брак ${part.rejectedCount}`,
              )
              .join("; ")}
          </Typography>
        )}
        <Box component="details">
          <Typography
            component="summary"
            variant="body2"
            sx={{cursor: "pointer", width: "fit-content"}}
          >
            События прогона
          </Typography>
          <Box sx={{pt: 1}}>
            <PrintRunTimeline run={run} />
          </Box>
        </Box>
      </Stack>
      <Stack direction="row" sx={{flexWrap: "wrap", alignItems: "center"}} useFlexGap spacing={0.5}>
        {hasMenuActions && (
          <Button
            size="small"
            variant="outlined"
            endIcon={<ExpandMoreIcon />}
            id={`${menuId}-button`}
            aria-haspopup="menu"
            aria-expanded={!!menuAnchor}
            aria-controls={menuAnchor ? menuId : undefined}
            onClick={(event) => setMenuAnchor(event.currentTarget)}
          >
            Действия
          </Button>
        )}
        <Tooltip title="К принтеру">
          <IconButton
            size="small"
            color="primary"
            component={Link}
            to={`/print-planning/printers?printerId=${run.printerId}`}
          >
            <SvgIcon fontSize="small">
              <path d={mdiPrinter3d} />
            </SvgIcon>
          </IconButton>
        </Tooltip>
        <Tooltip
          title={
            canEdit && run.remotePrinterError
              ? "К сверке в расписании"
              : "Показать прогон в расписании"
          }
        >
          <IconButton size="small" color="primary" component={Link} {...scheduleLink}>
            <ViewTimelineOutlinedIcon fontSize="small" />
          </IconButton>
        </Tooltip>
        <Menu
          anchorEl={menuAnchor}
          open={hasMenuActions && !!menuAnchor}
          onClose={() => setMenuAnchor(null)}
          slotProps={{list: {id: menuId, "aria-labelledby": `${menuId}-button`}}}
        >
          {canDownload && (
            <MenuItem
              disabled={download.isPending}
              onClick={() => {
                setMenuAnchor(null);
                download.mutate();
              }}
            >
              Скачать G-code
            </MenuItem>
          )}
          {canInspect && (
            <MenuItem
              onClick={() => {
                setMenuAnchor(null);
                onInspect();
              }}
            >
              Проверить детали
            </MenuItem>
          )}
          {canEditAssignment && (
            <MenuItem
              onClick={() => {
                setMenuAnchor(null);
                onEdit();
              }}
            >
              Редактировать прогон
            </MenuItem>
          )}
          {canEdit &&
            actions.map((action) => (
              <MenuItem
                key={action}
                onClick={() => {
                  setMenuAnchor(null);
                  onAction(action);
                }}
              >
                {actionLabels[action]}
              </MenuItem>
            ))}
        </Menu>
      </Stack>
    </Stack>
  );
}
