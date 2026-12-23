import {
  Box,
  Button,
  ButtonGroup,
  Chip,
  IconButton,
  Stack,
  Tooltip,
  Typography,
} from "@mui/material";
import {alpha, keyframes} from "@mui/material/styles";
import WavesIcon from "@mui/icons-material/Waves";
import AccessTimeIcon from "@mui/icons-material/AccessTime";
import CheckCircleOutlineIcon from "@mui/icons-material/CheckCircleOutlineOutlined";
import ErrorOutlineIcon from "@mui/icons-material/ErrorOutlineOutlined";
import FullscreenIcon from "@mui/icons-material/Fullscreen";
import FullscreenExitIcon from "@mui/icons-material/FullscreenExit";
import HourglassEmptyIcon from "@mui/icons-material/HourglassEmpty";
import PlayArrowIcon from "@mui/icons-material/PlayArrow";
import WarningAmberIcon from "@mui/icons-material/WarningAmber";
import {useEffect, useRef, useState} from "react";
import {useSnackbar} from "notistack";
import type {PrintRunDto, PrintScheduleBoard, PrintScheduleRun} from "@/api/types.gen";
import {printerTypeLabels} from "@/features/printPlanning/printerTypes";
import {printRunLabel} from "@/features/printPlanning/runLabel";
import {issueLabels, reasonLabels, scheduleAxis, scheduleDateTime} from "./scheduleTime";

const printStripeMotion = keyframes({
  to: {backgroundPositionX: "16px"},
});

type SlotStatus = {
  label: string;
  color: "primary" | "info" | "success" | "warning" | "error" | "secondary" | "neutral";
  icon: typeof AccessTimeIcon;
  stripeSeconds?: number;
};

function slotStatus(run: PrintRunDto, printing: boolean): SlotStatus | undefined {
  if (run.outcome === "failed") return {label: "Срыв", color: "error", icon: ErrorOutlineIcon};
  if (run.outcome === "canceled")
    return {label: "Отменён", color: "neutral", icon: ErrorOutlineIcon};
  if (run.outcome === "completed") {
    if (!run.inspectedAt)
      return {
        label: run.bedReleasedAt ? "Ждёт проверки" : "Ждёт снятия и проверки",
        color: "secondary",
        icon: AccessTimeIcon,
      };
    if (!run.actualOutputs.some(({goodCount}) => goodCount > 0))
      return {label: "Нет годных", color: "error", icon: ErrorOutlineIcon};
    if (
      run.actualOutputs.some(({rejectedCount}) => rejectedCount > 0) ||
      run.expectedOutputs.some(
        ({partId, quantity}) =>
          (run.actualOutputs.find((output) => output.partId === partId)?.goodCount ?? 0) < quantity,
      )
    )
      return {label: "Частичный выпуск", color: "warning", icon: WarningAmberIcon};
    return {label: "Успешно", color: "success", icon: CheckCircleOutlineIcon};
  }
  if (run.remotePrinterError)
    return {label: "Ошибка принтера · требуется сверка", color: "error", icon: ErrorOutlineIcon};
  if (run.remoteNeedsReview)
    return {label: "Нужна сверка", color: "warning", icon: WarningAmberIcon};
  if (run.remoteStartError)
    return {label: "Ошибка запуска", color: "error", icon: ErrorOutlineIcon};
  if (run.remoteStartDeferred)
    return {label: "Ожидается связь", color: "neutral", icon: AccessTimeIcon};
  if (run.remoteUploadPending)
    return {label: "Загружается", color: "info", icon: HourglassEmptyIcon, stripeSeconds: 4};
  if (run.remoteStartPending) return {label: "В очереди", color: "neutral", icon: AccessTimeIcon};
  if (run.remoteStartUnconfirmed)
    return {
      label: "Ждёт подтверждения запуска",
      color: "info",
      icon: HourglassEmptyIcon,
      stripeSeconds: 4,
    };
  if (run.tracksPrinterTelemetry && run.startedAt && !run.observedPrintingAt)
    return {label: "Ждёт старта", color: "info", icon: HourglassEmptyIcon, stripeSeconds: 4};
  if (printing)
    return {label: "Печатается", color: "primary", icon: PlayArrowIcon, stripeSeconds: 2};
}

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
  focusRunKey: string | null;
  selectedPrinterId: string | null;
  onSelect: (id: string) => void;
  onSelectPrinter: (id: string) => void;
};

