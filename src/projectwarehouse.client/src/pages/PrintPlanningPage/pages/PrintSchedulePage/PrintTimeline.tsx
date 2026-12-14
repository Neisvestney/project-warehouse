import {Box, Button, ButtonGroup, Chip, Stack, Tooltip, Typography} from "@mui/material";
import {alpha} from "@mui/material/styles";
import {useState} from "react";
import type {PrintScheduleBoard, PrintScheduleRun} from "@/api/types.gen";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {issueLabels, reasonLabels, scheduleDateTime} from "./scheduleTime";

const HOUR = 3600000;

type Props = {
  board: PrintScheduleBoard;
  selected: string | null;
  onSelect: (id: string) => void;
};

export default function PrintTimeline({board, selected, onSelect}: Props) {
  const [offset, setOffset] = useState(() => {
    const slot = board.runs.find(({run}) => run.id === selected)?.slot;
    if (!slot) return 0;
    const start = Date.parse(slot.startAt);
    const day = board.dayBoundaries.findIndex((boundary) => Date.parse(boundary) > start) - 1;
    return Math.max(0, day);
  });
  const [days, setDays] = useState(1);
  const maxDay = board.dayBoundaries.length - 1;
  const endDay = Math.min(offset + days, maxDay);
  const start = Date.parse(board.dayBoundaries[offset]);
  const end = Date.parse(board.dayBoundaries[endDay]);
  const isWeek = days === 7;
  const tickInterval = (days === 1 ? 2 : 6) * HOUR;
  const ticks = isWeek
    ? board.dayBoundaries.slice(offset, endDay).map((boundary) => Date.parse(boundary))
    : Array.from(
        {length: Math.ceil((end - start) / tickInterval)},
        (_, index) => start + index * tickInterval,
      );
  const format = scheduleDateTime(board.timeZoneId);
  const tickFormat = isWeek
    ? new Intl.DateTimeFormat("ru-RU", {timeZone: board.timeZoneId, day: "numeric", month: "short"})
    : format;
  const now = Date.parse(board.asOf);
  const percentage = (at: number) => ((at - start) / (end - start)) * 100;
  const unscheduled = board.runs.filter((row) => row.slot === null);

  return (
    <Stack spacing={1.5}>
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", alignItems: "center"}}>
        <ButtonGroup size="small" aria-label="Навигация по расписанию">
          <Button disabled={offset === 0} onClick={() => setOffset(Math.max(0, offset - days))}>
            Назад
          </Button>
          <Button onClick={() => setOffset(0)}>Сегодня</Button>
          <Button
            disabled={offset + days >= maxDay}
            onClick={() => setOffset(Math.min(offset + days, maxDay - 1))}
          >
            Вперёд
          </Button>
        </ButtonGroup>
        <ButtonGroup size="small" aria-label="Масштаб расписания">
          {[1, 3, 7].map((value) => (
            <Button
              key={value}
              variant={days === value ? "contained" : "outlined"}
              onClick={() => setDays(value)}
            >
              {value} {value === 1 ? "день" : value === 3 ? "дня" : "дней"}
            </Button>
          ))}
        </ButtonGroup>
        <Typography color="text.secondary" variant="body2">
          {format.format(start)} — {format.format(end)} · {board.timeZoneId}
        </Typography>
      </Stack>
      <Box sx={{overflowX: "auto", border: 1, borderColor: "divider", borderRadius: 2}}>
        <Box sx={{minWidth: 1050, display: "grid", gridTemplateColumns: "176px minmax(0, 1fr)"}}>
          <Box sx={printerCell}>
            <Typography variant="subtitle2">Принтер</Typography>
          </Box>
          <Box sx={{position: "relative", minHeight: 34}}>
            {ticks.map((tick) => (
              <Typography
                key={tick}
                variant="caption"
                sx={{
                  position: "absolute",
                  left: `${percentage(tick)}%`,
                  top: 8,
                  pl: 0.75,
                  whiteSpace: "nowrap",
                  color: "text.secondary",
                }}
              >
                {tickFormat.format(tick)}
              </Typography>
            ))}
          </Box>
          {board.printers.map((printer) => (
            <Row
              key={printer.id}
              printer={printer}
              runs={board.runs.filter((row) => row.slot?.printerId === printer.id)}
              selected={selected}
              onSelect={onSelect}
              board={board}
              start={start}
              end={end}
              now={now}
              ticks={ticks}
            />
          ))}
        </Box>
      </Box>
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", alignItems: "center"}}>
        <Chip
          size="small"
          variant="outlined"
          label="Отдельный участок после печати — ожидание снятия"
        />
        <Chip
          size="small"
          variant="outlined"
          color="primary"
          label="Подсветка фона — рабочее время"
        />
      </Stack>
      {unscheduled.length > 0 && (
        <Stack spacing={1} sx={{p: 1.5, border: 1, borderColor: "divider", borderRadius: 2}}>
          <Typography variant="subtitle2">Без слота · {unscheduled.length}</Typography>
          <Stack direction="row" sx={{gap: 1, flexWrap: "wrap"}}>
            {unscheduled.map((row) => (
              <Chip
                key={row.run.id}
                id={`print-timeline-run-${row.run.id}`}
                label={`${row.run.plateName} · v${row.run.plateVersionNumber}`}
                onClick={() => onSelect(row.run.id)}
                variant={selected === row.run.id ? "filled" : "outlined"}
                color={selected === row.run.id ? "primary" : "default"}
              />
            ))}
          </Stack>
        </Stack>
      )}
    </Stack>
  );
}

