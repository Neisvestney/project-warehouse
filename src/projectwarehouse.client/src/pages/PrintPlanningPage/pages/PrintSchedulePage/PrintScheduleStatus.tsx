import {type ReactNode} from "react";
import {Box, Button, Typography} from "@mui/material";
import type {PrintRunDto, PrintScheduleBoard} from "@/api/types.gen";
import {resolveErrorMessage} from "@/utils/errorUtils";
import PrintRemoteActions from "@/features/printPlanning/PrintRemoteActions";
import PrintScheduleDisclosure from "./PrintScheduleDisclosure";

type Props = {
  board: PrintScheduleBoard;
  updatedAt: number;
  refreshFailed: boolean;
  onSelect: (id: string) => void;
};

function remoteStartStatus(run: PrintRunDto) {
  if (run.outcome || run.bedReleasedAt) return null;
  if (run.remoteNeedsReview)
    return {severity: "warning", message: "Проверьте состояние на принтере"} as const;
  if (run.remoteStartError)
    return {severity: "error", message: resolveErrorMessage(run.remoteStartError)} as const;
  if (run.remoteStartDeferred)
    return {
      severity: "info",
      message: "Ожидается связь · запуск продолжится автоматически",
    } as const;
  if (run.remoteUploadPending)
    return {severity: "info", message: "Загружается файл печати"} as const;
  if (run.remoteStartPending) return {severity: "info", message: "В очереди"} as const;
  if (run.remoteStartUnconfirmed)
    return {severity: "info", message: "Ожидается подтверждение команды"} as const;
  if (run.tracksPrinterTelemetry && run.startedAt && !run.observedPrintingAt)
    return {severity: "info", message: "Команда принята, ожидается начало печати"} as const;
  return null;
}

export default function PrintScheduleStatus({board, updatedAt, refreshFailed, onSelect}: Props) {
  const statuses = board.runs.flatMap(({run}) => {
    const status = remoteStartStatus(run);
    return status ? [{run, ...status}] : [];
  });
  const attention = statuses.filter((status) => status.severity !== "info");
  const errorCount = attention.filter((status) => status.severity === "error").length;
  const warningCount = attention.length - errorCount;
  const pending = statuses.filter((status) => status.severity === "info");
  const {autoPlan} = board;
  const refreshStatus = refreshFailed
    ? "Не удалось обновить расписание"
    : autoPlan?.hasError
      ? "Ошибка расчёта · WMS повторит попытку"
      : autoPlan?.isRunning
        ? "Идёт пересчёт расписания"
        : autoPlan?.isPending
          ? "Ожидается пересчёт расписания"
          : "Автообновление расписания";

  function printerLabel(run: PrintRunDto) {
    return board.printers.filter((printer) => printer.name === run.printerName).length > 1
      ? `${run.printerName} (${run.printerId.slice(-8)})`
      : run.printerName;
  }

  function queueAge(run: PrintRunDto) {
    if (!run.remoteStartPending || !run.operatorStartedAt) return null;
    const minutes = Math.floor((updatedAt - Date.parse(run.operatorStartedAt)) / 60000);
    return minutes > 0 ? ` (${minutes} мин)` : null;
  }

  return (
    <Box
      sx={{
        display: "grid",
        gridTemplateColumns: {xs: "minmax(0, 1fr)", md: "repeat(3, minmax(0, 1fr))"},
        alignItems: "start",
        columnGap: 2,
        rowGap: 0.25,
        px: 1.5,
        py: 0.75,
        border: 1,
        borderColor: "divider",
        borderRadius: 1,
      }}
    >
      <Typography
        variant="body2"
        role="status"
        color={refreshFailed || autoPlan?.hasError ? "warning.main" : "text.secondary"}
      >
        {refreshStatus}
      </Typography>
      <RemoteStartList
        color={errorCount > 0 ? "error.main" : "warning.main"}
        summary={[
          errorCount > 0 ? `Ошибки: ${errorCount}` : null,
          warningCount > 0 ? `Предупреждения: ${warningCount}` : null,
        ]
          .filter(Boolean)
          .join(" · ")}
      >
        {attention.map(({run, severity, message}) => (
          <li key={run.id}>
            {printerLabel(run)} · {severity === "error" ? "Ошибка" : "Предупреждение"} · {message}{" "}
            <Button size="small" onClick={() => onSelect(run.id)}>
              К прогону
            </Button>
            <PrintRemoteActions run={run} />
          </li>
        ))}
      </RemoteStartList>
      <RemoteStartList
        color="info.main"
        summary={pending.length ? `Удалённые запуски в работе: ${pending.length}` : ""}
      >
        {pending.map(({run, message}) => (
          <li key={run.id}>
            {printerLabel(run)} · {message}
            {queueAge(run)}{" "}
            <Button size="small" onClick={() => onSelect(run.id)}>
              К прогону
            </Button>
            <PrintRemoteActions run={run} />
          </li>
        ))}
      </RemoteStartList>
    </Box>
  );
}

function RemoteStartList({
  color,
  summary,
  children,
}: {
  color: string;
  summary: string;
  children: ReactNode;
}) {
  if (!summary) return null;

  return (
    <Box sx={{minWidth: 0, color}}>
      <PrintScheduleDisclosure summary={summary} empty="" height="8rem">
        <Box component="ul" sx={{m: 0, pl: 2, color: "text.primary", typography: "body2"}}>
          {children}
        </Box>
      </PrintScheduleDisclosure>
    </Box>
  );
}
