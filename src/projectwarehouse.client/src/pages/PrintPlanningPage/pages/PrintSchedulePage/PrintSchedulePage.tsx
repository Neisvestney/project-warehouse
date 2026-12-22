import {useEffect, useRef, useState} from "react";
import {createPortal} from "react-dom";
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Checkbox,
  CircularProgress,
  FormControlLabel,
  IconButton,
  Stack,
  TextField,
  Tooltip,
  Typography,
  useMediaQuery,
} from "@mui/material";
import FullscreenIcon from "@mui/icons-material/Fullscreen";
import SettingsIcon from "@mui/icons-material/Settings";
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query";
import {useSnackbar} from "notistack";
import {useLocation, useNavigate, useNavigationType} from "react-router";
import {
  printRunsConfirmNotStartedMutation,
  printRunsReleaseBedMutation,
  printRunsSetOutcomeMutation,
  printRunsStartMutation,
  printRunsStartRemoteMutation,
  printSchedulesAcceptMutation,
  printSchedulesGetOptions,
  printSchedulesPreviewMutation,
  printersGetWarehousesOptions,
} from "@/api/@tanstack/react-query.gen";
import type {
  MovePrintScheduleRunRequest,
  PrintOperatorTask,
  PrintRunDto,
  PrintSchedulePreview,
  PrintScheduleRun,
  WarehousePrintSettings,
} from "@/api/types.gen";
import AppBreadcrumbs from "@/components/AppBreadcrumbs";
import PageGenericHeader from "@/components/PageGenericHeader";
import PrintInspectionDialog from "@/features/printPlanning/PrintInspectionDialog";
import {
  printPlanningManage,
  printPlanningManageAssigned,
} from "@/features/printPlanning/permissions";
import {useEntityWatch} from "@/hooks/useEntityWatch";
import {useHasWarehousePermission} from "@/hooks/usePermission";
import {useRealtimeEvent} from "@/hooks/useRealtimeEvent";
import {useSyncedWithQueryState} from "@/hooks/useSyncedWithQueryState";
import {extractErrorMessage} from "@/utils/errorUtils";
import {byOperation} from "@/utils/queryKeys";
import PrintShiftHeader from "./PrintShiftHeader";
import PrintOperatorTasks from "./PrintOperatorTasks";
import PrintRemoteStarts from "./PrintRemoteStarts";
import PrintScheduleDetails, {PrintScheduleImpacts} from "./PrintScheduleDetails";
import {PrintMoveDialog, PrintTaskDialog} from "./PrintScheduleDialogs";
import PrintScheduleSettingsDialog from "./PrintScheduleSettingsDialog";
import PrintTimeline from "./PrintTimeline";

type Proposed = {value: PrintSchedulePreview; move: MovePrintScheduleRunRequest};
type CurrentAction = {task: PrintOperatorTask; run: PrintRunDto};

