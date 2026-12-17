import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Box,
  Button,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
} from "@mui/material";
import ExpandMoreIcon from "@mui/icons-material/ExpandMore";
import type {PrintMixLimit, PrintScheduleBoard} from "@/api/types.gen";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {useBackClosable} from "@/hooks/useBackClosable";
import {useRetainedValue} from "@/hooks/useRetainedValue";
import {useId} from "react";
import {scheduleDateTime} from "./scheduleTime";
import PrintShiftSummaryContent from "./PrintShiftSummaryContent";

type Props = {board: PrintScheduleBoard; onSelect: (id: string) => void};

const quantityFormat = new Intl.NumberFormat("ru-RU", {maximumFractionDigits: 2});
const deltaFormat = new Intl.NumberFormat("ru-RU", {
  maximumFractionDigits: 2,
  signDisplay: "exceptZero",
});
const mixLimitLabels: Record<PrintMixLimit, string> = {
  missingRecipe: "Нет действующего состава товара.",
  noCompatiblePlate: "Для недостающих деталей нет опубликованной нарезки на доступных принтерах.",
  noSlot: "Для ещё одного подходящего прогона нет места в смене.",
};

export default function PrintAutoPlanSummary({
  warehouseId,
  open,
  board,
  onSelect,
  onClose,
}: Props & {warehouseId: string; open: boolean; onClose: () => void}) {
  const titleId = useId();
  const [shown, release] = useRetainedValue(open ? true : null);
  useBackClosable(open, onClose);

  return (
    <Dialog
      open={open}
      onClose={onClose}
      aria-labelledby={titleId}
      fullWidth
      maxWidth="md"
      slotProps={{
        transition: {onExited: release},
        paper: {sx: {pointerEvents: open ? undefined : "none"}},
      }}
    >
      <DialogTitle id={titleId}>Сводка смены</DialogTitle>
      <DialogContent>
        {shown && (
          <PrintShiftSummaryContent warehouseId={warehouseId} board={board}>
            <SummaryContent
              board={board}
              onSelect={(id) => {
                onSelect(id);
                onClose();
              }}
            />
          </PrintShiftSummaryContent>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Закрыть</Button>
      </DialogActions>
    </Dialog>
  );
}

function SummaryContent({board, onSelect}: Props) {
  const {autoPlan} = board;
  const format = scheduleDateTime(board.timeZoneId);
  const start = autoPlan?.shiftStartsAt;
  const end = autoPlan?.shiftEndsAt;
  const runs =
    start && end
      ? board.runs.filter(
          ({slot}) =>
            slot &&
            Date.parse(slot.startAt) >= Date.parse(start) &&
            Date.parse(slot.startAt) < Date.parse(end),
        )
      : [];
  const overnight = end
    ? runs.filter(
        ({slot}) =>
          slot &&
          (Date.parse(slot.printEndAt) >= Date.parse(end) ||
            (slot.releaseAt && Date.parse(slot.releaseAt) > Date.parse(end))),
      )
    : [];
  const output = autoPlan?.mix ?? [];
  const total = output.reduce((sum, item) => sum + item.quantity, 0);
  const statusLabel = autoPlan?.isRunning
    ? "Расписание пересчитывается"
    : autoPlan?.isPending
      ? "Скоро пересчёт расписания"
      : null;

  return (
    <Stack spacing={1} sx={{alignItems: "stretch"}}>
      {statusLabel && (
        <Chip
          role="status"
          label={statusLabel}
          size="small"
          color="info"
          sx={{alignSelf: "start"}}
        />
      )}
      {autoPlan?.hasError && (
        <Alert severity="warning">Автоплан не обновился. WMS повторит расчёт автоматически.</Alert>
      )}
      {!statusLabel && !autoPlan?.updatedAt && !autoPlan?.hasError && (
        <Typography color="text.secondary" variant="body2">
          Ожидается первый расчёт.
        </Typography>
      )}
      {start && end ? (
        <Typography variant="body2">
          {format.format(new Date(start))} — {format.format(new Date(end))} · прогонов:{" "}
          {runs.length}
        </Typography>
      ) : (
        autoPlan?.updatedAt && (
          <Typography color="text.secondary" variant="body2">
            Следующей рабочей смены нет.
          </Typography>
        )
      )}
      {output.length > 0 && (
        <Accordion disableGutters elevation={0} variant="outlined" sx={{borderRadius: 1}}>
          <AccordionSummary expandIcon={<ExpandMoreIcon />}>
            <Stack>
              <Typography variant="subtitle2">Отклонения по пропорциям</Typography>
              <Typography variant="body2" color="text.secondary">
                Дополнительный выпуск в смену · {quantityFormat.format(total)} шт.
              </Typography>
            </Stack>
          </AccordionSummary>
          <AccordionDetails>
            <Stack spacing={1.5}>
              <Typography variant="body2" color="text.secondary">
                Цель считается от общего дополнительного выпуска в смену. Факт показывает, сколько
                полных комплектов дали прогоны по действующим пропорциям за предыдущие 14 дней.
                Перенос повышает приоритет товара при подборе прогонов.
              </Typography>
              {output.map((item) => {
                const target = (total * item.percent) / 100;
                const difference = (item.quantity * 100 - total * item.percent) / 100;
                const limit = difference < 0 || total === 0 ? item.limit : undefined;
                return (
                  <Box
                    key={item.catalogItemId}
                    sx={{p: 1.5, border: 1, borderColor: "divider", borderRadius: 1}}
                  >
                    <Typography variant="subtitle2">{item.catalogItemName || "Товар"}</Typography>
                    <Box
                      component="dl"
                      sx={{
                        display: "grid",
                        gridTemplateColumns: {
                          xs: "repeat(2, minmax(0, 1fr))",
                          sm: "repeat(5, minmax(0, 1fr))",
                        },
                        gap: 1,
                        my: 1,
                      }}
                    >
                      {[
                        ["Цель", `${item.percent}% · ${quantityFormat.format(target)} шт.`],
                        ["План", `${quantityFormat.format(item.quantity)} шт.`],
                        ["Отклонение", `${deltaFormat.format(difference)} шт.`],
                        [
                          "Факт прошлых смен",
                          item.actualQuantity == null
                            ? "—"
                            : `${quantityFormat.format(item.actualQuantity)} шт.`,
                        ],
                        ["Перенос в смену", `${quantityFormat.format(item.carryQuantity)} шт.`],
                      ].map(([label, value]) => (
                        <Box key={label}>
                          <Typography component="dt" variant="caption" color="text.secondary">
                            {label}
                          </Typography>
                          <Typography component="dd" variant="body2" sx={{m: 0}}>
                            {value}
                          </Typography>
                        </Box>
                      ))}
                    </Box>
                    {limit && (
                      <Typography variant="body2" color="text.secondary">
                        {mixLimitLabels[limit]}
                      </Typography>
                    )}
                  </Box>
                );
              })}
            </Stack>
          </AccordionDetails>
        </Accordion>
      )}
      {overnight.length > 0 && (
        <Box>
          <Typography variant="subtitle2">Снятие после смены</Typography>
          <Stack direction="row" sx={{flexWrap: "wrap", gap: 0.75}}>
            {overnight.map(({run, slot}) => (
              <Chip
                key={run.id}
                size="small"
                onClick={() => onSelect(run.id)}
                label={`${run.printerName} · ${printRunLabel(run)}${slot?.releaseAt ? ` · ${format.format(new Date(slot.releaseAt))}` : ""}`}
              />
            ))}
          </Stack>
        </Box>
      )}
      {autoPlan?.updatedAt && (
        <Typography variant="caption" color="text.secondary">
          Обновлено {format.format(new Date(autoPlan.updatedAt))}
        </Typography>
      )}
    </Stack>
  );
}
