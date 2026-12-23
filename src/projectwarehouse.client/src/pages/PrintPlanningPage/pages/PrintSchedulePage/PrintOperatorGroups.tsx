import MoreVertIcon from "@mui/icons-material/MoreVert";
import {
  Alert,
  Button,
  Checkbox,
  FormControlLabel,
  IconButton,
  Menu,
  MenuItem,
  Stack,
  Typography,
} from "@mui/material";
import {useMutation} from "@tanstack/react-query";
import {useState} from "react";
import {
  printRunsConfirmGroupMutation,
  printRunsStartGroupMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintOperatorTask, PrintScheduleBoard, StartPrintRunRequest} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {extractErrorMessage} from "@/utils/errorUtils";
import {scheduleDateTime} from "./scheduleTime";

type Operation = "confirm" | "start";

type Candidate = {
  runId: string;
  printerName: string;
  plateName: string;
  request: StartPrintRunRequest;
  outsideHours: boolean;
  acceptsParts: boolean;
  releasesBed: boolean;
  managed: boolean;
};

type Batch = {
  operation: Operation;
  groupId: string;
  candidates: Candidate[];
};

type Result = {runId: string; error: string | null};

type Props = {
  board: PrintScheduleBoard;
  warehouseId: string;
  startsPaused: boolean;
  onRefresh: () => Promise<unknown>;
  onAction: (task: PrintOperatorTask, manual?: boolean) => void;
};

