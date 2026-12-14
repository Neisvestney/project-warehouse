import {Box, Typography} from "@mui/material";
import type {PrintRunDto, PrintScheduleSlot} from "@/api/types.gen";

type Props = {
  run: PrintRunDto;
  slot?: PrintScheduleSlot | null;
  timeZone?: string;
};

const outcomeEvents = {
  completed: "Печать завершена",
  canceled: "Прогон отменён",
  failed: "Зафиксирован срыв печати",
};

export default function PrintRunTimeline({run, slot, timeZone}: Props) {
  const format = new Intl.DateTimeFormat("ru-RU", {
    timeZone,
    dateStyle: "medium",
    timeStyle: "medium",
  });
  const forecast = run.remoteStartUnconfirmed || run.remoteNeedsReview ? null : slot;
  const events: {at: string | null | undefined; label: string; planned?: boolean}[] = [
    {at: run.createdAt, label: "Прогон создан"},
    {
      at:
        run.operatorStartedAt ??
        (!run.tracksPrinterTelemetry || run.remoteStartPending ? run.startedAt : null),
      label:
        run.startedAt && !run.tracksPrinterTelemetry
          ? "Оператор занял стол для ручного запуска"
          : "Оператор запросил запуск",
    },
    {
      at: run.tracksPrinterTelemetry && !run.remoteStartPending ? run.startedAt : null,
      label: "Начата отправка команды принтеру",
    },
    {at: run.observedPrintingAt, label: "Начало печати по данным принтера"},
    {at: run.endedAt, label: run.outcome ? outcomeEvents[run.outcome] : "Исход зафиксирован"},
    {at: run.bedReleasedAt, label: "Стол свободен"},
    {at: run.inspectedAt, label: "Детали проверены"},
    {
      at: !run.startedAt && !run.outcome ? (forecast?.startAt ?? run.plannedStartAt) : null,
      label: "Начало подготовки",
      planned: true,
    },
    {
      at: !run.observedPrintingAt && !run.outcome ? forecast?.printStartAt : null,
      label: "Начало печати",
      planned: true,
    },
    {at: !run.outcome ? forecast?.printEndAt : null, label: "Окончание печати", planned: true},
    {
      at: !run.bedReleasedAt ? forecast?.releaseAt : null,
      label: "Освобождение стола",
      planned: true,
    },
    {at: !run.inspectedAt ? forecast?.availableAt : null, label: "Выпуск доступен", planned: true},
  ];

  return (
    <Box component="ol" aria-label="События прогона" sx={{listStyle: "none", m: 0, pl: 0.75}}>
      {events
        .flatMap(({at, label, planned}) => (at ? [{at, label, planned}] : []))
        .sort((left, right) => Date.parse(left.at) - Date.parse(right.at))
        .map(({at, label, planned}) => (
          <Box
            component="li"
            key={label}
            sx={{
              position: "relative",
              pl: 2,
              pb: 1.25,
              borderInlineStart: "1px solid",
              borderColor: "divider",
              "&:last-child": {pb: 0, borderColor: "transparent"},
              "&::before": {
                content: '""',
                position: "absolute",
                insetInlineStart: "-4.5px",
                top: "6px",
                width: 8,
                height: 8,
                borderRadius: "50%",
                bgcolor: planned ? "primary.main" : "text.secondary",
              },
            }}
          >
            <Typography
              component="time"
              dateTime={at}
              variant="caption"
              color={planned ? "primary.main" : "text.secondary"}
              sx={{display: "block"}}
            >
              {format.format(new Date(at))}
            </Typography>
            <Typography variant="body2" color={planned ? "primary.main" : "text.primary"}>
              {planned ? "План · " : ""}
              {label}
            </Typography>
          </Box>
        ))}
    </Box>
  );
}
