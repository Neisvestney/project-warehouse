import {Box, Button, Chip, FormControlLabel, Stack, Switch, Typography} from "@mui/material";
import {useMutation, useQueryClient} from "@tanstack/react-query";
import {type ReactNode, useEffect, useRef, useState} from "react";
import {Link} from "react-router";
import PrintRemoteActions from "@/features/printPlanning/PrintRemoteActions";
import {resolveErrorMessage} from "@/utils/errorUtils";
import {useSnackbar} from "notistack";
import {
  printSchedulesGetQueryKey,
  printSchedulesSkipOptionalVisitMutation,
} from "@/api/@tanstack/react-query.gen";
import type {PrintOperatorTask, PrintOperatorTaskKind, PrintScheduleBoard} from "@/api/types.gen";
import {formatDateOnly} from "@/utils/dateOnly";
import {extractErrorMessage} from "@/utils/errorUtils";
import PrintOperatorGroups from "./PrintOperatorGroups";
import PrintPrinterReadiness from "./PrintPrinterReadiness";
import PrintVisitPlan from "./PrintVisitPlan";
import PrintVisitStart from "./PrintVisitStart";
import PrintScheduleDisclosure from "./PrintScheduleDisclosure";
import {issueLabels, scheduleDateTime} from "./scheduleTime";

const taskLabels: Record<PrintOperatorTaskKind, string> = {
  start: "Подготовить и запустить",
  recordOutcome: "Зафиксировать исход",
  releaseBed: "Освободить стол",
  inspect: "Проверить детали",
  assemble: "Собрать комплекты",
  finishReceipt: "Завершить приёмку",
  reconcileRun: "Сверить состояние печати",
};

const futureConditions: Partial<Record<PrintOperatorTaskKind, string>> = {
  start: "когда принтер будет доступен для запуска",
  recordOutcome: "к ожидаемому окончанию",
  releaseBed: "после подтверждения исхода",
  inspect: "когда стол освобождён",
  assemble: "когда подтверждены годные детали",
};

type Props = {
  board: PrintScheduleBoard;
  warehouseId: string;
  canEdit: boolean;
  startsPaused: boolean;
  onAction: (task: PrintOperatorTask, manual?: boolean) => void;
  onRefresh: () => Promise<unknown>;
};