const printerCell = {
  px: 1.5,
  py: 0.75,
  position: "sticky",
  left: 0,
  zIndex: 3,
  bgcolor: "background.paper",
  borderBottom: 1,
  borderRight: 1,
  borderColor: "divider",
};

type RowProps = Props & {
  printer: PrintScheduleBoard["printers"][number];
  runs: PrintScheduleRun[];
  start: number;
  end: number;
  now: number;
  ticks: number[];
};

function Row({printer, runs, selected, onSelect, board, start, end, now, ticks}: RowProps) {
  const width = (time: number) => ((time - start) / (end - start)) * 100;
  const bounds = (from: number, to: number) => ({
    left: `${width(Math.max(start, from))}%`,
    width: `${Math.max(0, width(Math.min(end, to)) - width(Math.max(start, from)))}%`,
  });
  const formatter = scheduleDateTime(board.timeZoneId);

  return (
    <>
      <Box sx={printerCell}>
        <Typography variant="body2" sx={{fontWeight: 650}}>
          {printer.name}
        </Typography>
        <Typography variant="caption" color="text.secondary">
          {printer.isActive ? printerTypeLabels[printer.type] : "Недоступен для назначения"}
        </Typography>
      </Box>
      <Box
        sx={{
          position: "relative",
          minHeight: 62,
          borderBottom: 1,
          borderColor: "divider",
          overflow: "hidden",
        }}
      >
        {board.workPeriods.map((period) => (
          <Box
            key={period.start}
            sx={(theme) => ({
              ...bounds(Date.parse(period.start), Date.parse(period.end)),
              position: "absolute",
              insetBlock: 0,
              bgcolor: alpha(theme.palette.primary.main, 0.075),
            })}
          />
        ))}
        {ticks.map((tick) => (
          <Box
            key={tick}
            sx={{
              position: "absolute",
              insetBlock: 0,
              left: `${width(tick)}%`,
              borderLeft: 1,
              borderColor: "divider",
            }}
          />
        ))}
        {now >= start && now < end && (
          <Box
            sx={{
              position: "absolute",
              insetBlock: 0,
              left: `${width(now)}%`,
              borderLeft: 2,
              borderColor: "error.main",
              zIndex: 1,
            }}
          />
        )}
        {runs.map(({run, slot, isPinned, issues}) => {
          if (!slot) return null;
          const begin = Date.parse(slot.startAt);
          const printStart = slot.printStartAt ? Date.parse(slot.printStartAt) : begin;
          const printEnd = Date.parse(slot.printEndAt);
          const release = slot.releaseAt ? Date.parse(slot.releaseAt) : Date.parse(board.endsAt);
          if (begin >= end || release <= start) return null;
          const unconfirmed = run.remoteStartUnconfirmed || run.remoteNeedsReview;
          const active = !unconfirmed && run.startedAt !== null && run.outcome === null;
          const status = run.remotePrinterError
            ? "Ошибка принтера · требуется сверка"
            : run.remoteNeedsReview
              ? "Требуется сверка"
              : run.remoteStartUnconfirmed
                ? run.remoteStartPending
                  ? "Подготовка к запуску"
                  : "Запуск не подтверждён"
                : null;
          const progress =
            active &&
            printEnd > printStart &&
            (!run.tracksPrinterTelemetry || run.observedPrintingAt)
              ? Math.min(1, Math.max(0, (now - printStart) / (printEnd - printStart)))
              : 0;
          return (
            <Tooltip
              key={run.id}
              title={`${run.plateName} · v${run.plateVersionNumber} · ${formatter.format(begin)}. ${status ?? (issues.map((issue) => issueLabels[issue]).join(". ") || reasonLabels[slot.reason])}`}
            >
              <Box
                component="button"
                id={`print-timeline-run-${run.id}`}
                type="button"
                onClick={() => onSelect(run.id)}
                aria-pressed={selected === run.id}
                sx={(theme) => ({
                  ...bounds(begin, release),
                  position: "absolute",
                  top: 10,
                  bottom: 10,
                  minWidth: 20,
                  px: 0.75,
                  textAlign: "left",
                  borderRadius: 1,
                  border: 1,
                  overflow: "hidden",
                  borderColor:
                    run.remotePrinterError || issues.length
                      ? "error.main"
                      : unconfirmed
                        ? "warning.main"
                        : "primary.main",
                  bgcolor: alpha(theme.palette.primary.main, 0.18),
                  color: "text.primary",
                  cursor: "pointer",
                  outline:
                    selected === run.id ? `2px solid ${theme.palette.primary.main}` : undefined,
                  zIndex: selected === run.id ? 2 : undefined,
                })}
              >
                {!unconfirmed && (
                  <Box
                    sx={(theme) => ({
                      position: "absolute",
                      top: 0,
                      bottom: 0,
                      left: 0,
                      width: `${Math.max(0, (Math.min(end, printEnd) - Math.max(start, begin)) / (Math.min(end, release) - Math.max(start, begin))) * 100}%`,
                      bgcolor: alpha(theme.palette.primary.main, 0.14),
                      borderRight: "1px dashed",
                      borderColor: "primary.main",
                      pointerEvents: "none",
                    })}
                  >
                    {active && (
                      <Box
                        sx={{
                          width: `${progress * 100}%`,
                          height: "100%",
                          bgcolor: "action.selected",
                        }}
                      />
                    )}
                  </Box>
                )}
                <Typography
                  component="span"
                  variant="caption"
                  noWrap
                  sx={{position: "relative", display: "block"}}
                >
                  {run.plateName} · v{run.plateVersionNumber}
                  {status && ` · ${status}`}
                  {isPinned ? " · закреплён" : ""}
                </Typography>
              </Box>
            </Tooltip>
          );
        })}
      </Box>
    </>
  );
}
