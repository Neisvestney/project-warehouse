import {useState} from "react";
import {
  Alert,
  Button,
  DialogActions,
  DialogContent,
  MenuItem,
  Stack,
  TextField,
  Typography,
} from "@mui/material";
import type {
  MovePrintScheduleRunRequest,
  PrintOperatorTask,
  PrintRunDto,
  PrintRunOutcome,
  PrintScheduleBoard,
  PrintScheduleRun,
} from "@/api/types.gen";
import PrintFormDialog from "@/features/printPlanning/PrintFormDialog";
import PrintGCodeButton from "@/features/printPlanning/PrintGCodeButton";
import {printerOptionLabel} from "@/features/printPlanning/printerTypes";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {warehouseWallTime, warehouseWallTimeToIso} from "./scheduleTime";

type MoveProps = {
  target: PrintScheduleRun | null;
  board: PrintScheduleBoard;
  busy: boolean;
  error?: string;
  onClose: () => void;
  onPreview: (move: MovePrintScheduleRunRequest) => void;
};

export function PrintMoveDialog({target, board, busy, error, onClose, onPreview}: MoveProps) {
  return (
    <PrintFormDialog
      target={target}
      title={target?.isPinned ? "Изменить закрепление" : "Закрепить прогон"}
      busy={busy}
      onClose={onClose}
    >
      {(selected) => (
        <MoveForm
          key={selected.run.id}
          {...{board, busy, error, onClose, onPreview}}
          selected={selected}
        />
      )}
    </PrintFormDialog>
  );
}

function MoveForm({
  selected,
  board,
  busy,
  error,
  onClose,
  onPreview,
}: Omit<MoveProps, "target"> & {selected: PrintScheduleRun}) {
  const [printerId, setPrinterId] = useState(selected.slot?.printerId ?? selected.run.printerId);
  const [start, setStart] = useState(() =>
    warehouseWallTime(new Date(selected.slot?.startAt ?? board.asOf), board.timeZoneId),
  );
  const options = board.printers.filter((printer) =>
    selected.compatiblePrinterIds.includes(printer.id),
  );
  const startAt = start
    ? warehouseWallTimeToIso(start, board.timeZoneId, selected.slot?.startAt)
    : null;
  const payload = {runId: selected.run.id, printerId, isPinned: true};

  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        if (startAt && !busy && options.some((printer) => printer.id === printerId)) {
          onPreview({...payload, startAt});
        }
      }}
    >
      <DialogContent>
        <Stack spacing={2} sx={{pt: 0.5}}>
          <Typography>{printRunLabel(selected.run)}</Typography>
          <TextField
            select
            label="Принтер"
            value={options.some((printer) => printer.id === printerId) ? printerId : ""}
            onChange={(event) => setPrinterId(event.target.value)}
            disabled={busy || options.length === 0}
          >
            {options.map((printer) => (
              <MenuItem key={printer.id} value={printer.id}>
                {printerOptionLabel(printer)}
              </MenuItem>
            ))}
          </TextField>
          <TextField
            type="datetime-local"
            label="Начало"
            value={start}
            onChange={(event) => setStart(event.target.value)}
            disabled={busy}
            slotProps={{inputLabel: {shrink: true}}}
            error={start !== "" && startAt === null}
            helperText={
              start && startAt === null ? "Такого местного времени нет" : board.timeZoneId
            }
          />
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions sx={{flexWrap: "wrap"}}>
        {selected.isPinned && (
          <Button
            disabled={busy}
            color="warning"
            onClick={() =>
              onPreview({
                runId: selected.run.id,
                printerId: selected.run.printerId,
                startAt: null,
                isPinned: false,
              })
            }
          >
            Снять закрепление
          </Button>
        )}
        <Button onClick={onClose} disabled={busy}>
          Отмена
        </Button>
        <Button
          type="submit"
          variant="contained"
          disabled={busy || !startAt || !options.some((printer) => printer.id === printerId)}
        >
          Предпросмотр
        </Button>
      </DialogActions>
    </form>
  );
}

type Action = {task: PrintOperatorTask; run: PrintRunDto};
type TaskProps = {
  action: Action | null;
  busy: boolean;
  startBlockedReason?: string;
  error?: React.ReactNode;
  onClose: () => void;
  onConfirm: (action: Action, outcome: PrintRunOutcome, remote?: boolean) => void;
  onNotStarted: (run: PrintRunDto) => void;
};

