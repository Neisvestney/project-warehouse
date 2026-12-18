import {
  Box,
  Button,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  FormControlLabel,
  Stack,
  Switch,
  Typography,
  useMediaQuery,
} from "@mui/material";
import {useEffect, useRef, useState} from "react";
import {Link} from "react-router";
import {useSnackbar} from "notistack";
import type {PrintOperatorTask, PrintOperatorTaskKind, PrintScheduleBoard} from "@/api/types.gen";
import {formatDateOnly} from "@/utils/dateOnly";
import {useBackClosable} from "@/hooks/useBackClosable";
import PrintOperatorGroups from "./PrintOperatorGroups";
import PrintPrinterReadiness from "./PrintPrinterReadiness";
import PrintVisitStart from "./PrintVisitStart";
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
  startsPaused: boolean;
  onAction: (task: PrintOperatorTask, manual?: boolean) => void;
  onRefresh: () => Promise<unknown>;
};

type RoundAction = {time: number; kind: PrintOperatorTaskKind; tasks: PrintOperatorTask[]};

const roundDelay = new Intl.NumberFormat("ru-RU", {
  style: "unit",
  unit: "minute",
  unitDisplay: "short",
});

export default function PrintOperatorTasks({
  board,
  warehouseId,
  startsPaused,
  onAction,
  onRefresh,
}: Props) {
  const [now, setNow] = useState(Date.now);
  const [sound, setSound] = useState(false);
  const [desktop, setDesktop] = useState(false);
  const [showShiftRounds, setShowShiftRounds] = useState(false);
  useBackClosable(showShiftRounds, () => setShowShiftRounds(false));
  const isPhone = useMediaQuery((theme) => theme.breakpoints.down("sm"));
  const audio = useRef<AudioContext | null>(null);
  const checkedAt = useRef(now);
  const readyReleases = useRef<Set<string> | null>(null);
  const readyGroups = useRef<Set<string> | null>(null);
  const {enqueueSnackbar} = useSnackbar();

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    const old = checkedAt.current;
    checkedAt.current = now;
    const previousReadyReleases = readyReleases.current;
    const nextReadyReleases = new Set<string>();
    const groups = new Map<string, Set<string>>();
    for (const task of board.tasks) {
      if (
        !task.groupId ||
        !task.isGroupReady ||
        !task.canAct ||
        !task.isReady ||
        task.kind !== "releaseBed"
      )
        continue;
      const subjects = groups.get(task.groupId) ?? new Set<string>();
      subjects.add(task.subject);
      groups.set(task.groupId, subjects);
    }
    const newlyReady = [...groups].flatMap(([id, subjects]) =>
      readyGroups.current && !readyGroups.current.has(id) ? [...subjects] : [],
    );
    readyGroups.current = new Set(groups.keys());
    const due = board.tasks.filter((task) => {
      if (!task.canAct || !isRoundTask(task)) return false;
      if (task.groupId && task.kind === "releaseBed") return false;
      const time = task.expectedAt ? Date.parse(task.expectedAt) : null;
      const scheduledNow = time !== null && time > old && time <= now;
      if (task.kind === "releaseBed") {
        if (!task.isReady) return false;
        nextReadyReleases.add(task.id);
        return (
          scheduledNow ||
          ((time === null || time <= now) &&
            previousReadyReleases !== null &&
            !previousReadyReleases.has(task.id))
        );
      }
      return scheduledNow;
    });
    readyReleases.current = nextReadyReleases;
    const messages = due.map((task) => `${taskLabels[task.kind]}: ${task.subject}`);
    if (newlyReady.length > 0)
      messages.push(`Готовы к обходу: ${[...new Set(newlyReady)].join(", ")}`);
    if (messages.length === 0) return;
    const message = messages.join(" · ");
    enqueueSnackbar(`Обход: ${message}`, {variant: "info"});
    if (desktop && Notification.permission === "granted") {
      try {
        new Notification("Обход 3D-печати", {body: message});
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
  }, [board.tasks, desktop, enqueueSnackbar, now, sound]);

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
  const operatorTasks = board.tasks.toSorted((left, right) => {
    const leftCurrent = isCurrentPrinterTask(left);
    const rightCurrent = isCurrentPrinterTask(right);
    if (leftCurrent && rightCurrent) {
      return left.subject.localeCompare(right.subject, "ru", {numeric: true});
    }
    return Number(rightCurrent) - Number(leftCurrent);
  });
  const scheduled = board.tasks
    .flatMap((task) =>
      task.expectedAt && isRoundTask(task) ? [{task, time: Date.parse(task.expectedAt)}] : [],
    )
    .sort((left, right) => left.time - right.time);
  const nextAt = scheduled.find(({task, time}) => task.canAct && time > now)?.time;
  const seconds = nextAt === undefined ? 0 : Math.ceil((nextAt - now) / 1000);
  const countdown = `${Math.floor(seconds / 3600)}:${String(Math.floor(seconds / 60) % 60).padStart(2, "0")}:${String(seconds % 60).padStart(2, "0")}`;
  const shift = getRoundShift(board, now);
  const shiftRounds = shift ? buildShiftRounds(board, scheduled, shift) : [];
  const printers = new Map(board.runs.map(({run}) => [run.id, run.printerName]));
  const clock = new Intl.DateTimeFormat("ru-RU", {
    timeZone: board.timeZoneId,
    hour: "2-digit",
    minute: "2-digit",
  });

  return (
    <Stack spacing={2} sx={{p: 2, border: 1, borderColor: "divider", borderRadius: 2}}>
      <Stack direction="row" sx={{gap: 1, alignItems: "center", flexWrap: "wrap"}}>
        <Typography variant="h6" sx={{flexGrow: 1}}>
          Следующий обход
        </Typography>
        <PrintVisitStart
          board={board}
          warehouseId={warehouseId}
          now={now}
          startsPaused={startsPaused}
          onRefresh={onRefresh}
        />
        <Button size="small" aria-haspopup="dialog" onClick={() => setShowShiftRounds(true)}>
          Все обходы смены
        </Button>
      </Stack>
      {nextAt !== undefined ? (
        <Stack direction="row" sx={{alignItems: "center", flexWrap: "wrap", gap: 1.5}}>
          <Typography variant="h5" color="primary" sx={{fontVariantNumeric: "tabular-nums"}}>
            {countdown}
          </Typography>
          <Typography variant="body2" color="text.secondary">
            {format.format(nextAt)}
          </Typography>
        </Stack>
      ) : (
        <Typography color="text.secondary">Будущих обходов нет</Typography>
      )}
      <Dialog
        open={showShiftRounds}
        onClose={() => setShowShiftRounds(false)}
        fullWidth
        maxWidth="sm"
        fullScreen={isPhone}
      >
        <DialogTitle>Все обходы смены</DialogTitle>
        <DialogContent dividers>
          <Stack spacing={1.5}>
            {shift ? (
              <>
                <Typography variant="body2" color="text.secondary">
                  {format.formatRange(shift.start, shift.end)}
                </Typography>
                {shiftRounds.length === 0 && (
                  <Typography>На смену обходы не запланированы</Typography>
                )}
                {shiftRounds.map(([time, actions]) => {
                  const ordered = [...actions.values()].sort((a, b) => a.time - b.time);
                  const next = ordered.some((action) => action.time === nextAt);
                  return (
                    <Box
                      key={time}
                      aria-current={next ? "step" : undefined}
                      sx={{borderLeft: 3, borderColor: next ? "primary.main" : "divider", pl: 1.5}}
                    >
                      <Stack
                        direction="row"
                        sx={{alignItems: "center", gap: 1, flexWrap: "wrap", mb: 0.5}}
                      >
                        <Typography variant="subtitle2">{clock.format(time)}</Typography>
                        {next && (
                          <Chip size="small" color="primary" variant="outlined" label="Ближайший" />
                        )}
                      </Stack>
                      {ordered.map((action) => (
                        <Box
                          key={`${action.time}:${action.kind}`}
                          sx={{
                            display: "grid",
                            gridTemplateColumns: {
                              xs: "minmax(0, 1fr)",
                              sm: "minmax(10rem, 2fr) minmax(0, 3fr)",
                            },
                            columnGap: 1,
                            py: 0.75,
                            "& + &": {borderTop: 1, borderColor: "divider"},
                          }}
                        >
                          <Typography variant="body2" color="text.secondary">
                            {taskLabels[action.kind]}
                            {action.time > time &&
                              ` · через ${roundDelay.format(Math.ceil((action.time - time) / 60_000))}`}
                          </Typography>
                          <Typography variant="body2" sx={{overflowWrap: "anywhere"}}>
                            {action.tasks.map(({subject}) => subject).join(", ")}
                          </Typography>
                        </Box>
                      ))}
                    </Box>
                  );
                })}
              </>
            ) : (
              <Typography>Рабочих смен по графику нет</Typography>
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setShowShiftRounds(false)}>Закрыть</Button>
        </DialogActions>
      </Dialog>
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
        {"Notification" in window && !desktop && (
          <Button
            size="small"
            onClick={async () => {
              const permission = await Notification.requestPermission().catch(() => "denied");
              if (permission === "granted") setDesktop(true);
              else enqueueSnackbar("Браузер не разрешил уведомления", {variant: "info"});
            }}
          >
            Уведомлять на рабочем столе
          </Button>
        )}
      </Stack>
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
      {board.tasks.length === 0 && <Typography color="text.secondary">Задач пока нет</Typography>}
      {operatorTasks.map((task) => {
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
                  ` с ${printers.get(task.id)}`}{" "}
                · {task.subject}
              </Typography>
              {demand && (
                <Typography
                  variant="caption"
                  color={demand.priority === "urgent" ? "warning.main" : "text.secondary"}
                >
                  {demand.priority === "urgent" ? "Срочная потребность" : "Обычная потребность"} ·
                  срок {formatDateOnly(demand.dueDate)}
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
      })}
    </Stack>
  );
}

function isRoundTask(task: PrintOperatorTask) {
  return task.kind === "start" || task.kind === "recordOutcome" || task.kind === "releaseBed";
}

function isCurrentPrinterTask(task: PrintOperatorTask) {
  return task.isReady && (isRoundTask(task) || task.kind === "reconcileRun");
}

function buildShiftRounds(
  board: PrintScheduleBoard,
  scheduled: {task: PrintOperatorTask; time: number}[],
  shift: {start: number; end: number},
) {
  const runs = new Map(board.runs.map((row) => [row.run.id, row]));
  const service = board.settings.removalMinutes * 60_000;
  const maxGap = service + board.settings.betweenRunsMinutes * 60_000;
  const lastRemoval = new Map<string, number>();
  const intervals = [];
  for (const {task, time} of scheduled) {
    if (time < shift.start || time >= shift.end) continue;
    const row = runs.get(task.id);
    const printerId = row?.slot?.printerId ?? row?.run.printerId;
    let start = time;
    let end = time;
    if (printerId && task.kind === "releaseBed") {
      lastRemoval.set(printerId, time);
      end += service;
    } else if (printerId && task.kind === "start") {
      const removalTime = lastRemoval.get(printerId);
      if (row?.slot?.operatorStartEndsAt) {
        end = Date.parse(row.slot.operatorStartEndsAt);
      } else if (removalTime !== undefined && time - removalTime <= maxGap) {
        start = removalTime;
      }
      lastRemoval.delete(printerId);
    }
    intervals.push({task, time, start, end});
  }
  intervals.sort((left, right) => left.start - right.start || left.time - right.time);
  const rounds: [number, Map<string, RoundAction>][] = [];
  let until = -Infinity;
  let actions = new Map<string, RoundAction>();
  for (const {task, start, time, end} of intervals) {
    if (start > until + service) {
      actions = new Map();
      rounds.push([start, actions]);
    }
    until = Math.max(until, end);
    const key = `${time}:${task.kind}`;
    const action = actions.get(key) ?? {time, kind: task.kind, tasks: []};
    action.tasks.push(task);
    actions.set(key, action);
  }
  return rounds;
}

function getRoundShift(board: PrintScheduleBoard, now: number) {
  const period = board.workPeriods.find(({end}) => Date.parse(end) > now);
  if (!period) return;

  const start = Date.parse(period.start);
  const end = Date.parse(period.end);
  if (start <= now && end === Date.parse(board.endsAt)) {
    const boundaries = board.dayBoundaries.map((boundary) => Date.parse(boundary));
    const nextDay = boundaries.findIndex((boundary) => boundary > now);
    if (nextDay > 0)
      return {start: Math.max(start, boundaries[nextDay - 1]), end: boundaries[nextDay]};
  }
  return {start, end};
}