export default function PrintSchedulePage() {
  const [warehouseId, setWarehouseId] = useSyncedWithQueryState(
    "warehouseId",
    (value) =>
      value && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value) ? value.toLowerCase() : null,
    (value) => value,
  );
  const [selectedId, setSelectedId] = useSyncedWithQueryState(
    "runId",
    (value) => value,
    (value) => value,
  );
  const [selectedPrinterId, setSelectedPrinterId] = useSyncedWithQueryState(
    "printerId",
    (value) => value,
    (value) => value,
  );
  const {key, state} = useLocation();
  const navigationType = useNavigationType();
  const scrollKey = navigationType === "PUSH" && state?.scrollToRun === true ? key : null;
  const warehouses = useQuery({
    ...printersGetWarehousesOptions(),
    meta: {suppressGlobalError: true},
  });
  const options = warehouses.data ?? [];
  const selected = warehouseId ? options.find((option) => option.id === warehouseId) : options[0];
  const [fullscreenError, setFullscreenError] = useState(false);
  const [scheduleActions, setScheduleActions] = useState<HTMLDivElement | null>(null);

  async function toggleFullscreen() {
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await document.documentElement.requestFullscreen();
      setFullscreenError(false);
    } catch {
      setFullscreenError(true);
    }
  }

  return (
    <Stack
      spacing={2}
      sx={(theme) => ({
        width: "100%",
        ":fullscreen &": {
          position: "fixed",
          inset: 0,
          zIndex: theme.zIndex.appBar + 1,
          overflow: "auto",
          bgcolor: "background.default",
          p: {xs: 1.5, md: 3},
        },
      })}
    >
      <AppBreadcrumbs path={[{name: "3D-печать", link: "/print-planning"}, {name: "Расписание"}]} />
      <PageGenericHeader
        title="Расписание 3D-печати"
        actions={
          <>
            <Stack
              ref={setScheduleActions}
              direction="row"
              sx={{alignItems: "center", flexWrap: "wrap", gap: 1, "&:empty": {display: "none"}}}
            />
            {document.fullscreenEnabled && (
              <Tooltip title="Полноэкранный режим">
                <IconButton
                  aria-label="Полноэкранный режим"
                  size="small"
                  onClick={toggleFullscreen}
                >
                  <FullscreenIcon />
                </IconButton>
              </Tooltip>
            )}
          </>
        }
      >
        <Autocomplete
          options={options}
          value={selected ?? null}
          loading={warehouses.isPending}
          getOptionLabel={(option) => option.name}
          getOptionKey={(option) => option.id}
          onChange={(_, option) => {
            setWarehouseId(option?.id ?? null);
            setSelectedId(null);
            setSelectedPrinterId(null);
          }}
          noOptionsText="Нет доступных складов"
          loadingText="Загрузка…"
          renderInput={(params) => <TextField {...params} size="small" label="Склад" />}
        />
      </PageGenericHeader>
      {fullscreenError && (
        <Alert severity="info" onClose={() => setFullscreenError(false)}>
          Полноэкранный режим недоступен
        </Alert>
      )}
      {warehouses.isError && <Alert severity="error">Не удалось загрузить список складов</Alert>}
      {!warehouses.isPending && !warehouses.isError && !selected && (
        <Alert severity="info">
          {options.length ? "Выберите доступный склад" : "Нет доступных складов"}
        </Alert>
      )}
      {selected && (
        <WarehouseSchedule
          key={selected.id}
          warehouseId={selected.id}
          selectedId={selectedId}
          setSelectedId={(id) => {
            setSelectedId(id);
            setSelectedPrinterId(null);
          }}
          selectedPrinterId={selectedId ? null : selectedPrinterId}
          setSelectedPrinterId={(id) => {
            setSelectedPrinterId(id);
            setSelectedId(null);
          }}
          scrollKey={scrollKey}
          scheduleActions={scheduleActions}
        />
      )}
    </Stack>
  );
}