export default function PrintOperatorGroups({
  board,
  warehouseId,
  startsPaused,
  onRefresh,
  onAction,
}: Props) {
  const [batch, setBatch] = useState<Batch | null>(null);
  const [shownBatch, releaseBatch] = useRetainedValue(batch);
  const [results, setResults] = useState<Result[]>([]);
  const [requestError, setRequestError] = useState<string | null>(null);
  const [readyRunIds, setReadyRunIds] = useState<string[]>([]);
  const confirm = useMutation({
    ...printRunsConfirmGroupMutation(),
    meta: {suppressGlobalError: true},
  });
  const start = useMutation({...printRunsStartGroupMutation(), meta: {suppressGlobalError: true}});
  const [submitting, setSubmitting] = useState(false);
  const groups = new Map<string, PrintOperatorTask[]>();
  const format = scheduleDateTime(board.timeZoneId);
  const runs = new Map(board.runs.map(({run}) => [run.id, run]));
  for (const task of board.tasks) {
    if (!task.groupId) continue;
    const tasks = groups.get(task.groupId) ?? [];
    tasks.push(task);
    groups.set(task.groupId, tasks);
  }
  const activeGroups = [...groups].filter(([, tasks]) =>
    tasks.some((task) => task.isReady || runs.get(task.id)?.startedAt),
  );

  function getCandidates(tasks: PrintOperatorTask[], operation: Operation): Candidate[] {
    const candidates = new Map<string, Candidate>();
    for (const task of tasks) {
      const eligible =
        operation === "start" ? !startsPaused && task.canGroupStart : task.canGroupConfirm;
      const run = runs.get(task.id);
      if (!eligible || !run) continue;
      const next = tasks.find(
        (item) => item.kind === "start" && runs.get(item.id)?.printerId === run.printerId,
      );
      candidates.set(run.id, {
        runId: run.id,
        printerName: run.printerName,
        plateName: run.plateName,
        outsideHours: task.isOutsideWarehouseHours,
        acceptsParts: run.plateVersionId !== null,
        releasesBed: run.bedReleasedAt === null,
        managed: next ? !!runs.get(next.id)?.canStartRemotely : run.canStartRemotely,
        request: {
          expectedPrinterId: run.printerId,
          expectedPlateVersionId: run.plateVersionId,
          expectedGCodeFileId: run.gCodeFileId,
        },
      });
    }
    return [...candidates.values()];
  }

  const eligible = shownBatch
    ? new Map(
        getCandidates(groups.get(shownBatch.groupId) ?? [], shownBatch.operation).map(
          (candidate) => [candidate.runId, candidate],
        ),
      )
    : new Map<string, Candidate>();
  const successful = new Set(results.filter(({error}) => error === null).map(({runId}) => runId));
  const remaining =
    shownBatch?.candidates.filter((candidate) => !successful.has(candidate.runId)) ?? [];
  const canSubmit = remaining.filter(({runId, request}) => {
    const current = eligible.get(runId);
    return (
      current &&
      current.request.expectedPrinterId === request.expectedPrinterId &&
      current.request.expectedPlateVersionId === request.expectedPlateVersionId &&
      current.request.expectedGCodeFileId === request.expectedGCodeFileId
    );
  });
  const retrying = results.length > 0 || requestError !== null;
  const canRunBatch = canSubmit.length > 0 && (retrying || canSubmit.length === remaining.length);

  function openBatch(operation: Operation, groupId: string, candidates: Candidate[]) {
    setResults([]);
    setRequestError(null);
    setBatch({operation, groupId, candidates});
    setReadyRunIds(
      candidates.filter(({managed, releasesBed}) => managed && releasesBed).map(({runId}) => runId),
    );
  }

  async function submit() {
    if (!batch || submitting || !canRunBatch) return;
    setSubmitting(true);
    setRequestError(null);
    const common = {warehouseId, groupId: batch.groupId};
    try {
      const response =
        batch.operation === "start"
          ? await start.mutateAsync({
              body: {...common, items: canSubmit.map(({runId, request}) => ({runId, request}))},
            })
          : await confirm.mutateAsync({
              body: {
                ...common,
                runIds: canSubmit.map(({runId}) => runId),
                readyRunIds: readyRunIds.filter((id) => canSubmit.some(({runId}) => runId === id)),
              },
            });
      setResults((previous) => {
        const byRun = new Map(previous.map((result) => [result.runId, result]));
        for (const {runId, problem} of response.items) {
          byRun.set(runId, {runId, error: problem ? extractErrorMessage(problem) : null});
        }
        return [...byRun.values()];
      });
    } catch (error) {
      setRequestError(extractErrorMessage(error));
    } finally {
      try {
        await onRefresh();
      } finally {
        setSubmitting(false);
      }
    }
  }

  return (
    <>
      <Stack spacing={1} sx={{py: 0.75, px: 1, border: 1, borderColor: "divider", borderRadius: 1}}>
        <Typography
          variant="body2"
          color={activeGroups.length ? "text.primary" : "text.secondary"}
          sx={{fontWeight: activeGroups.length ? 600 : 400}}
        >
          {activeGroups.length
            ? `Группы принтеров: ${activeGroups.length}`
            : "Нет активных групп принтеров"}
        </Typography>
        {activeGroups.map(([groupId, tasks]) => {
          const confirmations = getCandidates(tasks, "confirm");
          const notifyAt = tasks[0].groupNotifyAt;
          const byRun = new Map<string, PrintOperatorTask[]>();
          for (const task of tasks) {
            const runTasks = byRun.get(task.id) ?? [];
            runTasks.push(task);
            byRun.set(task.id, runTasks);
          }
          return (
            <Stack
              key={groupId}
              spacing={1}
              sx={{
                p: 1.5,
                border: 1,
                borderColor: "divider",
                borderRadius: 2,
                minWidth: 0,
                overflowWrap: "anywhere",
              }}
            >
              <Typography variant="subtitle2">
                {tasks.some(({isGroupReady}) => isGroupReady)
                  ? "Обход готов"
                  : "Обход ожидает принтеры"}
                {notifyAt && ` · По плану ${format.format(new Date(notifyAt))}`}
              </Typography>
              {[...byRun].map(([runId, runTasks]) => {
                const run = runs.get(runId);
                if (!run) return null;
                const release = runTasks.find((task) => task.kind === "releaseBed");
                const inspect = runTasks.find((task) => task.kind === "inspect");
                const canRelease = release?.isReady && release.canAct;
                const manualStart = runTasks.find(
                  (task) => task.kind === "start" && !run.canStartRemotely,
                );
                const canInspect =
                  !!run.plateVersionId && inspect?.canAct && (inspect.isReady || canRelease);
                const current =
                  runTasks.find(({kind}) => kind === "reconcileRun" || kind === "recordOutcome") ??
                  release ??
                  runTasks.find(({kind}) => kind === "start") ??
                  inspect;
                return (
                  <Stack
                    key={runId}
                    direction="row"
                    sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}
                  >
                    <Stack sx={{flex: "1 1 12rem", minWidth: 0}}>
                      <Typography variant="body2" sx={{fontWeight: 600}}>
                        {run.printerName} · {run.plateName}
                      </Typography>
                      <Typography
                        variant="caption"
                        color={manualStart ? "warning.main" : "text.secondary"}
                      >
                        {manualStart
                          ? "Удалённый запуск недоступен. Проверьте принтер перед ручным запуском."
                          : current && getTaskStatus(current)}
                      </Typography>
                    </Stack>
                    <Stack
                      direction="row"
                      sx={{gap: 0.5, flexWrap: "wrap", alignItems: "center", minWidth: 0}}
                    >
                      {manualStart?.canAct && manualStart.isReady && (
                        <Button
                          size="small"
                          disabled={startsPaused}
                          onClick={() => onAction(manualStart)}
                        >
                          Занять стол
                        </Button>
                      )}
                      {canInspect && run.outcome === "completed" && (
                        <Button size="small" variant="contained" onClick={() => onAction(inspect)}>
                          {canRelease ? "Освободить стол и принять" : "Принять детали"}
                        </Button>
                      )}
                      {canInspect && (
                        <Button
                          size="small"
                          variant="outlined"
                          onClick={() => onAction(inspect, true)}
                        >
                          Указать брак
                        </Button>
                      )}
                      {canRelease &&
                        (canInspect ? (
                          <ReleaseMenu
                            printerName={run.printerName}
                            onRelease={() => onAction(release)}
                          />
                        ) : (
                          <Button size="small" onClick={() => onAction(release)}>
                            Освободить стол
                          </Button>
                        ))}
                    </Stack>
                  </Stack>
                );
              })}
              <Stack direction={{xs: "column", sm: "row"}} sx={{gap: 1, flexWrap: "wrap"}}>
                <Button
                  size="small"
                  disabled={!confirmations.length}
                  onClick={() => openBatch("confirm", groupId, confirmations)}
                >
                  {confirmLabel(confirmations)} ({confirmations.length})
                </Button>
              </Stack>
            </Stack>
          );
        })}
      </Stack>
      <ConfirmDialog
        open={batch !== null}
        onClose={() => setBatch(null)}
        onExited={releaseBatch}
        title={
          shownBatch?.operation === "start"
            ? "Запуск подготовленных прогонов"
            : confirmLabel(shownBatch?.candidates ?? [])
        }
        confirmText={
          retrying
            ? "Повторить для доступных"
            : shownBatch?.operation === "start"
              ? "Запустить"
              : "Подтвердить"
        }
        confirmDisabled={!canRunBatch}
        isPending={submitting}
        onConfirm={() => void submit()}
      >
        {shownBatch && (
          <Stack spacing={1} sx={{overflowWrap: "anywhere"}}>
            <Typography variant="body2">
              {shownBatch.operation === "start"
                ? "Проверьте свободные столы и материал. WMS поставит запуск перечисленных прогонов в очередь."
                : "Подтвердите свободные столы и годные детали. Отметьте принтеры с подготовленным материалом: WMS выберет для каждого один следующий прогон. Брак отметьте отдельно."}
            </Typography>
            {shownBatch.operation === "start" &&
              shownBatch.candidates.some(({outsideHours}) => outsideHours) && (
                <Alert severity="warning">
                  Есть прогоны с запуском вне рабочего времени склада.
                </Alert>
              )}
            {shownBatch.candidates.map(
              ({runId, printerName, plateName, acceptsParts, managed, releasesBed}) => {
                const result = results.find((entry) => entry.runId === runId);
                if (result && !result.error)
                  return (
                    <Alert key={runId} severity="success">
                      {printerName} ·{" "}
                      {shownBatch.operation === "start"
                        ? "Запуск принят"
                        : acceptsParts
                          ? "Детали приняты"
                          : "Стол свободен"}
                    </Alert>
                  );
                return (
                  <Stack key={runId}>
                    {result?.error && (
                      <Alert severity="error">
                        {printerName} · {result.error}
                      </Alert>
                    )}
                    <Typography variant="body2">
                      {printerName} · {plateName}
                    </Typography>
                    {shownBatch.operation === "confirm" && managed && releasesBed && (
                      <FormControlLabel
                        control={
                          <Checkbox
                            checked={readyRunIds.includes(runId)}
                            disabled={submitting}
                            onChange={(_, checked) =>
                              setReadyRunIds((ids) =>
                                checked ? [...ids, runId] : ids.filter((id) => id !== runId),
                              )
                            }
                          />
                        }
                        label="Готов к следующей печати"
                      />
                    )}
                  </Stack>
                );
              },
            )}
            {requestError && <Alert severity="error">{requestError}</Alert>}
            {canSubmit.length !== remaining.length && (
              <Alert severity="warning">
                Доступность или назначение части прогонов изменились. Проверьте задачи оператора.
              </Alert>
            )}
          </Stack>
        )}
      </ConfirmDialog>
    </>
  );
}

