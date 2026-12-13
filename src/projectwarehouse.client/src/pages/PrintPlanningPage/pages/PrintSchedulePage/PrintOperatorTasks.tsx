import {Alert, Button, Chip, FormControlLabel, Stack, Switch, Typography} from "@mui/material";
import {useEffect, useRef, useState} from "react";
import {Link} from "react-router";
import {useSnackbar} from "notistack";
import type {PrintOperatorTask, PrintOperatorTaskKind, PrintScheduleBoard} from "@/api/types.gen";
import {formatDateOnly} from "@/utils/dateOnly";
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
  start: "когда освободится принтер и наступит время запуска",
  recordOutcome: "к ожидаемому окончанию",
  releaseBed: "после подтверждения исхода",
  inspect: "когда стол освобождён",
  assemble: "когда подтверждены годные детали",
};

type Props = {
  board: PrintScheduleBoard;
  warehouseId: string;
  onAction: (task: PrintOperatorTask) => void;
};

export default function PrintOperatorTasks({board, warehouseId, onAction}: Props) {
  const [now, setNow] = useState(Date.now);
  const [sound, setSound] = useState(false);
  const [desktop, setDesktop] = useState(false);
  const audio = useRef<AudioContext | null>(null);
  const checkedAt = useRef(now);
  const readyReleases = useRef<Set<string> | null>(null);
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
    const due = board.tasks.filter((task) => {
      if (!task.canAct) return false;
      if (task.kind === "releaseBed") {
        if (!task.isReady) return false;
        nextReadyReleases.add(task.id);
        return previousReadyReleases !== null && !previousReadyReleases.has(task.id);
      }
      if (!task.expectedAt || !isRoundTask(task)) return false;
      const time = Date.parse(task.expectedAt);
      return time > old && time <= now;
    });
    readyReleases.current = nextReadyReleases;
    if (due.length === 0) return;
    const message = due.map((task) => `${taskLabels[task.kind]}: ${task.subject}`).join(" · ");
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
  const upcoming = board.tasks
    .filter(
      (task) =>
        task.canAct &&
        task.expectedAt &&
        isRoundTask(task) &&
        !(task.kind === "releaseBed" && task.isReady) &&
        Date.parse(task.expectedAt) > now,
    )
    .sort((left, right) => Date.parse(left.expectedAt!) - Date.parse(right.expectedAt!));
  const nextAt = upcoming[0]?.expectedAt;
  const seconds = nextAt ? Math.ceil((Date.parse(nextAt) - now) / 1000) : 0;
  const countdown = `${Math.floor(seconds / 3600)}:${String(Math.floor(seconds / 60) % 60).padStart(2, "0")}:${String(seconds % 60).padStart(2, "0")}`;

  return (
    <Stack spacing={2} sx={{p: 2, border: 1, borderColor: "divider", borderRadius: 2}}>
      <Typography variant="h6">Следующий обход</Typography>
      {nextAt ? (
        <Alert severity="info">
          <Typography variant="body2" sx={{fontWeight: 650}}>
            {format.format(new Date(nextAt))} · {countdown}
          </Typography>
          {upcoming
            .filter((task) => task.expectedAt === nextAt)
            .map((task) => (
              <Typography variant="body2" key={`${task.kind}:${task.id}`}>
                {taskLabels[task.kind]} · {task.subject}
              </Typography>
            ))}
        </Alert>
      ) : (
        <Typography color="text.secondary">Будущих обходов нет</Typography>
      )}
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
      {board.tasks.length === 0 && <Typography color="text.secondary">Задач пока нет</Typography>}
      {board.tasks.map((task) => {
        const issues = task.kind === "start" ? issuesByRun.get(task.id) : undefined;
        const overdue = issues?.includes("startOverdue");
        const blockers = issues
          ?.filter((issue) => issue !== "startOverdue")
          .map((issue) => issueLabels[issue])
          .join(" · ");
        const expected = task.expectedAt && format.format(new Date(task.expectedAt));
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
            <Stack spacing={0.25}>
              <Typography variant="body2" color={task.isReady ? "text.primary" : "text.secondary"}>
                {taskLabels[task.kind]} · {task.subject}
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
                {printerError
                  ? "Ошибка принтера"
                  : task.isReady
                    ? task.quantity
                      ? `Доступно к сборке: ${task.quantity}`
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
                <Button size="small" onClick={() => onAction(task)}>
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