export function PrintTaskDialog({
  action,
  busy,
  startBlockedReason,
  error,
  onClose,
  onConfirm,
  onNotStarted,
}: TaskProps) {
  return (
    <PrintFormDialog
      target={action}
      title={
        action?.task.isOutsideWarehouseHours
          ? "Запуск вне графика склада"
          : action?.task.kind === "reconcileRun"
            ? "Сверка состояния печати"
            : "Подтверждение задачи"
      }
      busy={busy}
      onClose={onClose}
    >
      {(selected) => (
        <TaskForm
          key={`${selected.task.kind}:${selected.run.id}`}
          {...{busy, startBlockedReason, error, onClose, onConfirm, onNotStarted}}
          action={selected}
        />
      )}
    </PrintFormDialog>
  );
}

function TaskForm({
  action,
  busy,
  startBlockedReason,
  error,
  onClose,
  onConfirm,
  onNotStarted,
}: Omit<TaskProps, "action"> & {action: Action}) {
  const isReview = action.task.kind === "reconcileRun";
  const isManualOutcome =
    action.task.kind === "recordOutcome" && !action.run.tracksPrinterTelemetry;
  const [outcome, setOutcome] = useState<PrintRunOutcome | "">(
    isReview || isManualOutcome ? "" : "completed",
  );
  const canStartRemotely = action.task.kind === "start" && action.run.canStartRemotely;
  return (
    <>
      <DialogContent>
        <Stack spacing={2} sx={{pt: 0.5}}>
          <Typography>
            {action.task.kind === "start" ? action.run.printerName : action.task.subject} ·{" "}
            {printRunLabel(action.run)}
          </Typography>
          {action.task.kind === "start" && (
            <Stack sx={{alignItems: "flex-start"}} spacing={1}>
              {action.task.isOutsideWarehouseHours && (
                <Alert severity="warning">Подтвердите запуск вне рабочего времени склада.</Alert>
              )}
              <Typography>Проверьте свободный стол и материал перед запуском.</Typography>
              <Typography>
                При ручном запуске дождитесь подтверждения, что WMS заняла стол, затем запустите
                печать на принтере.
              </Typography>
              <PrintGCodeButton
                versionId={action.run.plateVersionId}
                runId={action.run.gCodeFileId ? action.run.id : undefined}
                fileName={action.run.fileName}
              />
            </Stack>
          )}
          {action.task.kind === "releaseBed" && (
            <Typography>Подтвердите, что стол свободен.</Typography>
          )}
          {isReview && (
            <Typography>
              Проверьте состояние принтера, стол и историю задания. Если этот прогон не печатался и
              стол свободен, верните его в очередь. Если печать закончилась, укажите её исход.
            </Typography>
          )}
          {isReview && action.run.remotePrinterError && (
            <Alert severity="error">Принтер сообщил об ошибке при выполнении этого прогона.</Alert>
          )}
          {(action.task.kind === "recordOutcome" || isReview) && (
            <TextField
              select
              label="Исход прогона"
              value={outcome}
              disabled={busy}
              onChange={(event) => setOutcome(event.target.value as PrintRunOutcome)}
            >
              <MenuItem value="completed">Завершён</MenuItem>
              <MenuItem value="canceled">Отменён</MenuItem>
              <MenuItem value="failed">Сорван</MenuItem>
            </TextField>
          )}
          {startBlockedReason && action.task.kind === "start" && (
            <Alert severity="info">{startBlockedReason}</Alert>
          )}
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions disableSpacing sx={{flexWrap: "wrap", gap: 1, px: 3, pb: 2}}>
        <Button disabled={busy} onClick={onClose}>
          Отмена
        </Button>
        {isReview && !action.run.observedPrintingAt && (
          <Button disabled={busy} onClick={() => onNotStarted(action.run)}>
            Печать не началась
          </Button>
        )}
        <Button
          variant={canStartRemotely ? "outlined" : "contained"}
          disabled={
            busy || !outcome || (action.task.kind === "start" && Boolean(startBlockedReason))
          }
          onClick={() => outcome && onConfirm(action, outcome)}
        >
          {action.task.kind === "start"
            ? "Занять стол"
            : isReview
              ? "Зафиксировать исход"
              : "Подтвердить"}
        </Button>
        {canStartRemotely && (
          <Button
            variant="contained"
            disabled={busy || Boolean(startBlockedReason)}
            onClick={() => onConfirm(action, "completed", true)}
          >
            Запустить на принтере
          </Button>
        )}
      </DialogActions>
    </>
  );
}