export default function PrintTimeline({
  board,
  selected,
  focusRunKey,
  selectedPrinterId,
  onSelect,
  onSelectPrinter,
}: Props) {
  const timelineRef = useRef<HTMLDivElement>(null);
  const [fullscreen, setFullscreen] = useState(false);
  const {enqueueSnackbar} = useSnackbar();
  useEffect(() => {
    function syncFullscreen() {
      setFullscreen(document.fullscreenElement === timelineRef.current);
    }

    document.addEventListener("fullscreenchange", syncFullscreen);
    return () => document.removeEventListener("fullscreenchange", syncFullscreen);
  }, []);

  async function toggleFullscreen() {
    const timeline = timelineRef.current;
    if (!timeline) return;
    try {
      if (document.fullscreenElement === timeline) await document.exitFullscreen();
      else await timeline.requestFullscreen();
    } catch {
      enqueueSnackbar("Полноэкранный режим недоступен", {variant: "info"});
    }
  }

  const fullscreenLabel = fullscreen ? "Выйти из полноэкранного режима" : "Развернуть график";
  const tooltipContainer = fullscreen ? () => timelineRef.current : undefined;
  const now = Date.parse(board.asOf);
  const boundaries = board.dayBoundaries.map((boundary) => Date.parse(boundary));
  const maxDay = boundaries.length - 1;
  const today = boundaries.findLastIndex((boundary) => boundary <= now);
  function selectedDay() {
    const slot = board.runs.find(({run}) => run.id === selected)?.slot;
    if (!slot) return today;
    const start = Date.parse(slot.startAt);
    const release = slot.releaseAt ? Date.parse(slot.releaseAt) : boundaries[maxDay];
    if (start >= boundaries[maxDay] || release <= boundaries[0]) return today;
    return Math.max(
      0,
      boundaries.findLastIndex((boundary) => boundary <= start),
    );
  }
  const [viewDay, setViewDay] = useState(selectedDay);
  const [focusedRunKey, setFocusedRunKey] = useState(focusRunKey);
  if (focusRunKey && focusRunKey !== focusedRunKey) {
    setFocusedRunKey(focusRunKey);
    setViewDay(selectedDay());
  }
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
    <Stack
      ref={timelineRef}
      spacing={1.5}
      sx={{
        "&:fullscreen": {
          bgcolor: "background.default",
          p: {xs: 1.5, md: 3},
          overflow: "auto",
        },
      }}
    >
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", alignItems: "center", flexShrink: 0}}>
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
        {document.fullscreenEnabled && (
          <Tooltip title={fullscreenLabel} slotProps={{popper: {container: tooltipContainer}}}>
            <IconButton
              aria-label={fullscreenLabel}
              size="small"
              onClick={toggleFullscreen}
              sx={{ml: "auto"}}
            >
              {fullscreen ? <FullscreenExitIcon /> : <FullscreenIcon />}
            </IconButton>
          </Tooltip>
        )}
      </Stack>
      <Box
        role="region"
        aria-label="Шкала печати по принтерам"
        tabIndex={0}
        sx={{
          overflow: "auto",
          maxBlockSize: fullscreen ? "none" : "min(55dvh, 36rem)",
          flex: fullscreen ? "1 0 0" : undefined,
          minBlockSize: fullscreen ? 72 : undefined,
          border: 1,
          borderColor: "divider",
          borderRadius: 2,
        }}
      >
        <Box
          sx={{
            minWidth: {xs: 820, sm: 1050},
            display: "grid",
            gridTemplateColumns: {xs: "108px minmax(0, 1fr)", sm: "176px minmax(0, 1fr)"},
          }}
        >
          <Box sx={{...printerCell, top: 0, zIndex: 5}}>
            <Typography variant="subtitle2">Принтер</Typography>
          </Box>
          <Box
            sx={{
              position: "sticky",
              top: 0,
              minHeight: 38,
              overflow: "clip",
              zIndex: 4,
              bgcolor: "background.paper",
              borderBottom: 1,
              borderColor: "divider",
            }}
          >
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
                slotProps={{popper: {container: tooltipContainer}}}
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
              tooltipContainer={tooltipContainer}
            />
          ))}
          {board.printers.length === 0 && (
            <Typography
              variant="body2"
              color="text.secondary"
              sx={{
                gridColumn: "1 / -1",
                position: "sticky",
                left: 0,
                justifySelf: "start",
                px: 1.5,
                minBlockSize: 72,
                alignContent: "center",
              }}
            >
              На складе нет принтеров для расписания
            </Typography>
          )}
        </Box>
      </Box>
      <Stack direction="row" sx={{gap: 1, flexWrap: "wrap", alignItems: "center", flexShrink: 0}}>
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
      <Stack
        spacing={1}
        sx={{
          p: 1.5,
          border: 1,
          borderColor: "divider",
          borderRadius: 2,
          display: fullscreen ? "none" : undefined,
        }}
      >
        <Typography variant="subtitle2">Прогоны без слота · {unscheduled.length}</Typography>
        <Stack
          direction="row"
          sx={{gap: 1, alignItems: "center", minHeight: 44, overflowX: "auto", p: 0.75}}
        >
          {unscheduled.length === 0 ? (
            <Typography variant="body2" color="text.secondary">
              Нет прогонов без слота
            </Typography>
          ) : (
            unscheduled.map((row) => (
              <Chip
                key={row.run.id}
                id={`print-timeline-run-${row.run.id}`}
                label={printRunLabel(row.run)}
                onClick={() => onSelect(row.run.id)}
                variant={selected === row.run.id ? "filled" : "outlined"}
                color={selected === row.run.id ? "primary" : "default"}
                sx={selected === row.run.id ? selectedRunOutline : undefined}
              />
            ))
          )}
        </Stack>
      </Stack>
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