function WarehouseSchedule({
  warehouseId,
  selectedId,
  setSelectedId,
  selectedPrinterId,
  setSelectedPrinterId,
  scrollKey,
  scheduleActions,
}: {
  warehouseId: string;
  selectedId: string | null;
  setSelectedId: (id: string) => void;
  selectedPrinterId: string | null;
  setSelectedPrinterId: (id: string) => void;
  scrollKey: string | null;
  scheduleActions: HTMLDivElement | null;
}) {
  const client = useQueryClient();
  const {enqueueSnackbar} = useSnackbar();
  const isPhone = useMediaQuery((theme) => theme.breakpoints.down("sm"));
  const canEdit = useHasWarehousePermission(
    printPlanningManage,
    printPlanningManageAssigned,
    warehouseId,
  );
  const path = {warehouseId};
  const {search} = useLocation();
  const navigate = useNavigate();
  function refreshSchedule() {
    return client.invalidateQueries({queryKey: byOperation("printSchedulesGet", {path})});
  }

  const schedule = useQuery({
    ...printSchedulesGetOptions({path}),
    refetchInterval: ({state}) =>
      state.data?.autoPlan?.isPending || state.data?.autoPlan?.isRunning ? 3000 : 20000,
    meta: {suppressGlobalError: true},
  });
  useEntityWatch("warehouse", warehouseId, refreshSchedule);
  useRealtimeEvent("entityChanged", (_event, payload) => {
    if (payload.entityType === "warehouse" && payload.entityId === warehouseId) refreshSchedule();
  });
  const [moving, setMoving] = useState<PrintScheduleRun | null>(null);
  const [settings, setSettings] = useState<WarehousePrintSettings | null>(null);
  const [proposal, setProposal] = useState<Proposed | null>(null);
  const [showProposal, setShowProposal] = useState(true);
  const [action, setAction] = useState<CurrentAction | null>(null);
  const [inspecting, setInspecting] = useState<{run: PrintRunDto; manual: boolean} | null>(null);
  const scrolledKey = useRef<string | null>(null);
  useEffect(() => {
    if (!selectedId || !scrollKey || scrolledKey.current === scrollKey || !schedule.data) return;
    const target =
      document.getElementById(`print-timeline-run-${selectedId}`) ??
      document.getElementById(`print-schedule-details-${selectedId}`);
    if (!target) return;
    scrolledKey.current = scrollKey;
    target.scrollIntoView({block: "center", inline: "center"});
  }, [schedule.data, scrollKey, selectedId]);
  const preview = useMutation({
    ...printSchedulesPreviewMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (value, {body}) => {
      if (!body.move) return;
      setMoving(null);
      setShowProposal(true);
      setProposal({value, move: body.move});
    },
  });
  const accept = useMutation({
    ...printSchedulesAcceptMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      setProposal(null);
      invalidateSchedules();
    },
  });
  const onMutationSuccess = () => {
    setAction(null);
    setInspecting(null);
    invalidateSchedules();
  };
  const start = useMutation({
    ...printRunsStartMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (run) => {
      onMutationSuccess();
      enqueueSnackbar(`Стол занят. Запустите печать на принтере «${run.printerName}».`, {
        variant: "success",
      });
    },
    onError: invalidateSchedules,
  });
  const startRemote = useMutation({
    ...printRunsStartRemoteMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: (run) => {
      onMutationSuccess();
      setSelectedId(run.id);
      if (run.remoteStartPending) enqueueSnackbar("Запуск поставлен в очередь", {variant: "info"});
    },
    onError: invalidateSchedules,
  });
  const outcome = useMutation({
    ...printRunsSetOutcomeMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: onMutationSuccess,
    onError: invalidateSchedules,
  });
  const notStarted = useMutation({
    ...printRunsConfirmNotStartedMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: () => {
      onMutationSuccess();
      setProposal(null);
      enqueueSnackbar("Прогон возвращён в очередь", {variant: "success"});
    },
    onError: invalidateSchedules,
  });
  const release = useMutation({
    ...printRunsReleaseBedMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: onMutationSuccess,
  });

  function invalidateSchedules() {
    const refresh = refreshSchedule();
    void client.invalidateQueries({queryKey: byOperation("printSchedulesGetShift", {path})});
    void client.invalidateQueries({queryKey: byOperation("printRunsGetAll")});
    void client.invalidateQueries({queryKey: byOperation("printRunsGetById")});
    void client.invalidateQueries({queryKey: byOperation("printDemandsGetPlan")});
    return refresh;
  }

  function buildPreview(move: MovePrintScheduleRunRequest) {
    accept.reset();
    preview.mutate({path, body: {move}});
  }

  if (schedule.isPending)
    return (
      <Box sx={{py: 2}}>
        <CircularProgress size={26} />
      </Box>
    );
  if (!schedule.data) return <Alert severity="error">Не удалось загрузить расписание</Alert>;
  const actual = schedule.data;
  const startsPaused =
    !schedule.isRefetchError && Boolean(actual.autoPlan?.isPending || actual.autoPlan?.isRunning);
  const liveStartTask =
    action?.task.kind === "start"
      ? actual.tasks.find(({id, kind}) => id === action.run.id && kind === "start")
      : undefined;
  const startBlockedReason =
    action?.task.kind === "start"
      ? startsPaused
        ? "Запуск будет доступен после пересчёта расписания."
        : !liveStartTask?.isReady ||
            !liveStartTask.canAct ||
            actual.runs.find(({run}) => run.id === action.run.id)?.run.printerId !==
              action.run.printerId
          ? "Расположение прогона или время запуска изменилось. Проверьте задачи оператора."
          : undefined
      : undefined;
  const board = proposal && showProposal ? proposal.value.schedule : actual;
  const selected = board.runs.find((row) => row.run.id === selectedId);
  const selectedPrinter = board.printers.find((printer) => printer.id === selectedPrinterId);
  const actionError =
    start.error ?? startRemote.error ?? outcome.error ?? release.error ?? notStarted.error;
  const actionPending =
    start.isPending ||
    startRemote.isPending ||
    outcome.isPending ||
    release.isPending ||
    notStarted.isPending;

  const timeline = (
    <Box key="timeline" sx={{gridColumn: "1 / -1"}}>
      <PrintTimeline
        board={board}
        selected={selectedId}
        selectedPrinterId={selectedPrinterId}
        onSelect={setSelectedId}
        onSelectPrinter={setSelectedPrinterId}
      />
    </Box>
  );
  const details = (
    <PrintScheduleDetails
      key="details"
      board={board}
      warehouseId={warehouseId}
      selected={selected}
      selectedPrinter={selectedPrinter}
      onMove={
        canEdit &&
        !proposal &&
        selected &&
        !selected.run.startedAt &&
        !selected.run.outcome &&
        (selected.isPinned || selected.compatiblePrinterIds.length > 0)
          ? () => {
              preview.reset();
              setMoving(selected);
            }
          : null
      }
    />
  );
  const operatorTasks = (
    <PrintOperatorTasks
      key={`operatorTasks:${warehouseId}`}
      warehouseId={warehouseId}
      canEdit={canEdit}
      board={actual}
      startsPaused={startsPaused}
      onRefresh={invalidateSchedules}
      onAction={(task, manual = false) => {
        if (task.kind === "start" && startsPaused) return;
        const row = actual.runs.find((row) => row.run.id === task.id);
        if (!row) return;
        if (task.kind === "inspect") setInspecting({run: row.run, manual});
        else {
          start.reset();
          startRemote.reset();
          outcome.reset();
          release.reset();
          notStarted.reset();
          setAction({task, run: row.run});
        }
      }}
    />
  );

  return (
    <>
      {schedule.isRefetchError && <Alert severity="warning">Не удалось обновить расписание</Alert>}
      <PrintRemoteStarts
        board={actual}
        updatedAt={schedule.dataUpdatedAt}
        onSelect={(id) => {
          setShowProposal(false);
          const params = new URLSearchParams(search);
          params.delete("printerId");
          params.set("runId", id);
          void navigate({search: params.toString()}, {state: {scrollToRun: true}});
        }}
      />
      {selectedId && !selected && <Alert severity="info">Прогон отсутствует в расписании</Alert>}
      {!actual.isWorkScheduleConfigured && (
        <Alert severity="info">Задайте рабочий график склада для подбора слотов</Alert>
      )}
      {actual.isWorkScheduleConfigured &&
        !actual.workPeriods.some(({end}) => Date.parse(end) > Date.parse(actual.asOf)) && (
          <Alert severity="info">
            На ближайшие дни нет рабочих окон для обслуживания принтеров
          </Alert>
        )}
      {actual.printers.length === 0 && (
        <Alert severity="info">На складе нет принтеров для расписания</Alert>
      )}
      {scheduleActions &&
        canEdit &&
        createPortal(
          <Button
            variant="outlined"
            size="small"
            startIcon={<SettingsIcon />}
            onClick={() => setSettings(actual.settings)}
          >
            Настройки 3D-печати склада
          </Button>,
          scheduleActions,
        )}
      <PrintShiftHeader
        key={warehouseId}
        warehouseId={warehouseId}
        canEdit={canEdit}
        board={actual}
        onSaved={(replan) => {
          setProposal(null);
          enqueueSnackbar(replan ? "Смена перепланирована" : "Настройки смены сохранены", {
            variant: "success",
          });
          invalidateSchedules();
        }}
      />
      {preview.error && !moving && (
        <Alert severity="error">{extractErrorMessage(preview.error)}</Alert>
      )}
      {proposal && (
        <Stack spacing={1.5} sx={{p: 2, border: 1, borderColor: "primary.main", borderRadius: 2}}>
          <Stack direction="row" sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}>
            <Typography variant="h6" sx={{mr: "auto"}}>
              {proposal.move.isPinned
                ? "Последствия закрепления"
                : "Последствия снятия закрепления"}
            </Typography>
            <FormControlLabel
              label="Показать изменения на шкале"
              control={
                <Checkbox
                  checked={showProposal}
                  onChange={(_, checked) => setShowProposal(checked)}
                />
              }
            />
            <Button disabled={accept.isPending} onClick={() => setProposal(null)}>
              Закрыть
            </Button>
            <Button
              variant="contained"
              disabled={accept.isPending || accept.isError}
              onClick={() =>
                accept.mutate({
                  path,
                  body: {
                    token: proposal.value.token,
                    asOf: proposal.value.schedule.asOf,
                    move: proposal.move,
                  },
                })
              }
            >
              {proposal.move.isPinned ? "Закрепить" : "Снять закрепление"}
            </Button>
          </Stack>
          {accept.error && <Alert severity="warning">{extractErrorMessage(accept.error)}</Alert>}
          <PrintScheduleImpacts preview={proposal.value} />
        </Stack>
      )}
      <Box
        sx={{
          display: "grid",
          gap: 2,
          gridTemplateColumns: {xs: "minmax(0, 1fr)", lg: "repeat(2, minmax(0, 1fr))"},
        }}
      >
        {isPhone ? [operatorTasks, timeline, details] : [timeline, details, operatorTasks]}
      </Box>
      <PrintMoveDialog
        target={moving}
        board={actual}
        busy={preview.isPending}
        error={preview.error ? extractErrorMessage(preview.error) : undefined}
        onClose={() => {
          preview.reset();
          setMoving(null);
        }}
        onPreview={buildPreview}
      />
      <PrintScheduleSettingsDialog
        warehouseId={warehouseId}
        settings={settings}
        onClose={() => setSettings(null)}
        onSaved={() => {
          setSettings(null);
          setProposal(null);
          invalidateSchedules();
        }}
      />
      <PrintTaskDialog
        action={action && liveStartTask ? {...action, task: liveStartTask} : action}
        busy={actionPending}
        startBlockedReason={startBlockedReason}
        onClose={() => setAction(null)}
        error={actionError ? extractErrorMessage(actionError) : undefined}
        onNotStarted={(run) => {
          if (!run.startedAt) return;
          outcome.reset();
          notStarted.mutate({path: {id: run.id}, body: {expectedStartedAt: run.startedAt}});
        }}
        onConfirm={({task, run}, value, remote) => {
          const path = {id: run.id};
          if (task.kind === "start") {
            if (startBlockedReason) return;
            const body = {
              expectedPrinterId: run.printerId,
              expectedPlateVersionId: run.plateVersionId,
              expectedGCodeFileId: run.gCodeFileId,
            };
            if (remote) startRemote.mutate({path, body});
            else start.mutate({path, body});
          } else if (task.kind === "releaseBed") release.mutate({path});
          else {
            notStarted.reset();
            outcome.mutate({
              path,
              body: {
                outcome: value,
                expectedStartedAt: run.startedAt,
                requireReview: task.kind === "reconcileRun",
              },
            });
          }
        }}
      />
      <PrintInspectionDialog
        run={inspecting?.run ?? null}
        manual={inspecting?.manual}
        onClose={() => setInspecting(null)}
        onInspected={onMutationSuccess}
      />
    </>
  );
}