export default function PrintOperatorTasks({
  board,
  warehouseId,
  canEdit,
  startsPaused,
  onAction,
  onRefresh,
}: Props) {
  const [now, setNow] = useState(Date.now);
  const [sound, setSound] = useState(false);
  const [desktop, setDesktop] = useState(false);
  const client = useQueryClient();
  const audio = useRef<AudioContext | null>(null);
  const announcedMain = useRef(new Set<string>());
  const announcedOptional = useRef(new Set<string>());
  const announcedUrgent = useRef(new Set<string>());
  const {enqueueSnackbar} = useSnackbar();
  const skip = useMutation({
    ...printSchedulesSkipOptionalVisitMutation(),
    meta: {suppressGlobalError: true},
    onSuccess: async (_, {path: {warehouseId, visitId}}) => {
      const queryKey = printSchedulesGetQueryKey({path: {warehouseId}});
      await client.cancelQueries({queryKey, exact: true});
      client.setQueryData<PrintScheduleBoard>(
        queryKey,
        (current) =>
          current && {
            ...current,
            optionalVisits: current.optionalVisits.filter(({id}) => id !== visitId),
          },
      );
      enqueueSnackbar("Дополнительный обход пропущен", {variant: "success"});
    },
    onError: (error) => {
      if (error.status === 409)
        enqueueSnackbar("Дополнительный обход уже недоступен", {variant: "warning"});
      else enqueueSnackbar(extractErrorMessage(error), {variant: "error"});
    },
    onSettled: async () => {
      await onRefresh();
    },
  });

  const next = board.mainVisits.find(({completed}) => !completed);
  const readyMainTasks =
    next && Date.parse(next.plannedAt) <= now
      ? board.tasks.filter((task) => canActInVisit(task, next, startsPaused))
      : [];
  const optional = board.optionalVisits.filter(({latestAt}) => now < Date.parse(latestAt));
  const urgent = board.tasks.filter((task) => isUrgentTask(task, now));
  const releaseTasks = new Map(
    board.tasks.filter(({kind}) => kind === "releaseBed").map((task) => [task.id, task]),
  );

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    const messages: string[] = [];
    for (const visit of board.mainVisits) {
      if (
        visit.completed ||
        Date.parse(visit.plannedAt) > now ||
        announcedMain.current.has(visit.id)
      )
        continue;
      if (!board.tasks.some((task) => canActInVisit(task, visit, startsPaused))) continue;
      announcedMain.current.add(visit.id);
      messages.push("Наступило время основного обхода");
    }
    for (const visit of board.optionalVisits) {
      if (
        announcedOptional.current.has(visit.id) ||
        now < Date.parse(visit.earliestAt) ||
        now >= Date.parse(visit.latestAt)
      )
        continue;
      if (
        !board.tasks.some(
          (task) =>
            task.kind === "releaseBed" && canRelease(task) && visit.runIds.includes(task.id),
        )
      )
        continue;
      announcedOptional.current.add(visit.id);
      messages.push(`Доступен дополнительный обход. ${visit.reason}`);
    }
    for (const task of board.tasks) {
      if (!isUrgentTask(task, now)) continue;
      const key = `${task.kind}:${task.id}`;
      if (announcedUrgent.current.has(key)) continue;
      announcedUrgent.current.add(key);
      messages.push(`Срочная задача: ${taskLabels[task.kind]} · ${task.subject}`);
    }
    if (messages.length === 0) return;
    const message = messages.join(" · ");
    enqueueSnackbar(message, {variant: "info"});
    if (desktop && Notification.permission === "granted") {
      try {
        new Notification("3D-печать", {body: message});
      } catch {
        // The in-app alert is available on browsers without a notification constructor.
      }
    }
    if (sound && audio.current?.state === "running") {
      const tone = audio.current.createOscillator();
      const gain = audio.current.createGain();
      const at = audio.current.currentTime;
      tone.frequency.value = 660;
      gain.gain.setValueAtTime(0.13, at);
      gain.gain.exponentialRampToValueAtTime(0.01, at + 0.3);
      tone.connect(gain).connect(audio.current.destination);
      tone.start(at);
      tone.stop(at + 0.3);
    }
  }, [
    board.mainVisits,
    board.tasks,
    desktop,
    enqueueSnackbar,
    now,
    board.optionalVisits,
    sound,
    startsPaused,
  ]);

  useEffect(
    () => () => {
      if (audio.current) void audio.current.close();
    },
    [],
  );

  const format = scheduleDateTime(board.timeZoneId);
  const issuesByRun = new Map(board.runs.map(({run, issues}) => [run.id, issues]));
  const printerErrors = new Set(
    board.runs.filter(({run}) => run.remotePrinterError).map(({run}) => run.id),
  );
  const demandsById = new Map(board.demands.map(({demand}) => [demand.id, demand]));
  const operatorTasks = board.tasks
    .filter((task) => !isUrgentTask(task, now))
    .sort((left, right) => {
      const leftCurrent = isCurrentPrinterTask(left);
      const rightCurrent = isCurrentPrinterTask(right);
      if (leftCurrent && rightCurrent) {
        return left.subject.localeCompare(right.subject, "ru", {numeric: true});
      }
      return Number(rightCurrent) - Number(leftCurrent);
    });
  const printers = new Map(board.runs.map(({run}) => [run.id, run.printerName]));
  const printerNames = new Map(board.printers.map(({id, name}) => [id, name]));
  function renderTask(task: PrintOperatorTask) {
    const issues = task.kind === "start" ? issuesByRun.get(task.id) : undefined;
    const overdue = issues?.includes("startOverdue");
    const blockers = issues
      ?.filter((issue) => issue !== "startOverdue")
      .map((issue) => issueLabels[issue])
      .join(" · ");
    const expected = task.expectedAt && format.format(new Date(task.expectedAt));
    const earlyStart =
      task.kind === "start" && task.expectedAt && Date.parse(task.expectedAt) > now;
    const printerError = task.kind === "reconcileRun" && printerErrors.has(task.id);
    const demand = task.demandId ? demandsById.get(task.demandId) : undefined;
    const href =
      task.kind === "assemble"
        ? `/print-planning/output?warehouseId=${warehouseId}&tab=assembly&catalogItemId=${task.id}&assemblyTask=${task.demandId ?? task.id}`
        : task.kind === "finishReceipt"
          ? `/operations/receipts/${task.id}`
          : null;
    return (
      <Stack
        key={`${task.kind}:${task.demandId ?? task.id}`}
        direction="row"
        sx={{gap: 1, alignItems: "center", justifyContent: "space-between"}}
      >
        <Stack spacing={0.25} sx={{minWidth: 0, overflowWrap: "anywhere"}}>
          <Typography variant="body2" color={task.isReady ? "text.primary" : "text.secondary"}>
            {taskLabels[task.kind]}
            {task.kind === "inspect" &&
              printers.get(task.id) &&
              ` с ${printers.get(task.id)}`} · {task.subject}
          </Typography>
          {demand && (
            <Typography
              variant="caption"
              color={demand.priority === "urgent" ? "warning.main" : "text.secondary"}
            >
              {demand.priority === "urgent" ? "Срочная потребность" : "Обычная потребность"} · срок{" "}
              {formatDateOnly(demand.dueDate)}
            </Typography>
          )}
          {overdue && (
            <Typography variant="caption" color="warning.main">
              {issueLabels.startOverdue} · {expected}
            </Typography>
          )}
          <Typography variant="caption" color={printerError ? "error.main" : "text.secondary"}>
            {task.kind === "start" && task.isReady && startsPaused
              ? "Запуск после пересчёта"
              : printerError
                ? "Ошибка принтера"
                : task.isReady
                  ? task.quantity
                    ? `Доступно к сборке: ${task.quantity}`
                    : earlyStart
                      ? task.isOutsideWarehouseHours
                        ? `Запуск вне графика склада · по плану ${expected}`
                        : `Можно запустить раньше · по плану ${expected}`
                      : task.kind === "recordOutcome" && expected
                        ? `Ожидаемое окончание · ${expected}`
                        : "Можно выполнить"
                  : [!overdue && expected, blockers || futureConditions[task.kind]]
                      .filter(Boolean)
                      .join(" · ")}
          </Typography>
        </Stack>
        {task.isReady && task.canAct ? (
          href ? (
            <Button component={Link} to={href} size="small">
              Открыть
            </Button>
          ) : (
            <Button
              size="small"
              disabled={task.kind === "start" && startsPaused}
              onClick={() => onAction(task)}
            >
              {task.kind === "reconcileRun" ? "Сверить" : "Выполнить"}
            </Button>
          )
        ) : (
          <Chip size="small" label={task.isReady ? "Только просмотр" : "Ожидание"} />
        )}
      </Stack>
    );
  }

  return (
    <Stack spacing={2} sx={{p: 2, border: 1, borderColor: "divider", borderRadius: 2}}>
      <Stack direction="row" sx={{gap: 1, alignItems: "center"}}>
        <Typography variant="h6" sx={{flexGrow: 1, minWidth: 0}}>
          Следующий основной обход
        </Typography>
        <PrintVisitStart
          board={board}
          canEdit={canEdit}
          visit={next}
          warehouseId={warehouseId}
          now={now}
          startsPaused={startsPaused}
          onRefresh={onRefresh}
        />
      </Stack>
      {board.runs.map(({run}) =>
        run.remoteStartPending &&
        (run.remoteStartError || run.remoteStartDeferred) &&
        !run.outcome ? (
          <Box key={run.id}>
            <Typography variant="body2" color={run.remoteStartError ? "error" : "text.secondary"}>
              {run.printerName} ·{" "}
              {run.remoteStartError
                ? resolveErrorMessage(run.remoteStartError)
                : "Ожидается связь. Запуск продолжится автоматически."}
            </Typography>
            <PrintRemoteActions run={run} />
          </Box>
        ) : null,
      )}
      <PrintVisitPlan board={board} next={next} now={now} />
      <Stack spacing={1} sx={{py: 0.75, px: 1, border: 1, borderColor: "divider", borderRadius: 1}}>
        <Typography
          variant="body2"
          color={readyMainTasks.length ? "text.primary" : "text.secondary"}
          sx={{fontWeight: readyMainTasks.length ? 600 : 400}}
        >
          {readyMainTasks.length
            ? `Готовые действия обхода: ${readyMainTasks.length}`
            : "Нет доступных действий для обхода"}
        </Typography>
        {readyMainTasks.length > 0 && (
          <Stack direction="row" sx={{gap: 0.5, flexWrap: "wrap"}}>
            {readyMainTasks.map((task) => (
              <Button key={`${task.kind}:${task.id}`} size="small" onClick={() => onAction(task)}>
                {taskLabels[task.kind]} · {printers.get(task.id) ?? task.subject}
              </Button>
            ))}
          </Stack>
        )}
      </Stack>
      <Stack direction="row" sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}>
        <FormControlLabel
          label="Звук обхода"
          control={
            <Switch
              checked={sound}
              onChange={(_, checked) => {
                if (checked && typeof AudioContext === "undefined") return;
                if (checked) {
                  audio.current ??= new AudioContext();
                  void audio.current.resume();
                }
                setSound(checked);
              }}
            />
          }
        />
        {typeof Notification !== "undefined" && (
          <Button
            size="small"
            disabled={desktop}
            onClick={async () => {
              const permission = await Notification.requestPermission().catch(() => "denied");
              if (permission === "granted") setDesktop(true);
              else enqueueSnackbar("Браузер не разрешил уведомления", {variant: "info"});
            }}
          >
            {desktop ? "Уведомления включены" : "Уведомлять на рабочем столе"}
          </Button>
        )}
      </Stack>
      <TaskSection label="Срочные задачи" count={urgent.length} empty="Срочных задач нет" urgent>
        <Stack spacing={1.5}>{urgent.map(renderTask)}</Stack>
      </TaskSection>
      <TaskSection
        label="Дополнительные обходы"
        count={optional.length}
        empty="Дополнительных обходов нет"
      >
        <Stack spacing={1.5}>
          {optional.map((visit) => {
            const tasks = visit.runIds.map((id) => releaseTasks.get(id)).filter(canRelease);
            const inWindow = now >= Date.parse(visit.earliestAt);
            const skipping = skip.isPending && skip.variables?.path.visitId === visit.id;
            return (
              <Stack
                key={visit.id}
                spacing={0.75}
                sx={{p: 1.5, border: 1, borderColor: "divider", borderRadius: 2}}
              >
                <Typography variant="subtitle2">
                  {visit.printerIds.map((id) => printerNames.get(id) ?? id).join(", ")}
                </Typography>
                <Typography variant="body2">{visit.reason}</Typography>
                <Typography variant="body2">{visit.benefit}</Typography>
                <Typography variant="caption" color="text.secondary">
                  {format.formatRange(Date.parse(visit.earliestAt), Date.parse(visit.latestAt))}
                </Typography>
                <Stack direction="row" sx={{gap: 0.5, flexWrap: "wrap", alignItems: "center"}}>
                  {tasks.map((task) => (
                    <Button
                      size="small"
                      key={task.id}
                      disabled={!inWindow || skipping}
                      onClick={() => onAction(task)}
                    >
                      {tasks.length === 1
                        ? "Начать дополнительный обход"
                        : `Освободить стол · ${printers.get(task.id) ?? task.subject}`}
                    </Button>
                  ))}
                  {canEdit && (
                    <Button
                      size="small"
                      disabled={skip.isPending}
                      loading={skipping}
                      onClick={() => skip.mutate({path: {warehouseId, visitId: visit.id}})}
                    >
                      Пропустить
                    </Button>
                  )}
                  {tasks.length === 0 && (
                    <Typography variant="caption" color="text.secondary">
                      {inWindow ? "Ожидается готовность столов" : "Ожидается начало окна"}
                    </Typography>
                  )}
                </Stack>
              </Stack>
            );
          })}
        </Stack>
      </TaskSection>
      <Typography variant="h6">Задачи оператора</Typography>
      <PrintPrinterReadiness
        key={warehouseId}
        warehouseId={warehouseId}
        timeZoneId={board.timeZoneId}
        onRefresh={onRefresh}
      />
      <PrintOperatorGroups
        board={board}
        warehouseId={warehouseId}
        startsPaused={startsPaused}
        onRefresh={onRefresh}
        onAction={onAction}
      />
      {operatorTasks.length === 0 && (
        <Typography color="text.secondary">
          {urgent.length ? "Других задач нет" : "Задач пока нет"}
        </Typography>
      )}
      {operatorTasks.map(renderTask)}
    </Stack>
  );
}

