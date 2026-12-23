import {
  Box,
  Button,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
  useMediaQuery,
} from "@mui/material";
import {useId, useState} from "react";
import type {PrintMainVisit, PrintScheduleBoard} from "@/api/types.gen";
import {useBackClosable} from "@/hooks/useBackClosable";
import {scheduleDateTime} from "./scheduleTime";

type Props = {
  board: PrintScheduleBoard;
  next: PrintMainVisit | undefined;
  now: number;
};

export default function PrintVisitPlan({board, next, now}: Props) {
  const [open, setOpen] = useState(false);
  const titleId = useId();
  const isPhone = useMediaQuery((theme) => theme.breakpoints.down("sm"));
  const close = () => setOpen(false);
  useBackClosable(open, close);
  const format = scheduleDateTime(board.timeZoneId);
  const printers = new Map(board.printers.map(({id, name}) => [id, name]));
  const planned = next ? Date.parse(next.plannedAt) : now;
  const forecast = next?.forecastAt ? Date.parse(next.forecastAt) : planned;
  const seconds = Math.max(0, Math.ceil((planned - now) / 1000));
  const countdown = [
    Math.floor(seconds / 3600),
    String(Math.floor(seconds / 60) % 60).padStart(2, "0"),
    String(seconds % 60).padStart(2, "0"),
  ].join(":");

  return (
    <>
      <Stack
        direction={{xs: "column", sm: "row"}}
        sx={{gap: 1, alignItems: {xs: "flex-start", sm: "center"}}}
      >
        <Box sx={{flex: {sm: 1}, width: {xs: 1, sm: "auto"}, minWidth: 0, minBlockSize: "8.5rem"}}>
          {next ? (
            <>
              <Typography variant="h5" color="primary" sx={{fontVariantNumeric: "tabular-nums"}}>
                {seconds > 0 ? countdown : "Пора на обход"}
              </Typography>
              <Typography variant="body2" color="text.secondary">
                По плану {format.format(planned)}
              </Typography>
              <Typography variant="body2" color="text.secondary" sx={{minBlockSize: "1lh"}}>
                {forecast !== planned && `Прогноз: ${format.format(forecast)}`}
              </Typography>
              <Typography variant="body2" color="text.secondary">
                Готово принтеров: {next.readyPrinterIds.length} из {next.printerIds.length}
              </Typography>
              <Typography variant="body2" color="text.secondary" sx={{minBlockSize: "2lh"}}>
                {next.changeReason}
              </Typography>
            </>
          ) : (
            <Typography variant="body2" color="text.secondary">
              {board.mainVisits.length
                ? "Все основные обходы выполнены"
                : "Основные обходы не запланированы"}
            </Typography>
          )}
        </Box>
        <Button
          size="small"
          aria-haspopup="dialog"
          onClick={() => setOpen(true)}
          sx={{flexShrink: 0}}
        >
          Все обходы смены
        </Button>
      </Stack>
      <Dialog
        open={open}
        onClose={close}
        aria-labelledby={titleId}
        fullWidth
        maxWidth="sm"
        fullScreen={isPhone}
      >
        <DialogTitle id={titleId}>Основные обходы смены</DialogTitle>
        <DialogContent dividers>
          <Stack spacing={2}>
            {board.mainVisits.length === 0 && (
              <Typography color="text.secondary">На смену обходы не запланированы</Typography>
            )}
            {board.mainVisits.map((visit) => {
              const isNext = visit.id === next?.id;
              const ready = new Set(visit.readyPrinterIds);
              const delayed = new Set(visit.delayedPrinterIds);
              return (
                <Box
                  key={visit.id}
                  aria-current={isNext ? "step" : undefined}
                  sx={{borderLeft: 3, borderColor: isNext ? "primary.main" : "divider", pl: 1.5}}
                >
                  <Stack direction="row" sx={{alignItems: "center", gap: 1, flexWrap: "wrap"}}>
                    <Typography variant="subtitle2">
                      По плану {format.format(Date.parse(visit.plannedAt))}
                    </Typography>
                    {isNext && <Chip size="small" color="primary" label="Следующий" />}
                    {visit.completed && <Chip size="small" label="Выполнен" />}
                  </Stack>
                  {visit.forecastAt &&
                    Date.parse(visit.forecastAt) !== Date.parse(visit.plannedAt) && (
                      <Typography variant="body2">
                        Прогноз {format.format(Date.parse(visit.forecastAt))}
                      </Typography>
                    )}
                  {visit.changeReason && (
                    <Typography variant="body2" color="text.secondary">
                      {visit.changeReason}
                    </Typography>
                  )}
                  {visit.printerIds.map((id) => (
                    <Typography key={id} variant="body2" sx={{overflowWrap: "anywhere"}}>
                      {printers.get(id) ?? id}
                      {!visit.completed &&
                        (ready.has(id)
                          ? " · готов"
                          : delayed.has(id)
                            ? " · задерживается"
                            : " · ожидается")}
                    </Typography>
                  ))}
                </Box>
              );
            })}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={close}>Закрыть</Button>
        </DialogActions>
      </Dialog>
    </>
  );
}
