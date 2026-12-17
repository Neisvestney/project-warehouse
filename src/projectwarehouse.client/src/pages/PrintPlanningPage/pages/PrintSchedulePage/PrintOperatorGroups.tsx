import {Alert, Button, Stack, Typography} from "@mui/material";
import {useMutation} from "@tanstack/react-query";
import {useState} from "react";
import {
  printRunsConfirmGroupMutation,
  printRunsStartGroupMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintOperatorTask, PrintScheduleBoard, StartPrintRunRequest} from "@/api/types.gen";
import ConfirmDialog from "@/components/ConfirmDialog";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {extractErrorMessage} from "@/utils/errorUtils";

type Operation = "confirm" | "start";

type Candidate = {
  runId: string;
  printerName: string;
  plateName: string;
  request: StartPrintRunRequest;
  outsideHours: boolean;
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
  onAction: (task: PrintOperatorTask) => void;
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
  const confirm = useMutation({
    ...printRunsConfirmGroupMutation(),
    meta: {suppressGlobalError: true},
  });
  const start = useMutation({...printRunsStartGroupMutation(), meta: {suppressGlobalError: true}});
  const [submitting, setSubmitting] = useState(false);
  const groups = new Map<string, PrintOperatorTask[]>();
  const runs = new Map(board.runs.map(({run}) => [run.id, run]));
  for (const task of board.tasks) {
    if (!task.groupId) continue;
    const tasks = groups.get(task.groupId) ?? [];
    tasks.push(task);
    groups.set(task.groupId, tasks);
  }

  function getCandidates(tasks: PrintOperatorTask[], operation: Operation): Candidate[] {
    const candidates = new Map<string, Candidate>();
    for (const task of tasks) {
      const eligible =
        operation === "start" ? !startsPaused && task.canGroupStart : task.canGroupConfirm;
      const run = runs.get(task.id);
      if (!eligible || !run) continue;
      candidates.set(run.id, {
        runId: run.id,
        printerName: run.printerName,
        plateName: run.plateName,
        outsideHours: task.isOutsideWarehouseHours,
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
              body: {...common, runIds: canSubmit.map(({runId}) => runId)},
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
      {[...groups].map(([groupId, tasks]) => {
        const confirmations = getCandidates(tasks, "confirm");
        const starts = getCandidates(tasks, "start");
        if (!tasks.some((task) => task.isReady || runs.get(task.id)?.startedAt)) return null;
        const printers = new Map<string, PrintOperatorTask[]>();
        for (const task of tasks) {
          const run = runs.get(task.id);
          if (!run) continue;
          const printerTasks = printers.get(run.printerId) ?? [];
          printerTasks.push(task);
          printers.set(run.printerId, printerTasks);
        }
        return (
          <Stack
            key={groupId}
            spacing={1}
            sx={{p: 1.5, border: 1, borderColor: "divider", borderRadius: 2}}
          >
            <Typography variant="subtitle2">
              {tasks.some(({isGroupReady}) => isGroupReady)
                ? "Обход готов"
                : "Обход ожидает принтеры"}
            </Typography>
            {[...printers.values()].map((printerTasks) => {
              const run = runs.get(printerTasks[0].id);
              const inspect = printerTasks.find(
                (task) => task.kind === "inspect" && task.isReady && task.canAct,
              );
              const release = printerTasks.find(
                (task) => task.kind === "releaseBed" && task.isReady && task.canAct,
              );
              return (
                <Stack
                  key={run?.printerId}
                  direction="row"
                  sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}
                >
                  <Typography variant="body2">
                    {run?.printerName} ·{" "}
                    {[...new Set(printerTasks.map(getTaskStatus).filter(Boolean))].join(" · ")}
                  </Typography>
                  {release && (
                    <Button size="small" onClick={() => onAction(release)}>
                      Стол свободен
                    </Button>
                  )}
                  {inspect && (
                    <Button size="small" onClick={() => onAction(inspect)}>
                      Указать брак
                    </Button>
                  )}
                </Stack>
              );
            })}
            <Stack direction="row" sx={{gap: 1, flexWrap: "wrap"}}>
              <Button
                size="small"
                disabled={!confirmations.length}
                onClick={() => openBatch("confirm", groupId, confirmations)}
              >
                Подтвердить годные детали ({confirmations.length})
              </Button>
              <Button
                size="small"
                disabled={!starts.length}
                onClick={() => openBatch("start", groupId, starts)}
              >
                Запустить подготовленные прогоны ({starts.length})
              </Button>
            </Stack>
          </Stack>
        );
      })}
      <ConfirmDialog
        open={batch !== null}
        onClose={() => setBatch(null)}
        onExited={releaseBatch}
        title={
          shownBatch?.operation === "start"
            ? "Запуск подготовленных прогонов"
            : "Подтверждение годных деталей"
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
          <Stack spacing={1}>
            <Typography variant="body2">
              {shownBatch.operation === "start"
                ? "Проверьте свободные столы и материал. WMS поставит запуск перечисленных прогонов в очередь."
                : "Подтвердите, что столы освобождены и все детали с перечисленных принтеров годны. Брак отметьте отдельно."}
            </Typography>
            {shownBatch.operation === "start" &&
              shownBatch.candidates.some(({outsideHours}) => outsideHours) && (
                <Alert severity="warning">
                  Есть прогоны с запуском вне рабочего времени склада.
                </Alert>
              )}
            {shownBatch.candidates.map(({runId, printerName, plateName}) => {
              const result = results.find((entry) => entry.runId === runId);
              if (result?.error)
                return (
                  <Alert key={runId} severity="error">
                    {printerName} · {result.error}
                  </Alert>
                );
              if (result)
                return (
                  <Alert key={runId} severity="success">
                    {printerName} ·{" "}
                    {shownBatch.operation === "start" ? "Запуск принят" : "Детали подтверждены"}
                  </Alert>
                );
              return (
                <Typography key={runId} variant="body2">
                  {printerName} · {plateName}
                </Typography>
              );
            })}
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

function getTaskStatus(task: PrintOperatorTask) {
  switch (task.kind) {
    case "recordOutcome":
      return "ожидается исход печати";
    case "reconcileRun":
      return "нужно сверить печать";
    case "releaseBed":
      return task.isReady ? "снимите детали и освободите стол" : "стол занят";
    case "inspect":
      return task.canGroupConfirm ? "можно подтвердить детали" : "проверка деталей";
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