function TaskSection({
  label,
  count,
  empty,
  urgent = false,
  children,
}: {
  label: string;
  count: number;
  empty: string;
  urgent?: boolean;
  children: ReactNode;
}) {
  return (
    <Box sx={{py: 0.75, px: 1, border: 1, borderColor: "divider", borderRadius: 1}}>
      <PrintScheduleDisclosure
        summary={count ? `${label}: ${count}` : ""}
        empty={empty}
        urgent={urgent}
      >
        {children}
      </PrintScheduleDisclosure>
    </Box>
  );
}

function isRoundTask(task: PrintOperatorTask) {
  return task.kind === "start" || task.kind === "recordOutcome" || task.kind === "releaseBed";
}

function isCurrentPrinterTask(task: PrintOperatorTask) {
  return task.isReady && (isRoundTask(task) || task.kind === "reconcileRun");
}

function isUrgentTask(task: PrintOperatorTask, now: number) {
  return (
    task.isReady &&
    task.canAct &&
    (task.kind === "reconcileRun" ||
      (task.kind === "start" &&
        !task.groupId &&
        task.expectedAt != null &&
        Date.parse(task.expectedAt) < now))
  );
}

function canRelease(task: PrintOperatorTask | undefined): task is PrintOperatorTask {
  return Boolean(task?.canAct && task.isReady);
}

function canActInVisit(task: PrintOperatorTask, visit: {runIds: string[]}, startsPaused: boolean) {
  return (
    task.canAct &&
    task.isReady &&
    visit.runIds.includes(task.id) &&
    (task.kind === "releaseBed" || (task.kind === "start" && !startsPaused))
  );
}