type RowProps = Omit<Props, "focusRunKey"> & {
  printer: PrintScheduleBoard["printers"][number];
  runs: PrintScheduleRun[];
  start: number;
  end: number;
  now: number;
  ticks: number[];
  percentage: (at: number) => number;
  breakPositions: {start: number; position: number}[];
  tooltipContainer: (() => HTMLDivElement | null) | undefined;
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
  tooltipContainer,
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
          minHeight: 72,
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
          const status = slotStatus(run, printing);
          const StatusIcon = status?.icon;
          const statusColor = status?.color ?? "neutral";
          const plateName = run.plateName || "Ручной прогон";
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
              describeChild
              placement="top"
              slotProps={{
                popper: {container: tooltipContainer},
                tooltip: {
                  sx: {
                    maxWidth: 340,
                    p: 1.5,
                    bgcolor: "background.paper",
                    color: "text.primary",
                    border: 1,
                    borderColor: "divider",
                    boxShadow: 4,
                  },
                },
              }}
              title={
                <Stack spacing={0.75}>
                  {status && StatusIcon && (
                    <Stack direction="row" spacing={0.5} sx={{alignItems: "center"}}>
                      <StatusIcon
                        sx={{
                          fontSize: 16,
                          color:
                            statusColor === "neutral" ? "text.secondary" : `${statusColor}.main`,
                        }}
                      />
                      <Typography variant="caption">{status.label}</Typography>
                    </Stack>
                  )}
                  <Typography variant="subtitle2" sx={{overflowWrap: "anywhere"}}>
                    {plateName}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    {run.printerName} · {formatter.format(begin)}
                    {run.plateVersionNumber != null && ` · версия ${run.plateVersionNumber}`}
                  </Typography>
                  <Typography variant="caption">
                    {issues.map((issue) => issueLabels[issue]).join(" · ") ||
                      reasonLabels[slot.reason]}
                  </Typography>
                </Stack>
              }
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
                  minWidth: 26,
                  pl: 0.75,
                  pr: 0.25,
                  py: 0,
                  display: "flex",
                  flexDirection: "column",
                  justifyContent: "center",
                  textAlign: "left",
                  borderRadius: 1,
                  border: isSelected ? 3 : 1,
                  overflow: "hidden",
                  borderColor: isSelected
                    ? selectedRunColor
                    : (statusBorderColor ?? "primary.main"),
                  borderTopColor: statusBorderColor,
                  bgcolor: alpha(
                    statusColor === "neutral"
                      ? theme.palette.text.primary
                      : theme.palette[statusColor].main,
                    statusColor === "primary" ? 0.18 : 0.1,
                  ),
                  color: "text.primary",
                  cursor: "pointer",
                  zIndex: isSelected ? 2 : undefined,
                })}
              >
                {!unconfirmed && (
                  <Box
                    sx={{
                      position: "absolute",
                      top: 0,
                      bottom: 0,
                      left: 0,
                      width: `${runPosition(printEnd)}%`,
                      bgcolor: "action.hover",
                      borderRight: "1px dashed",
                      borderColor: "divider",
                      pointerEvents: "none",
                    }}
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
                {status?.stripeSeconds && (
                  <Box
                    component="span"
                    aria-hidden="true"
                    sx={(theme) => {
                      const color =
                        statusColor === "info"
                          ? theme.palette.info.main
                          : theme.palette.primary.main;
                      return {
                        position: "absolute",
                        bottom: 0,
                        left: 0,
                        right: 0,
                        height: 4,
                        pointerEvents: "none",
                        bgcolor: alpha(color, 0.3),
                        backgroundImage: `linear-gradient(135deg, ${color} 25%, transparent 25%, transparent 50%, ${color} 50%, ${color} 75%, transparent 75%)`,
                        backgroundSize: "16px 16px",
                        "@media (prefers-reduced-motion: no-preference)": {
                          animation: `${printStripeMotion} ${status.stripeSeconds}s linear infinite`,
                        },
                      };
                    }}
                  />
                )}
                <Box
                  component="span"
                  sx={{position: "relative", display: "flex", flexDirection: "column"}}
                >
                  {status && StatusIcon && (
                    <Box component="span" sx={{display: "flex", alignItems: "center", gap: 0.5}}>
                      <StatusIcon
                        sx={{
                          fontSize: 12,
                          flexShrink: 0,
                          color:
                            statusColor === "neutral" ? "text.secondary" : `${statusColor}.main`,
                        }}
                      />
                      <Typography component="span" variant="caption" noWrap sx={{lineHeight: 1.15}}>
                        {status.label}
                      </Typography>
                    </Box>
                  )}
                  <Typography
                    component="span"
                    variant="caption"
                    noWrap
                    sx={{fontWeight: "medium", lineHeight: 1.3}}
                  >
                    {plateName}
                  </Typography>
                  {isPinned && (
                    <Typography
                      component="span"
                      variant="caption"
                      color="text.secondary"
                      noWrap
                      sx={{lineHeight: 1.15}}
                    >
                      Закреплён
                    </Typography>
                  )}
                </Box>
              </Box>
            </Tooltip>
          );
        })}
      </Box>
    </>
  );
}
