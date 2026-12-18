import {Alert, Box, Button, Stack} from "@mui/material";
import type {PrintRunDto, PrintScheduleBoard} from "@/api/types.gen";
import {resolveErrorMessage} from "@/utils/errorUtils";

type Props = {
  board: PrintScheduleBoard;
  updatedAt: number;
  onSelect: (id: string) => void;
};

function remoteStartStatus(run: PrintRunDto) {
  if (run.outcome || run.bedReleasedAt) return null;
  if (run.remoteNeedsReview)
    return {severity: "warning", message: "Проверьте состояние на принтере"} as const;
  if (run.remoteStartError)
    return {severity: "error", message: resolveErrorMessage(run.remoteStartError)} as const;
  if (run.remoteUploadPending)
    return {severity: "info", message: "Загружается файл печати"} as const;
  if (run.remoteStartPending) return {severity: "info", message: "В очереди"} as const;
  if (run.remoteStartUnconfirmed)
    return {severity: "info", message: "Ожидается подтверждение команды"} as const;
  if (run.tracksPrinterTelemetry && run.startedAt && !run.observedPrintingAt)
    return {severity: "info", message: "Команда принята, ожидается начало печати"} as const;
  return null;
}

export default function PrintRemoteStarts({board, updatedAt, onSelect}: Props) {
  const statuses = board.runs.flatMap(({run}) => {
    const status = remoteStartStatus(run);
    return status ? [{run, ...status}] : [];
  });
  if (statuses.length === 0) return null;

  const attention = statuses.filter((status) => status.severity !== "info");
  const pending = statuses.filter((status) => status.severity === "info");

  function printerLabel(run: PrintRunDto) {
    return board.printers.filter((printer) => printer.name === run.printerName).length > 1
      ? `${run.printerName} (${run.printerId.slice(-8)})`
      : run.printerName;
  }

  function queueAge(run: PrintRunDto) {
    if (!run.remoteStartPending || run.remoteUploadPending || !run.operatorStartedAt) return null;
    const minutes = Math.floor((updatedAt - Date.parse(run.operatorStartedAt)) / 60000);
    return minutes > 0 ? ` (${minutes} мин)` : null;
  }

  return (
    <Stack spacing={1}>
      {attention.map(({run, severity, message}) => (
        <Alert
          key={run.id}
          severity={severity}
          action={<Button onClick={() => onSelect(run.id)}>К прогону</Button>}
        >
          {printerLabel(run)} · {message}
        </Alert>
      ))}
      {pending.length > 0 && (
        <Alert severity="info" role="status">
          <Box component="details">
            <Box component="summary" sx={{cursor: "pointer"}}>
              Удалённые запуски в работе: {pending.length}
            </Box>
            <Box component="ul" sx={{mb: 0, pl: 2}}>
              {pending.map(({run, message}) => (
                <li key={run.id}>
                  <Button size="small" onClick={() => onSelect(run.id)}>
                    {printerLabel(run)}
                  </Button>{" "}
                  · {message}
                  {queueAge(run)}
                </li>
              ))}
            </Box>
          </Box>
        </Alert>
      )}
    </Stack>
  );
}
