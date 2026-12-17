import {Box, Button, ButtonGroup, Chip, Stack, Tooltip, Typography} from "@mui/material";
import {alpha, keyframes} from "@mui/material/styles";
import WavesIcon from "@mui/icons-material/Waves";
import {useState} from "react";
import type {PrintScheduleBoard, PrintScheduleRun} from "@/api/types.gen";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {issueLabels, reasonLabels, scheduleAxis, scheduleDateTime} from "./scheduleTime";

const printStripeMotion = keyframes({
  to: {backgroundPositionX: "16px"},
});

const HOUR = 3600000;

const selectionOutline = {
  outline: "3px solid",
  outlineOffset: 1,
};

const selectedRunColor = "success.main";
const selectedRunOutline = {...selectionOutline, outlineColor: selectedRunColor};

type Props = {
  board: PrintScheduleBoard;
  selected: string | null;
  selectedPrinterId: string | null;
  onSelect: (id: string) => void;
  onSelectPrinter: (id: string) => void;
};

export default function PrintTimeline({
  board,
  selected,
  selectedPrinterId,
  onSelect,
  onSelectPrinter,
}: Props) {
  const now = Date.parse(board.asOf);
  const boundaries = board.dayBoundaries.map((boundary) => Date.parse(boundary));
  const maxDay = boundaries.length - 1;
  const today = boundaries.findLastIndex((boundary) => boundary <= now);
  const [viewDay, setViewDay] = useState(() => {
    const slot = board.runs.find(({run}) => run.id === selected)?.slot;
    if (!slot) return today;
    const start = Date.parse(slot.startAt);
    const release = slot.releaseAt ? Date.parse(slot.releaseAt) : boundaries[maxDay];
    if (start >= boundaries[maxDay] || release <= boundaries[0]) return today;
    return Math.max(
      0,
      boundaries.findLastIndex((boundary) => boundary <= start),
    );
  });
  const [days, setDays] = useState(1);
  const [compress, setCompress] = useState(false);
  const lastViewDay = Math.max(0, maxDay - days);
  const offset = Math.min(viewDay, lastViewDay);
  const endDay = Math.min(offset + days, maxDay);
  const start = boundaries[offset];
  const end = boundaries[endDay];
  const isWeek = days === 7;
  const tickInterval = (days === 1 ? 2 : 6) * HOUR;
  const axis = scheduleAxis(
    start,
    end,
    compress && board.isWorkScheduleConfigured ? board.workPeriods : null,
  );
  const {percentage, breaks} = axis;
  const regularTicks = isWeek
    ? boundaries.slice(offset, endDay)
    : Array.from(
        {length: Math.ceil((end - start) / tickInterval)},
        (_, index) => start + index * tickInterval,
      );
  const ticks =
    isWeek || !breaks.length
      ? regularTicks
      : Array.from(
          new Set([
            ...regularTicks.filter(
              (tick) => !breaks.some((gap) => gap.start <= tick && tick < gap.end),
            ),
            ...breaks.flatMap((gap) => [gap.start, gap.end]).filter((at) => at > start && at < end),
          ]),
        ).sort((left, right) => left - right);
  const breakPositions = breaks.map((gap) => ({
    ...gap,
    position: (percentage(gap.start) + percentage(gap.end)) / 2,
  }));
  const tickLabels: number[] = [];
  for (const tick of ticks) {
    const previous = tickLabels.at(-1);
    if (!breaks.length || previous === undefined || percentage(tick) - percentage(previous) >= 7) {
      tickLabels.push(tick);
    }
  }
  const format = scheduleDateTime(board.timeZoneId);
  const tickFormat = isWeek
    ? new Intl.DateTimeFormat("ru-RU", {timeZone: board.timeZoneId, day: "numeric", month: "short"})
    : format;
  const unscheduled = board.runs.filter((row) => row.slot === null);

  return (
    <Stack spacing={1.5}>
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", alignItems: "center"}}>
        <ButtonGroup size="small" aria-label="Навигация по расписанию">
          <Button disabled={offset === 0} onClick={() => setViewDay(Math.max(0, offset - days))}>
            Назад
          </Button>
          <Button onClick={() => setViewDay(today)}>Сегодня</Button>
          <Button
            disabled={offset >= lastViewDay}
            onClick={() => setViewDay(Math.min(offset + days, lastViewDay))}
          >
            Вперёд
          </Button>
        </ButtonGroup>
        <ButtonGroup size="small" aria-label="Масштаб расписания">
          {[1, 2, 3, 7].map((value) => (
            <Button
              key={value}
              variant={days === value ? "contained" : "outlined"}
              aria-pressed={days === value}
              onClick={() => setDays(value)}
            >
              {value} {value === 1 ? "день" : value < 5 ? "дня" : "дней"}
            </Button>
          ))}
        </ButtonGroup>
        <Button
          size="small"
          variant={compress ? "contained" : "outlined"}
          startIcon={<WavesIcon />}
          aria-pressed={compress && board.isWorkScheduleConfigured}
          disabled={!board.isWorkScheduleConfigured}
          onClick={() => setCompress(!compress)}
        >
          Сжать нерабочее время
        </Button>
        <Typography color="text.secondary" variant="body2">
          {format.format(start)} — {format.format(end)} · {board.timeZoneId}
        </Typography>
      </Stack>
      <Box sx={{overflowX: "auto", border: 1, borderColor: "divider", borderRadius: 2}}>
        <Box sx={{minWidth: 1050, display: "grid", gridTemplateColumns: "176px minmax(0, 1fr)"}}>
          <Box sx={printerCell}>
            <Typography variant="subtitle2">Принтер</Typography>
          </Box>
          <Box sx={{position: "relative", minHeight: 38, overflow: "clip"}}>
            {tickLabels.map((tick) => (
              <Typography
                key={tick}
                variant="caption"
                sx={{
                  position: "absolute",
                  left: `${percentage(tick)}%`,
                  top: breaks.length ? 1 : 8,
                  pl: 0.75,
                  whiteSpace: "nowrap",
                  color: "text.secondary",
                }}
              >
                {tickFormat.format(tick)}
              </Typography>
            ))}
            {breakPositions.map(({start, end, position}) => (
              <Tooltip
                key={start}
                title={`Нерабочее время · ${format.format(start)} — ${format.format(end)}`}
              >
                <WavesIcon
                  aria-label="Сжатый нерабочий интервал"
                  sx={{
                    position: "absolute",
                    left: `clamp(8px, ${position}%, calc(100% - 8px))`,
                    bottom: 0,
                    transform: "translateX(-50%)",
                    fontSize: 16,
                    color: "text.secondary",
                  }}
                />
              </Tooltip>
            ))}
          </Box>
          {board.printers.map((printer) => (
            <Row
              key={printer.id}
              printer={printer}
              runs={board.runs.filter((row) => row.slot?.printerId === printer.id)}
              selected={selected}
              selectedPrinterId={selectedPrinterId}
              onSelect={onSelect}
              onSelectPrinter={onSelectPrinter}
              board={board}
              start={start}
              end={end}
              now={now}
              ticks={ticks}
              percentage={percentage}
              breakPositions={breakPositions}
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
                label={printRunLabel(row.run)}
                onClick={() => onSelect(row.run.id)}
                variant={selected === row.run.id ? "filled" : "outlined"}
                color={selected === row.run.id ? "primary" : "default"}
                sx={selected === row.run.id ? selectedRunOutline : undefined}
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
  percentage: (at: number) => number;
  breakPositions: {start: number; position: number}[];
};

function Row({
  printer,
  runs,
  selected,
  selectedPrinterId,
  onSelect,
  onSelectPrinter,
  board,
  start,
  end,
  now,
  ticks,
  percentage,
  breakPositions,
}: RowProps) {
  const bounds = (from: number, to: number) => ({
    left: `${percentage(Math.max(start, from))}%`,
    width: `${Math.max(0, percentage(Math.min(end, to)) - percentage(Math.max(start, from)))}%`,
  });
  const formatter = scheduleDateTime(board.timeZoneId);
  const hasSelectedRun = runs.some(({run}) => run.id === selected);

  return (
    <>
      <Box sx={printerCell}>
        <Button
          size="small"
          variant={selectedPrinterId === printer.id ? "contained" : "text"}
          aria-pressed={selectedPrinterId === printer.id}
          onClick={() => onSelectPrinter(printer.id)}
          sx={{
            p: 0.25,
            minWidth: 0,
            textAlign: "left",
            overflowWrap: "anywhere",
            ...(hasSelectedRun && {...selectionOutline, outlineColor: "primary.main"}),
          }}
        >
          {printer.name}
        </Button>
        <Typography component="div" variant="caption" color="text.secondary">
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
        {board.workPeriods
          .filter((period) => Date.parse(period.start) < end && Date.parse(period.end) > start)
          .map((period) => (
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
              left: `${percentage(tick)}%`,
              borderLeft: 1,
              borderColor: "divider",
            }}
          />
        ))}
        {breakPositions.map(({start, position}) => (
          <Box
            key={start}
            sx={{
              position: "absolute",
              insetBlock: 0,
              left: `${position}%`,
              borderLeft: "1px dashed",
              borderColor: "text.disabled",
            }}
          />
        ))}
        {now >= start && now < end && (
          <Box
            sx={{
              position: "absolute",
              insetBlock: 0,
              left: `${percentage(now)}%`,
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
          const printing =
            active &&
            !run.remotePrinterError &&
            now >= printStart &&
            now < printEnd &&
            (!run.tracksPrinterTelemetry || Boolean(run.observedPrintingAt));
          const status = run.remotePrinterError
            ? "Ошибка принтера · требуется сверка"
            : run.remoteNeedsReview
              ? "Требуется сверка"
              : run.remoteStartUnconfirmed
                ? run.remoteStartPending
                  ? "Подготовка к запуску"
                  : "Запуск не подтверждён"
                : null;
          const progressAt =
            active &&
            printEnd > printStart &&
            (!run.tracksPrinterTelemetry || run.observedPrintingAt)
              ? Math.min(printEnd, Math.max(printStart, now))
              : printStart;
          const visibleStart = Math.max(start, begin);
          const visibleEnd = Math.min(end, release);
          const runWidth = percentage(visibleEnd) - percentage(visibleStart);
          const runPosition = (at: number) =>
            runWidth > 0
              ? ((percentage(Math.max(visibleStart, Math.min(visibleEnd, at))) -
                  percentage(visibleStart)) /
                  runWidth) *
                100
              : 0;
          const isSelected = selected === run.id;
          const statusBorderColor =
            run.remotePrinterError || issues.length
              ? "error.main"
              : unconfirmed
                ? "warning.main"
                : undefined;
          return (
            <Tooltip
              key={run.id}
              title={`${printing ? "Печатается · " : ""}${printRunLabel(run)} · ${formatter.format(begin)}. ${status ?? (issues.map((issue) => issueLabels[issue]).join(". ") || reasonLabels[slot.reason])}`}
            >
              <Box
                component="button"
                id={`print-timeline-run-${run.id}`}
                type="button"
                onClick={() => onSelect(run.id)}
                aria-pressed={isSelected}
                sx={(theme) => ({
                  ...bounds(begin, release),
                  position: "absolute",
                  top: 10,
                  bottom: 10,
                  minWidth: 20,
                  px: 0.75,
                  textAlign: "left",
                  borderRadius: 1,
                  border: isSelected ? 3 : 1,
                  overflow: "hidden",
                  borderColor: isSelected
                    ? selectedRunColor
                    : (statusBorderColor ?? "primary.main"),
                  borderTopColor: statusBorderColor,
                  bgcolor: alpha(theme.palette.primary.main, isSelected ? 0.32 : 0.18),
                  color: "text.primary",
                  cursor: "pointer",
                  zIndex: isSelected ? 2 : undefined,
                })}
              >
                {!unconfirmed && (
                  <Box
                    sx={(theme) => ({
                      position: "absolute",
                      top: 0,
                      bottom: 0,
                      left: 0,
                      width: `${runPosition(printEnd)}%`,
                      bgcolor: alpha(theme.palette.primary.main, 0.14),
                      borderRight: "1px dashed",
                      borderColor: "primary.main",
                      pointerEvents: "none",
                    })}
                  />
                )}
                {progressAt > printStart && (
                  <Box
                    sx={{
                      position: "absolute",
                      insetBlock: 0,
                      left: `${runPosition(printStart)}%`,
                      width: `${runPosition(progressAt) - runPosition(printStart)}%`,
                      bgcolor: "action.selected",
                      pointerEvents: "none",
                    }}
                  />
                )}
                {printing && (
                  <Box
                    component="span"
                    aria-hidden="true"
                    sx={(theme) => ({
                      position: "absolute",
                      bottom: 0,
                      left: 0,
                      right: 0,
                      height: 4,
                      pointerEvents: "none",
                      bgcolor: alpha(theme.palette.primary.main, 0.3),
                      backgroundImage: `linear-gradient(135deg, ${theme.palette.primary.main} 25%, transparent 25%, transparent 50%, ${theme.palette.primary.main} 50%, ${theme.palette.primary.main} 75%, transparent 75%)`,
                      backgroundSize: "16px 16px",
                      "@media (prefers-reduced-motion: no-preference)": {
                        animation: `${printStripeMotion} 2s linear infinite`,
                      },
                    })}
                  />
                )}
                <Typography
                  component="span"
                  variant="caption"
                  noWrap
                  sx={{position: "relative", display: "block"}}
                >
                  {printing && "Печатается · "}
                  {printRunLabel(run)}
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