function ReleaseMenu({printerName, onRelease}: {printerName: string; onRelease: () => void}) {
  const [anchor, setAnchor] = useState<HTMLElement | null>(null);
  const close = () => setAnchor(null);
  useBackClosable(Boolean(anchor), close);
  return (
    <>
      <IconButton
        size="small"
        aria-label={`Другие действия · ${printerName}`}
        aria-haspopup="menu"
        aria-expanded={Boolean(anchor)}
        onClick={(event) => setAnchor(event.currentTarget)}
      >
        <MoreVertIcon fontSize="small" />
      </IconButton>
      <Menu anchorEl={anchor} open={Boolean(anchor)} onClose={close}>
        <MenuItem
          sx={{whiteSpace: "normal"}}
          onClick={() => {
            close();
            onRelease();
          }}
        >
          Освободить стол без проверки
        </MenuItem>
      </Menu>
    </>
  );
}

function confirmLabel(candidates: Candidate[]) {
  if (!candidates.length) return "Освободить столы и принять детали";
  if (!candidates.some(({acceptsParts}) => acceptsParts)) return "Освободить столы";
  if (!candidates.some(({releasesBed}) => releasesBed)) return "Принять детали";
  return "Освободить столы и принять детали";
}

function getTaskStatus(task: PrintOperatorTask) {
  switch (task.kind) {
    case "recordOutcome":
      return "ожидается исход печати";
    case "reconcileRun":
      return "нужно сверить печать";
    case "releaseBed":
      return task.isReady ? "снимите детали и освободите стол" : "стол занят";
    case "inspect":
      return task.canGroupConfirm ? "можно принять детали" : "проверка деталей";
    case "start":
      return task.canGroupStart
        ? "доступен запуск"
        : task.isReady
          ? "проверьте способ запуска"
          : "запуск ожидает готовности";
    default:
      return null;
  }
}
